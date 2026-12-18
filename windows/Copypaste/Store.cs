using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Copypaste
{
    internal sealed class Share
    {
        public string Token { get; set; }
        public List<string> Paths { get; set; }
        public string Name { get; set; }
        public bool IsArchive { get; set; }
        public long CreatedUnix { get; set; }
        public string Kind { get; set; }        // "file" (기본), "text", "image"
        public string Title { get; set; }       // 메뉴·목록 표시 이름
        public string BlobFile { get; set; }    // blobs/ 내부 파일명 (text/image 전용)
        public string ContentHash { get; set; } // 중복 공유 방지용 SHA-256

        [ScriptIgnore]
        public string ResolvedKind
        {
            get { return string.IsNullOrEmpty(Kind) ? "file" : Kind; }
        }

        [ScriptIgnore]
        public string DisplayTitle
        {
            get { return string.IsNullOrEmpty(Title) ? Name : Title; }
        }

        [ScriptIgnore]
        public DateTime CreatedUtc
        {
            get { return UnixEpoch.AddSeconds(CreatedUnix); }
        }

        public DateTime GetExpiresUtc(TimeSpan ttl)
        {
            return CreatedUtc.Add(ttl);
        }

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long NowUnix()
        {
            return (long)(DateTime.UtcNow - UnixEpoch).TotalSeconds;
        }
    }

    internal sealed class Store
    {
        public const int MaxTextShareBytes = 10 * 1024 * 1024;  // 10 MB
        public const int MaxImageShareBytes = 50 * 1024 * 1024; // 50 MB
        public const int MaxBlobShares = 100;

        private readonly object _lock = new object();
        private readonly string _filePath;
        private readonly string _blobsDir;
        private readonly TimeSpan _ttl;
        private readonly List<Share> _shares = new List<Share>();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public Store() : this(Config.SharesPath, Config.ShareTtl)
        {
        }

        internal Store(string filePath, TimeSpan ttl)
        {
            _filePath = filePath;
            var dir = Path.GetDirectoryName(filePath) ?? Config.DataDir;
            _blobsDir = Path.Combine(dir, "blobs");
            _ttl = ttl;
            Load();
        }

        private void Load()
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                    Config.RestrictDirectoryToCurrentUser(dir);
                }
                if (!Directory.Exists(_blobsDir))
                {
                    Directory.CreateDirectory(_blobsDir);
                    Config.RestrictDirectoryToCurrentUser(_blobsDir);
                }

                if (File.Exists(_filePath))
                {
                    var text = File.ReadAllText(_filePath, Encoding.UTF8);
                    var loaded = _json.Deserialize<List<Share>>(text);
                    if (loaded != null)
                    {
                        foreach (var s in loaded)
                        {
                            if (s == null || string.IsNullOrEmpty(s.Token)) continue;
                            if (s.Paths == null) s.Paths = new List<string>();
                            var k = s.ResolvedKind;
                            if ((k == "file" && s.Paths.Count > 0) ||
                                ((k == "text" || k == "image") && !string.IsNullOrEmpty(s.BlobFile)))
                            {
                                _shares.Add(s);
                            }
                        }
                    }
                }

                lock (_lock)
                {
                    PruneAndSaveLocked();
                }
            }
            catch
            {
            }
        }

        private void PruneAndSaveLocked()
        {
            var now = DateTime.UtcNow;
            _shares.RemoveAll(s => s.GetExpiresUtc(_ttl) < now);

            var blobCount = 0;
            for (var i = 0; i < _shares.Count; i++)
            {
                if (!string.IsNullOrEmpty(_shares[i].BlobFile)) blobCount++;
            }
            if (blobCount > MaxBlobShares)
            {
                var toDrop = blobCount - MaxBlobShares;
                for (var i = 0; i < _shares.Count && toDrop > 0;)
                {
                    if (!string.IsNullOrEmpty(_shares[i].BlobFile))
                    {
                        _shares.RemoveAt(i);
                        toDrop--;
                    }
                    else
                    {
                        i++;
                    }
                }
            }

            // 만료되거나 제거된 블롭 파일 정리
            try
            {
                if (Directory.Exists(_blobsDir))
                {
                    var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < _shares.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(_shares[i].BlobFile))
                        {
                            active.Add(_shares[i].BlobFile);
                        }
                    }
                    var files = Directory.GetFiles(_blobsDir);
                    for (var i = 0; i < files.Length; i++)
                    {
                        var name = Path.GetFileName(files[i]);
                        if (!active.Contains(name))
                        {
                            try { File.Delete(files[i]); } catch { }
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var data = _json.Serialize(_shares);
                var tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, data, new UTF8Encoding(false));
                if (File.Exists(_filePath))
                {
                    File.Replace(tmp, _filePath, null);
                }
                else
                {
                    File.Move(tmp, _filePath);
                }
                Config.RestrictFileToCurrentUser(_filePath);
            }
            catch
            {
            }
        }

        public string GetBlobPath(Share share)
        {
            if (share == null || string.IsNullOrEmpty(share.BlobFile)) return null;
            if (share.BlobFile.IndexOf('/') >= 0 || share.BlobFile.IndexOf('\\') >= 0) return null;
            return Path.Combine(_blobsDir, share.BlobFile);
        }

        /// <summary>
        /// 같은 파일을 다시 복사하면 같은 링크를 재사용하고 만료 시간만 갱신한다.
        /// </summary>
        public Share Add(IList<string> paths)
        {
            if (paths == null || paths.Count == 0)
            {
                throw new ArgumentException("paths must not be empty", "paths");
            }

            var list = new List<string>(paths);
            lock (_lock)
            {
                for (var i = 0; i < _shares.Count; i++)
                {
                    if (_shares[i].ResolvedKind == "file" && PathsEqual(_shares[i].Paths, list))
                    {
                        var existing = _shares[i];
                        _shares.RemoveAt(i);
                        existing.CreatedUnix = Share.NowUnix();
                        _shares.Add(existing);
                        PruneAndSaveLocked();
                        return Clone(existing);
                    }
                }

                var firstName = GetDisplayName(list[0]);
                bool isArchive;
                string name;
                if (list.Count == 1)
                {
                    isArchive = Directory.Exists(list[0]);
                    name = isArchive ? firstName + ".zip" : firstName;
                }
                else
                {
                    isArchive = true;
                    name = string.Format(CultureInfo.InvariantCulture, "{0} 외 {1}개.zip", firstName, list.Count - 1);
                }

                var share = new Share
                {
                    Token = Security.GenerateRandomToken(22), // 약 130비트
                    Paths = list,
                    Name = name,
                    IsArchive = isArchive,
                    CreatedUnix = Share.NowUnix(),
                    Kind = "file"
                };
                _shares.Add(share);
                PruneAndSaveLocked();
                return Clone(share);
            }
        }

        public Share AddText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var bytes = new UTF8Encoding(false).GetBytes(text);
            if (bytes.Length == 0 || bytes.Length > MaxTextShareBytes) return null;

            var hash = Security.Sha256Hex(bytes);
            lock (_lock)
            {
                for (var i = 0; i < _shares.Count; i++)
                {
                    if (_shares[i].ResolvedKind == "text" &&
                        string.Equals(_shares[i].ContentHash, hash, StringComparison.Ordinal))
                    {
                        var blob = GetBlobPath(_shares[i]);
                        if (blob != null && File.Exists(blob))
                        {
                            var existing = _shares[i];
                            _shares.RemoveAt(i);
                            existing.CreatedUnix = Share.NowUnix();
                            _shares.Add(existing);
                            PruneAndSaveLocked();
                            return Clone(existing);
                        }
                    }
                }

                var token = Security.GenerateRandomToken(22);
                var blobName = token + ".txt";
                if (!WriteBlob(blobName, bytes)) return null;

                var share = new Share
                {
                    Token = token,
                    Paths = new List<string>(),
                    Name = "text.txt",
                    IsArchive = false,
                    CreatedUnix = Share.NowUnix(),
                    Kind = "text",
                    Title = BuildTextPreviewTitle(text),
                    BlobFile = blobName,
                    ContentHash = hash
                };
                _shares.Add(share);
                PruneAndSaveLocked();
                return Clone(share);
            }
        }

        public Share AddImage(byte[] pngData, int width, int height)
        {
            if (pngData == null || pngData.Length == 0 || pngData.Length > MaxImageShareBytes) return null;

            var hash = Security.Sha256Hex(pngData);
            lock (_lock)
            {
                for (var i = 0; i < _shares.Count; i++)
                {
                    if (_shares[i].ResolvedKind == "image" &&
                        string.Equals(_shares[i].ContentHash, hash, StringComparison.Ordinal))
                    {
                        var blob = GetBlobPath(_shares[i]);
                        if (blob != null && File.Exists(blob))
                        {
                            var existing = _shares[i];
                            _shares.RemoveAt(i);
                            existing.CreatedUnix = Share.NowUnix();
                            _shares.Add(existing);
                            PruneAndSaveLocked();
                            return Clone(existing);
                        }
                    }
                }

                var token = Security.GenerateRandomToken(22);
                var blobName = token + ".png";
                if (!WriteBlob(blobName, pngData)) return null;

                var title = (width > 0 && height > 0)
                    ? string.Format(CultureInfo.InvariantCulture, "이미지 ({0}×{1})", width, height)
                    : "이미지";

                var share = new Share
                {
                    Token = token,
                    Paths = new List<string>(),
                    Name = "image.png",
                    IsArchive = false,
                    CreatedUnix = Share.NowUnix(),
                    Kind = "image",
                    Title = title,
                    BlobFile = blobName,
                    ContentHash = hash
                };
                _shares.Add(share);
                PruneAndSaveLocked();
                return Clone(share);
            }
        }

        private bool WriteBlob(string blobName, byte[] data)
        {
            try
            {
                if (!Directory.Exists(_blobsDir))
                {
                    Directory.CreateDirectory(_blobsDir);
                    Config.RestrictDirectoryToCurrentUser(_blobsDir);
                }
                var dest = Path.Combine(_blobsDir, blobName);
                File.WriteAllBytes(dest, data);
                Config.RestrictFileToCurrentUser(dest);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static string BuildTextPreviewTitle(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "텍스트";
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var first = "";
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length > 0)
                {
                    first = trimmed;
                    break;
                }
            }
            var parts = first.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var collapsed = string.Join(" ", parts);
            const int limit = 34;
            var snippet = collapsed.Length > limit ? collapsed.Substring(0, limit) + "…" : collapsed;
            return snippet.Length == 0 ? "텍스트" : "텍스트: " + snippet;
        }

        public Share Get(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            var now = DateTime.UtcNow;
            lock (_lock)
            {
                for (var i = 0; i < _shares.Count; i++)
                {
                    var s = _shares[i];
                    if (string.Equals(s.Token, token, StringComparison.Ordinal) && s.GetExpiresUtc(_ttl) >= now)
                    {
                        return Clone(s);
                    }
                }
                return null;
            }
        }

        /// <summary>
        /// 최신순
        /// </summary>
        public List<Share> All()
        {
            lock (_lock)
            {
                PruneAndSaveLocked();
                var result = new List<Share>(_shares.Count);
                for (var i = _shares.Count - 1; i >= 0; i--)
                {
                    result.Add(Clone(_shares[i]));
                }
                return result;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _shares.Clear();
                PruneAndSaveLocked();
            }
        }

        public TimeSpan Ttl
        {
            get { return _ttl; }
        }

        private static bool PathsEqual(List<string> a, List<string> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        private static string GetDisplayName(string path)
        {
            var trimmed = path.TrimEnd('\\', '/');
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? trimmed : name;
        }

        private static Share Clone(Share s)
        {
            return new Share
            {
                Token = s.Token,
                Paths = s.Paths != null ? new List<string>(s.Paths) : new List<string>(),
                Name = s.Name,
                IsArchive = s.IsArchive,
                CreatedUnix = s.CreatedUnix,
                Kind = s.Kind,
                Title = s.Title,
                BlobFile = s.BlobFile,
                ContentHash = s.ContentHash
            };
        }
    }
}
