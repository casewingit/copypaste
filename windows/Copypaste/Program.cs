using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Copypaste
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            var isStop = args != null && args.Any(a => string.Equals(a, "--stop", StringComparison.OrdinalIgnoreCase));
            var isUninstall = args != null && args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase));
            var isCleanup = args != null && args.Any(a => string.Equals(a, "--cleanup", StringComparison.OrdinalIgnoreCase));

            if (isStop)
            {
                SingleInstance.SignalRunningInstanceToExit();
                return;
            }

            if (isUninstall || isCleanup)
            {
                SingleInstance.SignalRunningInstanceToExit();
                RemoveDataAndSettings();
                if (isUninstall)
                {
                    LaunchExecutableRemoval();
                }
                return;
            }

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Config.TrimLog();

            using (var app = new TrayApp())
            {
                if (app.Start())
                {
                    Application.Run(app);
                }
            }
        }

        internal static void RemoveDataAndSettings()
        {
            try
            {
                Config.SetLaunchAtLogin(false, "");
            }
            catch
            {
            }

            try
            {
                using (var ts = new TailscaleClient())
                {
                    ts.RemoveServe();
                }
            }
            catch
            {
            }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(Config.RegistryKeyPath, false);
            }
            catch
            {
            }

            // shares.json, secret, copypaste.log 및 blobs/ 삭제
            DeleteFileSafe(Config.SharesPath);
            DeleteFileSafe(Config.SecretPath);
            DeleteFileSafe(Config.LogPath);
            try
            {
                if (Directory.Exists(Config.BlobsDir)) Directory.Delete(Config.BlobsDir, true);
            }
            catch
            {
            }
            try
            {
                if (Directory.Exists(Config.DataDir) && Directory.GetFileSystemEntries(Config.DataDir).Length == 0)
                {
                    Directory.Delete(Config.DataDir, false);
                }
            }
            catch
            {
            }
        }

        internal static void LaunchExecutableRemoval()
        {
            var exePath = Application.ExecutablePath;
            var exeDir = Path.GetDirectoryName(exePath) ?? "";
            var uninstaller = Path.Combine(exeDir, "unins000.exe");

            if (File.Exists(uninstaller))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = uninstaller,
                        Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                        UseShellExecute = true
                    });
                    return;
                }
                catch
                {
                }
            }

            // 포터블 실행 파일은 종료 직후 휴지통으로 이동한다.
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -WindowStyle Hidden -Command \"Start-Sleep -Milliseconds 800; Add-Type -AssemblyName Microsoft.VisualBasic; [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($env:COPYPASTE_REMOVE_TARGET, 'OnlyErrorDialogs', 'SendToRecycleBin')\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.EnvironmentVariables["COPYPASTE_REMOVE_TARGET"] = exePath;
                Process.Start(psi);
            }
            catch
            {
            }
        }

        private static void DeleteFileSafe(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private SingleInstance _singleInstance;
        private Store _store;
        private TailscaleClient _tailscale;
        private HttpServer _server;
        private ClipboardWatcher _watcher;
        private Updater _updater;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _menu;
        private Control _uiControl;
        private Timer _flashTimer;
        private Icon _currentIcon;
        private TrayIconKind? _flashKind;

        public bool Start()
        {
            _singleInstance = new SingleInstance();
            if (!_singleInstance.Acquire(RequestExitFromBackground))
            {
                return false;
            }

            _store = new Store();
            _tailscale = new TailscaleClient();
            _server = new HttpServer(_store, _tailscale, (kind, body, hash, url, from) =>
            {
                InvokeOnUi(() =>
                {
                    if (_watcher != null)
                    {
                        _watcher.ApplyRemoteSync(kind, body, hash, url, from);
                    }
                });
            });

            try
            {
                _server.Start();
            }
            catch (Exception ex)
            {
                Config.Log("포트 " + Config.LocalPort + "를 열 수 없음: " + ex.Message);
                MessageBox.Show(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "로컬 포트 {0}를 다른 프로그램이 쓰고 있습니다.\nPowerShell에서 다음을 실행한 뒤 다시 여세요:\n\nreg add HKCU\\Software\\Copypaste /v localPort /t REG_DWORD /d 48800 /f",
                        Config.LocalPort),
                    "Copypaste를 시작할 수 없습니다",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }

            Config.Log("시작: Copypaste " + Config.AppVersion);

            _uiControl = new Control();
            var _ = _uiControl.Handle;

            _menu = new ContextMenuStrip();
            _menu.Opening += (s, e) => RebuildMenu();

            _trayIcon = new NotifyIcon
            {
                Text = "Copypaste",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _trayIcon.MouseUp += OnTrayMouseUp;

            _flashTimer = new Timer { Interval = 1200 };
            _flashTimer.Tick += (s, e) =>
            {
                _flashTimer.Stop();
                _flashKind = null;
                RefreshIcon();
            };

            _watcher = new ClipboardWatcher(_store, _tailscale, () => FlashIcon(TrayIconKind.Copied), () => FlashIcon(TrayIconKind.Received));
            _updater = new Updater(InvokeOnUi, () => ExitThread());
            _tailscale.StatusChanged += () => InvokeOnUi(RefreshIcon);
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            RefreshIcon();
            _tailscale.Start();
            _updater.StartPeriodicChecks();
            FirstRunSetup();

            return true;
        }

        private void RequestExitFromBackground()
        {
            InvokeOnUi(() => ExitThread());
        }

        private void InvokeOnUi(Action action)
        {
            try
            {
                if (_uiControl != null && !_uiControl.IsDisposed && _uiControl.IsHandleCreated)
                {
                    _uiControl.BeginInvoke(action);
                }
            }
            catch
            {
            }
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General)
            {
                InvokeOnUi(RefreshIcon);
            }
        }

        private void OnTrayMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                try
                {
                    var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (mi != null)
                    {
                        mi.Invoke(_trayIcon, null);
                    }
                }
                catch
                {
                }
            }
        }

        private void FlashIcon(TrayIconKind kind)
        {
            _flashKind = kind;
            RefreshIcon();
            _flashTimer.Stop();
            _flashTimer.Start();
        }

        private void RefreshIcon()
        {
            if (_trayIcon == null) return;
            var kind = _flashKind.HasValue
                ? _flashKind.Value
                : _tailscale.Problem != null
                    ? TrayIconKind.Problem
                    : (_watcher != null && _watcher.Paused)
                        ? TrayIconKind.Paused
                        : TrayIconKind.Normal;

            var next = TrayIcons.Create(kind);
            var prev = _currentIcon;
            _currentIcon = next;
            _trayIcon.Icon = next;
            if (prev != null) prev.Dispose();

            var tip = _tailscale.Problem != null
                ? "Copypaste — 확인 필요"
                : (_watcher != null && _watcher.Paused)
                    ? "Copypaste — 일시 정지됨"
                    : "Copypaste";
            _trayIcon.Text = tip;
        }

        private void FirstRunSetup()
        {
            if (Config.GetDidFirstRun()) return;
            Config.SetDidFirstRun();
            Config.SetLaunchAtLogin(true, Application.ExecutablePath);
            MessageBox.Show(
                "파일·이미지·텍스트를 복사(Ctrl+C)하면 같은 Tailscale 계정의 기기에서만 열리는 공유 링크가 자동으로 만들어집니다.\n\n• 파일·이미지: 원본은 유지되고 텍스트 칸에 붙여넣으면 링크가 들어갑니다.\n• 텍스트: 원본 클립보드는 그대로 두고, 트레이의 최근 공유와 공유 목록 페이지에 링크가 등록됩니다.",
                "Copypaste가 시스템 트레이에서 실행 중입니다",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        private void RebuildMenu()
        {
            _menu.Items.Clear();

            var problem = _tailscale.Problem;
            if (problem != null)
            {
                var loginUrl = TailscaleClient.ExtractTailscaleLoginUrl(problem);
                var probItem = new ToolStripMenuItem(EscapeMenuText("⚠ " + problem));
                if (loginUrl != null)
                {
                    probItem.Click += (s, e) => OpenUrl(loginUrl);
                }
                else
                {
                    probItem.Enabled = false;
                }
                _menu.Items.Add(probItem);

                var logItem = new ToolStripMenuItem("로그 보기");
                logItem.Click += (s, e) => OpenLog();
                _menu.Items.Add(logItem);
            }
            else
            {
                var id = _tailscale.Identity;
                var host = id != null ? id.Host : "";
                var peerCount = _tailscale.Peers.Count;
                var headerTitle = peerCount > 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0} (온라인 기기 {1}대)", host, peerCount)
                    : host;
                var hostItem = new ToolStripMenuItem(EscapeMenuText(headerTitle)) { Enabled = false };
                _menu.Items.Add(hostItem);
            }

            _menu.Items.Add(new ToolStripSeparator());

            var shares = _store.All().Take(8).ToList();
            if (shares.Count == 0)
            {
                _menu.Items.Add(new ToolStripMenuItem("파일·이미지·텍스트를 복사하면 링크가 만들어집니다") { Enabled = false });
            }
            else
            {
                _menu.Items.Add(new ToolStripMenuItem("최근 공유 (누르면 링크만 복사)") { Enabled = false });
                foreach (var share in shares)
                {
                    var token = share.Token;
                    var item = new ToolStripMenuItem(EscapeMenuText(share.DisplayTitle));
                    item.Click += (s, e) => CopyLink(token);
                    _menu.Items.Add(item);
                }
            }

            _menu.Items.Add(new ToolStripSeparator());

            var syncItem = new ToolStripMenuItem("다른 기기와 클립보드 자동 동기화") { Checked = _watcher.SyncEnabled };
            syncItem.Click += (s, e) =>
            {
                _watcher.SyncEnabled = !_watcher.SyncEnabled;
                Config.SetSyncEnabled(_watcher.SyncEnabled);
            };
            _menu.Items.Add(syncItem);

            var pauseItem = new ToolStripMenuItem("일시 정지") { Checked = _watcher.Paused };
            pauseItem.Click += (s, e) =>
            {
                _watcher.Paused = !_watcher.Paused;
                _flashKind = null;
                RefreshIcon();
            };
            _menu.Items.Add(pauseItem);

            var indexItem = new ToolStripMenuItem("공유 목록 페이지 열기");
            indexItem.Enabled = _tailscale.Identity != null && _tailscale.Problem == null;
            indexItem.Click += (s, e) => OpenIndex();
            _menu.Items.Add(indexItem);

            var clearItem = new ToolStripMenuItem("모든 공유 링크 끊기");
            clearItem.Click += (s, e) => _store.Clear();
            _menu.Items.Add(clearItem);

            _menu.Items.Add(new ToolStripSeparator());

            var loginItem = new ToolStripMenuItem("로그인 시 자동 실행") { Checked = Config.GetLaunchAtLogin() };
            loginItem.Click += (s, e) => Config.SetLaunchAtLogin(!Config.GetLaunchAtLogin(), Application.ExecutablePath);
            _menu.Items.Add(loginItem);

            var uninstallItem = new ToolStripMenuItem("Copypaste 제거…");
            uninstallItem.Click += (s, e) => Uninstall();
            _menu.Items.Add(uninstallItem);

            if (_updater != null && _updater.Busy)
            {
                _menu.Items.Add(new ToolStripMenuItem("업데이트 다운로드 중…") { Enabled = false });
            }
            else if (_updater != null && _updater.Available != null)
            {
                var avail = _updater.Available;
                var updateItem = new ToolStripMenuItem(EscapeMenuText("업데이트 가능 (v" + avail.Version + " 설치…)"));
                updateItem.Click += (s, e) => _updater.PromptAndInstall(avail);
                _menu.Items.Add(updateItem);
            }
            else
            {
                var checkItem = new ToolStripMenuItem("업데이트 확인…");
                checkItem.Click += (s, e) =>
                {
                    if (_updater != null)
                    {
                        var unused = _updater.CheckAsync(true);
                    }
                };
                _menu.Items.Add(checkItem);
            }

            _menu.Items.Add(new ToolStripMenuItem("버전 " + Config.AppVersion) { Enabled = false });

            _menu.Items.Add(new ToolStripSeparator());

            var quitItem = new ToolStripMenuItem("종료");
            quitItem.Click += (s, e) => ExitThread();
            _menu.Items.Add(quitItem);
        }

        private static string EscapeMenuText(string text)
        {
            return (text ?? "").Replace("&", "&&");
        }

        private void CopyLink(string token)
        {
            var share = _store.Get(token);
            if (share == null) return;
            var url = _tailscale.LinkFor(share);
            if (string.IsNullOrEmpty(url)) return;
            _watcher.CopyTextOnly(url);
        }

        private void OpenIndex()
        {
            var id = _tailscale.Identity;
            if (id == null || string.IsNullOrEmpty(id.Host)) return;
            OpenUrl(string.Format(CultureInfo.InvariantCulture, "https://{0}:{1}/", id.Host, Config.PublicPort));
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

        private static void OpenLog()
        {
            try
            {
                Config.EnsureDataDir();
                if (!File.Exists(Config.LogPath))
                {
                    File.WriteAllText(Config.LogPath, "");
                }
                Process.Start(new ProcessStartInfo { FileName = Config.LogPath, UseShellExecute = true });
            }
            catch
            {
            }
        }

        private void Uninstall()
        {
            var res = MessageBox.Show(
                "자동 실행 등록, Tailscale 공유 설정, 공유 목록을 지우고 앱을 제거합니다. 만들어 둔 링크는 모두 끊깁니다.",
                "Copypaste를 제거할까요?",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (res != DialogResult.OK) return;

            StopServices();
            Program.RemoveDataAndSettings();
            Program.LaunchExecutableRemoval();
            ExitThread();
        }

        private void StopServices()
        {
            try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            try { if (_flashTimer != null) { _flashTimer.Stop(); _flashTimer.Dispose(); _flashTimer = null; } } catch { }
            try { if (_watcher != null) { _watcher.Dispose(); _watcher = null; } } catch { }
            try { if (_updater != null) { _updater.Dispose(); _updater = null; } } catch { }
            try { if (_server != null) { _server.Dispose(); _server = null; } } catch { }
            try { if (_tailscale != null) { _tailscale.Dispose(); _tailscale = null; } } catch { }
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
            }
            catch
            {
            }
            try { if (_currentIcon != null) { _currentIcon.Dispose(); _currentIcon = null; } } catch { }
            try { if (_menu != null) { _menu.Dispose(); _menu = null; } } catch { }
            try { if (_uiControl != null) { _uiControl.Dispose(); _uiControl = null; } } catch { }
            try { if (_singleInstance != null) { _singleInstance.Dispose(); _singleInstance = null; } } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopServices();
            }
            base.Dispose(disposing);
        }
    }
}
