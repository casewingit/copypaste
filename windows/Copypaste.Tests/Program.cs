using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Copypaste.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main()
        {
            Run("SensitivePaths", TestSensitivePaths);
            Run("Store", TestStore);
            Run("TailscaleJson", TestTailscaleJson);
            Run("HttpServerIntegration", TestHttpServerIntegration);
            Run("TrayIcons", TestTrayIcons);
            Run("Updater", TestUpdater);

            Console.WriteLine();
            Console.WriteLine("Result: {0} passed, {1} failed", _passed, _failed);
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine("[FAIL] " + name + ": " + ex);
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception("Assertion failed: " + message);
        }

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception(string.Format("{0}: expected <{1}>, actual <{2}>", message, expected, actual));
            }
        }

        private static void TestSensitivePaths()
        {
            var tmp = Path.Combine(Path.GetTempPath(), "copypaste-test-sec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var fakeHome = Path.Combine(tmp, "Users", "alice");
                var fakeWin = Path.Combine(tmp, "Windows");
                Directory.CreateDirectory(Path.Combine(fakeHome, "Desktop"));
                Directory.CreateDirectory(Path.Combine(fakeHome, ".ssh"));
                Directory.CreateDirectory(Path.Combine(fakeHome, "AppData", "Local", "Copypaste"));
                Directory.CreateDirectory(Path.Combine(fakeHome, "AppData", "Roaming", "Microsoft", "Protect"));
                Directory.CreateDirectory(fakeWin);

                var normalFile = Path.Combine(fakeHome, "Desktop", "report.pdf");
                File.WriteAllText(normalFile, "hello");
                Assert(!Security.IsSensitive(normalFile, fakeHome, fakeWin), "normal desktop file should be allowed");

                // Roots and system dirs
                Assert(Security.IsSensitive(@"C:\", fakeHome, fakeWin), "drive root blocked");
                Assert(Security.IsSensitive(fakeHome, fakeHome, fakeWin), "home dir blocked");
                Assert(Security.IsSensitive(Path.Combine(tmp, "Users"), fakeHome, fakeWin), "ancestor of home blocked");
                Assert(Security.IsSensitive(fakeWin, fakeHome, fakeWin), "Windows dir blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeWin, "System32", "cmd.exe"), fakeHome, fakeWin), "file in Windows dir blocked");

                // Sensitive dirs and parents containing them
                Assert(Security.IsSensitive(Path.Combine(fakeHome, ".ssh", "config"), fakeHome, fakeWin), ".ssh blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "AppData"), fakeHome, fakeWin), "AppData parent blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "AppData", "Local"), fakeHome, fakeWin), "AppData\\Local parent blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "AppData", "Local", "Copypaste", "secret"), fakeHome, fakeWin), "own secret blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "AppData", "Roaming", "Microsoft", "Protect", "key"), fakeHome, fakeWin), "DPAPI Protect blocked");

                // Sensitive filenames, prefixes, extensions
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", ".env"), fakeHome, fakeWin), ".env blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", ".env.production"), fakeHome, fakeWin), ".env.* blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", "_netrc"), fakeHome, fakeWin), "_netrc blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", "id_ed25519"), fakeHome, fakeWin), "id_ed25519 blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", "server.pem"), fakeHome, fakeWin), ".pem blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", "putty.ppk"), fakeHome, fakeWin), ".ppk blocked");
                Assert(Security.IsSensitive(Path.Combine(fakeHome, "Desktop", "cert.pfx"), fakeHome, fakeWin), ".pfx blocked");

                // .key distinction (private key vs Keynote zip/folder)
                var privKey = Path.Combine(fakeHome, "Desktop", "server.key");
                File.WriteAllText(privKey, "-----BEGIN PRIVATE KEY-----");
                Assert(Security.IsSensitive(privKey, fakeHome, fakeWin), "private .key blocked");

                var keynoteFile = Path.Combine(fakeHome, "Desktop", "slides.key");
                File.WriteAllBytes(keynoteFile, new byte[] { (byte)'P', (byte)'K', 3, 4 });
                Assert(Security.IsSensitive(keynoteFile, fakeHome, fakeWin) == false, "Keynote zip .key allowed");

                var keynoteDir = Path.Combine(fakeHome, "Desktop", "deck.key");
                Directory.CreateDirectory(keynoteDir);
                Assert(!Security.IsSensitive(keynoteDir, fakeHome, fakeWin), "Keynote folder .key allowed");

                // Sensitive text check
                Assert(Security.IsSensitiveText("-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----"), "PEM private key text blocked");
                Assert(!Security.IsSensitiveText("안녕하세요 테스트 문장입니다"), "normal text allowed");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static void TestStore()
        {
            var tmp = Path.Combine(Path.GetTempPath(), "copypaste-test-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var file1 = Path.Combine(tmp, "build.zip");
                var file2 = Path.Combine(tmp, "notes.txt");
                var folder = Path.Combine(tmp, "assets");
                File.WriteAllText(file1, "zip");
                File.WriteAllText(file2, "txt");
                Directory.CreateDirectory(folder);

                var storeFile = Path.Combine(tmp, "shares.json");
                var store = new Store(storeFile, TimeSpan.FromHours(24));

                var s1 = store.Add(new[] { file1 });
                AssertEqual(22, s1.Token.Length, "token length");
                AssertEqual("build.zip", s1.Name, "single file name");
                Assert(!s1.IsArchive, "single file not archive");

                var sFolder = store.Add(new[] { folder });
                AssertEqual("assets.zip", sFolder.Name, "folder name");
                Assert(sFolder.IsArchive, "folder is archive");

                var sMulti = store.Add(new[] { file1, file2 });
                AssertEqual("build.zip 외 1개.zip", sMulti.Name, "multi-item name");
                Assert(sMulti.IsArchive, "multi-item is archive");

                // Re-adding s1 reuses token and moves it to top (most recent)
                var s1Again = store.Add(new[] { file1 });
                AssertEqual(s1.Token, s1Again.Token, "reused token");
                var all = store.All();
                AssertEqual(3, all.Count, "share count");
                AssertEqual(s1.Token, all[0].Token, "re-added share moved to top");

                // Text & Image shares + deduplication + blob cleanup
                var sText = store.AddText("  첫째 줄   내용입니다  \n둘째 줄");
                Assert(sText != null, "text share added");
                AssertEqual("text", sText.ResolvedKind, "text kind");
                AssertEqual("텍스트: 첫째 줄 내용입니다", sText.DisplayTitle, "text preview title");
                var textBlob = store.GetBlobPath(sText);
                Assert(File.Exists(textBlob), "text blob written");

                var sTextDup = store.AddText("  첫째 줄   내용입니다  \n둘째 줄");
                AssertEqual(sText.Token, sTextDup.Token, "duplicate text reuses token");

                var pngBytes = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
                var sImg = store.AddImage(pngBytes, 1280, 720);
                Assert(sImg != null, "image share added");
                AssertEqual("image", sImg.ResolvedKind, "image kind");
                AssertEqual("이미지 (1280×720)", sImg.DisplayTitle, "image title");
                var imgBlob = store.GetBlobPath(sImg);
                Assert(File.Exists(imgBlob), "image blob written");

                var sImgDup = store.AddImage(pngBytes, 1280, 720);
                AssertEqual(sImg.Token, sImgDup.Token, "duplicate image reuses token");

                // Reload from disk
                var reloaded = new Store(storeFile, TimeSpan.FromHours(24));
                Assert(reloaded.Get(s1.Token) != null, "reloaded file share found");
                Assert(reloaded.Get(sText.Token) != null, "reloaded text share found");
                Assert(reloaded.Get(sImg.Token) != null, "reloaded image share found");

                reloaded.Clear();
                AssertEqual(0, reloaded.All().Count, "cleared shares");
                Assert(!File.Exists(textBlob), "text blob deleted on clear");
                Assert(!File.Exists(imgBlob), "image blob deleted on clear");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static void TestTailscaleJson()
        {
            var statusJson = @"{
                ""BackendState"": ""Running"",
                ""Self"": { ""DNSName"": ""win-pc.tail1234.ts.net."", ""UserID"": 123456789012345 },
                ""User"": { ""123456789012345"": { ""LoginName"": ""alice@example.com"" } },
                ""Peer"": {
                    ""p1"": { ""DNSName"": ""macbook.tail1234.ts.net."", ""UserID"": 123456789012345, ""Online"": true },
                    ""p2"": { ""DNSName"": ""offline-mac.tail1234.ts.net."", ""UserID"": 123456789012345, ""Online"": false },
                    ""p3"": { ""DNSName"": ""bob-pc.tail1234.ts.net."", ""UserID"": 999999, ""Online"": true },
                    ""p4"": { ""DNSName"": ""tagged-srv.tail1234.ts.net."", ""UserID"": 123456789012345, ""Online"": true, ""Tags"": [""tag:server""] }
                }
            }";
            TailscaleIdentity id;
            string state;
            List<string> peers;
            Assert(TailscaleClient.TryParseStatus(statusJson, out id, out state, out peers), "status parses");
            AssertEqual("Running", state, "backend state");
            AssertEqual("win-pc.tail1234.ts.net", id.Host, "host trimmed trailing dot");
            AssertEqual("alice@example.com", id.Login, "login name");
            AssertEqual(1, peers.Count, "only online same-user untagged peer included");
            AssertEqual("macbook.tail1234.ts.net", peers[0], "peer dns parsed");

            var secret = "0123456789abcdef0123456789abcdef01234567";
            AssertEqual(
                TailscaleClient.ServeCheckResult.NeedConfigure,
                TailscaleClient.InspectServeStatus("{}", id.Host, 8765, 48765, secret),
                "empty serve needs configure");

            var exactServe = @"{
                ""TCP"": { ""8765"": { ""HTTPS"": true } },
                ""Web"": { ""win-pc.tail1234.ts.net:8765"": { ""Handlers"": { ""/"": { ""Proxy"": ""http://127.0.0.1:48765/" + secret + @""" } } } }
            }";
            AssertEqual(
                TailscaleClient.ServeCheckResult.AlreadyConfigured,
                TailscaleClient.InspectServeStatus(exactServe, id.Host, 8765, 48765, secret),
                "exact serve already configured");

            var legacyServe = @"{
                ""TCP"": { ""8765"": { ""HTTPS"": true } },
                ""Web"": { ""win-pc.tail1234.ts.net:8765"": { ""Handlers"": { ""/"": { ""Proxy"": ""http://127.0.0.1:48765"" } } } }
            }";
            AssertEqual(
                TailscaleClient.ServeCheckResult.NeedConfigure,
                TailscaleClient.InspectServeStatus(legacyServe, id.Host, 8765, 48765, secret),
                "legacy serve on our port can be updated");

            var otherServe = @"{
                ""TCP"": { ""8765"": { ""HTTPS"": true } },
                ""Web"": { ""win-pc.tail1234.ts.net:8765"": { ""Handlers"": { ""/"": { ""Proxy"": ""http://127.0.0.1:3000"" } } } }
            }";
            AssertEqual(
                TailscaleClient.ServeCheckResult.PortInUseByOther,
                TailscaleClient.InspectServeStatus(otherServe, id.Host, 8765, 48765, secret),
                "other service on port must not be overwritten");

            AssertEqual(
                "https://login.tailscale.com/f/serve?node=abc",
                TailscaleClient.ExtractTailscaleLoginUrl("Serve is not enabled. Visit:\nhttps://login.tailscale.com/f/serve?node=abc\n"),
                "extract login url");
        }

        private static void TestHttpServerIntegration()
        {
            var tmp = Path.Combine(Path.GetTempPath(), "copypaste-test-http-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var sampleFile = Path.Combine(tmp, "hello.txt");
                File.WriteAllText(sampleFile, "0123456789ABCDEF", new UTF8Encoding(false));

                var folder = Path.Combine(tmp, "bundle");
                Directory.CreateDirectory(Path.Combine(folder, "sub"));
                File.WriteAllText(Path.Combine(folder, "한글파일.txt"), "안녕하세요", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(folder, "sub", "data.txt"), "subdata", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(folder, ".env"), "SECRET=123", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(folder, "private.pem"), "PEMDATA", new UTF8Encoding(false));

                var store = new Store(Path.Combine(tmp, "shares.json"), TimeSpan.FromHours(24));
                var fileShare = store.Add(new[] { sampleFile });
                var folderShare = store.Add(new[] { folder });
                var textShare = store.AddText("Hello <script>alert(1)</script> 한글");
                var fakePng = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x42, 0x43 };
                var imageShare = store.AddImage(fakePng, 640, 480);

                var identity = new TailscaleIdentity { Host = "win-pc.tail.ts.net", Login = "alice@example.com" };
                var secret = "testsecret0123456789testsecret0123456789";

                var syncedEvents = new List<Tuple<string, byte[], string, string, string>>();
                using (var server = new HttpServer(store, () => identity, 0, 8765, secret, (k, b, h, u, f) =>
                {
                    lock (syncedEvents) { syncedEvents.Add(Tuple.Create(k, b, h, u, f)); }
                }))
                {
                    server.Start();
                    var baseUri = "http://127.0.0.1:" + server.LocalPort;

                    using (var http = new HttpClient())
                    {
                        // 1. Wrong Host -> 403
                        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUri + "/" + secret + "/"))
                        {
                            req.Headers.Host = "evil.example.com:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.Forbidden, res.StatusCode, "wrong host -> 403");
                        }

                        // 2. Wrong User -> 403
                        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUri + "/" + secret + "/"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", "bob@example.com");
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.Forbidden, res.StatusCode, "wrong user -> 403");
                        }

                        // 3. Wrong Secret -> 404
                        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUri + "/wrongsecret/"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.NotFound, res.StatusCode, "wrong secret -> 404");
                        }

                        // 4. POST -> 405
                        using (var req = new HttpRequestMessage(HttpMethod.Post, baseUri + "/" + secret + "/"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.MethodNotAllowed, res.StatusCode, "POST -> 405");
                        }

                        // 5. Index page -> 200 HTML
                        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUri + "/" + secret + "/"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "index -> 200");
                            var html = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            Assert(html.Contains("hello.txt"), "index lists hello.txt");
                            Assert(html.Contains("bundle.zip"), "index lists bundle.zip");
                            Assert(html.Contains("이미지 (640×480)"), "index lists image share");
                            Assert(html.Contains("텍스트:"), "index lists text share");
                        }

                        // 6. Full file download -> 200
                        var fileUrl = baseUri + "/" + secret + "/s/" + fileShare.Token + "/hello.txt";
                        using (var req = new HttpRequestMessage(HttpMethod.Get, fileUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "file -> 200");
                            var body = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            AssertEqual("0123456789ABCDEF", body, "file contents");
                        }

                        // 7. HEAD request -> 200 with Content-Length and empty body
                        using (var req = new HttpRequestMessage(HttpMethod.Head, fileUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "HEAD -> 200");
                            AssertEqual(16L, res.Content.Headers.ContentLength ?? -1L, "HEAD Content-Length");
                        }

                        // 8. Range request -> 206
                        using (var req = new HttpRequestMessage(HttpMethod.Get, fileUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Range = new RangeHeaderValue(2, 5);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.PartialContent, res.StatusCode, "Range -> 206");
                            var body = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            AssertEqual("2345", body, "Range body");
                        }

                        // 9. Suffix Range request -> 206
                        using (var req = new HttpRequestMessage(HttpMethod.Get, fileUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Range = new RangeHeaderValue(null, 4);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.PartialContent, res.StatusCode, "Suffix Range -> 206");
                            var body = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            AssertEqual("CDEF", body, "Suffix Range body");
                        }

                        // 10. Invalid Range -> 416
                        using (var req = new HttpRequestMessage(HttpMethod.Get, fileUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Range = new RangeHeaderValue(999, 1000);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.RequestedRangeNotSatisfiable, res.StatusCode, "Bad Range -> 416");
                        }

                        // 11. Streaming ZIP download -> 200, contains Korean + sub files, excludes .env & .pem
                        var zipUrl = baseUri + "/" + secret + "/s/" + folderShare.Token + "/bundle.zip";
                        using (var req = new HttpRequestMessage(HttpMethod.Get, zipUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "ZIP -> 200");
                            var zipBytes = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            using (var ms = new MemoryStream(zipBytes))
                            using (var za = new ZipArchive(ms, ZipArchiveMode.Read, false, Encoding.UTF8))
                            {
                                var names = za.Entries.Select(e => e.FullName).ToList();
                                Assert(names.Contains("bundle/한글파일.txt"), "zip contains Korean filename");
                                Assert(names.Contains("bundle/sub/data.txt"), "zip contains nested file");
                                Assert(!names.Any(n => n.EndsWith(".env", StringComparison.OrdinalIgnoreCase)), "zip excludes .env");
                                Assert(!names.Any(n => n.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)), "zip excludes .pem");
                            }
                        }

                        // 12. Text share: HTML viewer for browser (XSS-escaped), raw text for non-browser / ?raw=1, attachment for ?download=1
                        var textUrl = baseUri + "/" + secret + "/s/" + textShare.Token + "/text.txt";
                        using (var req = new HttpRequestMessage(HttpMethod.Get, textUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "text html -> 200");
                            AssertEqual("text/html", res.Content.Headers.ContentType.MediaType, "text html content-type");
                            var html = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            Assert(html.Contains("&lt;script&gt;alert(1)&lt;/script&gt;"), "text html escapes script tag");
                            Assert(html.Contains("텍스트 복사"), "text html has copy button");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Get, textUrl + "?raw=1"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "text raw -> 200");
                            AssertEqual("text/plain", res.Content.Headers.ContentType.MediaType, "text raw content-type");
                            var rawText = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            AssertEqual("Hello <script>alert(1)</script> 한글", rawText, "text raw body");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Get, textUrl + "?download=1"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "text download -> 200");
                            Assert(res.Content.Headers.ContentDisposition != null && res.Content.Headers.ContentDisposition.DispositionType == "attachment", "text download has attachment");
                        }

                        // 13. Image share: HTML preview for browser, raw PNG for ?raw=1 / non-browser, attachment for ?download=1
                        var imageUrl = baseUri + "/" + secret + "/s/" + imageShare.Token + "/image.png";
                        using (var req = new HttpRequestMessage(HttpMethod.Get, imageUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "image html -> 200");
                            AssertEqual("text/html", res.Content.Headers.ContentType.MediaType, "image html content-type");
                            var html = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            Assert(html.Contains("<img src=\"?raw=1\""), "image html renders img preview");
                            Assert(html.Contains("이미지 복사"), "image html has copy image button");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Get, imageUrl + "?raw=1"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "image raw -> 200");
                            AssertEqual("image/png", res.Content.Headers.ContentType.MediaType, "image raw content-type");
                            var bytes = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            Assert(bytes.SequenceEqual(fakePng), "image raw bytes match");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Get, imageUrl + "?download=1"))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.OK, res.StatusCode, "image download -> 200");
                            Assert(res.Content.Headers.ContentDisposition != null && res.Content.Headers.ContentDisposition.DispositionType == "attachment", "image download has attachment");
                        }

                        // 14. POST /sync endpoint tests (auth, text, image, link, size cap, sensitive text filter)
                        var syncUrl = baseUri + "/" + secret + "/sync";
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Kind", "text");
                            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes("missing header"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.Forbidden, res.StatusCode, "sync without X-Copypaste-Sync -> 403");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "text");
                            req.Headers.Add("X-Copypaste-Hash", "hash-text-1");
                            req.Headers.Add("X-Copypaste-From", "macbook.tail.ts.net");
                            req.Content = new ByteArrayContent(new UTF8Encoding(false).GetBytes("맥에서 복사한 텍스트"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.NoContent, res.StatusCode, "sync text -> 204");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "image");
                            req.Headers.Add("X-Copypaste-Hash", "hash-img-1");
                            req.Headers.Add("X-Copypaste-Url", "https://macbook.tail.ts.net:8765/s/abc/image.png");
                            req.Headers.Add("X-Copypaste-From", "macbook.tail.ts.net");
                            req.Content = new ByteArrayContent(fakePng);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.NoContent, res.StatusCode, "sync image -> 204");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "image");
                            req.Content = new ByteArrayContent(Encoding.ASCII.GetBytes("NOT_A_PNG"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.BadRequest, res.StatusCode, "sync invalid png -> 400");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "link");
                            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes("https://macbook.tail.ts.net:8765/s/xyz/big.zip"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.NoContent, res.StatusCode, "sync link -> 204");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "text");
                            req.Content = new ByteArrayContent(new byte[Config.SyncMaxTextBytes + 1]);
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.RequestEntityTooLarge, res.StatusCode, "oversized text sync -> 413");
                        }
                        using (var req = new HttpRequestMessage(HttpMethod.Post, syncUrl))
                        {
                            req.Headers.Host = "win-pc.tail.ts.net:8765";
                            req.Headers.Add("Tailscale-User-Login", identity.Login);
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", "text");
                            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes("-----BEGIN RSA PRIVATE KEY-----\nabc\n-----END RSA PRIVATE KEY-----"));
                            var res = http.SendAsync(req).GetAwaiter().GetResult();
                            AssertEqual(HttpStatusCode.NoContent, res.StatusCode, "sensitive text ignored -> 204");
                        }
                        lock (syncedEvents)
                        {
                            AssertEqual(3, syncedEvents.Count, "exactly 3 valid sync events delivered");
                            AssertEqual("text", syncedEvents[0].Item1, "event 0 kind");
                            AssertEqual("맥에서 복사한 텍스트", Encoding.UTF8.GetString(syncedEvents[0].Item2), "event 0 body");
                            AssertEqual("image", syncedEvents[1].Item1, "event 1 kind");
                            Assert(syncedEvents[1].Item2.SequenceEqual(fakePng), "event 1 png bytes");
                            AssertEqual("link", syncedEvents[2].Item1, "event 2 kind");
                        }
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static void TestTrayIcons()
        {
            foreach (TrayIconKind kind in Enum.GetValues(typeof(TrayIconKind)))
            {
                using (var icon = TrayIcons.Create(kind))
                {
                    Assert(icon != null && icon.Width > 0 && icon.Height > 0, "icon created for " + kind);
                }
            }
        }

        private static void TestUpdater()
        {
            Assert(Updater.IsNewerVersion("1.3.1", "1.3.0"), "patch bump is newer");
            Assert(Updater.IsNewerVersion("v2.0.0", "1.9.9"), "major bump is newer");
            Assert(!Updater.IsNewerVersion("1.3.0", "1.3.0"), "same version not newer");
            Assert(!Updater.IsNewerVersion("1.2.9", "1.3.0"), "older version not newer");
            Assert(!Updater.IsNewerVersion("1.4.0", "dev"), "dev build skips update");

            var sums = "0566a668a3715c344606458c90a3c98c1f191baaf13a83b5d8c399033f7f9e03  Copypaste-1.3.1-windows-setup.exe\n" +
                       "29a0db934f33536597d9d805f5b9a4da6ceb235566543a6c61d9e5ff9ac2b023 *Copypaste-1.3.1-windows.zip\n";
            AssertEqual(
                "0566a668a3715c344606458c90a3c98c1f191baaf13a83b5d8c399033f7f9e03",
                Updater.ParseSha256Sums(sums, "Copypaste-1.3.1-windows-setup.exe"),
                "parse setup sha256");
            AssertEqual(
                "29a0db934f33536597d9d805f5b9a4da6ceb235566543a6c61d9e5ff9ac2b023",
                Updater.ParseSha256Sums(sums, "Copypaste-1.3.1-windows.zip"),
                "parse zip sha256 with star");

            var releaseJson = @"{
                ""tag_name"": ""v1.4.0"",
                ""html_url"": ""https://github.com/casewingit/copypaste/releases/tag/v1.4.0"",
                ""assets"": [
                    { ""name"": ""Copypaste-1.4.0-windows-setup.exe"", ""browser_download_url"": ""https://github.com/casewingit/copypaste/releases/download/v1.4.0/Copypaste-1.4.0-windows-setup.exe"" },
                    { ""name"": ""Copypaste-1.4.0-windows.zip"", ""browser_download_url"": ""https://github.com/casewingit/copypaste/releases/download/v1.4.0/Copypaste-1.4.0-windows.zip"" },
                    { ""name"": ""SHA256SUMS.txt"", ""browser_download_url"": ""https://github.com/casewingit/copypaste/releases/download/v1.4.0/SHA256SUMS.txt"" }
                ]
            }";
            UpdateInfo installedInfo;
            Assert(Updater.TryParseLatestRelease(releaseJson, true, out installedInfo), "parse release for installed copy");
            AssertEqual("1.4.0", installedInfo.Version, "parsed version");
            Assert(installedInfo.IsInstaller, "installed copy prefers setup.exe");
            AssertEqual("Copypaste-1.4.0-windows-setup.exe", installedInfo.AssetName, "setup asset name");

            UpdateInfo portableInfo;
            Assert(Updater.TryParseLatestRelease(releaseJson, false, out portableInfo), "parse release for portable copy");
            Assert(!portableInfo.IsInstaller, "portable copy prefers zip");
            AssertEqual("Copypaste-1.4.0-windows.zip", portableInfo.AssetName, "zip asset name");
        }
    }
}
