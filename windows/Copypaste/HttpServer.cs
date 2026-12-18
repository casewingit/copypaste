using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Copypaste
{
    internal sealed class HttpServer : IDisposable
    {
        private const int MaxActiveConnections = 32;
        private const int MaxHeaderBytes = 65536;
        private const int HeaderTimeoutMs = 10000;
        private const int FileChunkSize = 1 << 20; // 1MB

        private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private readonly Store _store;
        private readonly Func<TailscaleIdentity> _identityProvider;
        private readonly Action<string, byte[], string, string, string> _onSyncReceived;
        private readonly int _publicPort;
        private readonly string _upstreamSecret;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private int _activeConnections;
        private bool _disposed;

        public int LocalPort { get; private set; }

        public HttpServer(Store store, TailscaleClient tailscale, Action<string, byte[], string, string, string> onSyncReceived = null)
            : this(store, () => tailscale.Identity, Config.LocalPort, Config.PublicPort, Security.UpstreamSecret, onSyncReceived)
        {
        }

        internal HttpServer(
            Store store,
            Func<TailscaleIdentity> identityProvider,
            int localPort,
            int publicPort,
            string upstreamSecret,
            Action<string, byte[], string, string, string> onSyncReceived = null)
        {
            _store = store;
            _identityProvider = identityProvider;
            _onSyncReceived = onSyncReceived;
            _publicPort = publicPort;
            _upstreamSecret = upstreamSecret;
            _listener = new TcpListener(IPAddress.Loopback, localPort);
        }

        public void Start()
        {
            _listener.Start();
            LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }

                if (Interlocked.Increment(ref _activeConnections) > MaxActiveConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    try { client.Close(); } catch { }
                    continue;
                }

                var accepted = client;
                var _ = Task.Run(() => HandleConnection(accepted));
            }
        }

        private void HandleConnection(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = HeaderTimeoutMs;
                    client.SendTimeout = 60000;

                    using (var stream = client.GetStream())
                    {
                        byte[] leftoverBody;
                        var rawHeader = ReadRequestHeader(stream, out leftoverBody);
                        if (rawHeader == null) return;
                        HandleRequest(stream, rawHeader, leftoverBody);
                        // 응답(예: 413/403)을 보낸 뒤 TCP RST 없이 클라이언트가 응답을 끝까지 읽도록 우아하게 종료한다.
                        try
                        {
                            client.Client.Shutdown(SocketShutdown.Send);
                            client.ReceiveTimeout = 200;
                            var drain = new byte[4096];
                            var drained = 0;
                            while (drained < 524288)
                            {
                                var n = stream.Read(drain, 0, drain.Length);
                                if (n <= 0) break;
                                drained += n;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Decrement(ref _activeConnections);
            }
        }

        private static string ReadRequestHeader(NetworkStream stream, out byte[] leftoverBody)
        {
            leftoverBody = new byte[0];
            var buf = new byte[4096];
            using (var ms = new MemoryStream())
            {
                while (ms.Length < MaxHeaderBytes)
                {
                    int read;
                    try
                    {
                        read = stream.Read(buf, 0, Math.Min(buf.Length, MaxHeaderBytes - (int)ms.Length));
                    }
                    catch
                    {
                        return null;
                    }
                    if (read <= 0) return null;
                    ms.Write(buf, 0, read);

                    var data = ms.GetBuffer();
                    var len = (int)ms.Length;
                    var end = IndexOfHeaderEnd(data, len);
                    if (end >= 0)
                    {
                        var bodyStart = end + 4;
                        var bodyLen = len - bodyStart;
                        if (bodyLen > 0)
                        {
                            leftoverBody = new byte[bodyLen];
                            Buffer.BlockCopy(data, bodyStart, leftoverBody, 0, bodyLen);
                        }
                        return Encoding.UTF8.GetString(data, 0, end);
                    }
                }
            }
            return null;
        }

        private static byte[] ReadRequestBody(NetworkStream stream, byte[] initial, int expectedLength)
        {
            var result = new byte[expectedLength];
            var copied = Math.Min(initial.Length, expectedLength);
            if (copied > 0)
            {
                Buffer.BlockCopy(initial, 0, result, 0, copied);
            }
            stream.ReadTimeout = 15000;
            while (copied < expectedLength)
            {
                int n;
                try
                {
                    n = stream.Read(result, copied, expectedLength - copied);
                }
                catch
                {
                    return null;
                }
                if (n <= 0) return null;
                copied += n;
            }
            return result;
        }

        private static int IndexOfHeaderEnd(byte[] data, int len)
        {
            for (var i = 0; i <= len - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private void HandleRequest(NetworkStream stream, string raw, byte[] initialBody)
        {
            var lines = raw.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
            {
                SendText(stream, "400 Bad Request", "bad request\n", "text/plain; charset=utf-8", false);
                return;
            }

            var parts = lines[0].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                SendText(stream, "400 Bad Request", "bad request\n", "text/plain; charset=utf-8", false);
                return;
            }

            var method = parts[0];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                var key = lines[i].Substring(0, colon).Trim().ToLowerInvariant();
                var val = lines[i].Substring(colon + 1).Trim();
                headers[key] = val;
            }

            if (!string.Equals(method, "GET", StringComparison.Ordinal) &&
                !string.Equals(method, "HEAD", StringComparison.Ordinal) &&
                !string.Equals(method, "POST", StringComparison.Ordinal))
            {
                SendText(stream, "405 Method Not Allowed", "method not allowed\n", "text/plain; charset=utf-8", false);
                return;
            }
            var headOnly = string.Equals(method, "HEAD", StringComparison.Ordinal);

            // 접근 통제 (모두 통과해야 함, 확인할 수 없으면 거부):
            // 1) Host가 이 기기의 tailnet 주소여야 한다 -> 웹페이지의 DNS 리바인딩/로컬 포트 직접 접근 차단
            // 2) tailscale serve가 붙여 주는 Tailscale-User-Login이 이 기기 소유 계정과 같아야 한다
            //    -> 같은 tailnet의 다른 사용자, 공유받은 기기, 태그 기기 차단
            var id = _identityProvider();
            if (id == null || string.IsNullOrEmpty(id.Login) || string.IsNullOrEmpty(id.Host))
            {
                SendText(stream, "503 Service Unavailable", "Tailscale 계정을 아직 확인하지 못했습니다.\n", "text/plain; charset=utf-8", headOnly);
                return;
            }

            string hostHeader;
            string userHeader;
            headers.TryGetValue("host", out hostHeader);
            headers.TryGetValue("tailscale-user-login", out userHeader);

            var expectedHost = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", id.Host, _publicPort);
            if (!string.Equals(hostHeader, expectedHost, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(userHeader, id.Login, StringComparison.OrdinalIgnoreCase))
            {
                SendText(stream, "403 Forbidden", "이 기기의 소유 계정으로 Tailscale을 통해서만 접근할 수 있습니다.\n", "text/plain; charset=utf-8", headOnly);
                return;
            }

            var rawTarget = parts[1];
            var qIdx = rawTarget.IndexOf('?');
            var path = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;
            var query = qIdx >= 0 ? rawTarget.Substring(qIdx + 1) : "";
            var queryItems = new HashSet<string>(query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            var wantRaw = queryItems.Contains("raw=1");
            var wantDownload = queryItems.Contains("download=1");
            string acceptHeader;
            headers.TryGetValue("accept", out acceptHeader);
            var acceptsHtml = acceptHeader != null && acceptHeader.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0;

            var comps = new List<string>(path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));

            // 3) tailscale serve가 붙이는 비밀 경로로 들어온 요청만 받는다 -> 로컬 포트로 직접 온 요청 차단
            if (comps.Count == 0 || !string.Equals(comps[0], _upstreamSecret, StringComparison.Ordinal))
            {
                SendText(stream, "404 Not Found", "not found\n", "text/plain; charset=utf-8", headOnly);
                return;
            }
            comps.RemoveAt(0);

            if (string.Equals(method, "POST", StringComparison.Ordinal))
            {
                if (comps.Count == 1 && string.Equals(comps[0], "sync", StringComparison.Ordinal))
                {
                    HandleSync(stream, headers, initialBody);
                }
                else
                {
                    SendText(stream, "405 Method Not Allowed", "method not allowed\n", "text/plain; charset=utf-8", false);
                }
                return;
            }

            if (comps.Count == 0)
            {
                SendText(stream, "200 OK", BuildIndexPage(id), "text/html; charset=utf-8", headOnly);
                return;
            }

            if (comps.Count < 2 || !string.Equals(comps[0], "s", StringComparison.Ordinal))
            {
                SendText(stream, "404 Not Found", "링크가 없거나 만료되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                return;
            }

            var share = _store.Get(comps[1]);
            if (share == null)
            {
                SendText(stream, "404 Not Found", "링크가 없거나 만료되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                return;
            }

            string xff;
            headers.TryGetValue("x-forwarded-for", out xff);
            var peer = SanitizePeer(xff);
            var what = string.Format(CultureInfo.InvariantCulture, "{0} <- {1}", share.DisplayTitle, peer);

            var kind = share.ResolvedKind;
            if (kind == "text" || kind == "image")
            {
                var blobPath = _store.GetBlobPath(share);
                if (string.IsNullOrEmpty(blobPath) || !File.Exists(blobPath))
                {
                    SendText(stream, "404 Not Found", "링크가 없거나 만료되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                    return;
                }
                long blobSize;
                try
                {
                    blobSize = new FileInfo(blobPath).Length;
                }
                catch
                {
                    SendText(stream, "404 Not Found", "링크가 없거나 만료되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                    return;
                }
                if (!headOnly)
                {
                    Config.Log("열람/다운로드: " + what);
                }

                var blobDisposition = wantDownload ? ("attachment; filename*=UTF-8''" + PctEncode(share.Name)) : null;
                string blobRange;
                headers.TryGetValue("range", out blobRange);

                if (kind == "text")
                {
                    if (!wantRaw && !wantDownload && acceptsHtml)
                    {
                        string textBody;
                        try
                        {
                            textBody = File.ReadAllText(blobPath, Encoding.UTF8);
                        }
                        catch
                        {
                            SendText(stream, "500 Internal Server Error", "내용을 읽지 못했습니다.\n", "text/plain; charset=utf-8", headOnly);
                            return;
                        }
                        var nonce = Security.GenerateRandomToken(24);
                        var html = BuildTextViewerPage(share, textBody, blobSize, nonce);
                        var csp = "default-src 'none'; style-src 'unsafe-inline'; script-src 'nonce-" + nonce + "'";
                        SendText(stream, "200 OK", html, "text/html; charset=utf-8", headOnly, csp);
                        return;
                    }
                    SendFile(stream, blobPath, blobDisposition, blobRange, headOnly, what, "text/plain; charset=utf-8");
                    return;
                }
                else
                {
                    if (!wantRaw && !wantDownload && acceptsHtml)
                    {
                        var nonce = Security.GenerateRandomToken(24);
                        var html = BuildImageViewerPage(share, blobSize, nonce);
                        var csp = "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; connect-src 'self'; script-src 'nonce-" + nonce + "'";
                        SendText(stream, "200 OK", html, "text/html; charset=utf-8", headOnly, csp);
                        return;
                    }
                    SendFile(stream, blobPath, blobDisposition, blobRange, headOnly, what, "image/png");
                    return;
                }
            }

            // 복사한 뒤에 경로가 민감한 곳을 가리키도록 바뀌었을 수 있으므로(심볼릭 링크 등) 보낼 때 다시 확인한다.
            for (var i = 0; i < share.Paths.Count; i++)
            {
                if (Security.IsSensitive(share.Paths[i]))
                {
                    SendText(stream, "404 Not Found", "링크가 없거나 만료되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                    return;
                }
            }

            for (var i = 0; i < share.Paths.Count; i++)
            {
                var p = share.Paths[i];
                if (!File.Exists(p) && !Directory.Exists(p))
                {
                    SendText(stream, "404 Not Found", "원본 파일이 이동되었거나 삭제되었습니다.\n", "text/plain; charset=utf-8", headOnly);
                    return;
                }
            }

            if (!headOnly)
            {
                Config.Log("다운로드 시작: " + what);
            }

            var disposition = "attachment; filename*=UTF-8''" + PctEncode(share.Name);
            if (share.IsArchive)
            {
                SendArchive(stream, share, disposition, headOnly, what);
            }
            else
            {
                string range;
                headers.TryGetValue("range", out range);
                SendFile(stream, share.Paths[0], disposition, range, headOnly, what, "application/octet-stream");
            }
        }

        private void HandleSync(NetworkStream stream, Dictionary<string, string> headers, byte[] initialBody)
        {
            string syncMarker;
            if (!headers.TryGetValue("x-copypaste-sync", out syncMarker) || syncMarker != "1")
            {
                SendText(stream, "403 Forbidden", "forbidden\n", "text/plain; charset=utf-8", false);
                return;
            }

            string kind;
            headers.TryGetValue("x-copypaste-kind", out kind);
            int maxLen;
            if (kind == "text") maxLen = Config.SyncMaxTextBytes;
            else if (kind == "image") maxLen = Config.SyncMaxImageBytes;
            else if (kind == "link") maxLen = Config.SyncMaxLinkBytes;
            else
            {
                SendText(stream, "400 Bad Request", "invalid kind\n", "text/plain; charset=utf-8", false);
                return;
            }

            string lenStr;
            int contentLen;
            if (!headers.TryGetValue("content-length", out lenStr) ||
                !int.TryParse(lenStr, NumberStyles.None, CultureInfo.InvariantCulture, out contentLen) ||
                contentLen <= 0 || contentLen > maxLen)
            {
                SendText(stream, "413 Payload Too Large", "payload too large\n", "text/plain; charset=utf-8", false);
                return;
            }

            var body = ReadRequestBody(stream, initialBody, contentLen);
            if (body == null) return;

            if (kind == "image" && !HasPngMagic(body))
            {
                SendText(stream, "400 Bad Request", "invalid png\n", "text/plain; charset=utf-8", false);
                return;
            }
            if (kind == "link")
            {
                var s = Encoding.UTF8.GetString(body).Trim();
                if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    SendText(stream, "400 Bad Request", "invalid url\n", "text/plain; charset=utf-8", false);
                    return;
                }
            }
            if (kind == "text")
            {
                var s = Encoding.UTF8.GetString(body);
                if (Security.IsSensitiveText(s))
                {
                    SendNoContent(stream);
                    return;
                }
            }

            string hash, shareUrl, fromHost;
            headers.TryGetValue("x-copypaste-hash", out hash);
            headers.TryGetValue("x-copypaste-url", out shareUrl);
            headers.TryGetValue("x-copypaste-from", out fromHost);
            if (fromHost != null && fromHost.Length > 128) fromHost = fromHost.Substring(0, 128);

            var cb = _onSyncReceived;
            if (cb != null)
            {
                cb(kind, body, hash ?? "", shareUrl ?? "", fromHost ?? "?");
            }
            SendNoContent(stream);
        }

        private static bool HasPngMagic(byte[] data)
        {
            if (data == null || data.Length < PngMagic.Length) return false;
            for (var i = 0; i < PngMagic.Length; i++)
            {
                if (data[i] != PngMagic[i]) return false;
            }
            return true;
        }

        private static void SendNoContent(NetworkStream stream)
        {
            var hdr = BuildHeader("204 No Content", new[] { new KeyValuePair<string, string>("Content-Length", "0") });
            stream.Write(hdr, 0, hdr.Length);
            stream.Flush();
        }

        private string FormatRemaining(Share s, DateTime now)
        {
            var left = (int)(s.GetExpiresUtc(_store.Ttl) - now).TotalSeconds;
            return left >= 3600
                ? string.Format(CultureInfo.InvariantCulture, "{0}시간 남음", left / 3600)
                : string.Format(CultureInfo.InvariantCulture, "{0}분 남음", Math.Max(left / 60, 1));
        }

        private string BuildIndexPage(TailscaleIdentity id)
        {
            var rows = new StringBuilder();
            var shares = _store.All();
            var now = DateTime.UtcNow;

            for (var i = 0; i < shares.Count; i++)
            {
                var s = shares[i];
                string detail;
                var kind = s.ResolvedKind;
                if (kind == "text" || kind == "image")
                {
                    var prefix = kind == "text" ? "텍스트" : "이미지";
                    var bp = _store.GetBlobPath(s);
                    try
                    {
                        var fi = !string.IsNullOrEmpty(bp) ? new FileInfo(bp) : null;
                        detail = (fi != null && fi.Exists) ? (prefix + " · " + FormatByteSize(fi.Length)) : prefix;
                    }
                    catch
                    {
                        detail = prefix;
                    }
                }
                else if (s.IsArchive)
                {
                    detail = s.Paths.Count == 1 ? "폴더" : string.Format(CultureInfo.InvariantCulture, "{0}개 항목", s.Paths.Count);
                }
                else
                {
                    try
                    {
                        var fi = new FileInfo(s.Paths[0]);
                        detail = fi.Exists ? FormatByteSize(fi.Length) : "파일 없음";
                    }
                    catch
                    {
                        detail = "파일 없음";
                    }
                }

                detail += " · " + FormatRemaining(s, now);

                rows.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "<li><a href=\"/s/{0}/{1}\">{2}</a><span>{3}</span></li>\n",
                    HtmlEscape(s.Token),
                    PctEncode(s.Name),
                    HtmlEscape(s.DisplayTitle),
                    HtmlEscape(detail));
            }

            if (rows.Length == 0)
            {
                rows.Append("<li class=\"empty\">아직 공유한 항목이 없습니다. 파일·이미지·텍스트를 복사해 보세요.</li>");
            }

            var host = HtmlEscape(id != null && !string.IsNullOrEmpty(id.Host) ? id.Host : Environment.MachineName);
            return
                "<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\">\n" +
                "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n" +
                "<title>copypaste</title>\n" +
                "<style>\n" +
                ":root{color-scheme:light dark}\n" +
                "body{font:16px/1.5 -apple-system,Segoe UI,system-ui,sans-serif;max-width:680px;margin:48px auto;padding:0 16px}\n" +
                "h1{font-size:20px;margin:0}p{margin:4px 0 24px;opacity:.6;font-size:14px}\n" +
                "ul{list-style:none;padding:0;margin:0}\n" +
                "li{display:flex;justify-content:space-between;gap:16px;padding:12px 0;border-top:1px solid color-mix(in srgb,currentColor 15%,transparent)}\n" +
                "a{word-break:break-all;text-decoration:none;color:#0a84ff}a:hover{text-decoration:underline}\n" +
                "span{flex:none;opacity:.6;font-size:14px}.empty{opacity:.6}\n" +
                "</style></head><body>\n" +
                "<h1>copypaste</h1><p>" + host + "에서 최근 복사한 항목</p>\n" +
                "<ul>\n" + rows + "</ul></body></html>";
        }

        private string BuildTextViewerPage(Share s, string bodyText, long byteCount, string nonce)
        {
            var meta = "텍스트 · " + FormatByteSize(byteCount) + " · " + FormatRemaining(s, DateTime.UtcNow);
            return
                "<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\">\n" +
                "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n" +
                "<title>" + HtmlEscape(s.DisplayTitle) + " — copypaste</title>\n" +
                "<style>\n" +
                ":root{color-scheme:light dark}\n" +
                "body{font:16px/1.5 -apple-system,Segoe UI,system-ui,sans-serif;max-width:820px;margin:36px auto;padding:0 16px}\n" +
                ".top{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap;margin-bottom:16px}\n" +
                ".back{text-decoration:none;color:#0a84ff;font-size:14px}.back:hover{text-decoration:underline}\n" +
                ".meta{opacity:.6;font-size:14px;margin:4px 0 0}\n" +
                ".actions{display:flex;gap:8px;flex-wrap:wrap}\n" +
                ".btn{font:inherit;font-size:14px;padding:7px 14px;border-radius:8px;border:1px solid color-mix(in srgb,currentColor 20%,transparent);background:transparent;color:inherit;text-decoration:none;cursor:pointer}\n" +
                ".btn.primary{background:#0a84ff;border-color:#0a84ff;color:#fff}\n" +
                ".btn:hover{opacity:.85}\n" +
                "pre{margin:0;padding:16px;border-radius:10px;border:1px solid color-mix(in srgb,currentColor 15%,transparent);background:color-mix(in srgb,currentColor 4%,transparent);font:14px/1.6 ui-monospace,SFMono-Regular,Consolas,Menlo,monospace;white-space:pre-wrap;word-break:break-word;overflow-x:auto}\n" +
                "</style></head><body>\n" +
                "<div class=\"top\">\n" +
                "  <div><a class=\"back\" href=\"/\">← 목록</a><div class=\"meta\">" + HtmlEscape(meta) + "</div></div>\n" +
                "  <div class=\"actions\">\n" +
                "    <button id=\"copyBtn\" class=\"btn primary\" type=\"button\">텍스트 복사</button>\n" +
                "    <a class=\"btn\" href=\"?download=1\">다운로드</a>\n" +
                "    <a class=\"btn\" href=\"?raw=1\">원본</a>\n" +
                "  </div>\n" +
                "</div>\n" +
                "<pre id=\"content\">" + HtmlEscape(bodyText) + "</pre>\n" +
                "<script nonce=\"" + nonce + "\">\n" +
                "document.getElementById('copyBtn').addEventListener('click', async function() {\n" +
                "  var btn = this;\n" +
                "  var text = document.getElementById('content').textContent;\n" +
                "  try { await navigator.clipboard.writeText(text); } catch (e) {\n" +
                "    var ta = document.createElement('textarea'); ta.value = text;\n" +
                "    document.body.appendChild(ta); ta.select(); document.execCommand('copy'); document.body.removeChild(ta);\n" +
                "  }\n" +
                "  var orig = btn.textContent; btn.textContent = '복사됨 ✓';\n" +
                "  setTimeout(function() { btn.textContent = orig; }, 1500);\n" +
                "});\n" +
                "</script></body></html>";
        }

        private string BuildImageViewerPage(Share s, long byteCount, string nonce)
        {
            var meta = s.DisplayTitle + " · " + FormatByteSize(byteCount) + " · " + FormatRemaining(s, DateTime.UtcNow);
            return
                "<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\">\n" +
                "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n" +
                "<title>" + HtmlEscape(s.DisplayTitle) + " — copypaste</title>\n" +
                "<style>\n" +
                ":root{color-scheme:light dark}\n" +
                "body{font:16px/1.5 -apple-system,Segoe UI,system-ui,sans-serif;max-width:960px;margin:36px auto;padding:0 16px}\n" +
                ".top{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap;margin-bottom:16px}\n" +
                ".back{text-decoration:none;color:#0a84ff;font-size:14px}.back:hover{text-decoration:underline}\n" +
                ".meta{opacity:.6;font-size:14px;margin:4px 0 0}\n" +
                ".actions{display:flex;gap:8px;flex-wrap:wrap}\n" +
                ".btn{font:inherit;font-size:14px;padding:7px 14px;border-radius:8px;border:1px solid color-mix(in srgb,currentColor 20%,transparent);background:transparent;color:inherit;text-decoration:none;cursor:pointer}\n" +
                ".btn.primary{background:#0a84ff;border-color:#0a84ff;color:#fff}\n" +
                ".btn:hover{opacity:.85}\n" +
                ".frame{display:flex;justify-content:center;align-items:center;padding:16px;border-radius:10px;border:1px solid color-mix(in srgb,currentColor 15%,transparent);background-image:linear-gradient(45deg,color-mix(in srgb,currentColor 7%,transparent) 25%,transparent 25%),linear-gradient(-45deg,color-mix(in srgb,currentColor 7%,transparent) 25%,transparent 25%),linear-gradient(45deg,transparent 75%,color-mix(in srgb,currentColor 7%,transparent) 75%),linear-gradient(-45deg,transparent 75%,color-mix(in srgb,currentColor 7%,transparent) 75%);background-size:16px 16px;background-position:0 0,0 8px,8px -8px,-8px 0}\n" +
                "img{max-width:100%;max-height:75vh;height:auto;border-radius:4px;display:block}\n" +
                "</style></head><body>\n" +
                "<div class=\"top\">\n" +
                "  <div><a class=\"back\" href=\"/\">← 목록</a><div class=\"meta\">" + HtmlEscape(meta) + "</div></div>\n" +
                "  <div class=\"actions\">\n" +
                "    <button id=\"copyImgBtn\" class=\"btn primary\" type=\"button\">이미지 복사</button>\n" +
                "    <a class=\"btn\" href=\"?download=1\">다운로드</a>\n" +
                "    <a class=\"btn\" href=\"?raw=1\">원본</a>\n" +
                "  </div>\n" +
                "</div>\n" +
                "<div class=\"frame\"><img src=\"?raw=1\" alt=\"" + HtmlEscape(s.DisplayTitle) + "\"></div>\n" +
                "<script nonce=\"" + nonce + "\">\n" +
                "document.getElementById('copyImgBtn').addEventListener('click', async function() {\n" +
                "  var btn = this; var orig = btn.textContent;\n" +
                "  try {\n" +
                "    var res = await fetch('?raw=1'); var blob = await res.blob();\n" +
                "    await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })]);\n" +
                "    btn.textContent = '복사됨 ✓';\n" +
                "  } catch (e) { btn.textContent = '우클릭으로 복사하세요'; }\n" +
                "  setTimeout(function() { btn.textContent = orig; }, 1800);\n" +
                "});\n" +
                "</script></body></html>";
        }

        private static void SendFile(NetworkStream stream, string path, string disposition, string range, bool headOnly, string what, string contentType)
        {
            FileStream fs;
            long size;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                size = fs.Length;
            }
            catch
            {
                SendText(stream, "403 Forbidden", "파일을 읽을 수 없습니다. 파일 접근 권한을 확인하세요.\n", "text/plain; charset=utf-8", headOnly);
                return;
            }

            using (fs)
            {
                long start = 0;
                long end = size == 0 ? 0 : size - 1;
                var partial = false;

                if (!string.IsNullOrEmpty(range) &&
                    range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) &&
                    range.IndexOf(',') < 0 &&
                    size > 0)
                {
                    var spec = range.Substring(6);
                    var dash = spec.IndexOf('-');
                    if (dash >= 0)
                    {
                        var left = spec.Substring(0, dash);
                        var right = spec.Substring(dash + 1);
                        long a, b;
                        if (left.Length == 0 && long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out b) && b > 0)
                        {
                            start = size > b ? size - b : 0;
                            partial = true;
                        }
                        else if (long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out a))
                        {
                            start = a;
                            if (right.Length > 0 && long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out b))
                            {
                                end = Math.Min(b, size - 1);
                            }
                            partial = true;
                        }
                    }

                    if (partial && (start > end || start >= size))
                    {
                        var hdr416 = BuildHeader("416 Range Not Satisfiable", new[]
                        {
                            new KeyValuePair<string, string>("Content-Range", "bytes */" + size.ToString(CultureInfo.InvariantCulture)),
                            new KeyValuePair<string, string>("Content-Length", "0")
                        });
                        stream.Write(hdr416, 0, hdr416.Length);
                        stream.Flush();
                        return;
                    }
                }

                var length = size == 0 ? 0 : (end - start + 1);
                var fields = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("Content-Type", contentType),
                    new KeyValuePair<string, string>("Content-Length", length.ToString(CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Accept-Ranges", "bytes")
                };
                if (!string.IsNullOrEmpty(disposition))
                {
                    fields.Add(new KeyValuePair<string, string>("Content-Disposition", disposition));
                }
                if (partial)
                {
                    fields.Add(new KeyValuePair<string, string>(
                        "Content-Range",
                        string.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}", start, end, size)));
                }

                var headerBytes = BuildHeader(partial ? "206 Partial Content" : "200 OK", fields);
                stream.Write(headerBytes, 0, headerBytes.Length);
                if (headOnly || length == 0)
                {
                    stream.Flush();
                    if (!headOnly) Config.Log("다운로드 완료: " + what);
                    return;
                }

                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[Math.Min(FileChunkSize, (int)Math.Min(length, FileChunkSize))];
                var remaining = length;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(remaining, buf.Length);
                    var n = fs.Read(buf, 0, toRead);
                    if (n <= 0)
                    {
                        Config.Log("다운로드 중단(파일 읽기 실패): " + what);
                        return;
                    }
                    try
                    {
                        stream.Write(buf, 0, n);
                    }
                    catch
                    {
                        Config.Log("다운로드 중단(연결 끊김): " + what);
                        return;
                    }
                    remaining -= n;
                }
                stream.Flush();
                Config.Log("다운로드 완료: " + what);
            }
        }

        /// <summary>
        /// 폴더나 여러 파일은 받는 순간 zip으로 묶어 흘려보낸다 (디스크에 임시 파일을 만들지 않음).
        /// </summary>
        private static void SendArchive(NetworkStream stream, Share share, string disposition, bool headOnly, string what)
        {
            var fields = new[]
            {
                new KeyValuePair<string, string>("Content-Type", "application/zip"),
                new KeyValuePair<string, string>("Transfer-Encoding", "chunked"),
                new KeyValuePair<string, string>("Content-Disposition", disposition)
            };
            var headerBytes = BuildHeader("200 OK", fields);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (headOnly)
            {
                stream.Flush();
                return;
            }

            try
            {
                using (var chunked = new ChunkedEncodingStream(stream))
                {
                    using (var zip = new ZipArchive(chunked, ZipArchiveMode.Create, true, Encoding.UTF8))
                    {
                        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < share.Paths.Count; i++)
                        {
                            var rawPath = share.Paths[i];
                            if (Security.IsSensitive(rawPath)) continue;

                            var trimmed = rawPath.TrimEnd('\\', '/');
                            var baseName = Path.GetFileName(trimmed);
                            if (string.IsNullOrEmpty(baseName)) continue;

                            var uniqueRoot = MakeUniqueName(baseName, usedRoots);
                            if (Directory.Exists(trimmed))
                            {
                                AddDirectoryToZip(zip, trimmed, uniqueRoot);
                            }
                            else if (File.Exists(trimmed))
                            {
                                AddFileToZip(zip, trimmed, uniqueRoot);
                            }
                        }
                    }
                    chunked.Finish();
                }
                Config.Log("다운로드 완료: " + what);
            }
            catch (IOException)
            {
                Config.Log("다운로드 중단(연결 끊김): " + what);
            }
            catch (Exception ex)
            {
                Config.Log("다운로드 중단(zip 오류: " + ex.Message + "): " + what);
            }
        }

        private static string MakeUniqueName(string name, HashSet<string> used)
        {
            if (used.Add(name)) return name;
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            for (var n = 2; ; n++)
            {
                var candidate = string.Format(CultureInfo.InvariantCulture, "{0}_{1}{2}", stem, n, ext);
                if (used.Add(candidate)) return candidate;
            }
        }

        private static void AddDirectoryToZip(ZipArchive zip, string dirPath, string entryPrefix)
        {
            string[] files;
            string[] subdirs;
            try
            {
                files = Directory.GetFiles(dirPath);
                subdirs = Directory.GetDirectories(dirPath);
            }
            catch
            {
                return;
            }

            var addedAny = false;
            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                if (Security.IsReparsePoint(file) || Security.IsSensitive(file)) continue;
                var entryName = entryPrefix + "/" + Path.GetFileName(file);
                AddFileToZip(zip, file, entryName);
                addedAny = true;
            }

            for (var i = 0; i < subdirs.Length; i++)
            {
                var sub = subdirs[i];
                if (Security.IsReparsePoint(sub) || Security.IsSensitive(sub)) continue;
                var subPrefix = entryPrefix + "/" + Path.GetFileName(sub);
                AddDirectoryToZip(zip, sub, subPrefix);
                addedAny = true;
            }

            if (!addedAny)
            {
                zip.CreateEntry(entryPrefix + "/");
            }
        }

        private static void AddFileToZip(ZipArchive zip, string filePath, string entryName)
        {
            FileStream fs = null;
            try
            {
                fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch
            {
                return;
            }

            using (fs)
            {
                var entry = zip.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Fastest);
                try
                {
                    entry.LastWriteTime = File.GetLastWriteTime(filePath);
                }
                catch
                {
                }
                using (var es = entry.Open())
                {
                    var buf = new byte[65536];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        es.Write(buf, 0, n);
                    }
                }
            }
        }

        private static void SendText(NetworkStream stream, string status, string body, string contentType, bool headOnly, string csp = null)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var headerBytes = BuildHeader(status, new[]
            {
                new KeyValuePair<string, string>("Content-Type", contentType),
                new KeyValuePair<string, string>("Content-Length", bodyBytes.Length.ToString(CultureInfo.InvariantCulture))
            }, csp);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (!headOnly && bodyBytes.Length > 0)
            {
                stream.Write(bodyBytes, 0, bodyBytes.Length);
            }
            stream.Flush();
        }

        private static byte[] BuildHeader(string status, IEnumerable<KeyValuePair<string, string>> fields, string csp = null)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            foreach (var kv in fields)
            {
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            }
            sb.Append("Connection: close\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: private, no-store\r\n");
            sb.Append("Content-Security-Policy: ").Append(csp ?? "default-src 'none'; style-src 'unsafe-inline'").Append("\r\n");
            sb.Append("Referrer-Policy: no-referrer\r\n");
            sb.Append("\r\n");
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        public static string PctEncode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var bytes = Encoding.UTF8.GetBytes(s);
            var sb = new StringBuilder(bytes.Length * 2);
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                var unreserved =
                    (b >= 'a' && b <= 'z') ||
                    (b >= 'A' && b <= 'Z') ||
                    (b >= '0' && b <= '9') ||
                    b == '-' || b == '.' || b == '_' || b == '~';
                if (unreserved)
                {
                    sb.Append((char)b);
                }
                else
                {
                    sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
            }
            return sb.ToString();
        }

        private static string HtmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;");
        }

        private static string SanitizePeer(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "?";
            var sb = new StringBuilder(Math.Min(raw.Length, 64));
            for (var i = 0; i < raw.Length && sb.Length < 64; i++)
            {
                var c = raw[i];
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') ||
                         c == '.' || c == ':' || c == ',' || c == ' ';
                if (ok) sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "?";
        }

        private static string FormatByteSize(long bytes)
        {
            if (bytes < 1000) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            string[] units = { "KB", "MB", "GB", "TB" };
            double v = bytes;
            var u = -1;
            while (v >= 1000 && u < units.Length - 1)
            {
                v /= 1000.0;
                u++;
            }
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", v, units[u]);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _cts.Dispose(); } catch { }
        }

        /// <summary>
        /// HTTP/1.1 Transfer-Encoding: chunked 쓰기 전용 스트림 (탐색 불가, 임시 파일 없이 ZipArchive 스트리밍).
        /// </summary>
        private sealed class ChunkedEncodingStream : Stream
        {
            private static readonly byte[] CrLf = { (byte)'\r', (byte)'\n' };
            private static readonly byte[] EndChunk = Encoding.ASCII.GetBytes("0\r\n\r\n");

            private readonly Stream _inner;
            private readonly byte[] _buffer = new byte[65536];
            private int _count;
            private long _position;
            private bool _finished;

            public ChunkedEncodingStream(Stream inner)
            {
                _inner = inner;
            }

            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { return _position; } }
            public override long Position
            {
                get { return _position; }
                set { throw new NotSupportedException(); }
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _position += count;
                while (count > 0)
                {
                    var space = _buffer.Length - _count;
                    var take = Math.Min(space, count);
                    Buffer.BlockCopy(buffer, offset, _buffer, _count, take);
                    _count += take;
                    offset += take;
                    count -= take;
                    if (_count == _buffer.Length)
                    {
                        FlushChunk();
                    }
                }
            }

            private void FlushChunk()
            {
                if (_count <= 0) return;
                var sizeHeader = Encoding.ASCII.GetBytes(_count.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
                _inner.Write(sizeHeader, 0, sizeHeader.Length);
                _inner.Write(_buffer, 0, _count);
                _inner.Write(CrLf, 0, CrLf.Length);
                _count = 0;
            }

            public override void Flush()
            {
                FlushChunk();
                _inner.Flush();
            }

            public void Finish()
            {
                if (_finished) return;
                _finished = true;
                FlushChunk();
                _inner.Write(EndChunk, 0, EndChunk.Length);
                _inner.Flush();
            }

            public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
        }
    }
}
