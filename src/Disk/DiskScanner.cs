using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace Ice {
    public sealed class Scan {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Entry {
            public uint attr, ct1, ct2, at1, at2, wt1, wt2, hi, lo, r1, r2;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string alt;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string pattern, int level, out Entry e, int search, IntPtr filter, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr h, out Entry e);

        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr h);

        private static readonly HashSet<string> CacheDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "cache", "code cache", "cache_data", "caches", "gpucache", "shadercache", "d3dscache",
            "temp", "tmp", ".cache", "pip-cache", "npm-cache", "media cache", "downloadcache",
            "cachefiles", "cache_storage", "cache-storage", "cachestorage"
        };

        private static readonly HashSet<string> ArchiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".exe", ".msi", ".msix", ".appx", ".msixbundle",
            ".zip", ".rar", ".7z", ".iso", ".tar", ".gz", ".xz", ".bz2", ".cab", ".apk", ".whl"
        };

        private static readonly HashSet<string> InstallerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".exe", ".msi", ".msix", ".appx", ".msixbundle"
        };

        private static readonly Regex ExeInstallerPathHint = new Regex(
            @"setup|install|下载|安装|download|[\\]temp[\\]|[\\]桌面[\\]|desktop|portable",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true);

        public Snapshot S = new Snapshot();
        public volatile bool Cancel;
        public volatile bool Paused;
        public volatile string Status = "";
        public List<Candidate> Packs = new List<Candidate>();

        public int MinFilesForCompleteScan = 1000;
        public long HashBudgetBytes = 4096L * Local.MB;
        public bool ThrottleOnBattery = true;
        public IPowerStatusProvider PowerProvider = RealPowerStatusProvider.Instance;

        public void Pause() {
            Paused = true;
            _pauseGate.Reset();
            Status = (string.IsNullOrEmpty(S.Drive) ? "" : S.Prefix + " 盘 · ") + "已暂停";
        }

        public void Resume() {
            Paused = false;
            _pauseGate.Set();
        }

        public void RequestCancel() {
            Cancel = true;
            Paused = false;
            _pauseGate.Set();
        }

        private void CheckControl() {
            if (Cancel) throw new OperationCanceledException();
            while (Paused && !Cancel) {
                _pauseGate.Wait(100);
            }
            if (Cancel) throw new OperationCanceledException();
        }

        public long Walk(string path, bool inCache = false, int depth = 0) {
            CheckControl();
            string normPath = PathUtil.NormalizeOrRaw(path);
            if (depth > 128) {
                RecordSkip(normPath, SkipReason.DepthLimit, 0);
                return 0;
            }

            string dirName = PathUtil.LeafName(normPath);
            bool cache = !inCache && dirName.Length > 0 && CacheDirNames.Contains(dirName);
            long bytes = 0;

            Entry e;
            string searchRoot = normPath.TrimEnd('\\');
            IntPtr h = FindFirstFileEx(@"\\?\" + searchRoot + @"\*", 1, out e, 0, IntPtr.Zero, 2);
            if (h == new IntPtr(-1)) {
                int err = Marshal.GetLastWin32Error();
                if (err != 2 && err != 18) {
                    RecordSkip(normPath, err == 5 ? SkipReason.AccessDenied : SkipReason.EnumerationError, err);
                }
                return 0;
            }

            try {
                do {
                    if (e.name == "." || e.name == "..") continue;
                    // ReparsePoint (0x400), Offline (0x1000), RecallOnOpen (0x40000), RecallOnDataAccess (0x400000)
                    if ((e.attr & (1024u | 4096u | 0x40000u | 0x400000u)) != 0) {
                        S.Links++;
                        if ((e.attr & 16u) != 0) {
                            S.SkippedEntries.Add(new SkipEntry(searchRoot + @"\" + e.name, SkipReason.ReparseOrOffline, 0));
                        }
                        continue;
                    }

                    if ((e.attr & 16u) != 0) {
                        string sub = searchRoot + @"\" + e.name;
                        if (string.Equals(e.name, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(e.name, "System Volume Information", StringComparison.OrdinalIgnoreCase)) {
                            RecordSkip(sub, SkipReason.SystemExcluded, 0);
                            continue;
                        }
                        if (string.Equals(sub, Local.Data, StringComparison.OrdinalIgnoreCase)) continue;
                        bytes += Walk(sub, cache || inCache, depth + 1);
                    } else {
                        long n = ((long)e.hi << 32) + e.lo;
                        bytes += n;
                        S.Files++;
                        if ((S.Files & 4095) == 0) {
                            CheckControl();
                            if (ThrottleOnBattery && PowerProvider != null && PowerProvider.IsOnBattery) {
                                Thread.Sleep(1);
                            }
                        }
                        if ((S.Files % 10000) == 0) {
                            Status = S.Prefix + " 盘 · " + S.Files.ToString("N0") + " 个文件"
                                + (ThrottleOnBattery && PowerProvider != null && PowerProvider.IsOnBattery ? "（电池节流）" : "");
                        }

                        if (n >= 8L * Local.MB) {
                            string ext = Path.GetExtension(e.name);
                            if (!string.IsNullOrEmpty(ext) && ArchiveExtensions.Contains(ext)) {
                                string full = searchRoot + @"\" + e.name;
                                bool inst = InstallerExtensions.Contains(ext);
                                if (!inst
                                    || !string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase)
                                    || ExeInstallerPathHint.IsMatch(full)) {
                                    Packs.Add(new Candidate(full, inst ? "安装包" : "压缩包", n));
                                }
                            }
                        }
                    }
                } while (FindNextFile(h, out e));

                int endErr = Marshal.GetLastWin32Error();
                if (endErr != 18 && endErr != 0) {
                    RecordSkip(normPath, endErr == 5 ? SkipReason.AccessDenied : SkipReason.EnumerationError, endErr);
                }
            } finally {
                FindClose(h);
            }

            if (depth <= 2 || bytes >= 65536) {
                S.Sizes[normPath] = bytes;
            }
            if (cache && bytes >= 256L * Local.MB) {
                S.Items.Add(new Candidate(normPath, "大型缓存", bytes));
            }
            return bytes;
        }

        private void RecordSkip(string path, SkipReason reason, int win32Error) {
            S.Skips++;
            S.SkippedEntries.Add(new SkipEntry(path, reason, win32Error));
        }

        public void Identify() {
            long budget = HashBudgetBytes;
            long hashedBytes = 0;
            int hashedFiles = 0;
            int uncheckedBudget = 0;
            int uncheckedUnreadable = 0;
            int hardLinkOnlyGroups = 0;

            var sameSizeGroups = Packs
                .GroupBy(c => c.Bytes)
                .Where(g => g.Count() > 1)
                .OrderBy(g => g.Key)
                .ToList();

            for (int gi = 0; gi < sameSizeGroups.Count; gi++) {
                CheckControl();
                List<Candidate> group = sameSizeGroups[gi].ToList();

                // First inspect file identities to detect hard links before spending SHA-256 I/O
                var physicalBuckets = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
                var noIdList = new List<Candidate>();

                for (int i = 0; i < group.Count; i++) {
                    Candidate c = group[i];
                    FileIdentity id;
                    if (Guard.TryGetIdentity(c.FileName, out id)) {
                        c.VolumeSerial = id.VolumeSerialNumber;
                        c.FileIndex = id.FileIndex;
                        c.HardLinkCount = id.NumberOfLinks;
                        string key = id.VolumeSerialNumber.ToString("X8") + ":" + id.FileIndex.ToString("X16");
                        List<Candidate> bucket;
                        if (!physicalBuckets.TryGetValue(key, out bucket)) {
                            bucket = new List<Candidate>();
                            physicalBuckets[key] = bucket;
                        }
                        bucket.Add(c);
                    } else {
                        noIdList.Add(c);
                    }
                }

                // If ALL candidates in this same-size group point to ONE physical file (hard links), skip hashing and do NOT mark duplicate!
                if (physicalBuckets.Count == 1 && noIdList.Count == 0) {
                    hardLinkOnlyGroups++;
                    foreach (var c in group) {
                        c.IsHardLinkDuplicate = true;
                    }
                    continue;
                }

                // Need at least 2 distinct physical candidates to possibly be duplicates
                int distinctCandidates = physicalBuckets.Count + noIdList.Count;
                if (distinctCandidates < 2) continue;

                long minGroupCost = group[0].Bytes * 2;
                if (budget < minGroupCost) {
                    uncheckedBudget += group.Count;
                    continue;
                }

                // Hash once per unique physical file, and share hash across hard links of that same physical file
                foreach (var kv in physicalBuckets) {
                    CheckControl();
                    List<Candidate> siblings = kv.Value;
                    Candidate rep = siblings[0];
                    if (budget < rep.Bytes) {
                        uncheckedBudget += siblings.Count;
                        continue;
                    }

                    try {
                        if (!Guard.Plain(rep.FileName)) {
                            uncheckedUnreadable += siblings.Count;
                            continue;
                        }
                        string sha;
                        FileIdentity idAfter;
                        if (!Guard.TryComputeDigestAndIdentity(rep.FileName, out sha, out idAfter)) {
                            uncheckedUnreadable += siblings.Count;
                            continue;
                        }
                        budget -= rep.Bytes;
                        hashedBytes += rep.Bytes;
                        hashedFiles++;
                        for (int s = 0; s < siblings.Count; s++) {
                            siblings[s].Hash = sha;
                            siblings[s].VolumeSerial = idAfter.VolumeSerialNumber;
                            siblings[s].FileIndex = idAfter.FileIndex;
                            siblings[s].HardLinkCount = idAfter.NumberOfLinks;
                        }
                    } catch {
                        uncheckedUnreadable += siblings.Count;
                    }
                }

                for (int i = 0; i < noIdList.Count; i++) {
                    CheckControl();
                    Candidate c = noIdList[i];
                    if (budget < c.Bytes) {
                        uncheckedBudget++;
                        continue;
                    }
                    try {
                        if (!Guard.Plain(c.FileName)) {
                            uncheckedUnreadable++;
                            continue;
                        }
                        c.Hash = Guard.Digest(c.FileName);
                        budget -= c.Bytes;
                        hashedBytes += c.Bytes;
                        hashedFiles++;
                    } catch {
                        uncheckedUnreadable++;
                    }
                }

                // Promote only hash groups that contain at least TWO DISTINCT physical files
                foreach (var hashGroup in group.Where(x => !string.IsNullOrEmpty(x.Hash)).GroupBy(x => x.Hash)) {
                    var members = hashGroup.ToList();
                    if (members.Count < 2) continue;

                    var distinctInodes = new HashSet<string>(StringComparer.Ordinal);
                    for (int m = 0; m < members.Count; m++) {
                        Candidate c = members[m];
                        if (c.HasPhysicalIdentity) {
                            distinctInodes.Add(c.VolumeSerial.ToString("X8") + ":" + c.FileIndex.ToString("X16"));
                        } else {
                            distinctInodes.Add("PATH:" + PathUtil.NormalizeOrRaw(c.FileName));
                        }
                    }

                    if (distinctInodes.Count >= 2) {
                        for (int m = 0; m < members.Count; m++) {
                            members[m].Kind = "重复文件";
                        }
                    } else {
                        for (int m = 0; m < members.Count; m++) {
                            members[m].IsHardLinkDuplicate = true;
                        }
                    }
                }
            }

            S.HashedBytes = hashedBytes;
            S.HashedFiles = hashedFiles;
            S.UncheckedDuplicateCandidates = uncheckedBudget + uncheckedUnreadable;
            var reasons = new List<string>();
            if (uncheckedBudget > 0) reasons.Add("超出 " + Local.Size(HashBudgetBytes) + " 哈希预算 " + uncheckedBudget + " 项");
            if (uncheckedUnreadable > 0) reasons.Add("受属性/占用限制 " + uncheckedUnreadable + " 项");
            if (hardLinkOnlyGroups > 0) reasons.Add("已排除纯硬链接组 " + hardLinkOnlyGroups + " 组");
            S.UncheckedReason = string.Join("；", reasons);

            S.Items.AddRange(Packs.Where(a => a.Kind == "重复文件" || a.Bytes >= 100L * Local.MB));
            S.Items = S.Items.OrderByDescending(i => i.Bytes).ToList();
        }

        public Snapshot Run(string drive) {
            var sw = Stopwatch.StartNew();
            string normDrive = PathUtil.NormalizeOrRaw(drive);
            S = new Snapshot { Drive = normDrive, FormatVersion = Snapshot.CurrentFormatVersion };
            Packs.Clear();
            Status = "扫描 " + normDrive;

            Walk(normDrive);
            CheckControl();

            if (S.Files < MinFilesForCompleteScan) {
                S.IsPartial = true;
                throw new IOException("扫描不完整（仅枚举 " + S.Files + " 个文件），已保留上一份记录");
            }

            Status = normDrive + " · 校验同大小文件";
            Identify();
            CheckControl();

            var d = new DriveInfo(normDrive);
            S.Free = d.TotalFreeSpace;
            S.Total = d.TotalSize;
            S.Time = DateTime.Now;
            sw.Stop();
            S.ScanDurationMs = sw.ElapsedMilliseconds;
            S.IsPartial = false;

            CheckControl();
            S.Write();
            return S;
        }
    }
}
