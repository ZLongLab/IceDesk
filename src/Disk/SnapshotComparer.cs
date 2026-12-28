using System;
using System.Collections.Generic;
using System.Linq;

namespace Ice {
    public enum ChangeKind {
        Grown,
        Added,
        Shrunk,
        Removed,
        RecoveredReadable,
        BecameUnreadable,
        CoverageChanged,
        UncertainAdded
    }

    public sealed class DirChange {
        public string Path;
        public long OldBytes;
        public long NewBytes;
        public long DeltaBytes;
        public ChangeKind Kind;
        public string Note = "";
        public string RelatedPath = "";

        public bool IsComparable {
            get {
                return Kind == ChangeKind.Grown
                    || Kind == ChangeKind.Added
                    || Kind == ChangeKind.Shrunk
                    || Kind == ChangeKind.Removed;
            }
        }

        public string BadgeText {
            get {
                switch (Kind) {
                    case ChangeKind.Grown: return "增长";
                    case ChangeKind.Added: return "新增";
                    case ChangeKind.Shrunk: return "减少";
                    case ChangeKind.Removed: return "消失";
                    case ChangeKind.RecoveredReadable: return "恢复可读";
                    case ChangeKind.BecameUnreadable: return "本次未读到";
                    case ChangeKind.CoverageChanged: return "覆盖变化";
                    case ChangeKind.UncertainAdded: return "可能新增";
                    default: return "变化";
                }
            }
        }
    }

    public sealed class GrowthReport {
        public Snapshot Baseline;
        public Snapshot Current;
        public bool HasBaseline;
        public DateTime StartTime;
        public DateTime EndTime;

        public long VolumeUsedDelta;
        public long LogicalSizeDelta;
        public bool LogicalDeltaAvailable;

        public List<DirChange> Increased = new List<DirChange>();
        public List<DirChange> Grown = new List<DirChange>();
        public List<DirChange> Added = new List<DirChange>();
        public List<DirChange> Shrunk = new List<DirChange>();
        public List<DirChange> Removed = new List<DirChange>();
        public List<DirChange> Uncomparable = new List<DirChange>();

        public int TotalIncreasedCount;
        public bool IsTruncated;
        public bool QualityDegraded;
        public string QualityNote = "";
        public bool LegacyBaselineWarning;

        public string FormatAlertCount() {
            return IsTruncated ? ("至少 " + TotalIncreasedCount + " 个") : (TotalIncreasedCount + " 个");
        }
    }

    public sealed class ScanQualityAssessment {
        public bool IsDegraded;
        public string Reason = "";
    }

    public sealed class DailyTrendRow {
        public DateTime Date;
        public DateTime FirstTime;
        public DateTime LastTime;
        public int SampleCount;
        public bool IsSingleSample;
        public long LatestFree;
        public long LatestTotal;
        public long UsedDelta;
    }

    public sealed class WeeklyTrendGroup {
        public DateTime WeekStart; // Always Monday
        public DateTime WeekEnd;   // Sunday
        public DateTime FirstSampleTime;
        public DateTime LastSampleTime;
        public bool IsSingleSample;
        public long UsedDelta;
        public List<DailyTrendRow> Days = new List<DailyTrendRow>();
        public int MissingDaysInSpan;
    }

    public static class SnapshotComparer {
        public static ScanQualityAssessment EvaluateScanQuality(Snapshot previousValid, Snapshot current) {
            if (current == null) {
                return new ScanQualityAssessment { IsDegraded = true, Reason = "当前扫描为空" };
            }
            if (current.IsPartial) {
                return new ScanQualityAssessment { IsDegraded = true, Reason = "扫描被中断或仅完成部分目录，已保留上一份完整基线" };
            }
            if (previousValid == null || previousValid.EffectiveDirCount < 30) {
                return new ScanQualityAssessment { IsDegraded = false };
            }

            int prevSkips = previousValid.CoverageKnown ? previousValid.TransientSkipCount : previousValid.Skips;
            int currSkips = current.CoverageKnown ? current.TransientSkipCount : current.Skips;
            if (currSkips > Math.Max(50, prevSkips * 5)) {
                return new ScanQualityAssessment {
                    IsDegraded = true,
                    Reason = "本次未读到目录数激增（由 " + prevSkips + " 增至 " + currSkips + "），扫描覆盖明显下降"
                };
            }

            long prevLogical = previousValid.RootLogicalBytes;
            long currLogical = current.RootLogicalBytes;
            if (prevLogical > 200L * Local.MB && currLogical >= 0) {
                long logicalDrop = prevLogical - currLogical;
                long prevUsed = previousValid.Total - previousValid.Free;
                long currUsed = current.Total - current.Free;
                long volumeDrop = prevUsed - currUsed;
                if (logicalDrop > 500L * Local.MB
                    && logicalDrop > (long)(prevLogical * 0.35)
                    && volumeDrop < (long)(logicalDrop * 0.30)) {
                    return new ScanQualityAssessment {
                        IsDegraded = true,
                        Reason = "扫描逻辑总容量骤降但卷实际已用空间未同步下降，可能存在大范围漏扫，建议保留上一份基线"
                    };
                }
            }

            return new ScanQualityAssessment { IsDegraded = false };
        }

