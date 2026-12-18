using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Copypaste
{
    internal sealed class ClipboardWatcher : NativeWindow, IDisposable
    {
        private const int WM_CLIPBOARDUPDATE = 0x031D;
        private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        private const uint CF_TEXT = 1;
        private const uint CF_BITMAP = 2;
        private const uint CF_METAFILEPICT = 3;
        private const uint CF_OEMTEXT = 7;
        private const uint CF_DIB = 8;
        private const uint CF_PALETTE = 9;
        private const uint CF_UNICODETEXT = 13;
        private const uint CF_ENHMETAFILE = 14;
        private const uint CF_HDROP = 15;
        private const uint CF_LOCALE = 16;
        private const uint CF_DIBV5 = 17;

        private const int DROPEFFECT_COPY = 1;
        private const int DROPEFFECT_MOVE = 2;
        private const uint GMEM_MOVEABLE = 0x0002;

        private readonly uint _cfMarker;
        private readonly uint _cfPreferredDropEffect;
        private readonly uint _cfFileNameW;
        private readonly uint _cfFileName;
        private readonly uint _cfExcludeMonitor;
        private readonly uint _cfCanIncludeHistory;
        private readonly uint _cfCanUploadCloud;
        private readonly uint _cfViewerIgnore;
        private readonly uint _cfHtmlFormat;
        private readonly uint _cfRtfFormat;
        private readonly uint _cfPngFormat;

        private static readonly HashSet<string> StandardImageFormatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PNG", "HTML Format", "DataObject", "Ole Private Data", "Preferred DropEffect",
            "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard",
            "Chromium internal source RFH token", "Chromium internal source URL",
            "text/html", "image/png", "image/jpeg", "image/webp"
        };

        private readonly Store _store;
        private readonly TailscaleClient _tailscale;
        private readonly Action _onShared;
        private readonly Action _onRemoteReceived;
        private readonly System.Windows.Forms.Timer _debounceTimer;
        private readonly Dictionary<string, DateTime> _recentRemoteHashes = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        private uint _lastSeq;
        private bool _disposed;

        public bool Paused { get; set; }
        public bool SyncEnabled { get; set; }

        public ClipboardWatcher(Store store, TailscaleClient tailscale, Action onShared, Action onRemoteReceived = null)
        {
            _store = store;
            _tailscale = tailscale;
            _onShared = onShared;
            _onRemoteReceived = onRemoteReceived;
            SyncEnabled = Config.GetSyncEnabled();

            _cfMarker = RegisterClipboardFormat(Config.MarkerFormatName);
            _cfPreferredDropEffect = RegisterClipboardFormat("Preferred DropEffect");
            _cfFileNameW = RegisterClipboardFormat("FileNameW");
            _cfFileName = RegisterClipboardFormat("FileName");
            _cfExcludeMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            _cfCanIncludeHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
            _cfCanUploadCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
            _cfViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");
            _cfHtmlFormat = RegisterClipboardFormat("HTML Format");
            _cfRtfFormat = RegisterClipboardFormat("Rich Text Format");
            _cfPngFormat = RegisterClipboardFormat("PNG");

            _debounceTimer = new System.Windows.Forms.Timer { Interval = 45 };
            _debounceTimer.Tick += (s, e) =>
            {
                _debounceTimer.Stop();
                ProcessClipboard();
            };

            var cp = new CreateParams
            {
                Caption = "CopypasteClipboardWatcher",
                Parent = HWND_MESSAGE
            };
            CreateHandle(cp);

            _lastSeq = GetClipboardSequenceNumber();
            if (!AddClipboardFormatListener(Handle))
            {
                Config.Log("클립보드 감시 등록 실패: " + Marshal.GetLastWin32Error());
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                var seq = GetClipboardSequenceNumber();
                if (seq != _lastSeq)
                {
                    _debounceTimer.Stop();
                    _debounceTimer.Start();
                }
                return;
            }
            base.WndProc(ref m);
        }

        public bool CopyTextOnly(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (!TryOpenClipboard()) return false;
            try
            {
                if (!EmptyClipboard()) return false;
                var ok = SetBytes(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
                return ok;
            }
            finally
            {
                CloseClipboard();
                _lastSeq = GetClipboardSequenceNumber();
            }
        }

        private bool IsOwnShareLink(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var id = _tailscale.Identity;
            if (id == null || string.IsNullOrEmpty(id.Host)) return false;
            var prefix = string.Format(CultureInfo.InvariantCulture, "https://{0}:{1}/", id.Host, Config.PublicPort);
            return text.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private void ProcessClipboard()
        {
            if (_disposed) return;
            var seen = GetClipboardSequenceNumber();
            if (seen == _lastSeq) return;
            _lastSeq = seen;
            if (Paused) return;

            var formats = new HashSet<uint>();
            List<string> paths = null;
            byte[] hDropBytes = null;
            byte[] fileNameWBytes = null;
            byte[] fileNameBytes = null;
            byte[] rawPngBytes = null;
            string plainText = null;
            var isCut = false;
            var hasCustomNonStandardFormats = false;

            if (!TryOpenClipboard()) return;
            try
            {
                uint fmt = 0;
                while ((fmt = EnumClipboardFormats(fmt)) != 0)
                {
                    formats.Add(fmt);
                }

                // 우리가 이미 처리했거나 비밀번호 관리자 등이 "기록 금지"로 표시한 내용은 건드리지 않는다.
                if (formats.Contains(_cfMarker) ||
                    formats.Contains(_cfExcludeMonitor) ||
                    formats.Contains(_cfViewerIgnore))
                {
                    return;
                }

                int historyFlag;
                if (formats.Contains(_cfCanIncludeHistory) && TryReadDword(_cfCanIncludeHistory, out historyFlag) && historyFlag == 0)
                {
                    return;
                }
                int cloudFlag;
                if (formats.Contains(_cfCanUploadCloud) && TryReadDword(_cfCanUploadCloud, out cloudFlag) && cloudFlag == 0)
                {
                    return;
                }

                if (formats.Contains(CF_HDROP))
                {
                    int dropEffect;
                    if (formats.Contains(_cfPreferredDropEffect) &&
                        TryReadDword(_cfPreferredDropEffect, out dropEffect) &&
                        (dropEffect & DROPEFFECT_MOVE) != 0)
                    {
                        isCut = true;
                    }
                    else
                    {
                        var hDrop = GetClipboardData(CF_HDROP);
                        if (hDrop != IntPtr.Zero)
                        {
                            paths = ReadDropFiles(hDrop);
                            hDropBytes = CopyHGlobalBytes(hDrop);
                            if (formats.Contains(_cfFileNameW))
                            {
                                fileNameWBytes = CopyHGlobalBytes(GetClipboardData(_cfFileNameW));
                            }
                            if (formats.Contains(_cfFileName))
                            {
                                fileNameBytes = CopyHGlobalBytes(GetClipboardData(_cfFileName));
                            }
                        }
                    }
                }

                if (formats.Contains(CF_UNICODETEXT))
                {
                    plainText = ReadUnicodeText();
                }

                if (formats.Contains(_cfPngFormat))
                {
                    rawPngBytes = CopyHGlobalBytes(GetClipboardData(_cfPngFormat));
                }

                foreach (var f in formats)
                {
                    if (f == CF_BITMAP || f == CF_DIB || f == CF_DIBV5 || f == CF_PALETTE ||
                        f == CF_TEXT || f == CF_UNICODETEXT || f == CF_OEMTEXT || f == CF_LOCALE)
                    {
                        continue;
                    }
                    var name = GetFormatName(f);
                    if (string.IsNullOrEmpty(name) || !StandardImageFormatNames.Contains(name))
                    {
                        hasCustomNonStandardFormats = true;
                        break;
                    }
                }
            }
            finally
            {
                CloseClipboard();
            }

            // 1) 순수한 파일 복사 처리 (잘라내기 Ctrl+X 제외)
            var hasImageFormat = formats.Contains(CF_BITMAP) || formats.Contains(CF_DIB) ||
                                 formats.Contains(CF_DIBV5) || formats.Contains(_cfPngFormat);
            var hasRichFormat = formats.Contains(_cfHtmlFormat) || formats.Contains(_cfRtfFormat) ||
                                formats.Contains(CF_ENHMETAFILE) || formats.Contains(CF_METAFILEPICT);

            if (formats.Contains(CF_HDROP))
            {
                if (isCut || hasImageFormat || hasRichFormat) return;
                if (paths == null || paths.Count == 0 || hDropBytes == null || hDropBytes.Length == 0) return;
                HandleFileCopy(seen, paths, hDropBytes, fileNameWBytes, fileNameBytes);
                return;
            }

            var hasNonEmptyText = !string.IsNullOrWhiteSpace(plainText);

            // 2) 이미지 복사 처리: 원본 이미지 유지 + 텍스트 슬롯에 링크 추가
            if (hasImageFormat && !formats.Contains(_cfRtfFormat) && !hasNonEmptyText)
            {
                HandleImageCopy(seen, rawPngBytes, !hasCustomNonStandardFormats);
                return;
            }

            // 3) 텍스트 복사 처리: 원본 클립보드는 그대로 두고 공유 목록·트레이에 링크 자동 등록
            if (hasNonEmptyText)
            {
                HandleTextCopy(seen, plainText);
            }
        }

        private void HandleFileCopy(uint seen, List<string> paths, byte[] hDropBytes, byte[] fileNameWBytes, byte[] fileNameBytes)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                if (!File.Exists(paths[i]) && !Directory.Exists(paths[i])) return;
            }

            Config.Log("파일 복사 감지: " + paths.Count + "개");

            for (var i = 0; i < paths.Count; i++)
            {
                if (Security.IsSensitive(paths[i]))
                {
                    Config.Log("민감한 경로라 공유하지 않음: " + Path.GetFileName(paths[i].TrimEnd('\\', '/')));
                    return;
                }
            }

            var problem = _tailscale.Problem;
            if (problem != null)
            {
                Config.Log("링크를 만들지 않음: " + problem);
                return;
            }

            if (GetClipboardSequenceNumber() != seen)
            {
                Config.Log("읽는 사이 클립보드가 바뀌어 건드리지 않음");
                return;
            }

            var share = _store.Add(paths);
            var url = _tailscale.LinkFor(share);
            if (string.IsNullOrEmpty(url)) return;

            if (!TryOpenClipboard()) return;
            var wrote = false;
            try
            {
                if (GetClipboardSequenceNumber() != seen)
                {
                    Config.Log("쓰기 직전 클립보드가 바뀌어 건드리지 않음");
                    return;
                }

                if (!EmptyClipboard()) return;

                if (!SetBytes(CF_HDROP, hDropBytes)) return;
                SetBytes(_cfPreferredDropEffect, BitConverter.GetBytes(DROPEFFECT_COPY));
                if (fileNameWBytes != null && fileNameWBytes.Length > 0)
                {
                    SetBytes(_cfFileNameW, fileNameWBytes);
                }
                if (fileNameBytes != null && fileNameBytes.Length > 0)
                {
                    SetBytes(_cfFileName, fileNameBytes);
                }
                SetBytes(CF_UNICODETEXT, Encoding.Unicode.GetBytes(url + "\0"));
                SetBytes(_cfMarker, Encoding.UTF8.GetBytes("1\0"));
                wrote = true;
            }
            finally
            {
                CloseClipboard();
                if (wrote) _lastSeq = GetClipboardSequenceNumber();
            }

            if (wrote)
            {
                Config.Log("공유: " + share.Name);
                if (SyncEnabled)
                {
                    var linkBytes = new UTF8Encoding(false).GetBytes(url);
                    _tailscale.BroadcastSync("link", linkBytes, Security.Sha256Hex(linkBytes), url);
                }
                NotifyShared();
            }
        }

        private void HandleImageCopy(uint seen, byte[] rawPngBytes, bool canRewriteClipboard)
        {
            byte[] pngBytes = null;
            Bitmap bitmapForClipboard = null;
            var width = 0;
            var height = 0;

            try
            {
                if (rawPngBytes != null && rawPngBytes.Length > 0)
                {
                    pngBytes = rawPngBytes;
                    using (var ms = new MemoryStream(pngBytes))
                    using (var img = Image.FromStream(ms))
                    {
                        width = img.Width;
                        height = img.Height;
                        if (canRewriteClipboard)
                        {
                            bitmapForClipboard = new Bitmap(img);
                        }
                    }
                }
                else
                {
                    Image clipImg = null;
                    try { clipImg = Clipboard.GetImage(); } catch { }
                    if (clipImg == null) return;
                    using (clipImg)
                    {
                        width = clipImg.Width;
                        height = clipImg.Height;
                        using (var ms = new MemoryStream())
                        {
                            clipImg.Save(ms, ImageFormat.Png);
                            pngBytes = ms.ToArray();
                        }
                        if (canRewriteClipboard)
                        {
                            bitmapForClipboard = new Bitmap(clipImg);
                        }
                    }
                }

                if (pngBytes == null || pngBytes.Length == 0) return;
                if (pngBytes.Length > Store.MaxImageShareBytes)
                {
                    Config.Log("이미지가 너무 커서 공유하지 않음 (" + pngBytes.Length + " bytes)");
                    return;
                }

                var problem = _tailscale.Problem;
                if (problem != null)
                {
                    Config.Log("링크를 만들지 않음: " + problem);
                    return;
                }

                if (GetClipboardSequenceNumber() != seen) return;
                var imgHash = Security.Sha256Hex(pngBytes);
                if (IsRecentRemoteHash(imgHash)) return;

                var share = _store.AddImage(pngBytes, width, height);
                if (share == null) return;
                var url = _tailscale.LinkFor(share);
                if (string.IsNullOrEmpty(url)) return;

                // 표준 이미지 복사일 때만 원본 이미지 데이터(Bitmap + PNG)를 유지한 채 텍스트 슬롯에 링크를 함께 넣는다.
                // (Figma/PowerPoint 등 앱 고유 벡터 포맷이 있으면 원본 클립보드를 건드리지 않는다.)
                if (canRewriteClipboard && bitmapForClipboard != null && GetClipboardSequenceNumber() == seen)
                {
                    try
                    {
                        var dataObj = new DataObject();
                        dataObj.SetData(DataFormats.Bitmap, true, bitmapForClipboard);
                        dataObj.SetData("PNG", false, new MemoryStream(pngBytes));
                        dataObj.SetData(DataFormats.UnicodeText, true, url);
                        dataObj.SetData(Config.MarkerFormatName, false, "1");
                        Clipboard.SetDataObject(dataObj, true);
                        _lastSeq = GetClipboardSequenceNumber();
                    }
                    catch
                    {
                    }
                }

                Config.Log("공유: " + share.DisplayTitle);
                if (SyncEnabled)
                {
                    if (pngBytes.Length <= Config.SyncMaxImageBytes)
                    {
                        _tailscale.BroadcastSync("image", pngBytes, imgHash, url);
                    }
                    else
                    {
                        var linkBytes = new UTF8Encoding(false).GetBytes(url);
                        _tailscale.BroadcastSync("link", linkBytes, Security.Sha256Hex(linkBytes), url);
                    }
                }
                NotifyShared();
            }
            catch
            {
            }
            finally
            {
                if (bitmapForClipboard != null)
                {
                    try { bitmapForClipboard.Dispose(); } catch { }
                }
            }
        }

        private void HandleTextCopy(uint seen, string text)
        {
            if (IsOwnShareLink(text)) return;
            if (Security.IsSensitiveText(text))
            {
                Config.Log("민감한 텍스트라 공유하지 않음");
                return;
            }
            var txtBytes = new UTF8Encoding(false).GetBytes(text);
            if (txtBytes.Length > Store.MaxTextShareBytes)
            {
                Config.Log("텍스트가 너무 커서 공유하지 않음");
                return;
            }
            var problem = _tailscale.Problem;
            if (problem != null)
            {
                Config.Log("링크를 만들지 않음: " + problem);
                return;
            }
            if (GetClipboardSequenceNumber() != seen) return;
            var txtHash = Security.Sha256Hex(txtBytes);
            if (IsRecentRemoteHash(txtHash)) return;

            var share = _store.AddText(text);
            if (share == null) return;
            var url = _tailscale.LinkFor(share);

            Config.Log("공유: " + share.DisplayTitle);
            if (SyncEnabled && !string.IsNullOrEmpty(url))
            {
                if (txtBytes.Length <= Config.SyncMaxTextBytes)
                {
                    _tailscale.BroadcastSync("text", txtBytes, txtHash, url);
                }
                else
                {
                    var linkBytes = new UTF8Encoding(false).GetBytes(url);
                    _tailscale.BroadcastSync("link", linkBytes, Security.Sha256Hex(linkBytes), url);
                }
            }
            NotifyShared();
        }

        private void MarkRemoteHash(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return;
            var now = DateTime.UtcNow;
            var expired = new List<string>();
            foreach (var kv in _recentRemoteHashes)
            {
                if ((now - kv.Value).TotalSeconds >= 15) expired.Add(kv.Key);
            }
            for (var i = 0; i < expired.Count; i++) _recentRemoteHashes.Remove(expired[i]);
            _recentRemoteHashes[hash] = now;
        }

        private bool IsRecentRemoteHash(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return false;
            DateTime ts;
            return _recentRemoteHashes.TryGetValue(hash, out ts) && (DateTime.UtcNow - ts).TotalSeconds < 15;
        }

        public void ApplyRemoteSync(string kind, byte[] body, string hash, string url, string from)
        {
            if (_disposed || Paused || !SyncEnabled || body == null || body.Length == 0) return;
            var effectiveHash = string.IsNullOrEmpty(hash) ? Security.Sha256Hex(body) : hash;
            if (IsRecentRemoteHash(effectiveHash)) return;
            MarkRemoteHash(effectiveHash);

            var applied = false;
            try
            {
                if (kind == "text" || kind == "link")
                {
                    var str = Encoding.UTF8.GetString(body);
                    if (string.IsNullOrEmpty(str)) return;
                    if (!TryOpenClipboard()) return;
                    try
                    {
                        if (!EmptyClipboard()) return;
                        if (SetBytes(CF_UNICODETEXT, Encoding.Unicode.GetBytes(str + "\0")))
                        {
                            SetBytes(_cfMarker, Encoding.UTF8.GetBytes("1\0"));
                            applied = true;
                        }
                    }
                    finally
                    {
                        CloseClipboard();
                        _lastSeq = GetClipboardSequenceNumber();
                    }
                }
                else if (kind == "image")
                {
                    using (var ms = new MemoryStream(body))
                    using (var img = Image.FromStream(ms))
                    using (var bmp = new Bitmap(img))
                    {
                        var dataObj = new DataObject();
                        dataObj.SetData(DataFormats.Bitmap, true, bmp);
                        dataObj.SetData("PNG", false, new MemoryStream(body));
                        if (!string.IsNullOrEmpty(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            dataObj.SetData(DataFormats.UnicodeText, true, url);
                        }
                        dataObj.SetData(Config.MarkerFormatName, false, "1");
                        Clipboard.SetDataObject(dataObj, true);
                        _lastSeq = GetClipboardSequenceNumber();
                        applied = true;
                    }
                }
            }
            catch
            {
            }

            if (applied)
            {
                Config.Log("클립보드 수신(" + kind + "): " + from);
                var handler = _onRemoteReceived;
                if (handler != null) handler();
            }
        }

        private void NotifyShared()
        {
            var handler = _onShared;
            if (handler != null) handler();
        }

        private bool TryOpenClipboard()
        {
            for (var i = 0; i < 6; i++)
            {
                if (OpenClipboard(Handle)) return true;
                Thread.Sleep(25);
            }
            return false;
        }

        private static string ReadUnicodeText()
        {
            var h = GetClipboardData(CF_UNICODETEXT);
            if (h == IntPtr.Zero) return null;
            var bytes = CopyHGlobalBytes(h);
            if (bytes == null || bytes.Length < 2) return null;
            var s = Encoding.Unicode.GetString(bytes);
            var nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        private static string GetFormatName(uint format)
        {
            var sb = new StringBuilder(256);
            var len = GetClipboardFormatNameW(format, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : null;
        }

        private static bool TryReadDword(uint format, out int value)
        {
            value = 0;
            var h = GetClipboardData(format);
            if (h == IntPtr.Zero) return false;
            var bytes = CopyHGlobalBytes(h);
            if (bytes == null || bytes.Length < 4) return false;
            value = BitConverter.ToInt32(bytes, 0);
            return true;
        }

        private static List<string> ReadDropFiles(IntPtr hDrop)
        {
            var count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            if (count == 0 || count > 10000) return null;
            var result = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                var len = DragQueryFileW(hDrop, i, null, 0);
                if (len == 0) continue;
                var sb = new StringBuilder((int)len + 1);
                if (DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity) > 0)
                {
                    result.Add(sb.ToString());
                }
            }
            return result;
        }

        private static byte[] CopyHGlobalBytes(IntPtr hGlobal)
        {
            if (hGlobal == IntPtr.Zero) return null;
            var size = (long)GlobalSize(hGlobal);
            if (size <= 0 || size > 64 * 1024 * 1024) return null;
            var ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                var data = new byte[size];
                Marshal.Copy(ptr, data, 0, (int)size);
                return data;
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }
        }

        private static bool SetBytes(uint format, byte[] data)
        {
            if (format == 0 || data == null || data.Length == 0) return false;
            var hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
            if (hMem == IntPtr.Zero) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            try
            {
                Marshal.Copy(data, 0, ptr, data.Length);
            }
            finally
            {
                GlobalUnlock(hMem);
            }

            if (SetClipboardData(format, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _debounceTimer.Stop(); _debounceTimer.Dispose(); } catch { }
            if (Handle != IntPtr.Zero)
            {
                try { RemoveClipboardFormatListener(Handle); } catch { }
                try { DestroyHandle(); } catch { }
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern uint EnumClipboardFormats(uint format);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder lpszFile, uint cch);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr GlobalSize(IntPtr hMem);
    }
}
