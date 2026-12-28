using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Ice {
    public enum FileReadStatus {
        Ok,
        NotFound,
        FileLocked,
        NoPermission,
        CorruptFormat,
        IoError
    }

    public struct FileVersionStamp {
        public bool Exists;
        public long Length;
        public long LastWriteUtcTicks;
        public string Sha256;

        public bool SameAs(FileVersionStamp other) {
            if (Exists != other.Exists) return false;
            if (!Exists) return true;
            return Length == other.Length
                && LastWriteUtcTicks == other.LastWriteUtcTicks
                && string.Equals(Sha256 ?? "", other.Sha256 ?? "", StringComparison.Ordinal);
        }
    }

    public static class PathUtil {
        private static readonly bool[] InvalidAscii = BuildInvalidAscii();

        private static bool[] BuildInvalidAscii() {
            var map = new bool[128];
            for (int i = 0; i < 32; i++) map[i] = true;
            char[] invalid = Path.GetInvalidPathChars();
            for (int i = 0; i < invalid.Length; i++) {
                if (invalid[i] < 128) map[invalid[i]] = true;
            }
            char[] extra = new char[] { '*', '?', '<', '>', '|', '"' };
            for (int i = 0; i < extra.Length; i++) {
                map[extra[i]] = true;
            }
            return map;
        }

        public static bool TryNormalizePath(string raw, out string normalized) {
            normalized = null;
            if (string.IsNullOrEmpty(raw)) return false;

            int len = raw.Length;
            // Ultra-fast path for already-canonical Windows paths like "D:\Group_001\Leaf_042" (zero allocations!)
            if (len >= 3
                && ((raw[0] >= 'A' && raw[0] <= 'Z') || (raw[0] >= 'a' && raw[0] <= 'z'))
                && raw[1] == ':'
                && raw[2] == '\\'
                && raw[0] != ' '
                && raw[len - 1] != ' '
                && (len == 3 || raw[len - 1] != '\\')) {
                bool fastOk = true;
                for (int i = 2; i < len; i++) {
                    char ch = raw[i];
                    if (ch < 128 && InvalidAscii[ch]) return false;
                    if (ch == '/' || ch == ':' || (ch == '\\' && i + 1 < len && (raw[i + 1] == '\\' || raw[i + 1] == '.'))) {
                        fastOk = false;
                        break;
                    }
                }
                if (fastOk) {
                    if (raw[0] >= 'a' && raw[0] <= 'z') {
                        normalized = char.ToUpperInvariant(raw[0]) + raw.Substring(1);
                    } else {
                        normalized = raw;
                    }
                    return true;
                }
            }

            string s = raw.Trim();
            if (s.Length < 2) return false;

            if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) {
                s = s.Substring(4);
                if (s.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) {
                    s = @"\\" + s.Substring(4);
                }
            }

            if (s.IndexOf('/') >= 0) s = s.Replace('/', '\\');
            if (s.Length < 2) return false;

            for (int i = 0; i < s.Length; i++) {
                char ch = s[i];
                if (ch < 128 && InvalidAscii[ch]) return false;
                if (ch == ':' && i != 1) return false;
            }

            bool isDrive = ((s[0] >= 'A' && s[0] <= 'Z') || (s[0] >= 'a' && s[0] <= 'z')) && s[1] == ':';
            bool isUnc = s.StartsWith(@"\\", StringComparison.Ordinal) && s.Length > 4;
            if (!isDrive && !isUnc) return false;

            if (isDrive) {
                if (s.Length == 2) {
                    s = char.ToUpperInvariant(s[0]) + @":\";
                } else if (s[2] != '\\') {
                    return false;
                } else {
                    s = char.ToUpperInvariant(s[0]) + s.Substring(1);
                }
            }

            try {
                string full = Path.GetFullPath(s);
                if (full.Length == 3 && full[1] == ':' && full[2] == '\\') {
                    normalized = char.ToUpperInvariant(full[0]) + @":\";
                    return true;
                }
                if (full.Length >= 2 && full[1] == ':') {
                    full = char.ToUpperInvariant(full[0]) + full.Substring(1);
                }
                normalized = full.TrimEnd('\\');
                if (normalized.Length == 2 && normalized[1] == ':') {
                    normalized = normalized + @"\";
                }
                return true;
            } catch {
                return false;
            }
        }

        public static string NormalizeOrRaw(string raw) {
            string norm;
            return TryNormalizePath(raw, out norm) ? norm : (raw ?? "").Trim();
        }

        public static bool IsUnderNormalized(string child, string parent) {
            if (string.IsNullOrEmpty(child) || string.IsNullOrEmpty(parent)) return false;
            if (parent.Length == 3 && parent[1] == ':' && parent[2] == '\\') {
                return child.Length > 3 && child.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
            }
            if (child.Length <= parent.Length) return false;
            if (child[parent.Length] != '\\') return false;
            return child.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsUnder(string child, string parent) {
            string c, p;
            if (!TryNormalizePath(child, out c) || !TryNormalizePath(parent, out p)) {
                if (string.IsNullOrEmpty(child) || string.IsNullOrEmpty(parent)) return false;
                string trimmedParent = parent.TrimEnd('\\');
                return child.StartsWith(trimmedParent + @"\", StringComparison.OrdinalIgnoreCase);
            }
            return IsUnderNormalized(c, p);
        }

        public static bool IsSameOrUnder(string path, string root) {
            string p, r;
            if (!TryNormalizePath(path, out p) || !TryNormalizePath(root, out r)) return false;
            if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
            return IsUnderNormalized(p, r);
        }

        public static string ParentDirectory(string normalizedPath) {
            if (string.IsNullOrEmpty(normalizedPath)) return null;
            if (normalizedPath.Length <= 3 && normalizedPath.Length >= 2 && normalizedPath[1] == ':') return null;
            int idx = normalizedPath.LastIndexOf('\\');
            if (idx < 0) return null;
            if (idx == 2 && normalizedPath[1] == ':') return normalizedPath.Substring(0, 3);
            return normalizedPath.Substring(0, idx);
        }

        public static string LeafName(string path) {
            if (string.IsNullOrEmpty(path)) return "";
            if (path.Length == 3 && path[1] == ':' && path[2] == '\\') return path;
            string trimmed = path.TrimEnd('\\');
            int idx = trimmed.LastIndexOf('\\');
            return idx >= 0 && idx + 1 < trimmed.Length ? trimmed.Substring(idx + 1) : trimmed;
        }
    }

    public static class Local {
        public const long MB = 1048576L;
        private const long MaxLogBytes = 2L * 1024L * 1024L;
        private const int MaxLogArchives = 3;

        private static readonly object LogLock = new object();
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, false);

        public static string Root = AppDomain.CurrentDomain.BaseDirectory;
        public static string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        private static string _data = ResolveDefaultDataDir();

        public static string Data {
            get { return _data; }
            set {
                _data = value;
                Guard.InvalidateCache();
            }
        }

        private static readonly string[] DevOutputSubdirs = new string[] { "dist", "build", "bin", "debug", "release", "out" };

        private static bool HasSourceMarkers(string dir) {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            return File.Exists(Path.Combine(dir, "build.ps1"))
                || File.Exists(Path.Combine(dir, "App.cs"))
                || Directory.Exists(Path.Combine(dir, "src"));
        }

        public static bool IsDevSourceDirectory(string dir) {
            if (string.IsNullOrEmpty(dir)) return false;
            string trimmed = dir.TrimEnd('\\', '/');
            if (HasSourceMarkers(trimmed)) return true;

            // Detect build/dist/bin subdirectories located inside a source checkout so running dist\IceDesk.exe
            // directly from the repo never writes real data into OneDrive or a second repo-local data folder.
            try {
                DirectoryInfo cur = new DirectoryInfo(trimmed);
                for (int depth = 0; depth < 2 && cur != null && cur.Parent != null; depth++) {
                    string folderName = cur.Name;
                    bool isOutputSubdir = false;
                    for (int i = 0; i < DevOutputSubdirs.Length; i++) {
                        if (string.Equals(folderName, DevOutputSubdirs[i], StringComparison.OrdinalIgnoreCase)) {
                            isOutputSubdir = true;
                            break;
                        }
                    }
                    if (!isOutputSubdir) break;
                    if (HasSourceMarkers(cur.Parent.FullName)) return true;
                    cur = cur.Parent;
                }
            } catch { }

            return false;
        }

        public static string ResolveDefaultDataDir() {
            return ResolveDefaultDataDirFor(Root);
        }

        public static string ResolveDefaultDataDirFor(string baseDir) {
            string envDir = Environment.GetEnvironmentVariable("ICEDESK_DATA");
            if (!string.IsNullOrWhiteSpace(envDir)) return envDir.Trim();

            try {
                string pointer = Path.Combine(baseDir, "data.path");
                if (File.Exists(pointer)) {
                    string target = File.ReadAllText(pointer, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(target)) return target;
                }
            } catch {
                // Fall back to standard resolution.
            }

            if (IsDevSourceDirectory(baseDir)) {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localApp, "IceDesk", "dev-data");
            }

            return Path.Combine(baseDir, "data");
        }

        public static void ConfigureFromArgs(string[] args) {
            if (args == null) return;
            for (int i = 0; i < args.Length; i++) {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg)) continue;
                if (arg.StartsWith("/data:", StringComparison.OrdinalIgnoreCase)) {
                    string val = arg.Substring(6).Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(val)) Data = val;
                } else if ((string.Equals(arg, "--data", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "/data", StringComparison.OrdinalIgnoreCase))
                    && i + 1 < args.Length) {
                    string val = (args[i + 1] ?? "").Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(val)) Data = val;
                    i++;
                }
            }
        }

        public static string FileAt(string file) {
            return Path.Combine(Data, file);
        }

        public static string SanitizeLogText(string message) {
            if (string.IsNullOrEmpty(message)) return "";
            string clean = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.IndexOf("<send_user_message", StringComparison.OrdinalIgnoreCase) >= 0) {
                clean = "[redacted-session-message]";
            }
            if (clean.Length > 600) {
                clean = clean.Substring(0, 597) + "...";
            }
            return clean;
        }

        public static void Log(string message) {
            lock (LogLock) {
                try {
                    Directory.CreateDirectory(Data);
                    string logPath = FileAt("events.log");
                    RotateLogIfNeeded(logPath);
                    string line = DateTime.Now.ToString("s") + " " + SanitizeLogText(message) + Environment.NewLine;
                    File.AppendAllText(logPath, line, Utf8NoBom);
                } catch {
                    // Logging must never crash callers.
                }
            }
        }

        public static void LogError(string context, Exception ex) {
            if (ex == null) {
                Log("[ERR] " + context);
                return;
            }
            string detail = ex.GetType().Name + ": " + ex.Message;
            if (ex.InnerException != null) {
                detail += " -> " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
            }
            Log("[ERR] " + context + " | " + detail);
        }

        private static void RotateLogIfNeeded(string logPath) {
            try {
                if (!File.Exists(logPath)) return;
                FileInfo info = new FileInfo(logPath);
                if (info.Length < MaxLogBytes) return;

                string oldest = FileAt("events." + MaxLogArchives + ".log");
                if (File.Exists(oldest)) File.Delete(oldest);

                for (int i = MaxLogArchives - 1; i >= 1; i--) {
                    string src = FileAt("events." + i + ".log");
                    string dst = FileAt("events." + (i + 1) + ".log");
                    if (File.Exists(src)) {
                        if (File.Exists(dst)) File.Delete(dst);
                        File.Move(src, dst);
                    }
                }

                string firstArchive = FileAt("events.1.log");
                if (File.Exists(firstArchive)) File.Delete(firstArchive);
                File.Move(logPath, firstArchive);
            } catch {
                // Keep logging even if rotation temporarily fails.
            }
        }

        public static void Save(string name, string txt) {
            Directory.CreateDirectory(Data);
            string path = FileAt(name);
            string tmp = path + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
            try {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    byte[] bytes = Utf8NoBom.GetBytes(txt ?? "");
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                Commit(tmp, path);
            } catch {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        public static void Commit(string path) {
            Commit(path + ".tmp", path);
        }

        public static void Commit(string tempPath, string targetPath) {
            if (File.Exists(targetPath)) {
                File.Replace(tempPath, targetPath, null, true);
            } else {
                File.Move(tempPath, targetPath);
            }
        }

        public static bool TryReadTextStrict(
            string fullPath,
            out string content,
            out FileReadStatus status,
            out string errorDetail,
            out FileVersionStamp version) {

            content = null;
            errorDetail = "";
            version = new FileVersionStamp { Exists = false };

            try {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    long len = fs.Length;
                    byte[] raw = new byte[len];
                    int offset = 0;
                    while (offset < raw.Length) {
                        int n = fs.Read(raw, offset, raw.Length - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                    if (offset != raw.Length) {
                        Array.Resize(ref raw, offset);
                    }

                    // Strip UTF-8 BOM if present before strict decoding
                    int start = (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) ? 3 : 0;
                    content = StrictUtf8.GetString(raw, start, raw.Length - start);

                    using (var sha = SHA256.Create()) {
                        byte[] digest = sha.ComputeHash(raw);
                        version = new FileVersionStamp {
                            Exists = true,
                            Length = raw.Length,
                            LastWriteUtcTicks = File.GetLastWriteTimeUtc(fullPath).Ticks,
                            Sha256 = BitConverter.ToString(digest).Replace("-", "")
                        };
                    }
                    status = FileReadStatus.Ok;
                    return true;
                }
            } catch (FileNotFoundException) {
                status = FileReadStatus.NotFound;
                errorDetail = "文件不存在";
                return false;
            } catch (DirectoryNotFoundException) {
                status = FileReadStatus.NotFound;
                errorDetail = "数据目录不存在";
                return false;
            } catch (UnauthorizedAccessException ex) {
                status = FileReadStatus.NoPermission;
                errorDetail = "无权限读取文件: " + ex.Message;
                return false;
            } catch (DecoderFallbackException ex) {
                status = FileReadStatus.CorruptFormat;
                errorDetail = "文件编码损坏（非有效 UTF-8）: " + ex.Message;
                return false;
            } catch (IOException ex) {
                int hr = ex.HResult;
                if (hr == unchecked((int)0x80070020) || hr == unchecked((int)0x80070021)) {
                    status = FileReadStatus.FileLocked;
                    errorDetail = "文件正被其他程序占用";
                } else {
                    status = FileReadStatus.IoError;
                    errorDetail = "读取失败: " + ex.Message;
                }
                return false;
            }
        }

        public static string Read(string name, string fallback = "") {
            try {
                string path = FileAt(name);
                if (!File.Exists(path)) return fallback;
                return File.ReadAllText(path, Encoding.UTF8).Trim();
            } catch {
                return fallback;
            }
        }

        public static int Number(string key, int def, int min, int max) {
            int v;
            return int.TryParse(Read(key), out v) && v >= min && v <= max ? v : def;
        }

        public static bool Flag(string key, bool def) {
            string v = Read(key);
            if (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return def;
        }

        public static string Size(long n, bool signed = false) {
            double a = Math.Abs(n) / (double)MB;
            string sign = n < 0 ? "−" : (signed && n > 0 ? "+" : "");
            if (a >= 1024.0) {
                return sign + (a / 1024.0).ToString("0.00") + " GB";
            }
            return sign + a.ToString("0.#") + " MB";
        }
    }
}