        public static GrowthReport Compare(Snapshot baseline, Snapshot current, long minBytes, int maxStoredPerCategory = 50000) {
            var report = new GrowthReport {
                Baseline = baseline,
                Current = current
            };

            if (current == null) return report;
            report.EndTime = current.Time;

            if (baseline == null || baseline.Time == current.Time) {
                report.HasBaseline = false;
                report.StartTime = current.Time;
                return report;
            }

            report.HasBaseline = true;
            report.StartTime = baseline.Time;
            report.VolumeUsedDelta = (current.Total - current.Free) - (baseline.Total - baseline.Free);

            long baseRoot = baseline.RootLogicalBytes;
            long currRoot = current.RootLogicalBytes;
            if (baseRoot >= 0 && currRoot >= 0) {
                report.LogicalDeltaAvailable = true;
                report.LogicalSizeDelta = currRoot - baseRoot;
            }

            ScanQualityAssessment qa = EvaluateScanQuality(baseline, current);
            report.QualityDegraded = qa.IsDegraded;
            report.QualityNote = qa.Reason;
            report.LegacyBaselineWarning = !baseline.CoverageKnown && baseline.Skips > 0;

            // Build skip sets for baseline & current
            HashSet<string> baseSkipped = BuildSkippedSet(baseline);
            HashSet<string> currSkipped = BuildSkippedSet(current);

            // Identify paths whose coverage changed between baseline and current
            var recoveredRoots = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var lostRoots = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var ancestorRecoveredBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var ancestorLostBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var uncomparableRaw = new List<DirChange>();

            bool legacyBaseUnknownSkips = !baseline.CoverageKnown && baseline.Skips > 0;
            bool legacyCurrUnknownSkips = !current.CoverageKnown && current.Skips > 0;

            // 1) Check every path in current (needed when baseline had skipped entries OR legacy 3201 had unknown skips)
            if (baseSkipped.Count > 0 || legacyBaseUnknownSkips) {
                foreach (var kv in current.Sizes) {
                    string key = kv.Key;
                    if (key.Length <= 3) continue;
                    string norm = PathUtil.NormalizeOrRaw(key);
                    if (norm.Length <= 3) continue;
                    bool inBase = baseline.Sizes.ContainsKey(key) || (!object.ReferenceEquals(key, norm) && baseline.Sizes.ContainsKey(norm));
                    if (inBase) continue;

                    if (baseSkipped.Count > 0 && IsPathOrAncestorIn(norm, baseSkipped)) {
                        string highest = FindHighestSkippedAncestor(norm, baseSkipped);
                        if (string.Equals(norm, highest, StringComparison.OrdinalIgnoreCase)
                            || !current.Sizes.ContainsKey(highest)) {
                            if (!recoveredRoots.ContainsKey(norm)) {
                                recoveredRoots[norm] = kv.Value;
                            }
                        }
                        if (kv.Value >= minBytes) {
                            uncomparableRaw.Add(new DirChange {
                                Path = key,
                                OldBytes = 0,
                                NewBytes = kv.Value,
                                DeltaBytes = kv.Value,
                                Kind = ChangeKind.RecoveredReadable,
                                Note = "上次扫描未读到，本次恢复可读，不计入真实增长"
                            });
                        }
                    } else if (legacyBaseUnknownSkips) {
                        // Conservative rule for legacy 3201 baseline with skips:
                        // Absent paths might have been skipped during the legacy scan -> classify as UncertainAdded (NOT definite growth!).
                        if (!recoveredRoots.ContainsKey(norm)) {
                            recoveredRoots[norm] = kv.Value;
                        }
                        if (kv.Value >= minBytes) {
                            uncomparableRaw.Add(new DirChange {
                                Path = key,
                                OldBytes = 0,
                                NewBytes = kv.Value,
                                DeltaBytes = kv.Value,
                                Kind = ChangeKind.UncertainAdded,
                                Note = "旧版基线(3201)存在 " + baseline.Skips + " 处漏扫且无路径记录，可能为恢复可读，不计入确定增长告警"
                            });
                        }
                    }
                }
            }

            // 2) Check every path in baseline that is now skipped in current (only needed when current had skipped entries)
            if (currSkipped.Count > 0) {
                foreach (var kv in baseline.Sizes) {
                    string key = kv.Key;
                    if (key.Length <= 3) continue;
                    string norm = PathUtil.NormalizeOrRaw(key);
                    if (norm.Length <= 3) continue;
                    bool inCurr = current.Sizes.ContainsKey(key) || (!object.ReferenceEquals(key, norm) && current.Sizes.ContainsKey(norm));
                    if (!inCurr && IsPathOrAncestorIn(norm, currSkipped)) {
                        string highest = FindHighestSkippedAncestor(norm, currSkipped);
                        if (string.Equals(norm, highest, StringComparison.OrdinalIgnoreCase)
                            || !baseline.Sizes.ContainsKey(highest)) {
                            if (!lostRoots.ContainsKey(norm)) {
                                lostRoots[norm] = kv.Value;
                            }
                        }
                        if (kv.Value >= minBytes) {
                            uncomparableRaw.Add(new DirChange {
                                Path = key,
                                OldBytes = kv.Value,
                                NewBytes = 0,
                                DeltaBytes = -kv.Value,
                                Kind = ChangeKind.BecameUnreadable,
                                Note = "本次扫描未读到，不计入真实减少"
                            });
                        }
                    }
                }
            }

            if (recoveredRoots.Count > 0) {
                List<KeyValuePair<string, long>> topRecovered = FilterTopMostRoots(recoveredRoots);
                for (int i = 0; i < topRecovered.Count; i++) {
                    PropagateToAncestors(topRecovered[i].Key, topRecovered[i].Value, ancestorRecoveredBytes);
                }
            }
            if (lostRoots.Count > 0) {
                List<KeyValuePair<string, long>> topLost = FilterTopMostRoots(lostRoots);
                for (int i = 0; i < topLost.Count; i++) {
                    PropagateToAncestors(topLost[i].Key, topLost[i].Value, ancestorLostBytes);
                }
            }

            bool hasBaseSkipped = baseSkipped.Count > 0;
            bool hasCurrSkipped = currSkipped.Count > 0;
            bool hasCoverageShift = ancestorRecoveredBytes.Count > 0 || ancestorLostBytes.Count > 0;

            var rawIncreased = new List<DirChange>();
            var rawShrunk = new List<DirChange>();
            var rawRemoved = new List<DirChange>();

            // 3) Classify comparable entries in current (zero-allocation fast path when unchanged!)
            foreach (var kv in current.Sizes) {
                string key = kv.Key;
                if (key.Length <= 3) continue;

                long oldBytes;
                bool existed = baseline.Sizes.TryGetValue(key, out oldBytes);
                long rawDelta = kv.Value - oldBytes;

                // Fast skip: if existed and |delta| < minBytes and no coverage shifts exist, skip immediately!
                if (existed && !hasCoverageShift && rawDelta < minBytes && -rawDelta < minBytes) {
                    continue;
                }

                string norm = (hasBaseSkipped || hasCoverageShift || !existed) ? PathUtil.NormalizeOrRaw(key) : key;
                if (norm.Length <= 3) continue;
                if (!existed && !object.ReferenceEquals(key, norm)) {
                    existed = baseline.Sizes.TryGetValue(norm, out oldBytes);
                    rawDelta = kv.Value - oldBytes;
                }

                if (!existed && ((hasBaseSkipped && IsPathOrAncestorIn(norm, baseSkipped)) || legacyBaseUnknownSkips)) {
                    continue;
                }

                long recSub = 0, lostSub = 0;
                if (hasCoverageShift) {
                    ancestorRecoveredBytes.TryGetValue(norm, out recSub);
                    ancestorLostBytes.TryGetValue(norm, out lostSub);
                }

                if (recSub > 0 || lostSub > 0) {
                    long adjustedDelta = rawDelta - recSub + lostSub;
                    if (Math.Abs(rawDelta) >= minBytes && Math.Abs(adjustedDelta) < minBytes) {
                        uncomparableRaw.Add(new DirChange {
                            Path = key,
                            OldBytes = oldBytes,
                            NewBytes = kv.Value,
                            DeltaBytes = rawDelta,
                            Kind = ChangeKind.CoverageChanged,
                            Note = recSub > 0
                                ? ("含恢复可读子目录 " + Local.Size(recSub) + "，净变化不构成真实超阈增长")
                                : ("含本次未读到子目录 " + Local.Size(lostSub) + "，不可精确比较")
                        });
                        continue;
                    }
                    rawDelta = adjustedDelta;
                }

                if (rawDelta >= minBytes) {
                    ChangeKind kind = existed ? ChangeKind.Grown : ChangeKind.Added;
                    string note = "";
                    if (recSub > 0 || lostSub > 0) {
                        note = "已剔除覆盖变化子目录影响";
                    }
                    rawIncreased.Add(new DirChange {
                        Path = key,
                        OldBytes = oldBytes,
                        NewBytes = kv.Value,
                        DeltaBytes = rawDelta,
                        Kind = kind,
                        Note = note
                    });
                } else if (existed && -rawDelta >= minBytes) {
                    rawShrunk.Add(new DirChange {
                        Path = key,
                        OldBytes = oldBytes,
                        NewBytes = kv.Value,
                        DeltaBytes = rawDelta,
                        Kind = ChangeKind.Shrunk,
                        Note = (recSub > 0 || lostSub > 0) ? "已剔除覆盖变化子目录影响" : ""
                    });
                }
            }

            // 4) Classify removed entries (fast path skips keys < minBytes before any lookup!)
            foreach (var kv in baseline.Sizes) {
                if (kv.Value < minBytes) continue;
                string key = kv.Key;
                if (key.Length <= 3) continue;
                if (current.Sizes.ContainsKey(key)) continue;

                string norm = PathUtil.NormalizeOrRaw(key);
                if (norm.Length <= 3) continue;
                if (!object.ReferenceEquals(key, norm) && current.Sizes.ContainsKey(norm)) continue;
                if (hasCurrSkipped && IsPathOrAncestorIn(norm, currSkipped)) continue;

                if (legacyCurrUnknownSkips) {
                    uncomparableRaw.Add(new DirChange {
                        Path = key,
                        OldBytes = kv.Value,
                        NewBytes = 0,
                        DeltaBytes = -kv.Value,
                        Kind = ChangeKind.BecameUnreadable,
                        Note = "当前旧版快照(3201)存在漏扫且无路径记录，无法确认是否真正消失"
                    });
                    continue;
                }

                rawRemoved.Add(new DirChange {
                    Path = key,
                    OldBytes = kv.Value,
                    NewBytes = 0,
                    DeltaBytes = -kv.Value,
                    Kind = ChangeKind.Removed,
                    Note = ""
                });
            }

            // 5) Exact O(N) tree deduplication without artificial 80-item truncation
            bool incTrunc, shrTrunc, remTrunc, uncTrunc;
            int totalInc;
            report.Increased = DeduplicateByTree(rawIncreased, maxStoredPerCategory, out totalInc, out incTrunc);
            report.TotalIncreasedCount = totalInc;
            report.IsTruncated = incTrunc;

            int dummy;
            report.Shrunk = DeduplicateByTree(rawShrunk, maxStoredPerCategory, out dummy, out shrTrunc);
            report.Removed = DeduplicateByTree(rawRemoved, maxStoredPerCategory, out dummy, out remTrunc);
            report.Uncomparable = DeduplicateByTree(uncomparableRaw, maxStoredPerCategory, out dummy, out uncTrunc);

            // Detect probable directory renames between Added and Removed
            DetectLikelyRenames(report.Increased, report.Removed);

            for (int i = 0; i < report.Increased.Count; i++) {
                DirChange c = report.Increased[i];
                if (c.Kind == ChangeKind.Added) report.Added.Add(c);
                else report.Grown.Add(c);
            }

            return report;
        }

