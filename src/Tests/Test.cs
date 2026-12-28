using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;

namespace Ice {
    internal sealed class MockRecycler : IRecycleService {
        public bool Available = true;
        public int Calls;
        public List<string> RecycledPaths = new List<string>();
        public string TempTrashDir;

        public MockRecycler(string trashDir) {
            TempTrashDir = trashDir;
            Directory.CreateDirectory(trashDir);
        }

        public RecycleResult SendToRecycleBin(string path, Func<bool> preDeleteValidator) {
            Calls++;
            if (!Available) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.RecycleBinUnavailable,
                    Message = "模拟回收站不可用，已停止（未永久删除）"
                };
            }
            if (preDeleteValidator != null && !preDeleteValidator()) {
                return new RecycleResult {
                    Outcome = RecycleOutcome.IdentityChanged,
                    Message = "删除前复核拦截"
                };
            }
            string dest = Path.Combine(TempTrashDir, Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(path));
            File.Move(path, dest);
            RecycledPaths.Add(path);
            return new RecycleResult {
                Outcome = RecycleOutcome.Success,
                Message = "模拟回收成功"
            };
        }
    }

    internal sealed class MockNotificationPresenter : INotificationPresenter {
        public readonly List<string> ShownTitles = new List<string>();
        public readonly List<string> ShownDetails = new List<string>();

        public void ShowBalloon(int timeoutMs, string title, string detail) {
            ShownTitles.Add(title);
            ShownDetails.Add(detail);
        }
    }

    internal sealed class TestProcessProbe : IProcessProbe {
        public bool Running = true;
        public bool IsCodexHostRunning(string source) { return Running; }
        public bool FocusCodexWindow() { return Running; }
    }

    internal sealed class MockDropDriveProvider : IDriveProvider {
        private readonly long _freeC, _freeD;
        public MockDropDriveProvider(long freeC, long freeD) { _freeC = freeC; _freeD = freeD; }
        public string[] GetDriveLetters() { return new string[] { "C", "D" }; }
        public DriveStatusInfo GetDriveStatus(string driveLetter) {
            bool isC = string.Equals(driveLetter, "C", StringComparison.OrdinalIgnoreCase);
            return new DriveStatusInfo { Drive = driveLetter, Available = true, FreeBytes = isC ? _freeC : _freeD, TotalBytes = 100000L * Local.MB, Kind = DriveType.Fixed };
        }
        public bool DirectoryExists(string path) { return false; }
        public bool FileExists(string path) { return false; }
        public string LegacyReportsDirectory { get { return null; } }
    }

    public class Test {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private static int _passed;

        private static void Assert(bool cond, string message) {
            if (!cond) throw new Exception("FAIL: " + message);
            _passed++;
            Console.WriteLine("PASS " + message);
        }

        private static string Ev(string t) {
            return "{\"timestamp\":\"" + DateTime.UtcNow.ToString("o") + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"" + t + "\"}}";
        }

        private static string EvAt(DateTime utc, string cat, string payloadInner) {
            return "{\"timestamp\":\"" + utc.ToString("o") + "\",\"type\":\"" + cat + "\",\"payload\":{" + payloadInner + "}}";
        }

        public static int Main(string[] args) {
            try {
                Exec(args);
                Console.WriteLine("ALL TESTS PASSED (" + _passed + " assertions)");
                return 0;
            } catch (Exception e) {
                Console.WriteLine(e.GetType().Name + " " + e.Message);
                if (e.InnerException != null) Console.WriteLine(e.InnerException.Message);
                Console.WriteLine(e.StackTrace);
                return 1;
            }
        }

        private static string NewTempDir(string prefix) {
            string dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SafeDeleteDir(string dir) {
            try {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, true);
            } catch { }
        }

        private static void Exec(string[] args) {
            if (args.Length > 0 && args[0] != "--bench") {
                Local.Data = args[0];
                foreach (string drive in new string[] { "C", "D" }) {
                    Snapshot x = Snapshot.LatestSafe(drive, 2).Value;
                    if (x != null) {
                        Console.WriteLine("Snapshot {0} v{1} files {2} folders {3} free {4}",
                            drive, x.FormatVersion, x.Files, x.Sizes.Count, Local.Size(x.Free));
                    }
                }
                return;
            }

            // 1. Original 13 assertions (preserved 100% in an isolated %TEMP% directory!)
            RunOriginalAssertions();

            // 2. Batch 1 tests: Items 01, 02, 03
            TestItem01_ProtectionSafety();
            TestItem02_DuplicateSafetyAndHardLinks();
            TestItem03_UnifiedDataIsolation();

            // 3. Batch 2 tests: Items 04, 05, 06, 07, 08
            TestItem04_PerRequestApprovals();
            TestItem05_ProgressVsHeartbeatAndResilience();
            TestItem06_NotificationIsolationAndFastTurn();
            TestItem07_CoverageComparabilityAndLegacy3201();
            TestItem08_ExactCountsNetChangesAndTrends();

            // 4. Batch 3 tests: Items 09, 10, 11, 12
            TestItem09_ScannerControlsAndTelemetry();
            TestItem10_LargeScalePerformanceAndCorruptSkip();
            TestItem11_MultiMonitorAndDpiPositioning();
            TestItem12_LogSanitizationAndRotation();
        }

        private static void RunOriginalAssertions() {
            string tmp = NewTempDir("IceTestOrig");
            try {
                Local.Data = tmp;
                SnapshotCache.Clear();

                var t1 = new Tail();
                string f = Local.FileAt("test.jsonl");
                File.WriteAllText(f, Ev("task_started") + "\n" + Ev("request_user_input"));
                t1.Read(f);
                Assert(t1.Item.State == "运行中", "ignore partial line");

                File.AppendAllText(f, "\n");
                t1.Read(f);
                Assert(t1.Item.State == "等待确认", "approval");

                t1.Accept(Ev("user_input_response"));
                Assert(t1.Item.State == "运行中", "resume");

                t1.Item.Last = DateTime.Now.AddMinutes(-20);
                Assert(t1.Item.Stale(10), "idle");

                t1.Accept(Ev("task_complete"));
                Assert(t1.Item.State == "已完成" && t1.Item.Done == 1, "complete");

                t1.Accept(Ev("task_started"));
                t1.Accept(Ev("turn_aborted"));
                Assert(!t1.Item.Active && t1.Item.Done == 1, "cancel");

                var replay = new Tail();
                replay.Accept(Ev("task_started"));
                string ask = Ev("function_call")
                    .Replace("event_msg", "response_item")
                    .Replace("\"function_call\"", "\"function_call\",\"name\":\"request_user_input_async\"");
                replay.Accept(ask);
                Assert(replay.Item.State == "等待确认", "async wait");

                replay.Accept(Ev("message")
                    .Replace("event_msg", "response_item")
                    .Replace("\"message\"", "\"message\",\"role\":\"user\",\"content\":\"<send_user_message_question_reply>\""));
                Assert(replay.Item.State == "运行中", "async reply");

                var a = new Snapshot { Drive = @"C:\", Time = DateTime.Now.AddDays(-2) };
                var b = new Snapshot { Drive = @"C:\", Time = DateTime.Now };
                a.Sizes[@"C:\work"] = 1;
                b.Sizes[@"C:\work"] = 1234567890;
                b.Sizes[@"C:\work\large"] = 1234567800;
                a.Write();
                b.Write();
                Assert(Snapshot.Latest("C").Sizes.Count == 2 && Snapshot.History("C").Count == 2, "snapshot round trip");

                Assert(Snapshot.Growth(a, b, Local.MB).Single().Key.EndsWith("large")
                    && !Snapshot.Growth(a, b, 2000 * Local.MB).Any()
                    && !Snapshot.Growth(null, b, 1).Any(), "threshold and nesting");

                Assert(Guard.Locked(@"D:\VMs\Example\a.zip")
                    && Guard.Locked(@"D:\Research\Example\test.zip")
                    && Guard.Locked(@"D:\课程实验\test.zip")
                    && !Guard.Locked(@"D:\Downloads\test.zip"), "protected");

                var scan = new Scan();
                foreach (string s in new string[] { "a.zip", "b.zip", "c.zip" }) {
                    string file = Local.FileAt(s);
                    File.WriteAllText(file, s == "c.zip" ? "4321" : "1234");
                    scan.Packs.Add(new Candidate(file, "压缩包", 4));
                }
                scan.Identify();
                Assert(scan.S.Items.Count == 2 && scan.S.Items.All(c => c.Kind == "重复文件"), "identical hash only");

                Local.Save("protected.txt", @"D:\Downloads");
                Assert(Guard.Locked(@"D:\Downloads\a.zip"), "custom protection");
            } finally {
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem01_ProtectionSafety() {
            string tmp = NewTempDir("IceTest01");
            try {
                Local.Data = tmp;

                // 1) FirstUse state
                ProtectionSnapshot s0 = Guard.Reload();
                Assert(s0.Status == ProtectionStatus.FirstUse && s0.CanCleanup, "01 first use healthy");

                // 2) Valid empty file
                Local.Save("protected.txt", "");
                ProtectionSnapshot sEmpty = Guard.Reload();
                Assert(sEmpty.Status == ProtectionStatus.ValidEmpty && sEmpty.CanCleanup, "01 valid empty list");

                // 3) Add custom path with trailing slash & test sibling prefix isolation
                ProtectionSaveResult addRes = Guard.AddCustomRoot(@"D:\MyData\\\", sEmpty.Version);
                Assert(addRes.Outcome == ProtectionSaveOutcome.Saved && addRes.Snapshot.Status == ProtectionStatus.Valid, "01 add custom normalized");
                Assert(Guard.Locked(@"D:\MyData\sub\file.zip"), "01 custom dir locked");
                Assert(!Guard.Locked(@"D:\MyData2\file.zip"), "01 sibling prefix not falsely locked");

                // 4) Exclusive file lock -> keeps last valid custom protection AND disables cleanup & save!
                FileVersionStamp vBeforeLock = addRes.Snapshot.Version;
                using (var fs = new FileStream(Local.FileAt("protected.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                    ProtectionSnapshot lockedSnap = Guard.Reload();
                    Assert(lockedSnap.Status == ProtectionStatus.FileLocked && !lockedSnap.CanCleanup && !lockedSnap.CanModify, "01 exclusive lock pauses cleanup");
                    Assert(Guard.Locked(@"D:\MyData\sub\file.zip"), "01 retains last valid custom list while locked");
                    ProtectionSaveResult blockedSave = Guard.AddCustomRoot(@"D:\Other", vBeforeLock);
                    Assert(blockedSave.Outcome == ProtectionSaveOutcome.BlockedByReadError, "01 blocks overwrite save while locked");
                }

                // 5) After releasing lock -> recovers and entries remain intact!
                ProtectionSnapshot recovered = Guard.Reload();
                Assert(recovered.Status == ProtectionStatus.Valid && recovered.CanCleanup && recovered.CustomRoots.Contains(@"D:\MyData"), "01 recovers intact after unlock");

                // 6) Optimistic concurrency conflict check (external edit must not be overwritten)
                FileVersionStamp staleVer = recovered.Version;
                File.AppendAllText(Local.FileAt("protected.txt"), "D:\\ExternalEntry\r\n", Encoding.UTF8);
                ProtectionSaveResult conflict = Guard.AddCustomRoot(@"D:\Another", staleVer);
                Assert(conflict.Outcome == ProtectionSaveOutcome.VersionConflict, "01 optimistic version conflict detected");
                Assert(Guard.Locked(@"D:\ExternalEntry\x.zip"), "01 external edit preserved");

                // 7) Corrupt format detection (bad UTF-8 bytes + malformed non-rooted line)
                File.WriteAllBytes(Local.FileAt("protected.txt"), new byte[] { 0xFF, 0xFE, 0x80, 0x81 });
                ProtectionSnapshot badUtf8 = Guard.Reload();
                Assert(badUtf8.Status == ProtectionStatus.CorruptFormat && !badUtf8.CanCleanup, "01 corrupt UTF-8 detected");
                Assert(Guard.Locked(@"D:\MyData\a.zip"), "01 keeps last valid cache during corruption");

                File.WriteAllText(Local.FileAt("protected.txt"), "relative\\bad\\path\r\n", Encoding.UTF8);
                ProtectionSnapshot badPath = Guard.Reload();
                Assert(badPath.Status == ProtectionStatus.CorruptFormat && !badPath.CanCleanup, "01 malformed relative line detected");

                // 8) Unexpected missing (meta/bak present while protected.txt deleted!)
                File.Delete(Local.FileAt("protected.txt"));
                ProtectionSnapshot missing = Guard.Reload();
                Assert(missing.Status == ProtectionStatus.UnexpectedMissing && !missing.CanCleanup, "01 unexpected missing detected");

                // 9) Drive root protection ("D:\" and "D:")
                Local.Save("protected.txt", "D:\\\r\n");
                ProtectionSnapshot rootSnap = Guard.Reload();
                Assert(rootSnap.IsHealthy && Guard.Locked(@"D:\") && Guard.Locked(@"D:\Anything\test.zip") && !Guard.Locked(@"C:\Temp\test.zip"), "01 drive root protection");
            } finally {
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem02_DuplicateSafetyAndHardLinks() {
            string tmp = NewTempDir("IceTest02");
            string work = NewTempDir("IceTest02Files");
            string trash = NewTempDir("IceTest02Trash");
            try {
                Guard.TestBypassBuiltinPrefix = work;
                Local.Data = tmp;
                Local.Save("protected.txt", "");
                Guard.Reload();

                // Create two genuinely distinct duplicate files
                string fA = Path.Combine(work, "dup_a.zip");
                string fB = Path.Combine(work, "dup_b.zip");
                byte[] payload = Encoding.UTF8.GetBytes(new string('X', 2048));
                File.WriteAllBytes(fA, payload);
                File.WriteAllBytes(fB, payload);

                // Create a hard link pair pointing to the SAME physical file
                string hlOrig = Path.Combine(work, "hard_orig.zip");
                string hlLink = Path.Combine(work, "hard_link.zip");
                byte[] hlData = Encoding.UTF8.GetBytes(new string('H', 4096));
                File.WriteAllBytes(hlOrig, hlData);
                bool hlCreated = CreateHardLinkW(hlLink, hlOrig, IntPtr.Zero);
                Assert(hlCreated, "02 create NTFS hard link");

                // Scan.Identify must mark fA & fB as duplicates, and MUST NOT mark hard links as duplicates!
                var sc = new Scan();
                sc.Packs.Add(new Candidate(fA, "压缩包", payload.Length));
                sc.Packs.Add(new Candidate(fB, "压缩包", payload.Length));
                sc.Packs.Add(new Candidate(hlOrig, "压缩包", hlData.Length));
                sc.Packs.Add(new Candidate(hlLink, "压缩包", hlData.Length));
                sc.Identify();

                var dups = sc.S.Items.Where(c => c.Kind == "重复文件").ToList();
                Assert(dups.Count == 2 && dups.All(c => c.FileName == fA || c.FileName == fB), "02 hard links excluded from duplicates");

                // Direct VerifyDuplicate on hard link pair must fail with HardLinkConflict
                string hlHash = Guard.Digest(hlOrig);
                var hlCand1 = new Candidate(hlOrig, "重复文件", hlData.Length) { Hash = hlHash };
                var hlCand2 = new Candidate(hlLink, "重复文件", hlData.Length) { Hash = hlHash };
                DuplicateVerifyResult hlVerify = Guard.VerifyDuplicate(hlCand1, hlCand2);
                Assert(!hlVerify.IsVerified && hlVerify.FailureReason == RecycleOutcome.HardLinkConflict, "02 verify rejects hard links");

                Candidate candA = dups.First(c => c.FileName == fA);
                Candidate candB = dups.First(c => c.FileName == fB);
                var coord = new DuplicateCoordinator();
                var recycler = new MockRecycler(trash);

                // Test 1: Group busy / concurrent click blocked
                Assert(coord.TryAcquireGroup(candA.Hash), "02 acquire group lock");
                RecycleResult busyRes = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true);
                Assert(busyRes.Outcome == RecycleOutcome.GroupBusy && File.Exists(fA), "02 concurrent group submit rejected");
                coord.ReleaseGroup(candA.Hash);

                // Test 2: User cancel -> untouched
                RecycleResult cancelRes = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => false);
                Assert(cancelRes.Outcome == RecycleOutcome.Cancelled && File.Exists(fA), "02 user cancel keeps file");

                // Test 3: Target replaced AFTER hash verification -> IdentityChanged, untouched!
                RecycleResult swappedTarget = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true, delegate {
                    string tempSwap = Path.Combine(work, "swap.tmp");
                    File.WriteAllBytes(tempSwap, payload);
                    File.Delete(fA);
                    File.Move(tempSwap, fA); // Different FileIndex / MTime!
                });
                Assert(swappedTarget.Outcome == RecycleOutcome.IdentityChanged && File.Exists(fA), "02 TOCTOU target replacement blocked");

                // Test 4: Backup deleted AFTER hash verification -> BackupChanged, untouched!
                string backupStash = Path.Combine(work, "stash_b.zip");
                RecycleResult missingBackup = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true, delegate {
                    File.Move(fB, backupStash);
                });
                File.Move(backupStash, fB);
                Assert(missingBackup.Outcome == RecycleOutcome.BackupChanged && File.Exists(fA), "02 TOCTOU backup deletion blocked");

                // Test 5: Protection added AFTER hash verification -> Protected, untouched!
                RecycleResult protAdded = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true, delegate {
                    Local.Save("protected.txt", work + "\r\n");
                });
                Assert(protAdded.Outcome == RecycleOutcome.Protected && File.Exists(fA), "02 protection added mid-flight blocked");
                Local.Save("protected.txt", "");
                Guard.Reload();

                // Test 6: Recycle Bin unavailable -> stops, NEVER permanently deletes!
                recycler.Available = false;
                RecycleResult noBin = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true);
                Assert(noBin.Outcome == RecycleOutcome.RecycleBinUnavailable && File.Exists(fA), "02 unavailable recycle bin stops safely");
                recycler.Available = true;

                // Test 7: Clean verified recycle succeeds AND snapshot sync demotes remaining copy!
                RecycleResult okRes = coord.ExecuteVerifiedRecycle(candA, candB, recycler, () => true);
                Assert(okRes.Succeeded && !File.Exists(fA) && File.Exists(fB) && recycler.RecycledPaths.Count == 1, "02 clean verified recycle succeeds");

                DrivePanel.SyncSnapshotAfterRecycle(sc.S, candA);
                Assert(!sc.S.Items.Any(c => c.Kind == "重复文件"), "02 remaining lone copy demoted from duplicates");
            } finally {
                Guard.TestBypassBuiltinPrefix = null;
                SafeDeleteDir(tmp);
                SafeDeleteDir(work);
                SafeDeleteDir(trash);
            }
        }

        private static void TestItem03_UnifiedDataIsolation() {
            string tmp = NewTempDir("IceTest03");
            try {
                // Dev source directory detection must redirect repo root, build/, and dist/ away from source folder
                string devDir = Path.Combine(tmp, "FakeRepo");
                string devBuild = Path.Combine(devDir, "build");
                string devDist = Path.Combine(devDir, "dist");
                Directory.CreateDirectory(devBuild);
                Directory.CreateDirectory(devDist);
                File.WriteAllText(Path.Combine(devDir, "build.ps1"), "# build");
                Assert(Local.IsDevSourceDirectory(devDir), "03 detects dev source directory");
                Assert(Local.IsDevSourceDirectory(devBuild), "03 detects build subdir inside repo");
                Assert(Local.IsDevSourceDirectory(devDist), "03 detects dist subdir inside repo");
                Assert(!Local.ResolveDefaultDataDirFor(devDist).StartsWith(devDir, StringComparison.OrdinalIgnoreCase),
                    "03 dist inside repo never defaults to repo-local data");

                string prodDir = Path.Combine(tmp, "DeployedApp");
                Directory.CreateDirectory(prodDir);
                Assert(!Local.IsDevSourceDirectory(prodDir), "03 detects deployed directory");
                Assert(string.Equals(Local.ResolveDefaultDataDirFor(prodDir), Path.Combine(prodDir, "data"), StringComparison.OrdinalIgnoreCase),
                    "03 standalone deploy defaults to local data dir");

                // CLI /data: override
                string customData = Path.Combine(tmp, "CustomData");
                Local.ConfigureFromArgs(new string[] { "/disk", "/data:" + customData });
                Assert(string.Equals(Local.Data, customData, StringComparison.OrdinalIgnoreCase), "03 CLI /data override works");
            } finally {
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem04_PerRequestApprovals() {
            DateTime utc = DateTime.UtcNow;
            var t = new Tail();
            t.Accept(EvAt(utc, "event_msg", "\"type\":\"task_started\",\"turn_id\":\"turn-A\""));

            // 1) Two concurrent exec_approval_request with distinct call_ids
            t.Accept(EvAt(utc.AddSeconds(1), "event_msg", "\"type\":\"exec_approval_request\",\"turn_id\":\"turn-A\",\"call_id\":\"c1\""));
            t.Accept(EvAt(utc.AddSeconds(2), "event_msg", "\"type\":\"exec_approval_request\",\"turn_id\":\"turn-A\",\"call_id\":\"c2\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 2, "04 two concurrent approvals tracked");

            // 2) Out-of-order reply c2 -> still waiting for c1!
            t.Accept(EvAt(utc.AddSeconds(3), "event_msg", "\"type\":\"exec_approval_response\",\"turn_id\":\"turn-A\",\"call_id\":\"c2\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 1, "04 out-of-order reply keeps remaining request");

            // 3) Duplicate reply c2 -> still waiting for c1!
            t.Accept(EvAt(utc.AddSeconds(4), "event_msg", "\"type\":\"exec_approval_response\",\"turn_id\":\"turn-A\",\"call_id\":\"c2\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 1, "04 duplicate ack does not clear other request");

            // 4) Reply c1 -> finally running!
            t.Accept(EvAt(utc.AddSeconds(5), "event_msg", "\"type\":\"exec_approval_response\",\"turn_id\":\"turn-A\",\"call_id\":\"c1\""));
            Assert(t.Item.State == "运行中" && t.Item.PendingCount == 0, "04 resumes only when last approval resolved");

            // 5) request_user_input NOT cleared by unrelated exec_command_begin!
            t.Accept(EvAt(utc.AddSeconds(6), "event_msg", "\"type\":\"request_user_input\",\"turn_id\":\"turn-A\",\"call_id\":\"u1\""));
            t.Accept(EvAt(utc.AddSeconds(7), "event_msg", "\"type\":\"exec_command_begin\",\"turn_id\":\"turn-A\",\"call_id\":\"bg99\""));
            t.Accept(EvAt(utc.AddSeconds(8), "event_msg", "\"type\":\"exec_command_end\",\"turn_id\":\"turn-A\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 1, "04 unrelated background exec does not clear user input");

            // 6) Regular prose containing <send_user_message_question_reply> must NOT clear waiting!
            t.Accept(EvAt(utc.AddSeconds(9), "response_item", "\"type\":\"message\",\"role\":\"assistant\",\"content\":\"Explain <send_user_message_question_reply> tag\""));
            t.Accept(EvAt(utc.AddSeconds(10), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":\"What does <send_user_message_question_reply> do?\""));
            Assert(t.Item.State == "等待确认", "04 prose mentioning reply tag does not clear waiting");

            // 7) Async accepted ack with whitespace must NOT clear waiting!
            t.Accept(EvAt(utc.AddSeconds(11), "response_item", "\"type\":\"function_call\",\"name\":\"request_user_input_async\",\"call_id\":\"qa1\""));
            t.Accept(EvAt(utc.AddSeconds(12), "response_item", "\"type\":\"function_call_output\",\"call_id\":\"qa1\",\"output\":\"{ \\\"accepted\\\" : true }\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 2, "04 async accepted ack keeps waiting");

            // 8) Cross-turn late event from older turn-OLD must NOT affect turn-A!
            t.Accept(EvAt(utc.AddSeconds(13), "event_msg", "\"type\":\"user_input_response\",\"turn_id\":\"turn-OLD\",\"call_id\":\"u1\""));
            t.Accept(EvAt(utc.AddSeconds(14), "event_msg", "\"type\":\"task_complete\",\"turn_id\":\"turn-OLD\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 2, "04 cross-turn late events ignored");

            // 9) Structured replies resolve u1 and qa1
            t.Accept(EvAt(utc.AddSeconds(15), "event_msg", "\"type\":\"user_input_response\",\"turn_id\":\"turn-A\",\"call_id\":\"u1\""));
            Assert(t.Item.State == "等待确认" && t.Item.PendingCount == 1, "04 resolving u1 leaves qa1 pending");

            t.Accept(EvAt(utc.AddSeconds(16), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":\"<send_user_message_question_reply call_id=\\\"qa1\\\">yes</send_user_message_question_reply>\""));
            Assert(t.Item.State == "运行中" && t.Item.PendingCount == 0, "04 structured reply resolves qa1 and resumes");

            // 10) Real Codex ArrayList content blocks + questionItemId JSON array + duplicate sub-questions + malformed tag rejection
            var realTail = new Tail();
            realTail.Accept(EvAt(utc, "event_msg", "\"type\":\"task_started\",\"turn_id\":\"turn-R\""));
            realTail.Accept(EvAt(utc.AddSeconds(1), "response_item", "\"type\":\"function_call\",\"name\":\"request_user_input_async\",\"call_id\":\"call_A\""));
            realTail.Accept(EvAt(utc.AddSeconds(2), "response_item", "\"type\":\"function_call_output\",\"call_id\":\"call_A\",\"output\":\"{\\\"accepted\\\":true}\""));
            realTail.Accept(EvAt(utc.AddSeconds(3), "response_item", "\"type\":\"function_call\",\"name\":\"request_user_input_async\",\"call_id\":\"call_B\""));
            realTail.Accept(EvAt(utc.AddSeconds(4), "response_item", "\"type\":\"function_call_output\",\"call_id\":\"call_B\",\"output\":\"{\\\"accepted\\\":true}\""));
            Assert(realTail.Item.PendingCount == 2, "04 real async schema holds 2 pending");

            // Invalid prefix tag, unclosed tag, and non-empty unattributed body must all be ignored
            realTail.Accept(EvAt(utc.AddSeconds(5), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":\"<send_user_message_question_reply_book>example\""));
            realTail.Accept(EvAt(utc.AddSeconds(6), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":\"<send_user_message_question_reply>unclosed text\""));
            realTail.Accept(EvAt(utc.AddSeconds(6.5), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":\"<send_user_message_question_reply>unattributed free text</send_user_message_question_reply>\""));
            Assert(realTail.Item.PendingCount == 2, "04 malformed, unclosed, and unattributed reply tags ignored");

            // Unrelated call_id must NOT clear call_A or call_B
            string unrelatedBody = "[{\\\"questionItemId\\\":\\\"[\\\\\\\"request_user_input_async\\\\\\\",\\\\\\\"call_OTHER\\\\\\\",\\\\\\\"0\\\\\\\"]\\\",\\\"answer\\\":\\\"x\\\"}]";
            realTail.Accept(EvAt(utc.AddSeconds(7), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"<send_user_message_question_reply>\\n" + unrelatedBody + "\\n</send_user_message_question_reply>\"}]"));
            Assert(realTail.Item.PendingCount == 2, "04 unrelated questionItemId rejected");

            // Real ArrayList reply answering 2 sub-questions of call_B -> deduplicated, pending 2 -> 1
            string replyB = "[{\\\"questionItemId\\\":\\\"[\\\\\\\"request_user_input_async\\\\\\\",\\\\\\\"call_B\\\\\\\",\\\\\\\"0\\\\\\\"]\\\",\\\"answer\\\":\\\"ok\\\"},{\\\"questionItemId\\\":\\\"[\\\\\\\"request_user_input_async\\\\\\\",\\\\\\\"call_B\\\\\\\",\\\\\\\"1\\\\\\\"]\\\",\\\"answer\\\":\\\"ok2\\\"}]";
            realTail.Accept(EvAt(utc.AddSeconds(8), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"<send_user_message_question_reply>\\n" + replyB + "\\n</send_user_message_question_reply>\"}]"));
            Assert(realTail.Item.PendingCount == 1 && realTail.Item.State == "等待确认", "04 ArrayList questionItemId reply resolves call_B only");

            // Reply call_A -> pending 1 -> 0, resumes running
            string replyA = "[{\\\"questionItemId\\\":\\\"[\\\\\\\"request_user_input_async\\\\\\\",\\\\\\\"call_A\\\\\\\",\\\\\\\"0\\\\\\\"]\\\",\\\"answer\\\":\\\"ok\\\"}]";
            realTail.Accept(EvAt(utc.AddSeconds(9), "response_item", "\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"<send_user_message_question_reply>\\n" + replyA + "\\n</send_user_message_question_reply>\"}]"));
            Assert(realTail.Item.PendingCount == 0 && realTail.Item.State == "运行中", "04 ArrayList questionItemId reply resolves call_A and resumes");
        }

        private static void TestItem05_ProgressVsHeartbeatAndResilience() {
            string tmp = NewTempDir("IceTest05");
            try {
                DateTime baseLocal = new DateTime(2026, 12, 28, 23, 55, 0, DateTimeKind.Local);
                var clock = new FixedClock(baseLocal);
                var tail = new Tail(clock);

                // 1) Token_count heartbeat must NOT reset LastProgress / Stale!
                tail.Accept(EvAt(baseLocal.AddHours(-1).ToUniversalTime(), "event_msg", "\"type\":\"task_started\",\"turn_id\":\"t1\""));
                Assert(tail.Item.Stale(10, baseLocal, DateTime.MinValue), "05 stale before heartbeat");

                tail.Accept(EvAt(baseLocal.AddSeconds(-5).ToUniversalTime(), "event_msg", "\"type\":\"token_count\",\"turn_id\":\"t1\""));
                Assert(tail.Item.LastEvent > tail.Item.LastProgress, "05 heartbeat updates LastEvent only");
                Assert(tail.Item.Stale(10, baseLocal, DateTime.MinValue), "05 heartbeat does not hide stuck task");

                // 2) Resume grace period suppresses stale alert right after sleep wake
                DateTime graceUntil = baseLocal.AddSeconds(90);
                Assert(!tail.Item.Stale(10, baseLocal.AddSeconds(30), graceUntil), "05 wake grace suppresses stale");
                Assert(tail.Item.Stale(10, baseLocal.AddSeconds(95), graceUntil), "05 stale fires after grace window");

                // 3) Waiting for approval never triggers stale
                tail.Accept(EvAt(baseLocal.AddSeconds(-2).ToUniversalTime(), "event_msg", "\"type\":\"exec_approval_request\",\"call_id\":\"a1\""));
                tail.Item.LastProgress = baseLocal.AddHours(-1);
                Assert(!tail.Item.Stale(10, baseLocal, DateTime.MinValue), "05 waiting approval never marked stale");
                tail.Accept(EvAt(baseLocal.ToUniversalTime(), "event_msg", "\"type\":\"exec_approval_response\",\"call_id\":\"a1\""));

                // 4) Real progress event clears stale
                tail.Accept(EvAt(baseLocal.ToUniversalTime(), "event_msg", "\"type\":\"exec_command_output_delta\",\"turn_id\":\"t1\""));
                Assert(!tail.Item.Stale(10, baseLocal, DateTime.MinValue), "05 real progress resets stale");

                // 5) Cross-midnight preserves active session and resets Done cleanly
                string sessBase = Path.Combine(tmp, ".codex");
                string dayDir = Path.Combine(sessBase, "sessions", "2026", "12", "28");
                Directory.CreateDirectory(dayDir);
                string guid = Guid.NewGuid().ToString();
                string logFile = Path.Combine(dayDir, "rollout-20261228-" + guid + ".jsonl");
                File.WriteAllText(logFile,
                    EvAt(baseLocal.AddMinutes(-4).ToUniversalTime(), "event_msg", "\"type\":\"task_started\",\"turn_id\":\"m0\"") + "\n"
                    + EvAt(baseLocal.AddMinutes(-3).ToUniversalTime(), "event_msg", "\"type\":\"task_complete\",\"turn_id\":\"m0\"") + "\n"
                    + EvAt(baseLocal.AddMinutes(-1).ToUniversalTime(), "event_msg", "\"type\":\"task_started\",\"turn_id\":\"m1\"") + "\n");

                var probe = new TestProcessProbe { Running = true };
                var sessions = new Sessions(clock, probe) { Base = sessBase };
                SessionPollResult rBefore = sessions.PollWithEvents();
                Assert(rBefore.Turns.Count == 1 && rBefore.Turns[0].State == "运行中" && rBefore.Turns[0].Done == 1, "05 pre-midnight state");

                // Cross midnight to 00:05 next day
                clock.Set(new DateTime(2026, 12, 29, 0, 5, 0, DateTimeKind.Local));
                SessionPollResult rAfter = sessions.PollWithEvents();
                Assert(rAfter.Turns.Count == 1 && rAfter.Turns[0].State == "运行中" && rAfter.Turns[0].Done == 0, "05 cross-midnight keeps active running and resets Done");

                // 6) Same-name file replacement (different FileIndex, LARGER size!) detected as rotation
                string rotatedTmp = Path.Combine(dayDir, "replacement.tmp");
                File.WriteAllText(rotatedTmp,
                    EvAt(clock.UtcNow, "event_msg", "\"type\":\"task_started\",\"turn_id\":\"rot1\"") + "\n"
                    + EvAt(clock.UtcNow.AddSeconds(1), "event_msg", "\"type\":\"agent_message\",\"turn_id\":\"rot1\",\"text\":\"" + new string('z', 600) + "\"") + "\n"
                    + EvAt(clock.UtcNow.AddSeconds(2), "event_msg", "\"type\":\"task_complete\",\"turn_id\":\"rot1\"") + "\n");
                File.Delete(logFile);
                File.Move(rotatedTmp, logFile);
                SessionPollResult rRot = sessions.PollWithEvents();
                Assert(rRot.Turns.Count == 1 && rRot.Turns[0].State == "已完成" && rRot.Turns[0].Done == 1, "05 same-name larger file replacement detected");

                // 7) Old conversation revived -> returns to 运行中, then Codex crashes -> 状态未知 (NOT 已完成!)
                File.AppendAllText(logFile, EvAt(clock.UtcNow.AddSeconds(5), "event_msg", "\"type\":\"task_started\",\"turn_id\":\"revived\"") + "\n");
                SessionPollResult rRev = sessions.PollWithEvents();
                Assert(rRev.Turns[0].State == "运行中", "05 old conversation revived");

                probe.Running = false;
                // Advance in normal 25s poll intervals past the 90s wake grace window & 60s silence -> host exit detected!
                for (int step = 0; step < 4; step++) {
                    clock.Advance(TimeSpan.FromSeconds(25));
                    sessions.PollWithEvents();
                }
                SessionPollResult rCrash = sessions.PollWithEvents();
                Assert(rCrash.Turns[0].State == "状态未知", "05 Codex abnormal exit marked unknown (not completed)");

                // 8) Active session whose log file vanishes -> 状态未知
                probe.Running = true;
                File.AppendAllText(logFile, EvAt(clock.UtcNow, "event_msg", "\"type\":\"task_started\",\"turn_id\":\"vanish\"") + "\n");
                sessions.PollWithEvents();
                File.Delete(logFile);
                SessionPollResult rVanish = sessions.PollWithEvents();
                Assert(rVanish.Turns.Any(x => x.State == "状态未知"), "05 vanished log transitions active session to unknown");
            } finally {
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem06_NotificationIsolationAndFastTurn() {
            var clock = new FixedClock(new DateTime(2026, 12, 28, 15, 0, 0));
            var presenter = new MockNotificationPresenter();
            var nm = new NotificationManager(presenter, clock, 7500);

            var clicks = new List<string>();
            nm.Enqueue("Codex · 任务已完成", "会话 A", "Codex", "sessA", delegate { clicks.Add("sessA"); }, "sessA|complete|t1", false);
            nm.Enqueue("Codex · 任务已完成", "会话 B", "Codex", "sessB", delegate { clicks.Add("sessB"); }, "sessB|complete|t1", false);
            nm.Enqueue("Codex · 有一个问题等你确认", "会话 C", "Codex", "sessC", delegate { clicks.Add("sessC"); }, "sessC|wait|t1", false);

            // Duplicate key must be suppressed
            bool dupAccepted = nm.Enqueue("Codex · 任务已完成", "会话 A 重复", "Codex", "sessA", delegate { clicks.Add("dup"); }, "sessA|complete|t1", false);
            Assert(!dupAccepted, "06 completion dedupe blocks duplicate alert");

            // Only first balloon is shown initially; active target must NOT be overwritten by B or C!
            Assert(presenter.ShownTitles.Count == 1 && nm.Active.TargetId == "sessA" && nm.QueuedCount == 2, "06 second notification queued without overwriting first");

            nm.HandleBalloonClicked(); // Clicks A -> automatically shows B
            nm.HandleBalloonClicked(); // Clicks B -> automatically shows C
            nm.HandleBalloonClicked(); // Clicks C
            Assert(clicks.SequenceEqual(new string[] { "sessA", "sessB", "sessC" }), "06 each notification click routes to exact target");

            // Silenced mode suppresses balloon display
            int beforeSilent = presenter.ShownTitles.Count;
            nm.Enqueue("Codex · 静音测试", "x", "Codex", "sessD", delegate { clicks.Add("sessD"); }, "silent-key", true);
            Assert(presenter.ShownTitles.Count == beforeSilent, "06 silent mode suppresses balloon");

            // Disk C and D simultaneous alerts stay separate
            clicks.Clear();
            nm.Enqueue("C 盘告警", "C", "Disk", "C", delegate { clicks.Add("C"); }, "disk|C|1", false);
            nm.Enqueue("D 盘告警", "D", "Disk", "D", delegate { clicks.Add("D"); }, "disk|D|1", false);
            nm.HandleBalloonClicked();
            nm.HandleBalloonClicked();
            Assert(clicks.SequenceEqual(new string[] { "C", "D" }), "06 C and D disk alerts never cross-wire");

            // Fast task_complete immediately followed by task_started in same batch still emits Completed event!
            var fastTail = new Tail(clock);
            fastTail.Item.Id = "fast-sess";
            fastTail.Accept(EvAt(clock.UtcNow, "event_msg", "\"type\":\"task_started\",\"turn_id\":\"fast-1\""));
            fastTail.Accept(EvAt(clock.UtcNow.AddSeconds(1), "event_msg", "\"type\":\"task_complete\",\"turn_id\":\"fast-1\""));
            fastTail.Accept(EvAt(clock.UtcNow.AddSeconds(2), "event_msg", "\"type\":\"task_started\",\"turn_id\":\"fast-2\""));
            List<TurnEvent> evs = fastTail.DrainEvents();
            Assert(fastTail.Item.State == "运行中" && evs.Count == 1 && evs[0].Kind == TurnEventKind.Completed && evs[0].TurnKey == "fast-1",
                "06 fast complete followed immediately by new turn still emits completion event");

            // Delayed HandleBalloonClosed right after Tick() timeout AND 3s+ later must NOT skip next queued notification B!
            var nmLate = new NotificationManager(new MockNotificationPresenter(), clock, 7500);
            nmLate.Enqueue("A", "A", "Codex", "A", null);
            nmLate.Enqueue("B", "B", "Codex", "B", null);
            nmLate.Enqueue("C", "C", "Codex", "C", null);
            clock.Advance(TimeSpan.FromSeconds(8));
            nmLate.Tick();
            Assert(nmLate.Active != null && nmLate.Active.TargetId == "B", "06 timeout advances A to B");
            clock.Advance(TimeSpan.FromSeconds(3));
            nmLate.Tick();
            nmLate.HandleBalloonClosed(); // Late close for A arriving 3s after timeout
            Assert(nmLate.Active != null && nmLate.Active.TargetId == "B", "06 late close 3s after timeout does not skip B");
            nmLate.HandleBalloonClosed(); // Genuine close for B
            Assert(nmLate.Active != null && nmLate.Active.TargetId == "C", "06 subsequent close advances B to C");

            // Ambiguous delayed click while timed-out balloon is unacknowledged falls back to list instead of opening wrong session!
            var lateClicks = new List<string>();
            int fallbackOpened = 0;
            var nmAmb = new NotificationManager(new MockNotificationPresenter(), clock, 7500);
            nmAmb.FallbackClickAction = delegate { fallbackOpened++; };
            nmAmb.Enqueue("A", "A", "Codex", "A", delegate { lateClicks.Add("A"); });
            string idA = nmAmb.Active.Id;
            nmAmb.Enqueue("B", "B", "Codex", "B", delegate { lateClicks.Add("B"); });
            clock.Advance(TimeSpan.FromSeconds(8));
            nmAmb.Tick(); // A times out -> B active, _unackedTimedOutCount == 1
            nmAmb.HandleBalloonClicked(); // Ambiguous anonymous click!
            Assert(fallbackOpened == 1 && lateClicks.Count == 0 && nmAmb.Active != null && nmAmb.Active.TargetId == "B",
                "06 ambiguous delayed click opens fallback list without misrouting to B");
            // Explicit ID click still routes accurately to A without skipping B
            nmAmb.HandleNotificationClicked(idA);
            Assert(lateClicks.SequenceEqual(new string[] { "A" }) && nmAmb.Active != null && nmAmb.Active.TargetId == "B",
                "06 explicit ID click routes accurately to A");

            // Post-idle late callback guard: A times out while queue is empty, 0.5s later B/C enqueue, 1s later A's late click/close arrives
            foreach (bool isClick in new bool[] { true, false }) {
                string opened = "none";
                var nmIdle = new NotificationManager(new MockNotificationPresenter(), clock, 7500);
                nmIdle.FallbackClickAction = delegate { opened = "fallback"; };
                nmIdle.Enqueue("A", "A", "Codex", "A", delegate { opened = "A"; });
                clock.Advance(TimeSpan.FromSeconds(8));
                nmIdle.Tick(); // A times out while queue empty
                clock.Advance(TimeSpan.FromMilliseconds(500));
                nmIdle.Enqueue("B", "B", "Codex", "B", delegate { opened = "B"; });
                nmIdle.Enqueue("C", "C", "Codex", "C", delegate { opened = "C"; });
                clock.Advance(TimeSpan.FromMilliseconds(500));
                if (isClick) nmIdle.HandleBalloonClicked(); else nmIdle.HandleBalloonClosed();
                Assert(nmIdle.Active != null && nmIdle.Active.TargetId == "B" && (!isClick || opened == "fallback"),
                    "06 post-idle late " + (isClick ? "click" : "close") + " preserves B safely");
            }

            // Unacked timeout expires after bounded retention (30s) so DND ghosts do not permanently block clicks
            string afterDnd = "none";
            var nmDnd = new NotificationManager(new MockNotificationPresenter(), clock, 7500);
            nmDnd.FallbackClickAction = delegate { afterDnd = "fallback"; };
            nmDnd.Enqueue("A", "A", "Codex", "A", delegate { afterDnd = "A"; });
            clock.Advance(TimeSpan.FromSeconds(8));
            nmDnd.Tick();
            clock.Advance(TimeSpan.FromSeconds(35)); // past 30s retention
            nmDnd.Enqueue("Fresh", "Fresh", "Codex", "Fresh", delegate { afterDnd = "Fresh"; });
            nmDnd.HandleBalloonClicked();
            Assert(afterDnd == "Fresh", "06 stale unacked timeout expires cleanly after retention window");

            // Privacy/silence purge drops queued plaintext titles immediately and does not replay after privacy off
            bool isPriv = false;
            var nmPriv = new NotificationManager(new MockNotificationPresenter(), clock, 7500);
            nmPriv.IsSilencedProvider = delegate { return isPriv; };
            nmPriv.Enqueue("B", "meeting1", "Codex", "B", null);
            nmPriv.Enqueue("C", "SECRET-TITLE", "Codex", "C", null);
            isPriv = true;
            nmPriv.ClearPendingAndActive();
            nmPriv.HandleBalloonClosed();
            Assert(nmPriv.Active == null && nmPriv.QueuedCount == 0, "06 privacy mode purges active and queued notifications");
            isPriv = false;
            nmPriv.HandleBalloonClosed();
            Assert(nmPriv.Active == null, "06 turning off privacy never replays purged private notifications");
        }

        private static void TestItem07_CoverageComparabilityAndLegacy3201() {
            string tmp = NewTempDir("IceTest07");
            try {
                Local.Data = tmp;
                SnapshotCache.Clear();

                // 1) Legacy 3201 snapshot backward compatibility
                string legacyPath = Local.FileAt("D-20261220-120000000.ice");
                using (var f = File.Create(legacyPath))
                using (var z = new GZipStream(f, CompressionLevel.Fastest))
                using (var w = new BinaryWriter(z)) {
                    w.Write(3201);
                    w.Write(@"D:\");
                    w.Write(new DateTime(2026, 12, 20, 12, 0, 0).Ticks);
                    w.Write(100L * 1024L * Local.MB);
                    w.Write(500L * 1024L * Local.MB);
                    w.Write(12345L);
                    w.Write(5);
                    w.Write(2);
                    w.Write(1);
                    w.Write(@"D:\a.zip"); w.Write("压缩包"); w.Write(200L * Local.MB); w.Write("");
                    w.Write(2);
                    w.Write(@"D:\"); w.Write(400L * 1024L * Local.MB);
                    w.Write(@"D:\Work"); w.Write(5000L * Local.MB);
                }

                Snapshot loaded3201 = Snapshot.Load(legacyPath, 2);
                Assert(loaded3201.FormatVersion == 3201 && !loaded3201.CoverageKnown && loaded3201.ScanDurationMs == -1 && loaded3201.Sizes[@"D:\Work"] == 5000L * Local.MB,
                    "07 legacy 3201 snapshot compatible with unknown metadata sentinels");

                // 2) Skipped directory becomes readable -> RecoveredReadable (NOT +2000 MB growth!), parent marked CoverageChanged!
                var s1 = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-3), Total = 500L * 1024L * Local.MB, Free = 200L * 1024L * Local.MB };
                s1.Sizes[@"D:\"] = 10000L * Local.MB;
                s1.Sizes[@"D:\Parent"] = 5000L * Local.MB;
                s1.Sizes[@"D:\OldName"] = 1200L * Local.MB;
                s1.Sizes[@"D:\WillLock"] = 1500L * Local.MB;
                s1.SkippedEntries.Add(new SkipEntry(@"D:\Parent\Locked2G", SkipReason.AccessDenied, 5));

                var s2 = new Snapshot { Drive = @"D:\", Time = DateTime.Now, Total = 500L * 1024L * Local.MB, Free = 199500L * Local.MB };
                s2.Sizes[@"D:\"] = 12500L * Local.MB;
                s2.Sizes[@"D:\Parent"] = 7000L * Local.MB;            // +2000 MB purely from Locked2G recovering!
                s2.Sizes[@"D:\Parent\Locked2G"] = 2000L * Local.MB;   // recovered readable!
                s2.Sizes[@"D:\NewName"] = 1200L * Local.MB;           // renamed from OldName!
                s2.Sizes[@"D:\BrandNew"] = 500L * Local.MB;           // genuinely new!
                s2.SkippedEntries.Add(new SkipEntry(@"D:\WillLock", SkipReason.AccessDenied, 5));

                GrowthReport rep = SnapshotComparer.Compare(s1, s2, Local.MB);
                Assert(!rep.Increased.Any(c => c.Path.Equals(@"D:\Parent\Locked2G", StringComparison.OrdinalIgnoreCase)),
                    "07 recovered readable dir NOT reported as growth");
                Assert(!rep.Increased.Any(c => c.Path.Equals(@"D:\Parent", StringComparison.OrdinalIgnoreCase)),
                    "07 ancestor of recovered dir NOT falsely alerted");
                Assert(rep.Uncomparable.Any(c => c.Path.Equals(@"D:\Parent\Locked2G", StringComparison.OrdinalIgnoreCase) && c.Kind == ChangeKind.RecoveredReadable),
                    "07 recovered readable classified in Uncomparable");
                Assert(rep.Uncomparable.Any(c => c.Path.Equals(@"D:\WillLock", StringComparison.OrdinalIgnoreCase) && c.Kind == ChangeKind.BecameUnreadable),
                    "07 newly unreadable dir NOT misclassified as removed");
                Assert(rep.Added.Any(c => c.Path.Equals(@"D:\BrandNew", StringComparison.OrdinalIgnoreCase)),
                    "07 genuinely new dir classified as Added");
                Assert(rep.Added.Any(c => c.Path.Equals(@"D:\NewName", StringComparison.OrdinalIgnoreCase) && c.RelatedPath.Equals(@"D:\OldName", StringComparison.OrdinalIgnoreCase)),
                    "07 directory rename annotated");

                // 3) Scan quality degradation check + persisted baseline separation across restarts!
                var degraded = new Snapshot { Drive = @"D:\", Time = DateTime.Now, IsPartial = true };
                Assert(SnapshotComparer.EvaluateScanQuality(s1, degraded).IsDegraded, "07 partial scan flagged degraded");

                // Simulate 10000 -> 1000 -> 10000 MB logical collapse with constant Windows used space
                string bDir = NewTempDir("IceTest07Base");
                try {
                    Local.Data = bDir;
                    SnapshotCache.Clear();
                    var gSnap = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-4), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                    gSnap.Sizes[@"D:\"] = 10000L * Local.MB;
                    gSnap.Sizes[@"D:\project"] = 9000L * Local.MB;
                    for (int i = 1; i <= 36; i++) gSnap.Sizes[@"D:\Dir" + i] = Local.MB;
                    gSnap.Write();

                    var bSnap = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-2), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                    bSnap.Sizes[@"D:\"] = 1000L * Local.MB;
                    for (int i = 1; i <= 36; i++) bSnap.Sizes[@"D:\Dir" + i] = Local.MB;
                    bSnap.Write();
                    Assert(bSnap.IsDegraded, "07 degraded observation marked on write");

                    // Clear cache to simulate process restart: LatestBaselineSafe must still pick gSnap!
                    SnapshotCache.Clear();
                    SnapshotLoadBatch<Snapshot> afterRestart = Snapshot.LatestBaselineSafe("D", 2);
                    Assert(afterRestart.Value != null && afterRestart.Value.Time == gSnap.Time && afterRestart.DegradedSkipped == 1,
                        "07 degraded observation skipped across restart preserving valid baseline");

                    var rSnap = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-1), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                    rSnap.Sizes[@"D:\"] = 10000L * Local.MB;
                    rSnap.Sizes[@"D:\project"] = 9000L * Local.MB;
                    for (int i = 1; i <= 36; i++) rSnap.Sizes[@"D:\Dir" + i] = Local.MB;
                    Assert(SnapshotComparer.Compare(afterRestart.Value, rSnap, 1024L * Local.MB).TotalIncreasedCount == 0,
                        "07 recovered scan vs preserved valid baseline triggers 0 false alerts");

                    // Legacy 3201 baseline with skips must exclude uncertain additions from definite alerts
                    var legacy3201 = new Snapshot { FormatVersion = 3201, Drive = @"D:\", Time = DateTime.Now.AddHours(-2), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000, Skips = 9 };
                    legacy3201.Sizes[@"D:\"] = 1000L * Local.MB;
                    for (int i = 1; i <= 36; i++) legacy3201.Sizes[@"D:\Dir" + i] = Local.MB;
                    GrowthReport legRep = SnapshotComparer.Compare(legacy3201, rSnap, 1024L * Local.MB);
                    Assert(legRep.TotalIncreasedCount == 0 && legRep.LegacyBaselineWarning && legRep.Uncomparable.Any(x => x.Kind == ChangeKind.UncertainAdded),
                        "07 legacy 3201 with skips classifies uncertain additions as Uncomparable not definite alerts");

                    // Direct child comparability (used by Details view) matches overview rules
                    var childMap = SnapshotComparer.CompareDirectChildren(s1, s2, new List<string> { @"D:\Parent\Locked2G" }, Local.MB);
                    Assert(childMap.ContainsKey(@"D:\Parent\Locked2G") && childMap[@"D:\Parent\Locked2G"].Kind == ChangeKind.RecoveredReadable,
                        "07 Details child comparability identifies RecoveredReadable");
                    var legacyChildMap = SnapshotComparer.CompareDirectChildren(legacy3201, rSnap, new List<string> { @"D:\project" }, Local.MB);
                    Assert(legacyChildMap.ContainsKey(@"D:\project") && legacyChildMap[@"D:\project"].Kind == ChangeKind.UncertainAdded,
                        "07 Details child comparability identifies legacy 3201 UncertainAdded");

                    // Upgrade boundary: 3201 -> 3203 and 3202 -> 3203 first degraded scan must persist IsDegraded=true!
                    foreach (int oldVer in new int[] { 3201, 3202 }) {
                        string migDir = NewTempDir("IceTest07Mig" + oldVer);
                        try {
                            Local.Data = migDir;
                            SnapshotCache.Clear();
                            DateTime tBase = DateTime.Now.AddHours(-6);
                            string oldFile = Local.FileAt("D-" + tBase.ToString("yyyyMMdd-HHmmssfff") + ".ice");
                            using (var fs = File.Create(oldFile))
                            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                            using (var bw = new BinaryWriter(gz)) {
                                bw.Write(oldVer); bw.Write(@"D:\"); bw.Write(tBase.Ticks);
                                bw.Write(20000L * Local.MB); bw.Write(100000L * Local.MB); bw.Write(60000L);
                                bw.Write(0); bw.Write(0);
                                if (oldVer == 3202) { bw.Write(5000L); bw.Write(0L); bw.Write(0); bw.Write(0); bw.Write(""); bw.Write(false); }
                                bw.Write(0); // items
                                bw.Write(42);
                                bw.Write(@"D:\"); bw.Write(10000L * Local.MB);
                                bw.Write(@"D:\project"); bw.Write(9000L * Local.MB);
                                for (int i = 1; i <= 40; i++) { bw.Write(@"D:\Dir" + i); bw.Write(25L * Local.MB); }
                                if (oldVer == 3202) bw.Write(0);
                            }

                            var degradedAfterUpgrade = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-3), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                            degradedAfterUpgrade.Sizes[@"D:\"] = 1000L * Local.MB;
                            for (int i = 1; i <= 40; i++) degradedAfterUpgrade.Sizes[@"D:\Dir" + i] = 25L * Local.MB;
                            degradedAfterUpgrade.Write();
                            Assert(degradedAfterUpgrade.IsDegraded, "07 " + oldVer + " -> 3203 first degraded scan persisted as degraded");

                            SnapshotCache.Clear();
                            Snapshot picked = Snapshot.LatestBaselineSafe("D", 2).Value;
                            Assert(picked != null && picked.FormatVersion == oldVer, "07 " + oldVer + " -> 3203 restart still picks legacy baseline");
                            var rec = new Snapshot { Drive = @"D:\", Time = DateTime.Now, Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                            rec.Sizes[@"D:\"] = 10000L * Local.MB;
                            rec.Sizes[@"D:\project"] = 9000L * Local.MB;
                            for (int i = 1; i <= 40; i++) rec.Sizes[@"D:\Dir" + i] = 25L * Local.MB;
                            Assert(SnapshotComparer.Compare(picked, rec, 1024L * Local.MB).TotalIncreasedCount == 0,
                                "07 " + oldVer + " -> 3203 recovery produces 0 false alerts");

                            // Truncated legacy payload (readable header, broken directory table) must skip to earlier complete legacy baseline!
                            DateTime tTrunc = tBase.AddHours(1);
                            string truncFile = Local.FileAt("D-" + tTrunc.ToString("yyyyMMdd-HHmmssfff") + ".ice");
                            using (var fs = File.Create(truncFile))
                            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                            using (var bw = new BinaryWriter(gz)) {
                                bw.Write(oldVer); bw.Write(@"D:\"); bw.Write(tTrunc.Ticks);
                                bw.Write(20000L * Local.MB); bw.Write(100000L * Local.MB); bw.Write(60000L);
                                bw.Write(0); bw.Write(0);
                                if (oldVer == 3202) { bw.Write(5000L); bw.Write(0L); bw.Write(0); bw.Write(0); bw.Write(""); bw.Write(false); }
                                bw.Write(0); bw.Write(42); // Truncated before writing directory entries!
                            }
                            // Remove previous degraded file so new write tests fallback past truncFile -> oldFile
                            File.Delete(degradedAfterUpgrade.SourcePath);
                            SnapshotCache.Clear();
                            var degradedPastTrunc = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-2), Total = 100000L * Local.MB, Free = 20000L * Local.MB, Files = 60000 };
                            degradedPastTrunc.Sizes[@"D:\"] = 1000L * Local.MB;
                            for (int i = 1; i <= 40; i++) degradedPastTrunc.Sizes[@"D:\Dir" + i] = 25L * Local.MB;
                            degradedPastTrunc.Write();
                            SnapshotCache.Clear();
                            Snapshot pickedPastTrunc = Snapshot.LatestBaselineSafe("D", 2).Value;
                            Assert(degradedPastTrunc.IsDegraded && pickedPastTrunc != null && pickedPastTrunc.Time == tBase,
                                "07 " + oldVer + " truncated payload skipped during Write and baseline selection");
                        } finally {
                            SafeDeleteDir(migDir);
                        }
                    }
                } finally {
                    SafeDeleteDir(bDir);
                }
            } finally {
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem08_ExactCountsNetChangesAndTrends() {
            // 1) 90 independent directories each growing by 2 GB -> exact count 90 (not truncated to 80!)
            var a = new Snapshot { Drive = @"D:\", Time = DateTime.Now.AddHours(-3), Total = 1000L * 1024L * Local.MB, Free = 600L * 1024L * Local.MB };
            var b = new Snapshot { Drive = @"D:\", Time = DateTime.Now, Total = 1000L * 1024L * Local.MB, Free = 420L * 1024L * Local.MB };
            a.Sizes[@"D:\"] = 400L * 1024L * Local.MB;
            b.Sizes[@"D:\"] = 580L * 1024L * Local.MB;

            for (int i = 0; i < 90; i++) {
                string p = @"D:\Dir_" + i.ToString("D3");
                a.Sizes[p] = 100L * Local.MB;
                b.Sizes[p] = 2148L * Local.MB; // +2048 MB
            }
            // Add one shrinking dir and one vanished dir
            a.Sizes[@"D:\ShrinkMe"] = 3000L * Local.MB;
            b.Sizes[@"D:\ShrinkMe"] = 1000L * Local.MB;
            a.Sizes[@"D:\GoneDir"] = 1500L * Local.MB;

            GrowthReport fullRep = SnapshotComparer.Compare(a, b, 1024L * Local.MB);
            Assert(fullRep.TotalIncreasedCount == 90 && fullRep.Increased.Count == 90 && !fullRep.IsTruncated,
                "08 exact count 90 independent dirs without 80 cap");
            Assert(fullRep.Shrunk.Any(x => x.Path == @"D:\ShrinkMe") && fullRep.Removed.Any(x => x.Path == @"D:\GoneDir"),
                "08 separates shrunk and removed dirs");
            Assert(fullRep.VolumeUsedDelta == 180L * 1024L * Local.MB && fullRep.LogicalSizeDelta == 180L * 1024L * Local.MB,
                "08 separates volume net delta and logical delta");

            // Verify explicit truncation formatting when maxStoredPerCategory is smaller than real count
            GrowthReport truncRep = SnapshotComparer.Compare(a, b, 1024L * Local.MB, 80);
            Assert(truncRep.TotalIncreasedCount == 90 && truncRep.Increased.Count == 80 && truncRep.IsTruncated && truncRep.FormatAlertCount().StartsWith("至少 "),
                "08 truncated report reports exact total and '至少' indicator");

            // 2) TrendBuilder: Monday start, cross-month week, single-snapshot day, missing days
            var history = new List<Snapshot> {
                new Snapshot { Drive = @"D:\", Time = new DateTime(2027, 1, 2, 18, 0, 0), Total = 500L * 1024L * Local.MB, Free = 100L * 1024L * Local.MB }, // Sat (cross-month week starting Mon Dec 28)
                new Snapshot { Drive = @"D:\", Time = new DateTime(2027, 1, 2, 9, 0, 0),  Total = 500L * 1024L * Local.MB, Free = 101L * 1024L * Local.MB },
                new Snapshot { Drive = @"D:\", Time = new DateTime(2026, 12, 28, 10, 0, 0), Total = 500L * 1024L * Local.MB, Free = 105L * 1024L * Local.MB }, // Mon single sample!
                new Snapshot { Drive = @"D:\", Time = new DateTime(2026, 12, 27, 22, 0, 0), Total = 500L * 1024L * Local.MB, Free = 106L * 1024L * Local.MB }  // Sun belongs to previous week (Dec 21)!
            };
            List<WeeklyTrendGroup> weeks = TrendBuilder.Build(history);
            Assert(weeks.Count == 2 && weeks[0].WeekStart == new DateTime(2026, 12, 28) && weeks[1].WeekStart == new DateTime(2026, 12, 21),
                "08 trend starts weeks on Monday across month/year boundary");
            DailyTrendRow monRow = weeks[0].Days.First(d => d.Date == new DateTime(2026, 12, 28));
            Assert(monRow.IsSingleSample && monRow.UsedDelta == 0 && weeks[0].MissingDaysInSpan == 4,
                "08 single-snapshot day does not fabricate full-day change and counts missing days");
        }

        private static void TestItem09_ScannerControlsAndTelemetry() {
            string tmp = NewTempDir("IceTest09Data");
            string root = NewTempDir("IceTest09Tree");
            try {
                Local.Data = tmp;
                for (int i = 0; i < 40; i++) {
                    string sub = Path.Combine(root, "Sub_" + i);
                    Directory.CreateDirectory(sub);
                    File.WriteAllBytes(Path.Combine(sub, "f.dat"), new byte[1024]);
                }

                // Pause / Resume works cleanly
                var sc = new Scan { MinFilesForCompleteScan = 1 };
                sc.Pause();
                bool walked = false;
                var th = new Thread(new ThreadStart(delegate {
                    sc.Walk(root);
                    walked = true;
                }));
                th.Start();
                Thread.Sleep(80);
                Assert(!walked && sc.Paused, "09 scan pauses cleanly");
                sc.Resume();
                th.Join(5000);
                Assert(walked && sc.S.Files == 40, "09 scan resumes and finishes cleanly");

                // Cancel while paused aborts immediately and does NOT write .ice
                var scCancel = new Scan { MinFilesForCompleteScan = 1 };
                scCancel.Pause();
                bool gotCancel = false;
                var th2 = new Thread(new ThreadStart(delegate {
                    try { scCancel.Walk(root); }
                    catch (OperationCanceledException) { gotCancel = true; }
                }));
                th2.Start();
                Thread.Sleep(60);
                scCancel.RequestCancel();
                th2.Join(5000);
                Assert(gotCancel && Snapshot.Paths("C").Length == 0, "09 cancel aborts cleanly without writing partial snapshot");

                // Hash budget telemetry tracks unchecked candidates & reason
                string p1 = Path.Combine(root, "pkg1.zip");
                string p2 = Path.Combine(root, "pkg2.zip");
                byte[] big = new byte[4096];
                File.WriteAllBytes(p1, big);
                File.WriteAllBytes(p2, big);
                var scBudget = new Scan { HashBudgetBytes = 1024 }; // Smaller than 2*4096
                scBudget.Packs.Add(new Candidate(p1, "压缩包", big.Length));
                scBudget.Packs.Add(new Candidate(p2, "压缩包", big.Length));
                scBudget.Identify();
                Assert(scBudget.S.UncheckedDuplicateCandidates == 2 && scBudget.S.UncheckedReason.Contains("哈希预算"),
                    "09 hash budget reports unchecked candidate count and reason");

                // Per-drive ScanScheduler: degraded/failed/cancelled backoff, free-space drop gating, single-drive retry & restart persistence
                string schedDir = NewTempDir("IceTest09Sched");
                try {
                    Local.Data = schedDir;
                    DateTime t0 = new DateTime(2026, 12, 28, 17, 0, 0);
                    var sched = new ScanScheduler();
                    sched.RecordAttempt("C", ScanAttemptOutcome.Succeeded, t0, new Snapshot { Drive = @"C:\", Time = t0, Free = 80000L * Local.MB });
                    sched.SetValidBaseline("D", t0.AddHours(-4), 20000L * Local.MB);
                    sched.RecordAttempt("D", ScanAttemptOutcome.Degraded, t0, null);

                    DateTime nextAt = sched.ComputeNextTime(new string[] { "C", "D" }, t0, 3, false, true);
                    Assert(nextAt == t0.AddMinutes(30), "09 degraded D sets 30m retry backoff instead of past due time");

                    // Simulated free-space drop on D during cooldown MUST NOT bypass RetryNotBefore!
                    var dropDrives = new MockDropDriveProvider(80000L * Local.MB, 17000L * Local.MB);
                    var dueDuringCooldown = sched.GetDueDrives(new string[] { "C", "D" }, t0.AddMinutes(25), 3, 1024L * Local.MB, dropDrives, false, true);
                    Assert(dueDuringCooldown.Count == 0, "09 free-space drop respects degraded retry cooldown");

                    // At 17:30, ONLY degraded drive D is retried; healthy drive C is NOT dragged in!
                    var dueAtRetry = sched.GetDueDrives(new string[] { "C", "D" }, t0.AddMinutes(30), 3, 1024L * Local.MB, dropDrives, false, true);
                    Assert(dueAtRetry.SequenceEqual(new string[] { "D" }), "09 retry targets only abnormal drive D without rescanning healthy C");

                    // Simulated restart preserves cooldown state from disk!
                    var restarted = new ScanScheduler();
                    restarted.HydrateFromDisk(new string[] { "C", "D" });
                    restarted.SetValidBaseline("C", t0, 80000L * Local.MB);
                    restarted.SetValidBaseline("D", t0.AddHours(-4), 20000L * Local.MB);
                    Assert(restarted.ComputeNextTime(new string[] { "C", "D" }, t0.AddMinutes(5), 3, false, true) == t0.AddMinutes(30),
                        "09 restart preserves degraded cooldown and avoids immediate rescan storm");

                    // Failed and cancelled outcomes also enforce backoff
                    sched.RecordAttempt("D", ScanAttemptOutcome.Failed, t0.AddMinutes(30), null);
                    Assert(sched.GetNextDueForDrive("D", t0.AddMinutes(31), 3, false, true) == t0.AddMinutes(45),
                        "09 failed scan enforces 15m backoff");
                    sched.RecordAttempt("D", ScanAttemptOutcome.Cancelled, t0.AddMinutes(45), null);
                    Assert(sched.GetNextDueForDrive("D", t0.AddMinutes(46), 3, false, true) == t0.AddMinutes(65),
                        "09 cancelled scan enforces 20m backoff");

                    // Early manual scan (15m after valid baseline) failing/degrading honors exact promised retry time (15m / 30m)
                    var earlySched = new ScanScheduler();
                    earlySched.SetValidBaseline("D", t0.AddMinutes(-15), 20000L * Local.MB);
                    earlySched.RecordAttempt("D", ScanAttemptOutcome.Failed, t0, null);
                    Assert(earlySched.GetNextDueForDrive("D", t0, 3, false, true) == t0.AddMinutes(15)
                        && earlySched.GetDueDrives(new string[] { "D" }, t0.AddMinutes(15), 3, 1024L * Local.MB, null, false, true).SequenceEqual(new string[] { "D" }),
                        "09 early manual failed scan retries at promised +15m");
                    earlySched.RecordAttempt("D", ScanAttemptOutcome.Degraded, t0, null);
                    Assert(earlySched.GetNextDueForDrive("D", t0, 3, false, true) == t0.AddMinutes(30)
                        && earlySched.GetDueDrives(new string[] { "D" }, t0.AddMinutes(30), 3, 1024L * Local.MB, null, false, true).SequenceEqual(new string[] { "D" }),
                        "09 early manual degraded scan retries at promised +30m");
                    earlySched.RecordAttempt("D", ScanAttemptOutcome.Cancelled, t0, null);
                    Assert(earlySched.GetNextDueForDrive("D", t0, 3, false, true) == t0.AddMinutes(-15).AddHours(3),
                        "09 early manual cancelled scan keeps normal cycle without forcing extra scan");

                    // Corrupt out-of-range ticks in scan.schedule must not crash startup and preserves valid rows
                    Local.Save("scan.schedule", "D|9223372036854775807|0|3\r\nC|" + t0.Ticks + "|0|1\r\n");
                    var safeSched = new ScanScheduler();
                    safeSched.HydrateFromDisk(new string[] { "C", "D" });
                    Assert(safeSched.GetOrCreate("C").LastAttemptTime == t0 && safeSched.GetOrCreate("D").LastAttemptTime == DateTime.MinValue,
                        "09 out-of-range ticks in scan.schedule ignored safely while preserving valid drives");
                } finally {
                    SafeDeleteDir(schedDir);
                }
            } finally {
                SafeDeleteDir(tmp);
                SafeDeleteDir(root);
            }
        }

        private static void TestItem10_LargeScalePerformanceAndCorruptSkip() {
            string tmp = NewTempDir("IceTest10Bench");
            try {
                Local.Data = tmp;
                SnapshotCache.Clear();

                // Build 60,000-directory snapshots for C and D + 36 days (72 headers) of history + corrupt .ice files!
                DateTime now = new DateTime(2026, 12, 28, 18, 0, 0);
                foreach (string drive in new string[] { "C", "D" }) {
                    // 35 historical days (2 snapshots/day = 70 lightweight history snaps)
                    for (int day = 35; day >= 1; day--) {
                        var h1 = new Snapshot {
                            Drive = drive + @":\",
                            Time = now.Date.AddDays(-day).AddHours(9),
                            Total = 500L * 1024L * Local.MB,
                            Free = (150000L + day * 100L) * Local.MB,
                            Files = 500000
                        };
                        h1.Sizes[drive + @":\"] = 350000L * Local.MB;
                        h1.Write();

                        var h2 = new Snapshot {
                            Drive = drive + @":\",
                            Time = now.Date.AddDays(-day).AddHours(21),
                            Total = 500L * 1024L * Local.MB,
                            Free = (149950L + day * 100L) * Local.MB,
                            Files = 500500
                        };
                        h2.Sizes[drive + @":\"] = 350050L * Local.MB;
                        h2.Write();
                    }

                    // Today's baseline + latest with 60,000 directories!
                    var sBase = new Snapshot {
                        Drive = drive + @":\",
                        Time = now.Date.AddHours(9),
                        Total = 500L * 1024L * Local.MB,
                        Free = 148000L * Local.MB,
                        Files = 1200000
                    };
                    var sCurr = new Snapshot {
                        Drive = drive + @":\",
                        Time = now,
                        Total = 500L * 1024L * Local.MB,
                        Free = 145000L * Local.MB,
                        Files = 1205000
                    };
                    sBase.Sizes[drive + @":\"] = 352000L * Local.MB;
                    sCurr.Sizes[drive + @":\"] = 355000L * Local.MB;

                    for (int g = 0; g < 600; g++) {
                        string grp = drive + @":\Group_" + g.ToString("D3");
                        long gBase = 0, gCurr = 0;
                        for (int k = 0; k < 99; k++) {
                            string leaf = grp + @"\Leaf_" + k.ToString("D3");
                            long bsz = 10L * Local.MB;
                            long csz = (g < 10 && k == 0) ? (320L * Local.MB) : bsz;
                            sBase.Sizes[leaf] = bsz;
                            sCurr.Sizes[leaf] = csz;
                            gBase += bsz;
                            gCurr += csz;
                        }
                        sBase.Sizes[grp] = gBase;
                        sCurr.Sizes[grp] = gCurr;
                    }
                    sBase.Write();
                    sCurr.Write();
                }

                // Inject corrupt second-latest snapshot on D to verify graceful skip!
                File.WriteAllBytes(Local.FileAt("D-20261228-175959999.ice"), new byte[] { 1, 2, 3, 4, 5, 6, 7 });

                SnapshotCache.Clear();
                var swCold = Stopwatch.StartNew();
                SnapshotLoadBatch<Snapshot> dLatest = Snapshot.LatestSafe("D", 2);
                SnapshotLoadBatch<Snapshot> dPrev = Snapshot.PreviousSafe("D", dLatest.Value.SourcePath, 2);
                GrowthReport diffD = SnapshotComparer.Compare(dPrev.Value, dLatest.Value, Local.MB);
                swCold.Stop();

                Assert(dLatest.Value != null && dLatest.Value.Sizes.Count == 60001, "10 loaded 60,000-dir snapshot");
                Assert(dPrev.CorruptFilesSkipped == 1 && dPrev.Value != null, "10 skipped corrupt previous snapshot safely");
                Assert(diffD.TotalIncreasedCount == 10, "10 accurate diff on 60,000 dirs");

                // Warm cached rapid alternating C/D drive switching (10 switches!)
                // Pre-warm C too
                Snapshot cLatest = Snapshot.LatestSafe("C", 2).Value;
                Snapshot cPrev = Snapshot.PreviousSafe("C", cLatest.SourcePath, 2).Value;
                SnapshotComparer.Compare(cPrev, cLatest, Local.MB);

                var swSwitch = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) {
                    string drv = (i % 2 == 0) ? "D" : "C";
                    Snapshot cur = Snapshot.LatestSafe(drv, 2).Value;
                    Snapshot prv = Snapshot.PreviousSafe(drv, cur.SourcePath, 2).Value;
                    SnapshotComparer.Compare(prv, cur, Local.MB);
                    List<string> kids = cur.GetDirectChildren(drv + @":\Group_000");
                    if (kids.Count != 99) throw new Exception("Index mismatch");
                }
                swSwitch.Stop();

                var swHist = Stopwatch.StartNew();
                var hist = Snapshot.HistorySafe("D");
                List<WeeklyTrendGroup> weeks = TrendBuilder.Build(hist.Value);
                swHist.Stop();

                Console.WriteLine("BENCH 60k-dir cold load+diff=" + swCold.ElapsedMilliseconds
                    + "ms | 10x cached C/D switches+diff+drill=" + swSwitch.ElapsedMilliseconds
                    + "ms (avg " + (swSwitch.ElapsedMilliseconds / 10.0).ToString("0.0") + "ms/switch)"
                    + " | 36-day history(" + hist.Value.Count + " snaps)=" + swHist.ElapsedMilliseconds + "ms, weeks=" + weeks.Count);

                Assert(hist.Value.Count >= 70 && weeks.Count >= 5, "10 36-day history loaded");
                Assert(swSwitch.ElapsedMilliseconds < 5000, "10 10x cached 60k-dir switches fast");
            } finally {
                SnapshotCache.Clear();
                SafeDeleteDir(tmp);
            }
        }

        private static void TestItem11_MultiMonitorAndDpiPositioning() {
            // Simulate Primary 150% laptop (1280x693 DIP) + Secondary 100% monitor on right (1920x1040 DIP)
            var primary = new ScreenWorkArea {
                DeviceName = @"\\.\DISPLAY1",
                Primary = true,
                DipWorkArea = new Rect(0, 0, 1280, 693),
                PixelBounds = new Rect(0, 0, 1920, 1040)
            };
            var secondary = new ScreenWorkArea {
                DeviceName = @"\\.\DISPLAY2",
                Primary = false,
                DipWorkArea = new Rect(1280, 0, 1920, 1040),
                PixelBounds = new Rect(1920, 0, 1920, 1040)
            };
            var dual = new List<ScreenWorkArea> { primary, secondary };

            // Save on secondary monitor
            string saved = WindowPositioner.SerializePosition("", dual, 2800, 300, 276, 210);
            Point restoredDual = WindowPositioner.RestorePosition(saved, dual, 276, 210);
            Assert(restoredDual.X >= 1280 && restoredDual.X + 276 <= 3200, "11 restores position on secondary monitor");

            // Unplug secondary monitor -> MUST relocate safely inside primary monitor!
            var singleOnly = new List<ScreenWorkArea> { primary };
            Point relocated = WindowPositioner.RestorePosition(saved, singleOnly, 276, 210);
            Assert(relocated.X >= 0 && relocated.X + 276 <= 1280 && relocated.Y >= 0 && relocated.Y + 210 <= 693,
                "11 unplugged secondary monitor relocates widget inside primary screen");

            // Legacy x|y format compatibility
            Point legacyPt = WindowPositioner.RestorePosition("500|200", singleOnly, 276, 210);
            Assert(Math.Abs(legacyPt.X - 500) < 0.1 && Math.Abs(legacyPt.Y - 200) < 0.1, "11 legacy x|y widget.pos compatible");

            // 125% DPI bounds clamping
            var dpi125 = new List<ScreenWorkArea> {
                new ScreenWorkArea { DeviceName = "D125", Primary = true, DipWorkArea = new Rect(0, 0, 1536, 824) }
            };
            Point clamped = WindowPositioner.ClampToWorkArea(dpi125[0].DipWorkArea, 1500, 800, 276, 210);
            Assert(clamped.X + 276 <= 1536 && clamped.Y + 210 <= 824, "11 125% DPI clamping keeps widget fully visible");
        }

        private static void TestItem12_LogSanitizationAndRotation() {
            string tmp = NewTempDir("IceTest12");
            try {
                Local.Data = tmp;
                string cleaned = Local.SanitizeLogText("line1\r\n<send_user_message_question_reply>secret</send_user_message_question_reply>");
                Assert(cleaned == "[redacted-session-message]", "12 redacts session message body from logs");

                string longStr = Local.SanitizeLogText(new string('A', 1000));
                Assert(longStr.Length <= 600, "12 clamps overly long log line");

                // Log rotation when file exceeds 2 MB
                string logPath = Local.FileAt("events.log");
                File.WriteAllBytes(logPath, new byte[2 * 1024 * 1024 + 64]);
                Local.Log("post-rotation entry");
                Assert(File.Exists(Local.FileAt("events.1.log")) && new FileInfo(logPath).Length < 4096, "12 rotates events.log cleanly");
            } finally {
                SafeDeleteDir(tmp);
            }
        }
    }
}
