using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Copypaste
{
    internal sealed class TailscaleIdentity
    {
        public string Host { get; set; }
        public string Login { get; set; }
    }

    internal sealed class TailscaleClient : IDisposable
    {
        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly HttpClient _syncHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        private TailscaleIdentity _identity;
        private List<string> _peers = new List<string>();
        private DateTime _lastServeCheckUtc = DateTime.MinValue;
        private string _problem = "Tailscale 연결 확인 중…";
        private Timer _recheckTimer;
        private bool _disposed;

        public event Action StatusChanged;

        public TailscaleIdentity Identity
        {
            get { lock (_lock) { return _identity; } }
        }

        public List<string> Peers
        {
            get { lock (_lock) { return new List<string>(_peers); } }
        }

        public string Problem
        {
            get { lock (_lock) { return _problem; } }
        }

        private void SetProblem(string problem)
        {
            bool changed;
            lock (_lock)
            {
                changed = !string.Equals(_problem, problem, StringComparison.Ordinal);
                _problem = problem;
            }
            if (changed && problem != null)
            {
                Config.Log("사용 불가: " + problem);
            }
            if (changed)
            {
                var handler = StatusChanged;
                if (handler != null) handler();
            }
        }

        public static string FindBinary()
        {
            var candidates = new List<string>();
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf))
            {
                candidates.Add(Path.Combine(pf, "Tailscale", "tailscale.exe"));
            }
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86))
            {
                candidates.Add(Path.Combine(pf86, "Tailscale", "tailscale.exe"));
            }
            candidates.Add(@"C:\Program Files\Tailscale\tailscale.exe");
            candidates.Add(@"C:\Program Files (x86)\Tailscale\tailscale.exe");

            for (var i = 0; i < candidates.Count; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }

            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            var dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < dirs.Length; i++)
            {
                try
                {
                    var p = Path.Combine(dirs[i].Trim().Trim('"'), "tailscale.exe");
                    if (File.Exists(p)) return p;
                }
                catch
                {
                }
            }
            return null;
        }

        private static void RunProcess(string binary, string arguments, out int exitCode, out string output)
        {
            exitCode = -1;
            output = "";
            if (string.IsNullOrEmpty(binary)) return;

            var sb = new StringBuilder();
            var sbLock = new object();

            try
            {
                using (var p = new Process())
                {
                    p.StartInfo.FileName = binary;
                    p.StartInfo.Arguments = arguments;
                    p.StartInfo.UseShellExecute = false;
                    p.StartInfo.CreateNoWindow = true;
                    p.StartInfo.RedirectStandardOutput = true;
                    p.StartInfo.RedirectStandardError = true;
                    p.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                    p.StartInfo.StandardErrorEncoding = Encoding.UTF8;

                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null)
                        {
                            lock (sbLock) { sb.AppendLine(e.Data); }
                        }
                    };
                    p.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null)
                        {
                            lock (sbLock) { sb.AppendLine(e.Data); }
                        }
                    };

                    if (!p.Start()) return;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    // 사용자 입력을 기다리며 멈추는 경우(예: serve 사용 동의 대기)에 대비해 20초로 제한한다.
                    if (!p.WaitForExit(20000))
                    {
                        try { p.Kill(); } catch { }
                        exitCode = -1;
                    }
                    else
                    {
                        p.WaitForExit(); // 비동기 출력 버퍼 비우기
                        exitCode = p.ExitCode;
                    }
                }
            }
            catch
            {
                exitCode = -1;
            }

            lock (sbLock)
            {
                output = sb.ToString();
            }
        }

        internal static bool TryParseStatus(string jsonText, out TailscaleIdentity identity, out string backendState)
        {
            List<string> unused;
            return TryParseStatus(jsonText, out identity, out backendState, out unused);
        }

        internal static bool TryParseStatus(string jsonText, out TailscaleIdentity identity, out string backendState, out List<string> onlinePeers)
        {
            identity = null;
            backendState = null;
            onlinePeers = new List<string>();
            if (string.IsNullOrWhiteSpace(jsonText)) return false;

            try
            {
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = ser.DeserializeObject(jsonText) as Dictionary<string, object>;
                if (root == null) return false;

                object stObj;
                if (root.TryGetValue("BackendState", out stObj) && stObj is string)
                {
                    backendState = (string)stObj;
                }

                object selfObj;
                if (!root.TryGetValue("Self", out selfObj)) return false;
                var me = selfObj as Dictionary<string, object>;
                if (me == null) return false;

                object dnsObj;
                if (!me.TryGetValue("DNSName", out dnsObj)) return false;
                var dns = dnsObj as string;
                if (string.IsNullOrWhiteSpace(dns)) return false;
                dns = dns.Trim().TrimEnd('.');

                var login = "";
                string selfUid = null;
                object uidObj;
                object usersObj;
                if (me.TryGetValue("UserID", out uidObj) && uidObj != null)
                {
                    selfUid = Convert.ToString(uidObj, CultureInfo.InvariantCulture);
                    if (root.TryGetValue("User", out usersObj))
                    {
                        var users = usersObj as Dictionary<string, object>;
                        object userObj;
                        if (users != null && selfUid != null && users.TryGetValue(selfUid, out userObj))
                        {
                            var user = userObj as Dictionary<string, object>;
                            object loginObj;
                            if (user != null && user.TryGetValue("LoginName", out loginObj) && loginObj is string)
                            {
                                login = (string)loginObj;
                            }
                        }
                    }
                }

                // 같은 계정의 온라인 피어 추출 (자기 자신·태그 기기 제외)
                object peerMapObj;
                if (!string.IsNullOrEmpty(selfUid) && root.TryGetValue("Peer", out peerMapObj))
                {
                    var peerMap = peerMapObj as Dictionary<string, object>;
                    if (peerMap != null)
                    {
                        foreach (var kv in peerMap)
                        {
                            var p = kv.Value as Dictionary<string, object>;
                            if (p == null) continue;
                            object onlineObj;
                            if (!p.TryGetValue("Online", out onlineObj) || !(onlineObj is bool) || !(bool)onlineObj) continue;

                            object puidObj;
                            if (!p.TryGetValue("UserID", out puidObj) || puidObj == null) continue;
                            var puid = Convert.ToString(puidObj, CultureInfo.InvariantCulture);
                            if (!string.Equals(puid, selfUid, StringComparison.Ordinal)) continue;

                            object tagsObj;
                            if (p.TryGetValue("Tags", out tagsObj) && tagsObj is object[] && ((object[])tagsObj).Length > 0) continue;

                            object pdnsObj;
                            if (!p.TryGetValue("DNSName", out pdnsObj) || !(pdnsObj is string)) continue;
                            var pdns = ((string)pdnsObj).Trim().TrimEnd('.');
                            if (string.IsNullOrEmpty(pdns) || string.Equals(pdns, dns, StringComparison.OrdinalIgnoreCase)) continue;

                            onlinePeers.Add(pdns);
                        }
                        onlinePeers.Sort(StringComparer.OrdinalIgnoreCase);
                    }
                }

                identity = new TailscaleIdentity { Host = dns, Login = login };
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal enum ServeCheckResult
        {
            NeedConfigure,
            AlreadyConfigured,
            PortInUseByOther
        }

        internal static ServeCheckResult InspectServeStatus(string jsonText, string host, int publicPort, int localPort, string secret)
        {
            var baseUrl = string.Format(CultureInfo.InvariantCulture, "http://127.0.0.1:{0}", localPort);
            var target = baseUrl + "/" + secret;

            Dictionary<string, object> cfg = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(jsonText))
                {
                    var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    cfg = ser.DeserializeObject(jsonText) as Dictionary<string, object>;
                }
            }
            catch
            {
            }

            if (cfg == null) return ServeCheckResult.NeedConfigure;

            var tcp = GetDict(cfg, "TCP");
            var portKey = publicPort.ToString(CultureInfo.InvariantCulture);
            if (tcp == null || !tcp.ContainsKey(portKey))
            {
                return ServeCheckResult.NeedConfigure;
            }

            var web = GetDict(cfg, "Web");
            var hostPortKey = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", host, publicPort);
            var hostEntry = GetDict(web, hostPortKey);
            var handlers = GetDict(hostEntry, "Handlers");

            string proxy = null;
            if (handlers != null && handlers.Count == 1)
            {
                var rootHandler = GetDict(handlers, "/");
                if (rootHandler != null)
                {
                    object pObj;
                    if (rootHandler.TryGetValue("Proxy", out pObj) && pObj is string)
                    {
                        proxy = (string)pObj;
                    }
                }
            }

            if (string.Equals(proxy, target, StringComparison.Ordinal))
            {
                return ServeCheckResult.AlreadyConfigured;
            }

            // 우리 로컬 포트를 가리키는 예전 설정(비밀 경로 없음/바뀜)만 갱신하고, 남의 설정은 건드리지 않는다.
            if (proxy != null && (string.Equals(proxy, baseUrl, StringComparison.Ordinal) ||
                                  proxy.StartsWith(baseUrl + "/", StringComparison.Ordinal)))
            {
                return ServeCheckResult.NeedConfigure;
            }

            return ServeCheckResult.PortInUseByOther;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> parent, string key)
        {
            if (parent == null) return null;
            object val;
            if (parent.TryGetValue(key, out val)) return val as Dictionary<string, object>;
            // 대소문자 차이 대비
            foreach (var kv in parent)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value as Dictionary<string, object>;
                }
            }
            return null;
        }

        private string EnsureServe(string binary, string host)
        {
            int sc;
            string sd;
            RunProcess(binary, "serve status --json", out sc, out sd);
            if (sc != 0)
            {
                return "tailscale serve 상태를 읽지 못했습니다";
            }

            var check = InspectServeStatus(sd, host, Config.PublicPort, Config.LocalPort, Security.UpstreamSecret);
            if (check == ServeCheckResult.AlreadyConfigured)
            {
                return null;
            }
            if (check == ServeCheckResult.PortInUseByOther)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "포트 {0}를 다른 tailscale serve 설정이 쓰고 있습니다 (COPYPASTE_PORT로 변경 후 재시작)",
                    Config.PublicPort);
            }

            var target = string.Format(
                CultureInfo.InvariantCulture,
                "http://127.0.0.1:{0}/{1}",
                Config.LocalPort,
                Security.UpstreamSecret);

            int c;
            string output;
            RunProcess(
                binary,
                string.Format(CultureInfo.InvariantCulture, "serve --bg --https={0} {1}", Config.PublicPort, target),
                out c,
                out output);

            if (c == 0) return null;

            var msg = (output ?? "").Trim();
            Config.Log("tailscale serve 실패: " + msg);

            var url = ExtractTailscaleLoginUrl(msg);
            if (url != null)
            {
                return "Tailscale에서 HTTPS/Serve를 켜야 합니다: " + url;
            }
            if (msg.IndexOf("access is denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("administrator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("operator", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Tailscale 권한이 필요합니다 (로그 확인)";
            }
            return "tailscale serve 설정 실패 (로그 확인)";
        }

        public static string ExtractTailscaleLoginUrl(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var tokens = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].StartsWith("https://login.tailscale.com", StringComparison.OrdinalIgnoreCase))
                {
                    return tokens[i].TrimEnd('.', ',', ')', ']');
                }
            }
            return null;
        }

        /// <summary>
        /// 제거할 때: 이 포트의 serve 설정이 우리 것일 때만 끈다.
        /// </summary>
        public void RemoveServe()
        {
            var binary = FindBinary();
            if (string.IsNullOrEmpty(binary)) return;

            var host = Identity != null ? Identity.Host : null;
            if (string.IsNullOrEmpty(host))
            {
                int code;
                string data;
                RunProcess(binary, "status --json", out code, out data);
                TailscaleIdentity parsed;
                string st;
                if (code == 0 && TryParseStatus(data, out parsed, out st) && parsed != null)
                {
                    host = parsed.Host;
                }
            }
            if (string.IsNullOrEmpty(host)) return;

            int sc;
            string sd;
            RunProcess(binary, "serve status --json", out sc, out sd);
            if (sc != 0) return;

            try
            {
                var cfg = _json.DeserializeObject(sd) as Dictionary<string, object>;
                var web = GetDict(cfg, "Web");
                var hostPortKey = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", host, Config.PublicPort);
                var handlers = GetDict(GetDict(web, hostPortKey), "Handlers");
                var rootHandler = GetDict(handlers, "/");
                object pObj;
                if (rootHandler != null && rootHandler.TryGetValue("Proxy", out pObj) && pObj is string)
                {
                    var proxy = (string)pObj;
                    var prefix = string.Format(CultureInfo.InvariantCulture, "http://127.0.0.1:{0}", Config.LocalPort);
                    if (proxy.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        int offCode;
                        string offOut;
                        RunProcess(
                            binary,
                            string.Format(CultureInfo.InvariantCulture, "serve --https={0} off", Config.PublicPort),
                            out offCode,
                            out offOut);
                    }
                }
            }
            catch
            {
            }
        }

        public void Start()
        {
            ThreadPool.QueueUserWorkItem(_ => SetupOnce());
        }

        private void SetupOnce()
        {
            if (_disposed) return;

            var binary = FindBinary();
            int code;
            string data;
            RunProcess(binary, "status --json", out code, out data);

            TailscaleIdentity parsed = null;
            string backendState = null;
            List<string> peers = null;
            if (code == 0 && TryParseStatus(data, out parsed, out backendState, out peers) && parsed != null &&
                (string.IsNullOrEmpty(backendState) || string.Equals(backendState, "Running", StringComparison.OrdinalIgnoreCase)))
            {
                bool first;
                bool needServeCheck;
                lock (_lock)
                {
                    first = _identity == null;
                    var prevHost = _identity != null ? _identity.Host : null;
                    _identity = parsed;
                    _peers = peers ?? new List<string>();
                    needServeCheck = _problem != null ||
                                     !string.Equals(prevHost, parsed.Host, StringComparison.OrdinalIgnoreCase) ||
                                     (DateTime.UtcNow - _lastServeCheckUtc).TotalSeconds >= 600;
                }
                if (first)
                {
                    Config.Log(string.Format(CultureInfo.InvariantCulture, "tailscale: {0} ({1})", parsed.Host, parsed.Login));
                }

                if (string.IsNullOrEmpty(parsed.Login) ||
                    string.Equals(parsed.Login, "tagged-devices", StringComparison.OrdinalIgnoreCase))
                {
                    SetProblem("태그된 기기에서는 사용할 수 없습니다 (소유 계정 없음)");
                }
                else if (needServeCheck)
                {
                    var prevProblem = Problem;
                    var problem = EnsureServe(binary, parsed.Host);
                    if (problem == null)
                    {
                        lock (_lock) { _lastServeCheckUtc = DateTime.UtcNow; }
                    }
                    if (problem == null && prevProblem != null)
                    {
                        Config.Log(string.Format(CultureInfo.InvariantCulture, "준비 완료: https://{0}:{1}/", parsed.Host, Config.PublicPort));
                    }
                    SetProblem(problem);
                }

                ScheduleNext(Problem == null ? 60000 : 30000);
            }
            else
            {
                var why = string.IsNullOrEmpty(binary)
                    ? "Tailscale 앱을 찾을 수 없습니다"
                    : "Tailscale에 로그인되어 있지 않거나 꺼져 있습니다";
                if (code == 0 && !string.IsNullOrEmpty(backendState) &&
                    !string.Equals(backendState, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    why += " (" + backendState + ")";
                }
                lock (_lock)
                {
                    _identity = null;
                    _peers = new List<string>();
                }
                SetProblem(why);
                ScheduleNext(30000);
            }
        }

        private void ScheduleNext(int delayMs)
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (_recheckTimer == null)
                {
                    _recheckTimer = new Timer(_ => SetupOnce(), null, delayMs, Timeout.Infinite);
                }
                else
                {
                    _recheckTimer.Change(delayMs, Timeout.Infinite);
                }
            }
        }

        public string LinkFor(Share share)
        {
            if (share == null || Problem != null) return null;
            var id = Identity;
            if (id == null || string.IsNullOrEmpty(id.Host)) return null;
            return string.Format(
                CultureInfo.InvariantCulture,
                "https://{0}:{1}/s/{2}/{3}",
                id.Host,
                Config.PublicPort,
                share.Token,
                HttpServer.PctEncode(share.Name));
        }

        public void BroadcastSync(string kind, byte[] body, string hash, string url)
        {
            if (_disposed || Problem != null || body == null || body.Length == 0) return;
            var id = Identity;
            if (id == null || string.IsNullOrEmpty(id.Host)) return;
            var peers = Peers;
            if (peers.Count == 0) return;

            var payload = (byte[])body.Clone();
            var fromHost = id.Host;
            for (var i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                var _ = Task.Run(async () =>
                {
                    try
                    {
                        var dest = string.Format(CultureInfo.InvariantCulture, "https://{0}:{1}/sync", peer, Config.PublicPort);
                        using (var req = new HttpRequestMessage(HttpMethod.Post, dest))
                        {
                            req.Content = new ByteArrayContent(payload);
                            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                            req.Headers.Add("X-Copypaste-Sync", "1");
                            req.Headers.Add("X-Copypaste-Kind", kind);
                            req.Headers.Add("X-Copypaste-Hash", hash ?? "");
                            req.Headers.Add("X-Copypaste-Url", url ?? "");
                            req.Headers.Add("X-Copypaste-From", fromHost);
                            using (var res = await _syncHttp.SendAsync(req).ConfigureAwait(false))
                            {
                            }
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                if (_recheckTimer != null)
                {
                    _recheckTimer.Dispose();
                    _recheckTimer = null;
                }
            }
            try { _syncHttp.Dispose(); } catch { }
        }
    }
}
