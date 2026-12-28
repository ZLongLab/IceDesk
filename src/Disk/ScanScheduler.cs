using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ice {
    public enum ScanAttemptOutcome {
        None = 0,
        Succeeded = 1,
        Degraded = 2,
        Failed = 3,
        Cancelled = 4
    }

    public sealed class DriveScheduleRecord {
        public string Drive = "";
        public DateTime LastValidBaselineTime = DateTime.MinValue;
        public long LastValidBaselineFree;
        public DateTime LastAttemptTime = DateTime.MinValue;
        public DateTime RetryNotBefore = DateTime.MinValue;
        public ScanAttemptOutcome LastOutcome = ScanAttemptOutcome.None;
    }

    /// <summary>
    /// Per-drive scan scheduler separating valid comparison baselines from scan attempts and retry cooldowns.
    /// Prevents degraded/failed/cancelled scans from triggering 60-second rescan loops or dragging healthy drives,
    /// gates free-space drop triggers during cooldowns, and persists retry state across restarts.
    /// </summary>
    public sealed class ScanScheduler {
        private const string ScheduleFileName = "scan.schedule";

        public static readonly TimeSpan DegradedBackoff = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan FailedBackoff = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan CancelledBackoff = TimeSpan.FromMinutes(20);
        public static readonly TimeSpan MinAutoDropInterval = TimeSpan.FromMinutes(20);

        private readonly Dictionary<string, DriveScheduleRecord> _records =
            new Dictionary<string, DriveScheduleRecord>(StringComparer.OrdinalIgnoreCase);

        public DriveScheduleRecord GetOrCreate(string drive) {
            string key = NormalizeDriveKey(drive);
            DriveScheduleRecord rec;
            if (!_records.TryGetValue(key, out rec)) {
                rec = new DriveScheduleRecord { Drive = key };
                _records[key] = rec;
            }
            return rec;
        }

        private static string NormalizeDriveKey(string drive) {
            if (string.IsNullOrWhiteSpace(drive)) return "C";
            return drive.Trim().Substring(0, 1).ToUpperInvariant();
        }

        public void HydrateFromDisk(IEnumerable<string> drives) {
            LoadPersistedSchedule();

            if (drives == null) return;
            foreach (string raw in drives) {
                string d = NormalizeDriveKey(raw);
                DriveScheduleRecord rec = GetOrCreate(d);

                SnapshotLoadBatch<Snapshot> batch = Snapshot.LatestBaselineSafe(d, 0);
                if (batch.Value != null && batch.Value.IsBaselineEligible) {
                    rec.LastValidBaselineTime = batch.Value.Time;
                    rec.LastValidBaselineFree = batch.Value.Free;
                    if (batch.Value.Time > rec.LastAttemptTime) {
                        rec.LastAttemptTime = batch.Value.Time;
                        rec.LastOutcome = ScanAttemptOutcome.Succeeded;
                    }
                }

                if (batch.LatestDegradedObservation != null) {
                    DateTime obsTime = batch.LatestDegradedObservation.Time;
                    if (obsTime > rec.LastValidBaselineTime && obsTime >= rec.LastAttemptTime) {
                        rec.LastAttemptTime = obsTime;
                        rec.LastOutcome = ScanAttemptOutcome.Degraded;
                        DateTime minRetry = obsTime.Add(DegradedBackoff);
                        if (minRetry > rec.RetryNotBefore) {
                            rec.RetryNotBefore = minRetry;
                        }
                    }
                }
            }
        }

        public void SetValidBaseline(string drive, DateTime time, long freeBytes) {
            DriveScheduleRecord rec = GetOrCreate(drive);
            rec.LastValidBaselineTime = time;
            rec.LastValidBaselineFree = freeBytes;
        }

        public void RecordAttempt(string drive, ScanAttemptOutcome outcome, DateTime attemptTime, Snapshot validSnapshot = null) {
            DriveScheduleRecord rec = GetOrCreate(drive);
            rec.LastAttemptTime = attemptTime;
            rec.LastOutcome = outcome;

            if (outcome == ScanAttemptOutcome.Succeeded) {
                rec.RetryNotBefore = DateTime.MinValue;
                if (validSnapshot != null) {
                    rec.LastValidBaselineTime = validSnapshot.Time;
                    rec.LastValidBaselineFree = validSnapshot.Free;
                } else {
                    rec.LastValidBaselineTime = attemptTime;
                }
            } else if (outcome == ScanAttemptOutcome.Degraded) {
                rec.RetryNotBefore = attemptTime.Add(DegradedBackoff);
            } else if (outcome == ScanAttemptOutcome.Failed) {
                rec.RetryNotBefore = attemptTime.Add(FailedBackoff);
            } else if (outcome == ScanAttemptOutcome.Cancelled) {
                rec.RetryNotBefore = attemptTime.Add(CancelledBackoff);
            }

            PersistSchedule();
        }

        public DateTime GetNextDueForDrive(string drive, DateTime now, int intervalHours, bool onBattery, bool batteryThrottle) {
            DriveScheduleRecord rec = GetOrCreate(drive);
            int effectiveHours = (batteryThrottle && onBattery) ? Math.Min(24, intervalHours * 2) : intervalHours;

            DateTime regularDue;
            if (rec.LastValidBaselineTime == DateTime.MinValue) {
                regularDue = now;
            } else {
                regularDue = rec.LastValidBaselineTime.AddHours(effectiveHours);
            }

            if (rec.RetryNotBefore != DateTime.MinValue) {
                if (rec.LastOutcome == ScanAttemptOutcome.Failed || rec.LastOutcome == ScanAttemptOutcome.Degraded) {
                    // Honor the promised independent retry time for failed (15m) or degraded (30m) drives,
                    // even when an early manual scan happened shortly after a valid baseline.
                    return rec.RetryNotBefore;
                }
                // Cancelled outcome acts strictly as a minimum cooldown floor without forcing an earlier extra scan.
                if (rec.RetryNotBefore > regularDue) {
                    return rec.RetryNotBefore;
                }
            }
            return regularDue;
        }

        public DateTime ComputeNextTime(IEnumerable<string> drives, DateTime now, int intervalHours, bool onBattery, bool batteryThrottle) {
            DateTime earliest = DateTime.MaxValue;
            foreach (string d in drives) {
                DateTime due = GetNextDueForDrive(d, now, intervalHours, onBattery, batteryThrottle);
                if (due < earliest) earliest = due;
            }
            return earliest == DateTime.MaxValue ? now.AddHours(Math.Max(1, intervalHours)) : earliest;
        }

        public List<string> GetDueDrives(
            IEnumerable<string> drives,
            DateTime now,
            int intervalHours,
            long freeDropThresholdBytes,
            IDriveProvider driveProvider,
            bool onBattery,
            bool batteryThrottle) {

            var dueList = new List<string>();
            if (drives == null) return dueList;

            foreach (string raw in drives) {
                string d = NormalizeDriveKey(raw);
                DriveScheduleRecord rec = GetOrCreate(d);
                DateTime scheduledDue = GetNextDueForDrive(d, now, intervalHours, onBattery, batteryThrottle);

                if (now >= scheduledDue) {
                    dueList.Add(d);
                    continue;
                }

                // Respect retry cooldown and battery throttle before evaluating free-space drop trigger
                if (batteryThrottle && onBattery) continue;
                if (rec.RetryNotBefore != DateTime.MinValue && now < rec.RetryNotBefore) continue;
                if (rec.LastValidBaselineTime == DateTime.MinValue) continue;

                DateTime lastActivity = rec.LastAttemptTime > rec.LastValidBaselineTime
                    ? rec.LastAttemptTime
                    : rec.LastValidBaselineTime;
                if (now - lastActivity < MinAutoDropInterval) continue;

                if (driveProvider != null) {
                    try {
                        DriveStatusInfo st = driveProvider.GetDriveStatus(d);
                        if (st != null && st.Available && rec.LastValidBaselineFree - st.FreeBytes >= freeDropThresholdBytes) {
                            dueList.Add(d);
                        }
                    } catch { }
                }
            }

            return dueList;
        }

        private static bool IsValidDateTicks(long ticks) {
            return ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks;
        }

        private void LoadPersistedSchedule() {
            string raw = Local.Read(ScheduleFileName, "");
            if (string.IsNullOrWhiteSpace(raw)) return;

            string[] lines = raw.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++) {
                try {
                    string[] parts = lines[i].Split('|');
                    if (parts.Length < 4) {
                        Local.Log("[WARN] scan.schedule line " + (i + 1) + " malformed column count");
                        continue;
                    }
                    string rawDrive = (parts[0] ?? "").Trim();
                    if (rawDrive.Length == 0 || !((rawDrive[0] >= 'A' && rawDrive[0] <= 'Z') || (rawDrive[0] >= 'a' && rawDrive[0] <= 'z'))) {
                        Local.Log("[WARN] scan.schedule line " + (i + 1) + " invalid drive key");
                        continue;
                    }

                    long attemptTicks, retryTicks;
                    int outcomeInt;
                    if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out attemptTicks)
                        || !IsValidDateTicks(attemptTicks)) {
                        Local.Log("[WARN] scan.schedule line " + (i + 1) + " invalid attemptTicks ignored");
                        continue;
                    }
                    if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out retryTicks)
                        || !IsValidDateTicks(retryTicks)) {
                        Local.Log("[WARN] scan.schedule line " + (i + 1) + " invalid retryTicks ignored");
                        continue;
                    }
                    if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out outcomeInt)
                        || !Enum.IsDefined(typeof(ScanAttemptOutcome), outcomeInt)) {
                        Local.Log("[WARN] scan.schedule line " + (i + 1) + " invalid outcome ignored");
                        continue;
                    }

                    DriveScheduleRecord rec = GetOrCreate(rawDrive);
                    rec.LastAttemptTime = attemptTicks > 0 ? new DateTime(attemptTicks) : DateTime.MinValue;
                    rec.RetryNotBefore = retryTicks > 0 ? new DateTime(retryTicks) : DateTime.MinValue;
                    rec.LastOutcome = (ScanAttemptOutcome)outcomeInt;
                } catch (Exception ex) {
                    Local.LogError("ScanScheduler.LoadPersistedSchedule line " + (i + 1), ex);
                }
            }
        }

        private void PersistSchedule() {
            try {
                var lines = new List<string>(_records.Count);
                foreach (var kv in _records.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)) {
                    DriveScheduleRecord r = kv.Value;
                    lines.Add(r.Drive + "|"
                        + r.LastAttemptTime.Ticks.ToString(CultureInfo.InvariantCulture) + "|"
                        + r.RetryNotBefore.Ticks.ToString(CultureInfo.InvariantCulture) + "|"
                        + ((int)r.LastOutcome).ToString(CultureInfo.InvariantCulture));
                }
                Local.Save(ScheduleFileName, string.Join("\r\n", lines) + (lines.Count > 0 ? "\r\n" : ""));
            } catch (Exception ex) {
                Local.LogError("ScanScheduler.PersistSchedule", ex);
            }
        }
    }
}
