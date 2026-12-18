using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Copypaste
{
    internal sealed class UpdateInfo
    {
        public string Version { get; set; }
        public string ReleaseUrl { get; set; }
        public string AssetUrl { get; set; }
        public string AssetName { get; set; }
        public string SumsUrl { get; set; }
        public bool IsInstaller { get; set; }
    }

    internal sealed class Updater : IDisposable
    {
        private const string GitHubRepo = "casewingit/copypaste";
        private const string LatestApiUrl = "https://api.github.com/repos/" + GitHubRepo + "/releases/latest";
        private const string LatestPageUrl = "https://github.com/" + GitHubRepo + "/releases/latest";
        private const string DownloadPrefix = "https://github.com/" + GitHubRepo + "/releases/download/";

        private readonly object _lock = new object();
        private readonly HttpClient _http;
        private readonly Action<Action> _uiInvoke;
        private readonly Action _requestExit;
        private System.Threading.Timer _timer;
        private UpdateInfo _available;
        private bool _busy;
        private bool _disposed;

        public UpdateInfo Available
        {
            get { lock (_lock) { return _available; } }
        }

        public bool Busy
        {
            get { lock (_lock) { return _busy; } }
        }

        public Updater(Action<Action> uiInvoke, Action requestExit)
        {
            _uiInvoke = uiInvoke;
            _requestExit = requestExit;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Copypaste/" + Config.AppVersion);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        }

        public void StartPeriodicChecks()
        {
            _timer = new System.Threading.Timer(_ =>
            {
                var unused = CheckAsync(false);
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromHours(6));
        }

        internal static bool IsNewerVersion(string candidate, string current)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current)) return false;
            if (string.Equals(current.Trim(), "dev", StringComparison.OrdinalIgnoreCase)) return false;
            var a = ParseSemVer(candidate);
            var b = ParseSemVer(current);
            var len = Math.Max(a.Length, b.Length);
            for (var i = 0; i < len; i++)
            {
                var av = i < a.Length ? a[i] : 0;
                var bv = i < b.Length ? b[i] : 0;
                if (av != bv) return av > bv;
            }
            return false;
        }

        private static int[] ParseSemVer(string v)
        {
            var s = v.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            var dash = s.IndexOf('-');
            if (dash >= 0) s = s.Substring(0, dash);
            var parts = s.Split('.');
            var nums = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                int n;
                if (int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n))
                {
                    nums[i] = n;
                }
            }
            return nums;
        }

        internal static string ParseSha256Sums(string sumsText, string filename)
        {
            if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(filename)) return null;
            var lines = sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < lines.Length; i++)
            {
                var parts = lines[i].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var hash = parts[0].Trim().ToLowerInvariant();
                var name = parts[1].Trim().TrimStart('*');
                if (string.Equals(name, filename, StringComparison.OrdinalIgnoreCase) && hash.Length == 64)
                {
                    return hash;
                }
            }
            return null;
        }

        internal static bool TryParseLatestRelease(string jsonText, bool isInstalled, out UpdateInfo info)
        {
            info = null;
            if (string.IsNullOrWhiteSpace(jsonText)) return false;

            try
            {
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = ser.DeserializeObject(jsonText) as Dictionary<string, object>;
                if (root == null) return false;

                object tagObj;
                if (!root.TryGetValue("tag_name", out tagObj) || !(tagObj is string)) return false;
                var tag = ((string)tagObj).Trim();
                var version = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
                if (string.IsNullOrWhiteSpace(version)) return false;

                object htmlObj;
                var releaseUrl = (root.TryGetValue("html_url", out htmlObj) && htmlObj is string && !string.IsNullOrWhiteSpace((string)htmlObj))
                    ? (string)htmlObj
                    : LatestPageUrl;

                string setupUrl = null, setupName = null;
                string zipUrl = null, zipName = null;
                string sumsUrl = null;

                object assetsObj;
                if (root.TryGetValue("assets", out assetsObj))
                {
                    var assets = assetsObj as object[];
                    if (assets != null)
                    {
                        for (var i = 0; i < assets.Length; i++)
                        {
                            var a = assets[i] as Dictionary<string, object>;
                            if (a == null) continue;
                            object nameObj, dlObj;
                            if (!a.TryGetValue("name", out nameObj) || !(nameObj is string)) continue;
                            if (!a.TryGetValue("browser_download_url", out dlObj) || !(dlObj is string)) continue;
                            var name = (string)nameObj;
                            var dl = (string)dlObj;
                            if (!dl.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                            if (name.EndsWith("-windows-setup.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                setupUrl = dl;
                                setupName = name;
                            }
                            else if (name.EndsWith("-windows.zip", StringComparison.OrdinalIgnoreCase))
                            {
                                zipUrl = dl;
                                zipName = name;
                            }
                            else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                            {
                                sumsUrl = dl;
                            }
                        }
                    }
                }

                var useInstaller = isInstalled && !string.IsNullOrEmpty(setupUrl);
                var chosenUrl = useInstaller ? setupUrl : (!string.IsNullOrEmpty(zipUrl) ? zipUrl : setupUrl);
                var chosenName = useInstaller ? setupName : (!string.IsNullOrEmpty(zipUrl) ? zipName : setupName);

                info = new UpdateInfo
                {
                    Version = version,
                    ReleaseUrl = releaseUrl,
                    AssetUrl = chosenUrl,
                    AssetName = chosenName,
                    SumsUrl = sumsUrl,
                    IsInstaller = !string.IsNullOrEmpty(chosenName) &&
                                  chosenName.EndsWith("-windows-setup.exe", StringComparison.OrdinalIgnoreCase)
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInstalledCopy()
        {
            var exeDir = Path.GetDirectoryName(Application.ExecutablePath) ?? "";
            return File.Exists(Path.Combine(exeDir, "unins000.exe"));
        }

        public async Task CheckAsync(bool manual)
        {
            if (_disposed) return;

            string jsonText = null;
            try
            {
                using (var res = await _http.GetAsync(LatestApiUrl).ConfigureAwait(false))
                {
                    if (res.IsSuccessStatusCode)
                    {
                        jsonText = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }

            UpdateInfo parsed;
            if (jsonText == null || !TryParseLatestRelease(jsonText, IsInstalledCopy(), out parsed))
            {
                if (manual)
                {
                    _uiInvoke(() =>
                    {
                        var r = MessageBox.Show(
                            "GitHub Releases에 연결하지 못했습니다. 릴리스 페이지를 브라우저로 열까요?",
                            "업데이트를 확인할 수 없습니다",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning);
                        if (r == DialogResult.Yes) OpenUrl(LatestPageUrl);
                    });
                }
                return;
            }

            if (IsNewerVersion(parsed.Version, Config.AppVersion))
            {
                lock (_lock) { _available = parsed; }
                Config.Log("새 버전 발견: v" + parsed.Version);
                if (manual)
                {
                    _uiInvoke(() => PromptAndInstall(parsed));
                }
            }
            else
            {
                lock (_lock) { _available = null; }
                if (manual)
                {
                    _uiInvoke(() =>
                    {
                        MessageBox.Show(
                            "현재 최신 버전(v" + Config.AppVersion + ")을 사용 중입니다.",
                            "최신 버전입니다",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    });
                }
            }
        }

        public void PromptAndInstall(UpdateInfo info)
        {
            if (info == null) return;
            var r = MessageBox.Show(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "새 버전(v{0})이 있습니다. (현재 v{1})\n지금 자동으로 다운로드해 업데이트할까요?",
                    info.Version,
                    Config.AppVersion),
                "업데이트 가능",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (r == DialogResult.Yes)
            {
                var unused = InstallAsync(info);
            }
        }

        public async Task InstallAsync(UpdateInfo info)
        {
            if (info == null || string.IsNullOrEmpty(info.AssetUrl) || string.IsNullOrEmpty(info.AssetName))
            {
                OpenUrl(info != null ? info.ReleaseUrl : LatestPageUrl);
                return;
            }

            lock (_lock)
            {
                if (_busy) return;
                _busy = true;
            }

            string error = null;
            try
            {
                error = await PerformInstallAsync(info).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                lock (_lock) { _busy = false; }
            }

            if (error != null)
            {
                Config.Log("업데이트 실패: " + error);
                _uiInvoke(() =>
                {
                    var r = MessageBox.Show(
                        error + "\n\n릴리스 페이지에서 직접 다운로드할까요?",
                        "업데이트를 완료하지 못했습니다",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Error);
                    if (r == DialogResult.Yes) OpenUrl(info.ReleaseUrl);
                });
            }
        }

        private async Task<string> PerformInstallAsync(UpdateInfo info)
        {
            byte[] assetBytes;
            using (var res = await _http.GetAsync(info.AssetUrl).ConfigureAwait(false))
            {
                if (!res.IsSuccessStatusCode)
                {
                    return "설치 파일(" + info.AssetName + ") 다운로드에 실패했습니다.";
                }
                assetBytes = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            if (assetBytes == null || assetBytes.Length == 0)
            {
                return "다운로드한 파일이 비어 있습니다.";
            }

            if (!string.IsNullOrEmpty(info.SumsUrl))
            {
                try
                {
                    using (var sres = await _http.GetAsync(info.SumsUrl).ConfigureAwait(false))
                    {
                        if (sres.IsSuccessStatusCode)
                        {
                            var sumsText = await sres.Content.ReadAsStringAsync().ConfigureAwait(false);
                            var expected = ParseSha256Sums(sumsText, info.AssetName);
                            if (expected != null)
                            {
                                var actual = Security.Sha256Hex(assetBytes);
                                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                                {
                                    return "다운로드 파일의 SHA-256 검증에 실패했습니다.";
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            var workDir = Path.Combine(Path.GetTempPath(), "copypaste-update-" + Security.GenerateRandomToken(8));
            Directory.CreateDirectory(workDir);
            var exePath = Application.ExecutablePath;

            if (info.IsInstaller)
            {
                var setupPath = Path.Combine(workDir, info.AssetName);
                File.WriteAllBytes(setupPath, assetBytes);
                Config.Log("v" + info.Version + " 설치 프로그램 실행");

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -WindowStyle Hidden -Command \"Start-Process -FilePath $env:COPYPASTE_SETUP -ArgumentList '/SILENT','/NORESTART' -Wait; if (Test-Path $env:COPYPASTE_EXE) { Start-Process -FilePath $env:COPYPASTE_EXE }\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.EnvironmentVariables["COPYPASTE_SETUP"] = setupPath;
                psi.EnvironmentVariables["COPYPASTE_EXE"] = exePath;
                Process.Start(psi);
                return null;
            }
            else
            {
                var zipPath = Path.Combine(workDir, info.AssetName);
                File.WriteAllBytes(zipPath, assetBytes);
                var extractedExe = Path.Combine(workDir, "Copypaste.exe");

                using (var za = ZipFile.OpenRead(zipPath))
                {
                    ZipArchiveEntry entry = null;
                    for (var i = 0; i < za.Entries.Count; i++)
                    {
                        if (string.Equals(Path.GetFileName(za.Entries[i].FullName), "Copypaste.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            entry = za.Entries[i];
                            break;
                        }
                    }
                    if (entry == null)
                    {
                        return "압축 파일에서 Copypaste.exe를 찾지 못했습니다.";
                    }
                    using (var src = entry.Open())
                    using (var dst = File.Create(extractedExe))
                    {
                        src.CopyTo(dst);
                    }
                }

                Config.Log("v" + info.Version + " 포터블 업데이트 적용 및 재시작");
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -WindowStyle Hidden -Command \"Start-Sleep -Milliseconds 700; Copy-Item -Force -LiteralPath $env:COPYPASTE_NEW -Destination $env:COPYPASTE_EXE; Start-Process -FilePath $env:COPYPASTE_EXE\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.EnvironmentVariables["COPYPASTE_NEW"] = extractedExe;
                psi.EnvironmentVariables["COPYPASTE_EXE"] = exePath;
                Process.Start(psi);
                _uiInvoke(_requestExit);
                return null;
            }
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_timer != null) { _timer.Dispose(); _timer = null; } } catch { }
            try { _http.Dispose(); } catch { }
        }
    }
}
