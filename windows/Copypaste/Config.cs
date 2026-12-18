using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Copypaste
{
    internal static class Config
    {
        public const string RegistryKeyPath = @"Software\Copypaste";
        public const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string RunValueName = "Copypaste";
        public const string MarkerFormatName = "com.copypaste.marker";
        public const int SyncMaxTextBytes = 256 * 1024;      // 256 KB 초과 텍스트는 링크로 동기화
        public const int SyncMaxImageBytes = 5 * 1024 * 1024; // 5 MB 초과 이미지는 링크로 동기화
        public const int SyncMaxLinkBytes = 8 * 1024;

        public static readonly string DataDir;
        public static readonly string BlobsDir;
        public static readonly string LogPath;
        public static readonly string SharesPath;
        public static readonly string SecretPath;
        public static readonly int LocalPort;
        public static readonly int PublicPort;
        public static readonly TimeSpan ShareTtl;
        public static readonly string AppVersion;

        private static readonly object LogLock = new object();

        static Config()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData))
            {
                localAppData = Path.GetTempPath();
            }
            DataDir = Path.Combine(localAppData, "Copypaste");
            BlobsDir = Path.Combine(DataDir, "blobs");
            LogPath = Path.Combine(DataDir, "copypaste.log");
            SharesPath = Path.Combine(DataDir, "shares.json");
            SecretPath = Path.Combine(DataDir, "secret");

            LocalPort = ReadPortSetting("localPort", "COPYPASTE_LOCAL_PORT", 48765);
            PublicPort = ReadPortSetting("port", "COPYPASTE_PORT", 8765);
            var ttlHours = Math.Max(ReadDoubleSetting("ttlHours", "COPYPASTE_TTL_HOURS", 24.0), 0.1);
            ShareTtl = TimeSpan.FromHours(ttlHours);
            AppVersion = ReadAppVersion();
        }

        private static string ReadAppVersion()
        {
            try
            {
                var asm = typeof(Config).Assembly;
                var info = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                    asm, typeof(AssemblyInformationalVersionAttribute));
                if (info != null && !string.IsNullOrWhiteSpace(info.InformationalVersion))
                {
                    var v = info.InformationalVersion.Trim();
                    var plus = v.IndexOf('+');
                    return plus > 0 ? v.Substring(0, plus) : v;
                }
                var ver = asm.GetName().Version;
                if (ver != null)
                {
                    return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", ver.Major, ver.Minor, ver.Build);
                }
            }
            catch
            {
            }
            return "dev";
        }

        internal static double ReadDoubleSetting(string regName, string envName, double fallback)
        {
            var envVal = Environment.GetEnvironmentVariable(envName);
            double parsed;
            if (!string.IsNullOrWhiteSpace(envVal) &&
                double.TryParse(envVal.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
                !double.IsNaN(parsed) && !double.IsInfinity(parsed))
            {
                return parsed;
            }

            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false))
                {
                    if (key != null)
                    {
                        var val = key.GetValue(regName);
                        if (val != null)
                        {
                            if (val is int) return (int)val;
                            if (val is long) return (long)val;
                            var s = Convert.ToString(val, CultureInfo.InvariantCulture);
                            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
                                !double.IsNaN(parsed) && !double.IsInfinity(parsed))
                            {
                                return parsed;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return fallback;
        }

        internal static int ReadPortSetting(string regName, string envName, int fallback)
        {
            var v = ReadDoubleSetting(regName, envName, fallback);
            return (v >= 1024 && v <= 65535) ? (int)v : fallback;
        }

        public static void EnsureDataDir()
        {
            try
            {
                if (!Directory.Exists(DataDir))
                {
                    Directory.CreateDirectory(DataDir);
                    RestrictDirectoryToCurrentUser(DataDir);
                }
            }
            catch
            {
            }
        }

        public static void RestrictFileToCurrentUser(string path)
        {
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                if (identity == null || identity.User == null) return;
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(true, false);
                sec.AddAccessRule(new FileSystemAccessRule(
                    identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
                File.SetAccessControl(path, sec);
            }
            catch
            {
            }
        }

        public static void RestrictDirectoryToCurrentUser(string path)
        {
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                if (identity == null || identity.User == null) return;
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(true, false);
                sec.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                Directory.SetAccessControl(path, sec);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 로그가 1MB를 넘으면 시작할 때 끝부분 200KB만 남긴다.
        /// </summary>
        public static void TrimLog()
        {
            lock (LogLock)
            {
                try
                {
                    if (!File.Exists(LogPath)) return;
                    var info = new FileInfo(LogPath);
                    if (info.Length <= 1000000) return;

                    byte[] tail;
                    using (var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        var keep = 200000;
                        fs.Seek(Math.Max(0, fs.Length - keep), SeekOrigin.Begin);
                        tail = new byte[Math.Min(keep, fs.Length)];
                        var read = 0;
                        while (read < tail.Length)
                        {
                            var n = fs.Read(tail, read, tail.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read < tail.Length)
                        {
                            Array.Resize(ref tail, read);
                        }
                    }

                    using (var fs = new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(tail, 0, tail.Length);
                    }
                    RestrictFileToCurrentUser(LogPath);
                }
                catch
                {
                }
            }
        }

        public static void Log(string message)
        {
            var line = string.Format(
                CultureInfo.InvariantCulture,
                "[{0}] {1}{2}",
                DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                message,
                Environment.NewLine);

            lock (LogLock)
            {
                try
                {
                    EnsureDataDir();
                    var existed = File.Exists(LogPath);
                    using (var fs = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        var bytes = Encoding.UTF8.GetBytes(line);
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    if (!existed)
                    {
                        RestrictFileToCurrentUser(LogPath);
                    }
                }
                catch
                {
                }
            }
        }

        public static bool GetDidFirstRun()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false))
                {
                    if (key == null) return false;
                    var v = key.GetValue("didFirstRun");
                    return v != null && Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetDidFirstRun()
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath))
                {
                    if (key != null) key.SetValue("didFirstRun", 1, RegistryValueKind.DWord);
                }
            }
            catch
            {
            }
        }

        public static bool GetLaunchAtLogin()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, false))
                {
                    if (key == null) return false;
                    var val = key.GetValue(RunValueName) as string;
                    return !string.IsNullOrWhiteSpace(val);
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetLaunchAtLogin(bool enabled, string exePath)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath))
                {
                    if (key == null) return;
                    if (enabled)
                    {
                        key.SetValue(RunValueName, "\"" + exePath + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("로그인 시 자동 실행 설정 실패: " + ex.Message);
            }
        }

        public static bool GetSyncEnabled()
        {
            var env = Environment.GetEnvironmentVariable("COPYPASTE_SYNC");
            if (!string.IsNullOrWhiteSpace(env))
            {
                var v = env.Trim().ToLowerInvariant();
                return v != "0" && v != "false" && v != "off";
            }
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false))
                {
                    if (key == null) return true;
                    var val = key.GetValue("syncEnabled");
                    if (val == null) return true;
                    return Convert.ToInt32(val, CultureInfo.InvariantCulture) != 0;
                }
            }
            catch
            {
                return true;
            }
        }

        public static void SetSyncEnabled(bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath))
                {
                    if (key != null) key.SetValue("syncEnabled", enabled ? 1 : 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
            }
        }
    }
}
