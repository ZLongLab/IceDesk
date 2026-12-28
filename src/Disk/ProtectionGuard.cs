using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Ice {
    public enum ProtectionStatus {
        FirstUse,
        ValidEmpty,
        Valid,
        UnexpectedMissing,
        FileLocked,
        NoPermission,
        CorruptFormat,
        IoError
    }

    public enum ProtectionSaveOutcome {
        Saved,
        AlreadyPresent,
        NotFoundInList,
        InvalidPath,
        BlockedByReadError,
        VersionConflict,
        SaveFailed
    }

    public sealed class ProtectionSnapshot {
        public ProtectionStatus Status;
        public string ErrorDetail;
        public string[] CustomRoots;
        public FileVersionStamp Version;
        public bool HasValidCache;
        public string DataDir;

        public bool IsHealthy {
            get {
                return Status == ProtectionStatus.FirstUse
                    || Status == ProtectionStatus.ValidEmpty
                    || Status == ProtectionStatus.Valid;
            }
        }

        public bool CanCleanup { get { return IsHealthy; } }
        public bool CanModify { get { return IsHealthy; } }
    }

    public sealed class ProtectionSaveResult {
        public ProtectionSaveOutcome Outcome;
        public string Message;
        public ProtectionSnapshot Snapshot;
    }

    public struct FileIdentity {
        public bool Valid;
        public uint VolumeSerialNumber;
        public ulong FileIndex;
        public long Length;
        public long LastWriteUtcTicks;
        public uint NumberOfLinks;
        public uint Attributes;

        public bool IsSamePhysicalFile(FileIdentity other) {
            return Valid && other.Valid
                && VolumeSerialNumber == other.VolumeSerialNumber
                && FileIndex == other.FileIndex;
        }

        public bool MatchesExact(FileIdentity other) {
            return Valid && other.Valid
                && VolumeSerialNumber == other.VolumeSerialNumber
                && FileIndex == other.FileIndex
                && Length == other.Length
                && LastWriteUtcTicks == other.LastWriteUtcTicks;
        }
    }

    public sealed class DuplicateVerifyResult {
        public bool IsVerified;
        public RecycleOutcome FailureReason;
        public string Message;
        public FileIdentity TargetIdentity;
        public FileIdentity BackupIdentity;
        public string TargetHash;
        public string BackupHash;
    }

    public static class Guard {
        private const string ProtectedFileName = "protected.txt";
        private const string ProtectedMetaName = "protected.meta";
        private const string ProtectedBackupName = "protected.txt.bak";

        private static readonly object SyncLock = new object();

        private static readonly Regex BuiltinKeywordRegex = new Regex(
            @"实验|科研|研究|虚拟机|资料|论文|毕设|课设|课程设计|项目|作业|备份|VirtualBox|VMware|backups?|research|[\\](?:VMs?|labs?|Program Files(?: \(x86\))?|WindowsApps|AppData|Windows|ProgramData|System Volume Information|\$Recycle\.Bin|\.git|\.venv|\.codex)(?:\\|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string[] Defaults = new string[] {
            @"D:\VirtualBox",
            @"D:\VMs",
            @"D:\Apps",
            @"D:\Backups",
            @"C:\Windows",
            @"C:\ProgramData",
            Local.Home + @"\VirtualBox VMs",
            Local.Home + @"\.codex",
            Local.Home + @"\OneDrive"
        };

        private static string _cachedDataDir;
        private static string[] _lastValidCustom = new string[0];
        private static FileVersionStamp _lastValidVersion;
        private static bool _hasValidCache;
        private static bool _hadFilePreviously;
        private static ProtectionSnapshot _lastState;
        internal static string TestBypassBuiltinPrefix = null;

        public static void InvalidateCache() {
            lock (SyncLock) {
                _cachedDataDir = null;
                _lastValidCustom = new string[0];
                _lastValidVersion = new FileVersionStamp { Exists = false };
                _hasValidCache = false;
                _hadFilePreviously = false;
                _lastState = null;
            }
        }

        public static ProtectionSnapshot CurrentState {
            get {
                lock (SyncLock) {
                    if (_lastState == null || !string.Equals(_cachedDataDir, Local.Data, StringComparison.OrdinalIgnoreCase)) {
                        return Reload();
                    }
                    return _lastState;
                }
            }
        }

        public static bool CanCleanup {
            get { return Reload().CanCleanup; }
        }

        public static ProtectionSnapshot Reload() {
            lock (SyncLock) {
                if (!string.Equals(_cachedDataDir, Local.Data, StringComparison.OrdinalIgnoreCase)) {
                    _cachedDataDir = Local.Data;
                    _lastValidCustom = new string[0];
                    _lastValidVersion = new FileVersionStamp { Exists = false };
                    _hasValidCache = false;
                    _hadFilePreviously = false;
                    _lastState = null;
                }

                string filePath = Local.FileAt(ProtectedFileName);
                string metaPath = Local.FileAt(ProtectedMetaName);
                string bakPath = Local.FileAt(ProtectedBackupName);

                string content;
                FileReadStatus readStatus;
                string err;
                FileVersionStamp ver;

                if (!Local.TryReadTextStrict(filePath, out content, out readStatus, out err, out ver)) {
                    if (readStatus == FileReadStatus.NotFound) {
                        bool expectedToExist = _hadFilePreviously || File.Exists(metaPath) || File.Exists(bakPath);
                        if (expectedToExist) {
                            _lastState = BuildState(
                                ProtectionStatus.UnexpectedMissing,
                                "自定义保护名单文件意外缺失，已保留上次有效保护并暂停清理。",
                                _lastValidCustom,
                                _lastValidVersion,
                                _hasValidCache);
                            Local.Log("[WARN] protected.txt unexpected missing in " + Local.Data);
                            return _lastState;
                        }

                        _lastValidCustom = new string[0];
                        _lastValidVersion = new FileVersionStamp { Exists = false };
                        _hasValidCache = true;
                        _lastState = BuildState(
                            ProtectionStatus.FirstUse,
                            "",
                            _lastValidCustom,
                            _lastValidVersion,
                            true);
                        return _lastState;
                    }

                    ProtectionStatus failStatus = MapReadStatus(readStatus);
                    _lastState = BuildState(
                        failStatus,
                        DescribeReadError(failStatus, err),
                        _lastValidCustom,
                        _lastValidVersion,
                        _hasValidCache);
                    Local.Log("[WARN] protected.txt read failed (" + failStatus + "): " + err);
                    return _lastState;
                }

                string[] parsed;
                string parseError;
                if (!TryParseProtectedContent(content, out parsed, out parseError)) {
                    _lastState = BuildState(
                        ProtectionStatus.CorruptFormat,
                        "保护名单格式损坏：" + parseError + "。已保留上次有效保护并暂停清理。",
                        _lastValidCustom,
                        _lastValidVersion,
                        _hasValidCache);
                    Local.Log("[WARN] protected.txt format corrupt: " + parseError);
                    return _lastState;
                }

                _lastValidCustom = parsed;
                _lastValidVersion = ver;
                _hasValidCache = true;
                _hadFilePreviously = true;
                _lastState = BuildState(
                    parsed.Length == 0 ? ProtectionStatus.ValidEmpty : ProtectionStatus.Valid,
                    "",
                    _lastValidCustom,
                    _lastValidVersion,
                    true);
                return _lastState;
            }
        }

        private static ProtectionSnapshot BuildState(
            ProtectionStatus status,
            string errorDetail,
            string[] customRoots,
            FileVersionStamp version,
            bool hasValidCache) {

            string[] copy = new string[customRoots.Length];
            Array.Copy(customRoots, copy, customRoots.Length);
            return new ProtectionSnapshot {
                Status = status,
                ErrorDetail = errorDetail ?? "",
                CustomRoots = copy,
                Version = version,
                HasValidCache = hasValidCache,
                DataDir = Local.Data
            };
        }

        private static ProtectionStatus MapReadStatus(FileReadStatus s) {
            switch (s) {
                case FileReadStatus.FileLocked: return ProtectionStatus.FileLocked;
                case FileReadStatus.NoPermission: return ProtectionStatus.NoPermission;
                case FileReadStatus.CorruptFormat: return ProtectionStatus.CorruptFormat;
                default: return ProtectionStatus.IoError;
            }
        }

        private static string DescribeReadError(ProtectionStatus s, string rawErr) {
            switch (s) {
                case ProtectionStatus.FileLocked:
                    return "保护名单文件正被其他程序占用，已暂停清理与保存。请关闭占用程序后重试。";
                case ProtectionStatus.NoPermission:
                    return "无权限读取保护名单文件，已暂停清理与保存。请检查文件权限后重试。";
                case ProtectionStatus.CorruptFormat:
                    return "保护名单文件编码或格式损坏，已暂停清理与保存。请修复后重试。";
                case ProtectionStatus.UnexpectedMissing:
                    return "保护名单文件意外缺失，已暂停清理与保存。";
                default:
                    return "保护名单读取失败（" + rawErr + "），已暂停清理与保存。";
            }
        }

        private static bool TryParseProtectedContent(string content, out string[] entries, out string error) {
            entries = null;
            error = "";
            if (content == null) {
                entries = new string[0];
                return true;
            }

            for (int i = 0; i < content.Length; i++) {
                char c = content[i];
                if (c == '\0' || (c < 32 && c != '\r' && c != '\n' && c != '\t')) {
                    error = "包含非法控制字符";
                    return false;
                }
            }

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = content.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

                string norm;
                if (!PathUtil.TryNormalizePath(line, out norm)) {
                    error = "第 " + (i + 1) + " 行不是有效绝对路径";
                    return false;
                }
                if (seen.Add(norm)) list.Add(norm);
            }

            entries = list.ToArray();
            return true;
        }

        public static string[] Roots() {
            ProtectionSnapshot snap = Reload();
            return RootsFrom(snap);
        }

        public static string[] RootsFrom(ProtectionSnapshot snap) {
            var result = new List<string>(Defaults.Length + (snap != null ? snap.CustomRoots.Length : 0));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Defaults.Length; i++) {
                string norm;
                if (PathUtil.TryNormalizePath(Defaults[i], out norm) && seen.Add(norm)) {
                    result.Add(norm);
                }
            }
            if (snap != null && snap.CustomRoots != null) {
                for (int i = 0; i < snap.CustomRoots.Length; i++) {
                    string norm;
                    if (PathUtil.TryNormalizePath(snap.CustomRoots[i], out norm) && seen.Add(norm)) {
                        result.Add(norm);
                    }
                }
            }
            return result.ToArray();
        }

        public static bool Locked(string p) {
            ProtectionSnapshot snap = Reload();
            return IsPathLocked(p, snap);
        }

        public static bool IsPathLocked(string p, ProtectionSnapshot snap) {
            string norm;
            if (!PathUtil.TryNormalizePath(p, out norm)) return true;

            bool bypassBuiltin = !string.IsNullOrEmpty(TestBypassBuiltinPrefix)
                && PathUtil.IsSameOrUnder(norm, TestBypassBuiltinPrefix);

            if (!bypassBuiltin) {
                if (BuiltinKeywordRegex.IsMatch(norm)) return true;

                for (int i = 0; i < Defaults.Length; i++) {
                    if (PathUtil.IsSameOrUnder(norm, Defaults[i])) return true;
                }
            }

            if (snap != null && snap.CustomRoots != null) {
                for (int i = 0; i < snap.CustomRoots.Length; i++) {
                    if (PathUtil.IsSameOrUnder(norm, snap.CustomRoots[i])) return true;
                }
            }

            // Fail-closed if protection list could never be loaded validly at all.
            if (snap == null || (!snap.IsHealthy && !snap.HasValidCache)) {
                return true;
            }

            return false;
        }

        public static ProtectionSaveResult AddCustomRoot(string folderPath, FileVersionStamp expectedVersion) {
            string norm;
            if (!PathUtil.TryNormalizePath(folderPath, out norm)) {
                return new ProtectionSaveResult {
                    Outcome = ProtectionSaveOutcome.InvalidPath,
                    Message = "所选路径格式无效。",
                    Snapshot = CurrentState
                };
            }

            lock (SyncLock) {
                ProtectionSnapshot fresh = Reload();
                if (!fresh.CanModify) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.BlockedByReadError,
                        Message = fresh.ErrorDetail,
                        Snapshot = fresh
                    };
                }
                if (!fresh.Version.SameAs(expectedVersion)) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.VersionConflict,
                        Message = "保护名单已被其他操作修改，请刷新后再添加，已取消覆盖保存。",
                        Snapshot = fresh
                    };
                }
                if (fresh.CustomRoots.Any(x => string.Equals(x, norm, StringComparison.OrdinalIgnoreCase))) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.AlreadyPresent,
                        Message = "该目录已在自定义保护名单中。",
                        Snapshot = fresh
                    };
                }

                var updated = new List<string>(fresh.CustomRoots);
                updated.Add(norm);
                return PersistCustomListLocked(updated.ToArray());
            }
        }

        public static ProtectionSaveResult RemoveCustomRoot(string folderPath, FileVersionStamp expectedVersion) {
            string norm;
            if (!PathUtil.TryNormalizePath(folderPath, out norm)) {
                return new ProtectionSaveResult {
                    Outcome = ProtectionSaveOutcome.InvalidPath,
                    Message = "路径格式无效。",
                    Snapshot = CurrentState
                };
            }

            lock (SyncLock) {
                ProtectionSnapshot fresh = Reload();
                if (!fresh.CanModify) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.BlockedByReadError,
                        Message = fresh.ErrorDetail,
                        Snapshot = fresh
                    };
                }
                if (!fresh.Version.SameAs(expectedVersion)) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.VersionConflict,
                        Message = "保护名单已被其他操作修改，请刷新后再移除，已取消覆盖保存。",
                        Snapshot = fresh
                    };
                }

                var updated = fresh.CustomRoots
                    .Where(x => !string.Equals(x, norm, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (updated.Length == fresh.CustomRoots.Length) {
                    return new ProtectionSaveResult {
                        Outcome = ProtectionSaveOutcome.NotFoundInList,
                        Message = "保护名单中未找到该目录。",
                        Snapshot = fresh
                    };
                }

                return PersistCustomListLocked(updated);
            }
        }

        private static ProtectionSaveResult PersistCustomListLocked(string[] entries) {
            try {
                Directory.CreateDirectory(Local.Data);
                string filePath = Local.FileAt(ProtectedFileName);
                string bakPath = Local.FileAt(ProtectedBackupName);
                if (File.Exists(filePath)) {
                    File.Copy(filePath, bakPath, true);
                }

                string body = string.Join("\r\n", entries);
                if (body.Length > 0) body += "\r\n";
                Local.Save(ProtectedFileName, body);

                ProtectionSnapshot after = Reload();
                if (after.IsHealthy) {
                    string meta = "initialized=1\r\ncount=" + after.CustomRoots.Length
                        + "\r\nsha256=" + (after.Version.Sha256 ?? "")
                        + "\r\nupdatedUtc=" + DateTime.UtcNow.Ticks + "\r\n";
                    Local.Save(ProtectedMetaName, meta);
                }

                return new ProtectionSaveResult {
                    Outcome = ProtectionSaveOutcome.Saved,
                    Message = "保护名单已保存。",
                    Snapshot = after
                };
            } catch (Exception ex) {
                Local.LogError("PersistCustomListLocked", ex);
                return new ProtectionSaveResult {
                    Outcome = ProtectionSaveOutcome.SaveFailed,
                    Message = "保存保护名单失败：" + ex.Message,
                    Snapshot = Reload()
                };
            }
        }

        // ---- File Attributes, File Identity, Hard Links & Digest ----

        private const uint AttrReparse = 0x00000400;
        private const uint AttrSystem = 0x00000004;
        private const uint AttrOffline = 0x00001000;
        private const uint AttrRecallOnOpen = 0x00040000;
        private const uint AttrRecallOnDataAccess = 0x00400000;
        private const uint UnsafeAttrMask = AttrReparse | AttrSystem | AttrOffline | AttrRecallOnOpen | AttrRecallOnDataAccess;

        private const uint FILE_READ_ATTRIBUTES = 0x0080;
        private const uint FILE_SHARE_ALL = 0x00000007;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
            public long ToTicks() {
                long fileTime = ((long)dwHighDateTime << 32) | dwLowDateTime;
                return DateTime.FromFileTimeUtc(fileTime).Ticks;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string lpFileName);

        public static bool Plain(string path) {
            string norm;
            if (!PathUtil.TryNormalizePath(path, out norm)) return false;
            if (!File.Exists(norm)) return false;

            for (string s = norm; s != null && s.Length > 3; s = PathUtil.ParentDirectory(s)) {
                uint attrs = GetFileAttributesW(@"\\?\" + s);
                if (attrs == 0xFFFFFFFF) return false;
                if ((attrs & UnsafeAttrMask) != 0) return false;
            }
            return true;
        }

        public static bool TryGetIdentity(string path, out FileIdentity id) {
            id = new FileIdentity { Valid = false };
            string norm;
            if (!PathUtil.TryNormalizePath(path, out norm)) return false;

            using (SafeFileHandle h = CreateFileW(
                @"\\?\" + norm,
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero)) {

                if (h == null || h.IsInvalid) return false;
                return TryReadHandleIdentity(h, out id);
            }
        }

        private static bool TryReadHandleIdentity(SafeFileHandle handle, out FileIdentity id) {
            id = new FileIdentity { Valid = false };
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info)) return false;

            long size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            id = new FileIdentity {
                Valid = true,
                VolumeSerialNumber = info.VolumeSerialNumber,
                FileIndex = index,
                Length = size,
                LastWriteUtcTicks = info.LastWriteTime.ToTicks(),
                NumberOfLinks = info.NumberOfLinks,
                Attributes = info.FileAttributes
            };
            return true;
        }

        public static bool TryComputeDigestAndIdentity(string path, out string sha256, out FileIdentity id) {
            sha256 = "";
            id = new FileIdentity { Valid = false };
            string norm;
            if (!PathUtil.TryNormalizePath(path, out norm)) return false;

            using (var fs = new FileStream(norm, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan)) {
                FileIdentity before;
                if (!TryReadHandleIdentity(fs.SafeFileHandle, out before)) return false;
                if ((before.Attributes & UnsafeAttrMask) != 0) return false;

                using (var sha = SHA256.Create()) {
                    byte[] hash = sha.ComputeHash(fs);
                    FileIdentity after;
                    if (!TryReadHandleIdentity(fs.SafeFileHandle, out after) || !before.MatchesExact(after)) {
                        return false;
                    }
                    sha256 = BitConverter.ToString(hash).Replace("-", "");
                    id = after;
                    return true;
                }
            }
        }

        public static string Digest(string p) {
            string sha;
            FileIdentity id;
            if (!TryComputeDigestAndIdentity(p, out sha, out id)) {
                throw new IOException("无法读取文件或其内容在校验期间发生了变化: " + p);
            }
            return sha;
        }

        public static DuplicateVerifyResult VerifyDuplicate(Candidate a, Candidate b) {
            ProtectionSnapshot snap = Reload();
            if (!snap.CanCleanup) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.ProtectionUnavailable,
                    Message = snap.ErrorDetail
                };
            }

            if (a == null || b == null || a.Kind != "重复文件" || string.IsNullOrEmpty(a.Hash) || a.Hash.Length != 64) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.Failed,
                    Message = "重复文件记录无效。"
                };
            }

            if (!string.Equals(a.Hash, b.Hash, StringComparison.OrdinalIgnoreCase)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.IdentityChanged,
                    Message = "两份文件校验值不一致，已中止操作。"
                };
            }

            string normA, normB;
            if (!PathUtil.TryNormalizePath(a.FileName, out normA) || !PathUtil.TryNormalizePath(b.FileName, out normB)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.Failed,
                    Message = "文件路径无效。"
                };
            }

            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.HardLinkConflict,
                    Message = "待处理文件与保留副本指向同一路径，已中止操作。"
                };
            }

            if (IsPathLocked(normA, snap)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.Protected,
                    Message = "目标文件位于受保护路径中，禁止清理。"
                };
            }

            if (!Plain(normA)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.IdentityChanged,
                    Message = "目标文件已消失或变为链接/系统/离线文件，已中止操作。"
                };
            }

            if (!Plain(normB)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.BackupChanged,
                    Message = "保留副本已消失或变为链接/系统/离线文件，已中止操作。"
                };
            }

            string hashA, hashB;
            FileIdentity idA, idB;
            try {
                if (!TryComputeDigestAndIdentity(normA, out hashA, out idA)) {
                    return new DuplicateVerifyResult {
                        IsVerified = false,
                        FailureReason = RecycleOutcome.IdentityChanged,
                        Message = "目标文件在校验期间发生变化，已中止操作。"
                    };
                }
            } catch (Exception ex) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.IdentityChanged,
                    Message = "无法校验目标文件：" + ex.Message
                };
            }

            try {
                if (!TryComputeDigestAndIdentity(normB, out hashB, out idB)) {
                    return new DuplicateVerifyResult {
                        IsVerified = false,
                        FailureReason = RecycleOutcome.BackupChanged,
                        Message = "保留副本在校验期间发生变化，已中止操作。"
                    };
                }
            } catch (Exception ex) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.BackupChanged,
                    Message = "无法校验保留副本：" + ex.Message
                };
            }

            if (idA.IsSamePhysicalFile(idB)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.HardLinkConflict,
                    Message = "两份路径为同一物理文件的硬链接，并非独立副本，已中止操作。",
                    TargetIdentity = idA,
                    BackupIdentity = idB
                };
            }

            if (idA.Length != a.Bytes || !string.Equals(hashA, a.Hash, StringComparison.OrdinalIgnoreCase)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.IdentityChanged,
                    Message = "目标文件内容或大小与扫描记录不一致，已中止操作。",
                    TargetIdentity = idA,
                    BackupIdentity = idB
                };
            }

            if (idB.Length != a.Bytes || !string.Equals(hashB, a.Hash, StringComparison.OrdinalIgnoreCase)) {
                return new DuplicateVerifyResult {
                    IsVerified = false,
                    FailureReason = RecycleOutcome.BackupChanged,
                    Message = "保留副本内容或大小已改变，已中止操作。",
                    TargetIdentity = idA,
                    BackupIdentity = idB
                };
            }

            return new DuplicateVerifyResult {
                IsVerified = true,
                FailureReason = RecycleOutcome.Success,
                Message = "校验通过",
                TargetIdentity = idA,
                BackupIdentity = idB,
                TargetHash = hashA,
                BackupHash = hashB
            };
        }

        public static bool ConfirmDuplicate(Candidate a, Candidate b) {
            return VerifyDuplicate(a, b).IsVerified;
        }
    }

    public sealed class DuplicateCoordinator {
        private readonly object _lock = new object();
        private readonly HashSet<string> _busyGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsGroupBusy(string hash) {
            if (string.IsNullOrEmpty(hash)) return false;
            lock (_lock) {
                return _busyGroups.Contains(hash);
            }
        }

        public bool TryAcquireGroup(string hash) {
            if (string.IsNullOrEmpty(hash)) return false;
            lock (_lock) {
                return _busyGroups.Add(hash);
            }
        }

        public void ReleaseGroup(string hash) {
            if (string.IsNullOrEmpty(hash)) return;
            lock (_lock) {
                _busyGroups.Remove(hash);
            }
        }

        public RecycleResult ExecuteVerifiedRecycle(
            Candidate target,
            Candidate backup,
            IRecycleService recycler,
            Func<bool> userConfirm,
            Action afterVerifyHook = null) {

            string targetPath = target != null ? target.FileName : "";
            string backupPath = backup != null ? backup.FileName : "";

            if (target == null || backup == null || string.IsNullOrEmpty(target.Hash)) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.Failed,
                    Message = "重复文件参数不完整。",
                    TargetPath = targetPath,
                    BackupPath = backupPath
                };
            }

            if (!TryAcquireGroup(target.Hash)) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.GroupBusy,
                    Message = "同一重复文件组正在核对处理中，请稍候。",
                    TargetPath = targetPath,
                    BackupPath = backupPath
                };
            }

            try {
                ProtectionSnapshot preSnap = Guard.Reload();
                if (!preSnap.CanCleanup) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.ProtectionUnavailable,
                        Message = preSnap.ErrorDetail,
                        TargetPath = targetPath,
                        BackupPath = backupPath
                    };
                }

                if (Guard.IsPathLocked(targetPath, preSnap)) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.Protected,
                        Message = "目标文件受保护，禁止移入回收站。",
                        TargetPath = targetPath,
                        BackupPath = backupPath
                    };
                }

                if (userConfirm != null && !userConfirm()) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.Cancelled,
                        Message = "用户已取消操作。",
                        TargetPath = targetPath,
                        BackupPath = backupPath
                    };
                }

                DuplicateVerifyResult verified = Guard.VerifyDuplicate(target, backup);
                if (!verified.IsVerified) {
                    return new RecycleResult {
                        Outcome = verified.FailureReason,
                        Message = verified.Message,
                        TargetPath = targetPath,
                        BackupPath = backupPath
                    };
                }

                if (afterVerifyHook != null) {
                    afterVerifyHook();
                }

                RecycleOutcome preCheckFailure = RecycleOutcome.Success;
                string preCheckMessage = "";

                Func<bool> preDeleteValidator = delegate {
                    ProtectionSnapshot nowSnap = Guard.Reload();
                    if (!nowSnap.CanCleanup) {
                        preCheckFailure = RecycleOutcome.ProtectionUnavailable;
                        preCheckMessage = nowSnap.ErrorDetail;
                        return false;
                    }
                    if (Guard.IsPathLocked(targetPath, nowSnap)) {
                        preCheckFailure = RecycleOutcome.Protected;
                        preCheckMessage = "保护配置已更新，目标文件现受保护，已中止移入回收站。";
                        return false;
                    }
                    if (!Guard.Plain(targetPath)) {
                        preCheckFailure = RecycleOutcome.IdentityChanged;
                        preCheckMessage = "目标文件在删除前发生属性变化或消失，已中止。";
                        return false;
                    }
                    if (!Guard.Plain(backupPath)) {
                        preCheckFailure = RecycleOutcome.BackupChanged;
                        preCheckMessage = "保留副本在删除前消失或发生属性变化，已中止。";
                        return false;
                    }

                    FileIdentity nowTarget, nowBackup;
                    if (!Guard.TryGetIdentity(targetPath, out nowTarget) || !nowTarget.MatchesExact(verified.TargetIdentity)) {
                        preCheckFailure = RecycleOutcome.IdentityChanged;
                        preCheckMessage = "校验后目标文件被替换或修改，已中止移入回收站。";
                        return false;
                    }
                    if (!Guard.TryGetIdentity(backupPath, out nowBackup) || !nowBackup.MatchesExact(verified.BackupIdentity)) {
                        preCheckFailure = RecycleOutcome.BackupChanged;
                        preCheckMessage = "校验后保留副本被替换或修改，已中止移入回收站。";
                        return false;
                    }
                    if (nowTarget.IsSamePhysicalFile(nowBackup)) {
                        preCheckFailure = RecycleOutcome.HardLinkConflict;
                        preCheckMessage = "目标文件与保留副本指向同一物理文件（硬链接），已中止。";
                        return false;
                    }
                    return true;
                };

                RecycleResult res = recycler.SendToRecycleBin(targetPath, preDeleteValidator);
                if (!res.Succeeded && preCheckFailure != RecycleOutcome.Success) {
                    res.Outcome = preCheckFailure;
                    res.Message = preCheckMessage;
                }
                res.TargetPath = targetPath;
                res.BackupPath = backupPath;
                return res;
            } finally {
                ReleaseGroup(target.Hash);
            }
        }
    }

    /// <summary>
    /// Windows Shell IFileOperation implementation strictly enforcing Recycle Bin only.
    /// Never falls back to permanent deletion: PreDeleteItem aborts with E_ABORT if TSF_DELETE_RECYCLE_IF_POSSIBLE is absent.
    /// </summary>
    public sealed class WindowsRecycleService : IRecycleService {
        public static readonly WindowsRecycleService Instance = new WindowsRecycleService();

        private static readonly Guid CLSID_FileOperation = new Guid("3AD05575-8857-4850-9277-11B85BDB8E09");
        private static readonly Guid IID_IShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");

        private const uint FOF_SILENT = 0x0004;
        private const uint FOF_NOCONFIRMATION = 0x0010;
        private const uint FOF_ALLOWUNDO = 0x0040;
        private const uint FOF_NOERRORUI = 0x0400;
        private const uint FOFX_RECYCLEONDELETE = 0x00080000;
        private const uint FOFX_EARLYFAILURE = 0x00100000;
        private const uint FOFX_ADDUNDORECORD = 0x20000000;

        private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x0080;
        private const int E_ABORT = unchecked((int)0x80004004);

        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport]
        [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem {
            [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport]
        [Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperationProgressSink {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(uint hrResult);
            [PreserveSig] int PreRenameItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostRenameItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrRename, [MarshalAs(UnmanagedType.Interface)] IShellItem psiNewlyCreated);
            [PreserveSig] int PreMoveItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostMoveItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrMove, [MarshalAs(UnmanagedType.Interface)] IShellItem psiNewlyCreated);
            [PreserveSig] int PreCopyItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostCopyItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrCopy, [MarshalAs(UnmanagedType.Interface)] IShellItem psiNewlyCreated);
            [PreserveSig] int PreDeleteItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem);
            [PreserveSig] int PostDeleteItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, int hrDelete, [MarshalAs(UnmanagedType.Interface)] IShellItem psiNewlyCreated);
            [PreserveSig] int PreNewItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostNewItem(uint dwFlags, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, uint dwFileAttributes, int hrNew, [MarshalAs(UnmanagedType.Interface)] IShellItem psiNewItem);
            [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComImport]
        [Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation {
            [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfops, out uint pdwCookie);
            [PreserveSig] int Unadvise(uint dwCookie);
            [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
            [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
            [PreserveSig] int SetProgressDialog([MarshalAs(UnmanagedType.Interface)] object popd);
            [PreserveSig] int SetProperties([MarshalAs(UnmanagedType.Interface)] object pproparray);
            [PreserveSig] int SetOwnerWindow(IntPtr hwndParent);
            [PreserveSig] int ApplyPropertiesToItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem);
            [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.Interface)] object punkItems);
            [PreserveSig] int RenameItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfopsItem);
            [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.Interface)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int MoveItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfopsItem);
            [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.Interface)] object punkItems, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder);
            [PreserveSig] int CopyItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfopsItem);
            [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.Interface)] object punkItems, [MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder);
            [PreserveSig] int DeleteItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem, [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfopsItem);
            [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.Interface)] object punkItems);
            [PreserveSig] int NewItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfopsItem);
            [PreserveSig] int PerformOperations();
            [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
        }

        private sealed class RecycleGuardSink : IFileOperationProgressSink {
            private readonly Func<bool> _validator;
            public bool BlockedPermanentDelete;
            public bool BlockedByValidator;
            public bool RecycledConfirmed;
            public int DeleteHr;

            public RecycleGuardSink(Func<bool> validator) {
                _validator = validator;
            }

            public int StartOperations() { return 0; }
            public int FinishOperations(uint hrResult) { return 0; }
            public int PreRenameItem(uint dwFlags, IShellItem psiItem, string pszNewName) { return 0; }
            public int PostRenameItem(uint dwFlags, IShellItem psiItem, string pszNewName, int hrRename, IShellItem psiNewlyCreated) { return 0; }
            public int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName) { return 0; }
            public int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName, int hrMove, IShellItem psiNewlyCreated) { return 0; }
            public int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName) { return 0; }
            public int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName, int hrCopy, IShellItem psiNewlyCreated) { return 0; }

            public int PreDeleteItem(uint dwFlags, IShellItem psiItem) {
                if ((dwFlags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0) {
                    BlockedPermanentDelete = true;
                    return E_ABORT;
                }
                if (_validator != null && !_validator()) {
                    BlockedByValidator = true;
                    return E_ABORT;
                }
                return 0;
            }

            public int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem psiNewlyCreated) {
                DeleteHr = hrDelete;
                RecycledConfirmed = hrDelete == 0 && psiNewlyCreated != null;
                if (psiNewlyCreated != null) {
                    try { Marshal.ReleaseComObject(psiNewlyCreated); } catch { }
                }
                return 0;
            }

            public int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, string pszNewName) { return 0; }
            public int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, string pszNewName, string pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem psiNewItem) { return 0; }
            public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) { return 0; }
            public int ResetTimer() { return 0; }
            public int PauseTimer() { return 0; }
            public int ResumeTimer() { return 0; }
        }

        public static bool IsRecycleBinAvailable(string path) {
            string norm;
            if (!PathUtil.TryNormalizePath(path, out norm)) return false;
            string root = Path.GetPathRoot(norm);
            if (string.IsNullOrEmpty(root) || root.Length < 3 || root[1] != ':') return false;
            try {
                var di = new DriveInfo(root);
                if (!di.IsReady || di.DriveType != DriveType.Fixed) return false;
                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
                return SHQueryRecycleBinW(root, ref info) == 0;
            } catch {
                return false;
            }
        }

        public RecycleResult SendToRecycleBin(string path, Func<bool> preDeleteValidator) {
            string norm;
            if (!PathUtil.TryNormalizePath(path, out norm)) {
                return new RecycleResult { Outcome = RecycleOutcome.Failed, Message = "无效路径。" };
            }

            if (!IsRecycleBinAvailable(norm)) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.RecycleBinUnavailable,
                    Message = "目标卷回收站不可用，已中止操作（严禁永久删除）。"
                };
            }

            if (preDeleteValidator != null && !preDeleteValidator()) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.IdentityChanged,
                    Message = "删除前复核未通过，文件未改动。"
                };
            }

            IFileOperation op = null;
            IShellItem item = null;
            try {
                Type t = Type.GetTypeFromCLSID(CLSID_FileOperation);
                op = (IFileOperation)Activator.CreateInstance(t);

                uint flags = FOF_ALLOWUNDO
                    | FOFX_RECYCLEONDELETE
                    | FOFX_ADDUNDORECORD
                    | FOFX_EARLYFAILURE
                    | FOF_NOCONFIRMATION
                    | FOF_NOERRORUI
                    | FOF_SILENT;
                int hr = op.SetOperationFlags(flags);
                if (hr != 0) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.RecycleBinUnavailable,
                        Message = "初始化回收站操作失败 (0x" + hr.ToString("X8") + ")，文件未改动。"
                    };
                }

                Guid iid = IID_IShellItem;
                hr = SHCreateItemFromParsingName(norm, IntPtr.Zero, ref iid, out item);
                if (hr != 0 || item == null) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.Failed,
                        Message = "无法定位文件对象 (0x" + hr.ToString("X8") + ")。"
                    };
                }

                var sink = new RecycleGuardSink(preDeleteValidator);
                hr = op.DeleteItem(item, sink);
                if (hr != 0) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.Failed,
                        Message = "排队回收站操作失败 (0x" + hr.ToString("X8") + ")。"
                    };
                }

                int perfHr = op.PerformOperations();
                bool aborted;
                op.GetAnyOperationsAborted(out aborted);

                if (sink.BlockedPermanentDelete) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.RecycleBinUnavailable,
                        Message = "系统试图永久删除而非移入回收站，已强制拦截并保留文件。"
                    };
                }
                if (sink.BlockedByValidator) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.IdentityChanged,
                        Message = "删除前复核检测到状态变化，已拦截并保留文件。"
                    };
                }
                if (perfHr != 0 || aborted || sink.DeleteHr != 0) {
                    bool recycleErr = perfHr == unchecked((int)0x80270022)
                        || perfHr == unchecked((int)0x80270023)
                        || sink.DeleteHr == unchecked((int)0x80270022)
                        || sink.DeleteHr == unchecked((int)0x80270023);
                    return new RecycleResult {
                        Outcome = recycleErr ? RecycleOutcome.RecycleBinUnavailable : RecycleOutcome.Failed,
                        Message = recycleErr
                            ? "回收站不可用或文件超过回收站容量限制，已停止操作（未永久删除）。"
                            : "移入回收站未完成 (0x" + (sink.DeleteHr != 0 ? sink.DeleteHr : perfHr).ToString("X8") + ")。"
                    };
                }

                if (File.Exists(norm)) {
                    return new RecycleResult {
                        Outcome = RecycleOutcome.Failed,
                        Message = "操作结束但目标文件仍存在，请检查占用情况。"
                    };
                }

                Local.Log("Recycled duplicate file: " + norm);
                return new RecycleResult {
                    Outcome = RecycleOutcome.Success,
                    Message = "已安全移入回收站。"
                };
            } catch (Exception ex) {
                Local.LogError("WindowsRecycleService " + norm, ex);
                return new RecycleResult {
                    Outcome = RecycleOutcome.Failed,
                    Message = "移入回收站失败：" + ex.Message
                };
            } finally {
                if (item != null) { try { Marshal.ReleaseComObject(item); } catch { } }
                if (op != null) { try { Marshal.ReleaseComObject(op); } catch { } }
            }
        }
    }
}
