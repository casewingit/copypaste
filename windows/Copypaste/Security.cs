using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Copypaste
{
    internal static class Security
    {
        private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

        /// <summary>
        /// 사용자 프로필 아래에서 공유를 금지하는 민감한 폴더들.
        /// 이 폴더 안이거나 이 폴더를 통째로 품은 상위 폴더(AppData, .config 등)는 공유하지 않는다.
        /// </summary>
        private static readonly string[] SensitiveRelativeDirs =
        {
            ".ssh",
            ".gnupg",
            ".aws",
            ".azure",
            ".kube",
            ".docker",
            ".config/gcloud",
            ".config/gh",
            ".password-store",
            "appdata/local/copypaste",
            "appdata/roaming/gnupg",
            "appdata/roaming/microsoft/protect",
            "appdata/roaming/microsoft/credentials",
            "appdata/local/microsoft/credentials",
            "appdata/roaming/microsoft/crypto",
            "appdata/local/microsoft/vault",
            "appdata/roaming/microsoft/systemcertificates"
        };

        private static readonly HashSet<string> SensitiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".env", ".netrc", "_netrc", ".npmrc", ".pypirc", ".git-credentials", ".pgpass", "credentials.json"
        };

        private static readonly string[] SensitivePrefixes =
        {
            ".env.", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"
        };

        private static readonly HashSet<string> SensitiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pem", ".p12", ".pfx", ".ppk", ".keychain", ".keychain-db", ".kdbx", ".ovpn"
        };

        private static readonly Lazy<string> LazyUpstreamSecret = new Lazy<string>(LoadOrCreateUpstreamSecret);

        public static string UpstreamSecret
        {
            get { return LazyUpstreamSecret.Value; }
        }

        public static string GenerateRandomToken(int length)
        {
            var chars = new char[length];
            var maxValid = 256 - (256 % Alphabet.Length);
            var buf = new byte[64];
            var written = 0;
            using (var rng = new RNGCryptoServiceProvider())
            {
                while (written < length)
                {
                    rng.GetBytes(buf);
                    for (var i = 0; i < buf.Length && written < length; i++)
                    {
                        if (buf[i] < maxValid)
                        {
                            chars[written++] = Alphabet[buf[i] % Alphabet.Length];
                        }
                    }
                }
            }
            return new string(chars);
        }

        public static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                for (var i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public static bool IsSensitiveText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.IndexOf("-----BEGIN ", StringComparison.Ordinal) >= 0 &&
                   text.IndexOf("PRIVATE KEY-----", StringComparison.Ordinal) >= 0;
        }

        private static string LoadOrCreateUpstreamSecret()
        {
            Config.EnsureDataDir();
            try
            {
                if (File.Exists(Config.SecretPath))
                {
                    var s = File.ReadAllText(Config.SecretPath, Encoding.UTF8).Trim();
                    if (s.Length == 40 && IsAsciiAlphaNumeric(s))
                    {
                        return s;
                    }
                }
            }
            catch
            {
            }

            var secret = GenerateRandomToken(40);
            try
            {
                File.WriteAllText(Config.SecretPath, secret, new UTF8Encoding(false));
                Config.RestrictFileToCurrentUser(Config.SecretPath);
            }
            catch
            {
            }
            return secret;
        }

        private static bool IsAsciiAlphaNumeric(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
                if (!ok) return false;
            }
            return true;
        }

        public static bool IsSensitive(string rawPath)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return IsSensitive(rawPath, home, windir);
        }

        internal static bool IsSensitive(string rawPath, string userHome, string windowsDir)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return true;

            var resolved = ResolveRealPath(rawPath);
            var normPath = NormalizePath(resolved);
            var normHome = NormalizePath(ResolveRealPath(userHome));
            var normWin = string.IsNullOrEmpty(windowsDir) ? "" : NormalizePath(ResolveRealPath(windowsDir));

            // 드라이브 루트(예: c:)나 UNC 루트
            if (IsRootPath(normPath)) return true;

            // 홈 폴더 자체나 그 상위 폴더 전체 (예: C:\Users, C:\)
            if (!string.IsNullOrEmpty(normHome) && PathContains(normPath, normHome)) return true;

            // Windows 시스템 폴더 자체나 그 안
            if (!string.IsNullOrEmpty(normWin) && (PathContains(normWin, normPath) || PathContains(normPath, normWin)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(normHome))
            {
                for (var i = 0; i < SensitiveRelativeDirs.Length; i++)
                {
                    var full = normHome + "/" + SensitiveRelativeDirs[i];
                    // 민감한 폴더 안이거나, 민감한 폴더를 통째로 품은 상위 폴더(AppData, .config 등)
                    if (PathContains(full, normPath) || PathContains(normPath, full))
                    {
                        return true;
                    }
                }
            }

            // 자체 데이터 폴더(환경변수 등으로 위치가 달라도 항상 보호)
            var normData = NormalizePath(ResolveRealPath(Config.DataDir));
            if (!string.IsNullOrEmpty(normData) && (PathContains(normData, normPath) || PathContains(normPath, normData)))
            {
                return true;
            }

            var name = GetFileName(normPath);
            if (string.IsNullOrEmpty(name)) return true;

            // .key 는 개인 키일 수도, Keynote 문서일 수도 있다. Keynote(zip 형식 또는 폴더)만 통과시킨다.
            var ext = Path.GetExtension(name);
            if (string.Equals(ext, ".key", StringComparison.OrdinalIgnoreCase))
            {
                var isDir = Directory.Exists(resolved);
                if (!isDir)
                {
                    if (!StartsWithPkMagic(resolved)) return true;
                }
            }

            if (SensitiveNames.Contains(name)) return true;

            for (var i = 0; i < SensitivePrefixes.Length; i++)
            {
                if (name.StartsWith(SensitivePrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(ext) && SensitiveExtensions.Contains(ext)) return true;

            return false;
        }

        private static bool StartsWithPkMagic(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var magic = new byte[2];
                    var n = fs.Read(magic, 0, 2);
                    return n == 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K';
                }
            }
            catch
            {
                return false;
            }
        }

        internal static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            var p = path.Trim().Replace('\\', '/');
            while (p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal))
            {
                p = p.Substring(0, p.Length - 1);
            }
            return p.ToLowerInvariant();
        }

        private static bool IsRootPath(string normPath)
        {
            if (string.IsNullOrEmpty(normPath)) return true;
            if (normPath == "/") return true;
            // 드라이브 루트: "c:"
            if (normPath.Length == 2 && normPath[1] == ':') return true;
            // UNC 루트: "//server" 또는 "//server/share"
            if (normPath.StartsWith("//", StringComparison.Ordinal))
            {
                var parts = normPath.Substring(2).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length <= 2) return true;
            }
            return false;
        }

        internal static bool PathContains(string outer, string inner)
        {
            if (string.Equals(outer, inner, StringComparison.OrdinalIgnoreCase)) return true;
            if (outer == "/") return inner.StartsWith("/", StringComparison.Ordinal);
            return inner.StartsWith(outer + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetFileName(string normPath)
        {
            var idx = normPath.LastIndexOf('/');
            return idx >= 0 ? normPath.Substring(idx + 1) : normPath;
        }

        /// <summary>
        /// 심볼릭 링크·정션·8.3 짧은 경로를 실제 경로로 푼다.
        /// </summary>
        internal static string ResolveRealPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch
            {
                full = path;
            }

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                return full;
            }

            try
            {
                using (var handle = CreateFileW(
                    full,
                    0,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero))
                {
                    if (handle.IsInvalid) return full;

                    var sb = new StringBuilder(512);
                    var len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                    if (len == 0) return full;
                    if (len >= sb.Capacity)
                    {
                        sb = new StringBuilder((int)len + 1);
                        len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                        if (len == 0) return full;
                    }
                    var result = sb.ToString();
                    if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    {
                        return @"\\" + result.Substring(8);
                    }
                    if (result.StartsWith(@"\\?\", StringComparison.Ordinal))
                    {
                        return result.Substring(4);
                    }
                    return result;
                }
            }
            catch
            {
                return full;
            }
        }

        public static bool IsReparsePoint(string path)
        {
            try
            {
                var attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return false;
            }
        }

        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint FILE_SHARE_DELETE = 4;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint VOLUME_NAME_DOS = 0x0;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);
    }
}