        /// <summary>
        /// Evaluates direct child directories for the Details drill-down using the exact same
        /// coverage, skipped-path, ancestor-adjustment, and legacy-3201 comparability rules as Compare().
        /// </summary>
        public static Dictionary<string, DirChange> CompareDirectChildren(
            Snapshot baseline,
            Snapshot current,
            IList<string> childKeys,
            long minBytes) {

            var result = new Dictionary<string, DirChange>(StringComparer.OrdinalIgnoreCase);
            if (baseline == null || current == null || baseline.Time == current.Time || childKeys == null || childKeys.Count == 0) {
                return result;
            }

            HashSet<string> baseSkipped = BuildSkippedSet(baseline);
            HashSet<string> currSkipped = BuildSkippedSet(current);
            bool legacyBaseUnknownSkips = !baseline.CoverageKnown && baseline.Skips > 0;

            var childNormSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < childKeys.Count; i++) {
                childNormSet.Add(PathUtil.NormalizeOrRaw(childKeys[i]));
            }

            // Compute recovered/lost subtree bytes underneath any of these direct children
            var childRecoveredBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var childLostBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            if (baseSkipped.Count > 0 || legacyBaseUnknownSkips) {
                var recRoots = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in current.Sizes) {
                    string norm = PathUtil.NormalizeOrRaw(kv.Key);
                    if (norm.Length <= 3 || baseline.Sizes.ContainsKey(kv.Key) || baseline.Sizes.ContainsKey(norm)) continue;
                    bool isRec = baseSkipped.Count > 0 && IsPathOrAncestorIn(norm, baseSkipped);
                    if (isRec || legacyBaseUnknownSkips) {
                        if (!recRoots.ContainsKey(norm)) recRoots[norm] = kv.Value;
                    }
                }
                if (recRoots.Count > 0) {
                    List<KeyValuePair<string, long>> topRec = FilterTopMostRoots(recRoots);
                    for (int i = 0; i < topRec.Count; i++) {
                        for (string anc = PathUtil.ParentDirectory(topRec[i].Key); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                            if (!childNormSet.Contains(anc)) continue;
                            long prev;
                            childRecoveredBytes.TryGetValue(anc, out prev);
                            childRecoveredBytes[anc] = prev + topRec[i].Value;
                        }
                    }
                }
            }

