using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace Ice {
    public enum SkipReason : byte {
        Unknown = 0,
        AccessDenied = 1,
        SystemExcluded = 2,
        DepthLimit = 3,
        EnumerationError = 4,
        ReparseOrOffline = 5,
        Cancelled = 6
    }

    public sealed class SkipEntry {
        public string Path;
        public SkipReason Reason;
        public int Win32Error;

        public SkipEntry() { }

        public SkipEntry(string path, SkipReason reason, int win32Error = 0) {
            Path = PathUtil.NormalizeOrRaw(path);
            Reason = reason;
            Win32Error = win32Error;
        }

        public bool IsStaticSystem {
            get { return Reason == SkipReason.SystemExcluded; }
        }

        public bool IsTransient {
            get {
                return Reason == SkipReason.AccessDenied
                    || Reason == SkipReason.EnumerationError
                    || Reason == SkipReason.DepthLimit
                    || Reason == SkipReason.Cancelled
                    || Reason == SkipReason.Unknown;
            }
        }
    }

    public sealed class Candidate {
        public string FileName;
        public string Kind;
        public string OriginalKind = "";
        public string Hash = "";
        public long Bytes;
        public uint VolumeSerial;
        public ulong FileIndex;
        public uint HardLinkCount;
        public bool IsHardLinkDuplicate;

        public Candidate(string p, string k, long n) {
            FileName = p;
            Kind = k;
            OriginalKind = k;
            Bytes = n;
        }

        public bool HasPhysicalIdentity {
            get { return VolumeSerial != 0 || FileIndex != 0; }
        }

        public bool IsSamePhysicalFile(Candidate other) {
            if (other == null || !HasPhysicalIdentity || !other.HasPhysicalIdentity) return false;
            return VolumeSerial == other.VolumeSerial && FileIndex == other.FileIndex;
        }

        public Candidate Clone() {
            return new Candidate(FileName, Kind, Bytes) {
                OriginalKind = OriginalKind,
                Hash = Hash,
                VolumeSerial = VolumeSerial,
                FileIndex = FileIndex,
                HardLinkCount = HardLinkCount,
                IsHardLinkDuplicate = IsHardLinkDuplicate
            };
        }
    }

    public sealed class SnapshotLoadBatch<T> {
        public T Value;
        public int CorruptFilesSkipped;
        public List<string> CorruptFiles = new List<string>();
        public int DegradedSkipped;
        public Snapshot LatestDegradedObservation;
    }

    public sealed class Snapshot {
        public const int LegacyFormatVersion = 3201;
        public const int FormatVersionV2 = 3202;
        public const int CurrentFormatVersion = 3203;

        private static readonly Regex SnapshotFileRegex = new Regex(@"^[A-Z]-\d{8}-\d{9}\.ice$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public int FormatVersion = CurrentFormatVersion;
        public string SourcePath = "";
        public string Drive = "";
        public DateTime Time;
        public long Free;
        public long Total;
        public long Files;
        public int Skips;
        public int Links;

        // v3202/v3203 telemetry & coverage fields (-1 indicates unknown in v3201)
        public long ScanDurationMs = -1;
        public long HashedBytes = -1;
        public int HashedFiles = -1;
        public int UncheckedDuplicateCandidates = -1;
        public string UncheckedReason = "";
        public bool IsPartial;
        public bool IsDegraded;
        public string QualityReason = "";
        public int HeaderDirCount = -1;
        public long HeaderRootLogicalBytes = -1;
        public int HeaderTransientSkips = -1;
        public List<SkipEntry> SkippedEntries = new List<SkipEntry>();

        public Dictionary<string, long> Sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public List<Candidate> Items = new List<Candidate>();

        private Dictionary<string, List<string>> _childrenIndex;

        public string Prefix {
            get { return string.IsNullOrEmpty(Drive) ? "?" : Drive.Substring(0, 1).ToUpperInvariant(); }
        }

        public bool CoverageKnown {
            get { return FormatVersion >= FormatVersionV2; }
        }

        public bool IsBaselineEligible {
            get { return !IsPartial && !IsDegraded; }
        }

        public int EffectiveDirCount {
            get { return Sizes != null && Sizes.Count > 0 ? Sizes.Count : Math.Max(0, HeaderDirCount); }
        }

        public int TransientSkipCount {
            get {
                if (!CoverageKnown) return Skips;
                if (SkippedEntries != null && SkippedEntries.Count > 0) {
                    int c = 0;
                    for (int i = 0; i < SkippedEntries.Count; i++) {
                        if (SkippedEntries[i].IsTransient) c++;
                    }
                    return c;
                }
                return HeaderTransientSkips >= 0 ? HeaderTransientSkips : 0;
            }
        }

        public long RootLogicalBytes {
            get {
                if (Sizes == null || Sizes.Count == 0) return HeaderRootLogicalBytes;
                long val;
                if (!string.IsNullOrEmpty(Drive)) {
                    if (Sizes.TryGetValue(Drive, out val)) return val;
                    string norm = PathUtil.NormalizeOrRaw(Drive);
                    if (Sizes.TryGetValue(norm, out val)) return val;
                    string trimmed = norm.TrimEnd('\\');
                    if (Sizes.TryGetValue(trimmed, out val)) return val;
                }
                long sum = 0;
                foreach (var kv in Sizes) {
                    if (kv.Key.Length > 3 && kv.Key.IndexOf('\\', 3) < 0) sum += kv.Value;
                }
                return sum;
            }
        }

        public double CoverageRatio {
            get {
                int dirs = Sizes.Count;
                int transient = TransientSkipCount;
                if (dirs + transient == 0) return 1.0;
                return (double)dirs / (double)(dirs + transient);
            }
        }

        public List<string> GetDirectChildren(string parentPath) {
            string normParent = PathUtil.NormalizeOrRaw(parentPath);
            if (_childrenIndex == null) {
                BuildChildrenIndex();
            }
            List<string> kids;
            return _childrenIndex.TryGetValue(normParent, out kids) ? kids : new List<string>();
        }

        private void BuildChildrenIndex() {
            var idx = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Sizes) {
                string key = kv.Key;
                if (string.IsNullOrEmpty(key) || key.Length <= 3) continue;
                string parent = PathUtil.ParentDirectory(key);
                if (string.IsNullOrEmpty(parent)) continue;
                List<string> list;
                if (!idx.TryGetValue(parent, out list)) {
                    list = new List<string>();
                    idx[parent] = list;
                }
                list.Add(key);
            }
            _childrenIndex = idx;
        }

        public void Write() {
            Directory.CreateDirectory(Local.Data);

            // Evaluate scan quality against the exact same fully-validated baseline that UI/LatestBaselineSafe(..., 2) uses!
            // Using level-2 guarantees any truncated or payload-corrupt 3201/3202/3203 snapshot is skipped cleanly
            // instead of falling back to an incomplete header.
            if (!IsDegraded && !IsPartial) {
                Snapshot prevBaseline = LatestBaselineSafe(Prefix, 2).Value;
                if (prevBaseline != null && prevBaseline.Time < Time) {
                    ScanQualityAssessment qa = SnapshotComparer.EvaluateScanQuality(prevBaseline, this);
                    if (qa.IsDegraded) {
                        IsDegraded = true;
                        QualityReason = qa.Reason ?? "";
                        Local.Log("[WARN] " + Prefix + " observation flagged degraded on write: " + QualityReason);
                    }
                }
            }

            HeaderDirCount = Sizes != null ? Sizes.Count : 0;
            HeaderRootLogicalBytes = RootLogicalBytes;
            HeaderTransientSkips = TransientSkipCount;

            string path = Local.FileAt(Prefix + "-" + Time.ToString("yyyyMMdd-HHmmssfff") + ".ice");
            string tmp = path + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
            try {
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var z = new GZipStream(f, CompressionLevel.Fastest))
                using (var w = new BinaryWriter(z)) {
                    w.Write(CurrentFormatVersion);
                    w.Write(Drive ?? "");
                    w.Write(Time.Ticks);
                    w.Write(Free);
                    w.Write(Total);
                    w.Write(Files);
                    w.Write(Skips);
                    w.Write(Links);

                    // v3202/v3203 header telemetry (readable at level 0)
                    w.Write(ScanDurationMs);
                    w.Write(HashedBytes);
                    w.Write(HashedFiles);
                    w.Write(UncheckedDuplicateCandidates);
                    w.Write(UncheckedReason ?? "");
                    w.Write(IsPartial);

                    // v3203 baseline quality metadata
                    w.Write(IsDegraded);
                    w.Write(QualityReason ?? "");
                    w.Write(HeaderDirCount);
                    w.Write(HeaderRootLogicalBytes);
                    w.Write(HeaderTransientSkips);

                    // Level 1: Items
                    w.Write(Items.Count);
                    for (int i = 0; i < Items.Count; i++) {
                        Candidate c = Items[i];
                        w.Write(c.FileName ?? "");
                        w.Write(c.Kind ?? "");
                        w.Write(c.Bytes);
                        w.Write(c.Hash ?? "");
                        w.Write(c.OriginalKind ?? "");
                        w.Write(c.VolumeSerial);
                        w.Write(c.FileIndex);
                        w.Write(c.HardLinkCount);
                        w.Write(c.IsHardLinkDuplicate);
                    }

                    // Level 2: Sizes + SkippedEntries
                    w.Write(Sizes.Count);
                    foreach (var kv in Sizes) {
                        w.Write(kv.Key);
                        w.Write(kv.Value);
                    }

                    w.Write(SkippedEntries.Count);
                    for (int i = 0; i < SkippedEntries.Count; i++) {
                        SkipEntry se = SkippedEntries[i];
                        w.Write(se.Path ?? "");
                        w.Write((byte)se.Reason);
                        w.Write(se.Win32Error);
                    }
                }
                Local.Commit(tmp, path);
                SourcePath = path;
                FormatVersion = CurrentFormatVersion;
            } catch {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }

            SnapshotCache.InvalidateDrive(Prefix);
            Local.Log(Prefix + " scan v3203 files=" + Files + " dirs=" + Sizes.Count + " skips=" + Skips
                + " links=" + Links + " candidates=" + Items.Count + " ms=" + ScanDurationMs
                + (IsDegraded ? " [DEGRADED]" : ""));

            PruneOldSnapshots(Prefix);
        }

        public static void PruneOldSnapshots(string drivePrefix) {
            string[] all = Paths(drivePrefix);
            if (all.Length <= 4) return;
            var keep = new HashSet<string>(
                all.Take(4).Concat(
                    all.Where(x => Path.GetFileName(x).Length >= 10)
                       .GroupBy(x => Path.GetFileName(x).Substring(2, 8))
                       .Take(36)
                       .SelectMany(g => new string[] { g.First(), g.Last() })),
                StringComparer.OrdinalIgnoreCase);

            // Always protect the latest valid baseline so consecutive degraded observations can never evict it
            Snapshot latestValid = LatestBaselineSafe(drivePrefix, 0).Value;
            if (latestValid != null && !string.IsNullOrEmpty(latestValid.SourcePath)) {
                keep.Add(latestValid.SourcePath);
            }

            foreach (string x in all) {
                if (!keep.Contains(x) && SnapshotFileRegex.IsMatch(Path.GetFileName(x))) {
                    try { File.Delete(x); } catch { }
                }
            }
        }

        public static string[] Paths(string drive) {
            if (string.IsNullOrEmpty(drive) || !Directory.Exists(Local.Data)) return new string[0];
            string prefix = drive.Substring(0, 1).ToUpperInvariant();
            try {
                return Directory.GetFiles(Local.Data, prefix + "-*.ice")
                    .OrderByDescending(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            } catch {
                return new string[0];
            }
        }

        public static Snapshot Load(string path, int level = 2) {
            return SnapshotCache.GetOrLoad(path, level);
        }

        internal static Snapshot LoadUncached(string path, int level) {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var z = new GZipStream(f, CompressionMode.Decompress))
            using (var r = new BinaryReader(z)) {
                int magic = r.ReadInt32();
                if (magic != LegacyFormatVersion && magic != FormatVersionV2 && magic != CurrentFormatVersion) {
                    throw new InvalidDataException("不支持的快照格式版本: " + magic);
                }

                string driveStr = r.ReadString();
                long timeTicks = r.ReadInt64();
                if (timeTicks < DateTime.MinValue.Ticks || timeTicks > DateTime.MaxValue.Ticks) {
                    throw new InvalidDataException("快照时间戳越界: " + timeTicks);
                }

                var s = new Snapshot {
                    FormatVersion = magic,
                    SourcePath = path,
                    Drive = driveStr,
                    Time = new DateTime(timeTicks),
                    Free = r.ReadInt64(),
                    Total = r.ReadInt64(),
                    Files = r.ReadInt64(),
                    Skips = r.ReadInt32(),
                    Links = r.ReadInt32()
                };

                if (magic >= FormatVersionV2) {
                    s.ScanDurationMs = r.ReadInt64();
                    s.HashedBytes = r.ReadInt64();
                    s.HashedFiles = r.ReadInt32();
                    s.UncheckedDuplicateCandidates = r.ReadInt32();
                    s.UncheckedReason = r.ReadString();
                    s.IsPartial = r.ReadBoolean();
                }

                if (magic >= CurrentFormatVersion) {
                    s.IsDegraded = r.ReadBoolean();
                    s.QualityReason = r.ReadString();
                    s.HeaderDirCount = r.ReadInt32();
                    s.HeaderRootLogicalBytes = r.ReadInt64();
                    s.HeaderTransientSkips = r.ReadInt32();
                }

                if (level == 0) return s;

                int itemCount = r.ReadInt32();
                if (itemCount < 0 || itemCount > 5000000) throw new InvalidDataException("快照候选项数量异常");
                s.Items = new List<Candidate>(itemCount);
                for (int i = 0; i < itemCount; i++) {
                    var c = new Candidate(r.ReadString(), r.ReadString(), r.ReadInt64());
                    c.Hash = r.ReadString();
                    if (magic >= FormatVersionV2) {
                        c.OriginalKind = r.ReadString();
                        c.VolumeSerial = r.ReadUInt32();
                        c.FileIndex = r.ReadUInt64();
                        c.HardLinkCount = r.ReadUInt32();
                        c.IsHardLinkDuplicate = r.ReadBoolean();
                    }
                    s.Items.Add(c);
                }

                if (level == 1) return s;

                int dirCount = r.ReadInt32();
                if (dirCount < 0 || dirCount > 5000000) throw new InvalidDataException("快照目录数量异常");
                s.Sizes = new Dictionary<string, long>(dirCount, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirCount; i++) {
                    string p = r.ReadString();
                    s.Sizes[p] = r.ReadInt64();
                }

                if (magic >= FormatVersionV2) {
                    int skipCount = r.ReadInt32();
                    if (skipCount < 0 || skipCount > 2000000) throw new InvalidDataException("快照跳过目录数量异常");
                    s.SkippedEntries = new List<SkipEntry>(skipCount);
                    for (int i = 0; i < skipCount; i++) {
                        string sp = r.ReadString();
                        SkipReason reason = (SkipReason)r.ReadByte();
                        int err = r.ReadInt32();
                        s.SkippedEntries.Add(new SkipEntry(sp, reason, err));
                    }
                }

                return s;
            }
        }

        public static SnapshotLoadBatch<Snapshot> LatestObservationSafe(string drive, int level = 2) {
            var batch = new SnapshotLoadBatch<Snapshot>();
            string[] files = Paths(drive);
            for (int i = 0; i < files.Length; i++) {
                try {
                    batch.Value = Load(files[i], level);
                    return batch;
                } catch (Exception ex) {
                    batch.CorruptFilesSkipped++;
                    batch.CorruptFiles.Add(Path.GetFileName(files[i]));
                    Local.LogError("Snapshot.LatestObservationSafe skip corrupt " + Path.GetFileName(files[i]), ex);
                }
            }
            return batch;
        }

        public static SnapshotLoadBatch<Snapshot> LatestBaselineSafe(string drive, int level = 2) {
            var batch = new SnapshotLoadBatch<Snapshot>();
            string[] files = Paths(drive);
            string fallbackDegradedPath = null;

            for (int i = 0; i < files.Length; i++) {
                try {
                    Snapshot head = Load(files[i], 0);
                    if (!head.IsBaselineEligible) {
                        batch.DegradedSkipped++;
                        if (batch.LatestDegradedObservation == null) {
                            batch.LatestDegradedObservation = head;
                            fallbackDegradedPath = files[i];
                        }
                        continue;
                    }
                    batch.Value = level == 0 ? head : Load(files[i], level);
                    return batch;
                } catch (Exception ex) {
                    batch.CorruptFilesSkipped++;
                    batch.CorruptFiles.Add(Path.GetFileName(files[i]));
                    Local.LogError("Snapshot.LatestBaselineSafe skip corrupt " + Path.GetFileName(files[i]), ex);
                }
            }

            if (fallbackDegradedPath != null) {
                try {
                    batch.Value = Load(fallbackDegradedPath, level);
                } catch { }
            }
            return batch;
        }

        public static SnapshotLoadBatch<Snapshot> LatestSafe(string drive, int level = 2) {
            return LatestBaselineSafe(drive, level);
        }

        public static SnapshotLoadBatch<Snapshot> PreviousSafe(string drive, string excludeSourcePath, int level = 2) {
            var batch = new SnapshotLoadBatch<Snapshot>();
            string[] files = Paths(drive);
            bool skippedFirst = false;
            for (int i = 0; i < files.Length; i++) {
                if (!string.IsNullOrEmpty(excludeSourcePath)
                    && string.Equals(files[i], excludeSourcePath, StringComparison.OrdinalIgnoreCase)) {
                    skippedFirst = true;
                    continue;
                }
                try {
                    Snapshot head = Load(files[i], 0);
                    if (!head.IsBaselineEligible) {
                        batch.DegradedSkipped++;
                        if (batch.LatestDegradedObservation == null) batch.LatestDegradedObservation = head;
                        continue;
                    }
                    if (string.IsNullOrEmpty(excludeSourcePath) && !skippedFirst) {
                        skippedFirst = true;
                        continue;
                    }
                    batch.Value = level == 0 ? head : Load(files[i], level);
                    return batch;
                } catch (Exception ex) {
                    batch.CorruptFilesSkipped++;
                    batch.CorruptFiles.Add(Path.GetFileName(files[i]));
                    Local.LogError("Snapshot.PreviousSafe skip corrupt " + Path.GetFileName(files[i]), ex);
                }
            }
            return batch;
        }

        public static SnapshotLoadBatch<Snapshot> SinceSafe(string drive, DateTime when, int level = 2) {
            var batch = new SnapshotLoadBatch<Snapshot>();
            string[] files = Paths(drive);
            for (int i = files.Length - 1; i >= 0; i--) {
                try {
                    Snapshot head = Load(files[i], 0);
                    if (!head.IsBaselineEligible) {
                        batch.DegradedSkipped++;
                        continue;
                    }
                    if (head.Time >= when) {
                        batch.Value = level == 0 ? head : Load(files[i], level);
                        return batch;
                    }
                } catch (Exception ex) {
                    batch.CorruptFilesSkipped++;
                    batch.CorruptFiles.Add(Path.GetFileName(files[i]));
                    Local.LogError("Snapshot.SinceSafe skip corrupt " + Path.GetFileName(files[i]), ex);
                }
            }
            return batch;
        }

        public static SnapshotLoadBatch<List<Snapshot>> HistorySafe(string drive) {
            var batch = new SnapshotLoadBatch<List<Snapshot>> { Value = new List<Snapshot>() };
            string[] files = Paths(drive);
            for (int i = 0; i < files.Length; i++) {
                try {
                    batch.Value.Add(Load(files[i], 0));
                } catch (Exception ex) {
                    batch.CorruptFilesSkipped++;
                    batch.CorruptFiles.Add(Path.GetFileName(files[i]));
                    Local.LogError("Snapshot.HistorySafe skip corrupt " + Path.GetFileName(files[i]), ex);
                }
            }
            return batch;
        }

        public static Snapshot Latest(string drive, int level = 2) {
            return LatestSafe(drive, level).Value;
        }

        public static List<Snapshot> History(string drive) {
            return HistorySafe(drive).Value;
        }

        public static long Used(string drive) {
            var d = new DriveInfo(drive);
            return d.TotalSize - d.TotalFreeSpace;
        }

        public static Snapshot Since(string drive, DateTime when) {
            return SinceSafe(drive, when, 2).Value;
        }

        public static List<KeyValuePair<string, long>> Growth(Snapshot a, Snapshot b, long min) {
            GrowthReport report = SnapshotComparer.Compare(a, b, min);
            var list = new List<KeyValuePair<string, long>>(report.Increased.Count);
            for (int i = 0; i < report.Increased.Count; i++) {
                DirChange c = report.Increased[i];
                list.Add(new KeyValuePair<string, long>(c.Path, c.DeltaBytes));
            }
            return list;
        }

        public static bool Under(string a, string b) {
            return PathUtil.IsUnder(a, b);
        }
    }

    public static class SnapshotCache {
        private sealed class CacheEntry {
            public string Key;
            public long Length;
            public long LastWriteUtcTicks;
            public Snapshot Value;
            public long LastAccessOrder;
        }

        private const int MaxFullEntries = 8;
        private const int MaxHeaderEntries = 256;

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, CacheEntry> FullCache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, CacheEntry> HeaderCache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static long _accessSeq;

        public static Snapshot GetOrLoad(string path, int level) {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException("快照文件不存在", path);
            long len = info.Length;
            long ticks = info.LastWriteTimeUtc.Ticks;
            string key = path + "|" + level;

            Dictionary<string, CacheEntry> bucket = level == 0 ? HeaderCache : FullCache;
            int capacity = level == 0 ? MaxHeaderEntries : MaxFullEntries;

            lock (Sync) {
                CacheEntry hit;
                if (bucket.TryGetValue(key, out hit) && hit.Length == len && hit.LastWriteUtcTicks == ticks) {
                    hit.LastAccessOrder = ++_accessSeq;
                    return hit.Value;
                }
            }

            Snapshot loaded = Snapshot.LoadUncached(path, level);

            lock (Sync) {
                bucket[key] = new CacheEntry {
                    Key = key,
                    Length = len,
                    LastWriteUtcTicks = ticks,
                    Value = loaded,
                    LastAccessOrder = ++_accessSeq
                };
                if (bucket.Count > capacity) {
                    EvictOldestLocked(bucket, capacity);
                }
            }

            return loaded;
        }

        private static void EvictOldestLocked(Dictionary<string, CacheEntry> bucket, int maxEntries) {
            while (bucket.Count > maxEntries) {
                string oldestKey = null;
                long oldestOrder = long.MaxValue;
                foreach (var kv in bucket) {
                    if (kv.Value.LastAccessOrder < oldestOrder) {
                        oldestOrder = kv.Value.LastAccessOrder;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey == null) break;
                bucket.Remove(oldestKey);
            }
        }

        public static void InvalidateDrive(string drivePrefix) {
            if (string.IsNullOrEmpty(drivePrefix)) return;
            string marker = Path.DirectorySeparatorChar + drivePrefix.Substring(0, 1).ToUpperInvariant() + "-";
            lock (Sync) {
                RemoveMatching(FullCache, marker);
                RemoveMatching(HeaderCache, marker);
            }
        }

        public static void Clear() {
            lock (Sync) {
                FullCache.Clear();
                HeaderCache.Clear();
            }
        }

        private static void RemoveMatching(Dictionary<string, CacheEntry> bucket, string marker) {
            var toRemove = bucket.Keys.Where(k => k.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            for (int i = 0; i < toRemove.Count; i++) {
                bucket.Remove(toRemove[i]);
            }
        }
    }
}