            if (currSkipped.Count > 0) {
                var lostRoots = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in baseline.Sizes) {
                    string norm = PathUtil.NormalizeOrRaw(kv.Key);
                    if (norm.Length <= 3 || current.Sizes.ContainsKey(kv.Key) || current.Sizes.ContainsKey(norm)) continue;
                    if (IsPathOrAncestorIn(norm, currSkipped)) {
                        if (!lostRoots.ContainsKey(norm)) lostRoots[norm] = kv.Value;
                    }
                }
                if (lostRoots.Count > 0) {
                    List<KeyValuePair<string, long>> topLost = FilterTopMostRoots(lostRoots);
                    for (int i = 0; i < topLost.Count; i++) {
                        for (string anc = PathUtil.ParentDirectory(topLost[i].Key); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                            if (!childNormSet.Contains(anc)) continue;
                            long prev;
                            childLostBytes.TryGetValue(anc, out prev);
                            childLostBytes[anc] = prev + topLost[i].Value;
                        }
                    }
                }
            }

            for (int i = 0; i < childKeys.Count; i++) {
                string key = childKeys[i];
                long curVal;
                if (!current.Sizes.TryGetValue(key, out curVal)) continue;

                string norm = PathUtil.NormalizeOrRaw(key);
                long oldVal;
                bool existed = TryGetSize(baseline, key, norm, out oldVal);

                if (!existed) {
                    if (baseSkipped.Count > 0 && IsPathOrAncestorIn(norm, baseSkipped)) {
                        result[key] = new DirChange {
                            Path = key,
                            OldBytes = 0,
                            NewBytes = curVal,
                            DeltaBytes = curVal,
                            Kind = ChangeKind.RecoveredReadable,
                            Note = "上次扫描未读到，本次恢复可读，不计入真实增长"
                        };
                        continue;
                    }
                    if (legacyBaseUnknownSkips) {
                        result[key] = new DirChange {
                            Path = key,
                            OldBytes = 0,
                            NewBytes = curVal,
                            DeltaBytes = curVal,
                            Kind = ChangeKind.UncertainAdded,
                            Note = "旧版基线(3201)存在漏扫且无路径记录，可能为恢复可读"
                        };
                        continue;
                    }
                    if (curVal >= minBytes) {
                        result[key] = new DirChange {
                            Path = key,
                            OldBytes = 0,
                            NewBytes = curVal,
                            DeltaBytes = curVal,
                            Kind = ChangeKind.Added
                        };
                    }
                    continue;
                }

                long recSub, lostSub;
                childRecoveredBytes.TryGetValue(norm, out recSub);
                childLostBytes.TryGetValue(norm, out lostSub);
                long rawDelta = curVal - oldVal;

                if (recSub > 0 || lostSub > 0) {
                    long adjusted = rawDelta - recSub + lostSub;
                    if (Math.Abs(rawDelta) >= minBytes && Math.Abs(adjusted) < minBytes) {
                        result[key] = new DirChange {
                            Path = key,
                            OldBytes = oldVal,
                            NewBytes = curVal,
                            DeltaBytes = rawDelta,
                            Kind = ChangeKind.CoverageChanged,
                            Note = recSub > 0
                                ? ("含恢复可读/不可比子目录 " + Local.Size(recSub) + "，不计入确定增长")
                                : ("含本次未读到子目录 " + Local.Size(lostSub) + "，不可精确比较")
                        };
                        continue;
                    }
                    rawDelta = adjusted;
                }

                if (rawDelta >= minBytes) {
                    result[key] = new DirChange {
                        Path = key,
                        OldBytes = oldVal,
                        NewBytes = curVal,
                        DeltaBytes = rawDelta,
                        Kind = ChangeKind.Grown,
                        Note = (recSub > 0 || lostSub > 0) ? "已剔除覆盖变化子目录影响" : ""
                    };
                } else if (-rawDelta >= minBytes) {
                    result[key] = new DirChange {
                        Path = key,
                        OldBytes = oldVal,
                        NewBytes = curVal,
                        DeltaBytes = rawDelta,
                        Kind = ChangeKind.Shrunk,
                        Note = (recSub > 0 || lostSub > 0) ? "已剔除覆盖变化子目录影响" : ""
                    };
                }
            }

            return result;
        }

        private static bool TryGetSize(Snapshot snap, string rawKey, string normKey, out long value) {
            if (snap.Sizes.TryGetValue(rawKey, out value)) return true;
            if (!string.Equals(rawKey, normKey, StringComparison.OrdinalIgnoreCase) && snap.Sizes.TryGetValue(normKey, out value)) {
                return true;
            }
            value = 0;
            return false;
        }

        private static HashSet<string> BuildSkippedSet(Snapshot snap) {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (snap == null || snap.SkippedEntries == null) return set;
            for (int i = 0; i < snap.SkippedEntries.Count; i++) {
                SkipEntry se = snap.SkippedEntries[i];
                if (string.IsNullOrEmpty(se.Path)) continue;
                string norm = PathUtil.NormalizeOrRaw(se.Path);
                if (norm.Length > 3) set.Add(norm);
            }
            return set;
        }

        private static bool IsPathOrAncestorIn(string normalizedPath, HashSet<string> set) {
            if (set.Count == 0) return false;
            for (string cur = normalizedPath; !string.IsNullOrEmpty(cur) && cur.Length > 3; cur = PathUtil.ParentDirectory(cur)) {
                if (set.Contains(cur)) return true;
            }
            return false;
        }

        private static string FindHighestSkippedAncestor(string normalizedPath, HashSet<string> set) {
            string highest = normalizedPath;
            for (string cur = normalizedPath; !string.IsNullOrEmpty(cur) && cur.Length > 3; cur = PathUtil.ParentDirectory(cur)) {
                if (set.Contains(cur)) highest = cur;
            }
            return highest;
        }

        private static List<KeyValuePair<string, long>> FilterTopMostRoots(Dictionary<string, long> map) {
            var sorted = map.OrderBy(kv => kv.Key.Length).ToList();
            var kept = new List<KeyValuePair<string, long>>();
            var keptSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < sorted.Count; i++) {
                string p = sorted[i].Key;
                bool underKept = false;
                for (string anc = PathUtil.ParentDirectory(p); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                    if (keptSet.Contains(anc)) { underKept = true; break; }
                }
                if (!underKept) {
                    keptSet.Add(p);
                    kept.Add(sorted[i]);
                }
            }
            return kept;
        }

        private static void PropagateToAncestors(string childNorm, long bytes, Dictionary<string, long> target) {
            for (string anc = PathUtil.ParentDirectory(childNorm); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                long prev;
                target.TryGetValue(anc, out prev);
                target[anc] = prev + bytes;
            }
        }

        private static List<DirChange> DeduplicateByTree(
            List<DirChange> raw,
            int maxStored,
            out int totalMatchedCount,
            out bool truncated) {

            totalMatchedCount = 0;
            truncated = false;
            if (raw == null || raw.Count == 0) return new List<DirChange>();

            // Map normalized path -> magnitude
            var byNorm = new Dictionary<string, DirChange>(raw.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < raw.Count; i++) {
                string norm = PathUtil.NormalizeOrRaw(raw[i].Path);
                if (!byNorm.ContainsKey(norm)) {
                    byNorm[norm] = raw[i];
                }
            }

            // O(N * depth) computation of maximum qualifying descendant magnitude
            var maxDesc = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byNorm) {
                long mag = Math.Abs(kv.Value.DeltaBytes);
                for (string anc = PathUtil.ParentDirectory(kv.Key); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                    if (!byNorm.ContainsKey(anc)) continue;
                    long cur;
                    if (!maxDesc.TryGetValue(anc, out cur) || mag > cur) {
                        maxDesc[anc] = mag;
                    }
                }
            }

            // Exclude ancestors whose growth/shrinkage is >= 85% explained by a more informative descendant
            var eligible = new List<KeyValuePair<string, DirChange>>(byNorm.Count);
            foreach (var kv in byNorm) {
                long mag = Math.Abs(kv.Value.DeltaBytes);
                long descMag;
                if (maxDesc.TryGetValue(kv.Key, out descMag) && descMag >= mag * 0.85) {
                    continue;
                }
                eligible.Add(kv);
            }

            eligible.Sort(delegate(KeyValuePair<string, DirChange> x, KeyValuePair<string, DirChange> y) {
                long mx = Math.Abs(x.Value.DeltaBytes);
                long my = Math.Abs(y.Value.DeltaBytes);
                int cmp = my.CompareTo(mx);
                if (cmp != 0) return cmp;
                cmp = y.Key.Length.CompareTo(x.Key.Length);
                if (cmp != 0) return cmp;
                return StringComparer.OrdinalIgnoreCase.Compare(x.Key, y.Key);
            });

            var selected = new List<DirChange>();
            var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selectedAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < eligible.Count; i++) {
                string norm = eligible[i].Key;
                // Skip if an already-selected descendant exists (meaning norm is an ancestor of a selected item)
                if (selectedAncestors.Contains(norm)) continue;

                // Skip if an already-selected ancestor exists
                bool hasSelectedAncestor = false;
                for (string anc = PathUtil.ParentDirectory(norm); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                    if (selectedPaths.Contains(anc)) {
                        hasSelectedAncestor = true;
                        break;
                    }
                }
                if (hasSelectedAncestor) continue;

                selectedPaths.Add(norm);
                for (string anc = PathUtil.ParentDirectory(norm); !string.IsNullOrEmpty(anc) && anc.Length > 3; anc = PathUtil.ParentDirectory(anc)) {
                    selectedAncestors.Add(anc);
                }

                totalMatchedCount++;
                if (selected.Count < maxStored) {
                    selected.Add(eligible[i].Value);
                } else {
                    truncated = true;
                }
            }

            return selected;
        }

        private static void DetectLikelyRenames(List<DirChange> increased, List<DirChange> removed) {
            if (increased.Count == 0 || removed.Count == 0) return;

            var addedList = increased.Where(x => x.Kind == ChangeKind.Added && x.NewBytes >= Local.MB).ToList();
            if (addedList.Count == 0) return;

            var matchedRemoved = new HashSet<int>();
            for (int i = 0; i < addedList.Count; i++) {
                DirChange add = addedList[i];
                string addParent = PathUtil.ParentDirectory(PathUtil.NormalizeOrRaw(add.Path));
                int matchIdx = -1;
                int candidates = 0;

                for (int j = 0; j < removed.Count; j++) {
                    if (matchedRemoved.Contains(j)) continue;
                    DirChange rem = removed[j];
                    string remParent = PathUtil.ParentDirectory(PathUtil.NormalizeOrRaw(rem.Path));
                    if (!string.Equals(addParent, remParent, StringComparison.OrdinalIgnoreCase)) continue;

                    long diff = Math.Abs(add.NewBytes - rem.OldBytes);
                    long tol = Math.Max(4096L, (long)(rem.OldBytes * 0.01));
                    if (diff <= tol) {
                        matchIdx = j;
                        candidates++;
                    }
                }

                if (candidates == 1 && matchIdx >= 0) {
                    matchedRemoved.Add(matchIdx);
                    DirChange rem = removed[matchIdx];
                    add.RelatedPath = rem.Path;
                    rem.RelatedPath = add.Path;
                    string addRenameNote = "疑似从「" + PathUtil.LeafName(rem.Path) + "」改名";
                    string remRenameNote = "疑似已改名为「" + PathUtil.LeafName(add.Path) + "」";
                    add.Note = string.IsNullOrEmpty(add.Note) ? addRenameNote : (add.Note + " · " + addRenameNote);
                    rem.Note = string.IsNullOrEmpty(rem.Note) ? remRenameNote : (rem.Note + " · " + remRenameNote);
                }
            }
        }
    }

    public static class TrendBuilder {
        public static DateTime WeekStartMonday(DateTime date) {
            int offset = ((int)date.DayOfWeek + 6) % 7;
            return date.Date.AddDays(-offset);
        }

        public static List<WeeklyTrendGroup> Build(List<Snapshot> history) {
            var weeks = new List<WeeklyTrendGroup>();
            if (history == null || history.Count == 0) return weeks;

            // Ensure descending order by Time
            var ordered = history.OrderByDescending(s => s.Time).ToList();
            var byDay = ordered.GroupBy(s => s.Time.Date)
                .OrderByDescending(g => g.Key)
                .ToList();

            var byWeek = ordered.GroupBy(s => WeekStartMonday(s.Time))
                .OrderByDescending(g => g.Key);

            foreach (var wk in byWeek) {
                Snapshot newest = wk.First();
                Snapshot oldest = wk.Last();
                bool singleWeek = wk.Count() <= 1 || newest.Time == oldest.Time;
                var group = new WeeklyTrendGroup {
                    WeekStart = wk.Key,
                    WeekEnd = wk.Key.AddDays(6),
                    FirstSampleTime = oldest.Time,
                    LastSampleTime = newest.Time,
                    IsSingleSample = singleWeek,
                    UsedDelta = singleWeek ? 0 : ((newest.Total - newest.Free) - (oldest.Total - oldest.Free))
                };

                var weekDays = byDay.Where(d => d.Key >= wk.Key && d.Key < wk.Key.AddDays(7)).ToList();
                foreach (var dayGroup in weekDays) {
                    Snapshot dNewest = dayGroup.First();
                    Snapshot dOldest = dayGroup.Last();
                    bool singleDay = dayGroup.Count() <= 1 || dNewest.Time == dOldest.Time;
                    group.Days.Add(new DailyTrendRow {
                        Date = dayGroup.Key,
                        FirstTime = dOldest.Time,
                        LastTime = dNewest.Time,
                        SampleCount = dayGroup.Count(),
                        IsSingleSample = singleDay,
                        LatestFree = dNewest.Free,
                        LatestTotal = dNewest.Total,
                        UsedDelta = singleDay ? 0 : ((dNewest.Total - dNewest.Free) - (dOldest.Total - dOldest.Free))
                    });
                }

                if (group.Days.Count >= 2) {
                    int spanDays = (int)(group.Days.First().Date - group.Days.Last().Date).TotalDays + 1;
                    group.MissingDaysInSpan = Math.Max(0, spanDays - group.Days.Count);
                }

                weeks.Add(group);
            }

            return weeks;
        }
    }
}
