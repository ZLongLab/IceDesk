using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using F = System.Windows.Forms;

namespace Ice {
    internal sealed class MockDriveProvider : IDriveProvider {
        private readonly Dictionary<string, DriveStatusInfo> _drives = new Dictionary<string, DriveStatusInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public MockDriveProvider() {
            _drives["C"] = new DriveStatusInfo {
                Drive = "C",
                Available = true,
                TotalBytes = 300L * 1024L * Local.MB,
                FreeBytes = 112400L * Local.MB,
                Kind = DriveType.Fixed
            };
            _drives["D"] = new DriveStatusInfo {
                Drive = "D",
                Available = true,
                TotalBytes = 650L * 1024L * Local.MB,
                FreeBytes = 148200L * Local.MB,
                Kind = DriveType.Fixed
            };
        }

        public void RegisterExisting(string path) {
            if (!string.IsNullOrEmpty(path)) _existingPaths.Add(path);
        }

        public string[] GetDriveLetters() { return new string[] { "C", "D" }; }

        public DriveStatusInfo GetDriveStatus(string driveLetter) {
            DriveStatusInfo info;
            return _drives.TryGetValue(driveLetter, out info)
                ? info
                : new DriveStatusInfo { Drive = driveLetter, Available = false };
        }

        public bool DirectoryExists(string path) { return _existingPaths.Contains(path); }
        public bool FileExists(string path) { return _existingPaths.Contains(path); }
        public string LegacyReportsDirectory { get { return null; } }
    }

    internal sealed class MockSessionSource : ISessionSource {
        public bool Accessible { get; set; }
        public int Errors { get; set; }
        public string HealthWarning { get; set; }
        public DateTime ResumeGraceUntil { get; set; }
        public List<Turn> Turns = new List<Turn>();

        public MockSessionSource() {
            Accessible = true;
            HealthWarning = "";
        }

        public void NotifySystemResume() { }

        public SessionPollResult PollWithEvents() {
            return new SessionPollResult {
                Turns = Turns.Select(t => t.Copy()).ToList(),
                Accessible = Accessible,
                Errors = Errors,
                HealthWarning = HealthWarning,
                ResumeGraceUntil = ResumeGraceUntil
            };
        }
    }

    internal sealed class NoopShellLauncher : IShellLauncher {
        public void OpenPath(string path) { }
        public void OpenFolderOrSelect(string path) { }
        public bool OpenUri(string uri) { return true; }
    }

    internal sealed class NoopRecycleService : IRecycleService {
        public RecycleResult SendToRecycleBin(string path, Func<bool> preDeleteValidator) {
            return new RecycleResult { Outcome = RecycleOutcome.Cancelled, Message = "预览模式禁止操作文件" };
        }
    }

    internal sealed class MockScreenProvider : IScreenProvider {
        public List<ScreenWorkArea> GetScreens(double fallbackDpiX, double fallbackDpiY) {
            var r = new Rect(0, 0, 1920, 1040);
            return new List<ScreenWorkArea> {
                new ScreenWorkArea { DeviceName = "MOCK_DISPLAY1", Primary = true, DipWorkArea = r, PixelBounds = r }
            };
        }
        public bool IsForegroundFullscreenOnMonitor(Window window) { return false; }
    }

    internal sealed class MockPowerProvider : IPowerStatusProvider {
        public bool IsOnBattery { get { return false; } }
    }

    internal sealed class MockProcessProbe : IProcessProbe {
        public bool IsCodexHostRunning(string source) { return true; }
        public bool FocusCodexWindow() { return true; }
    }

    internal sealed class NoopNotificationPresenter : INotificationPresenter {
        public void ShowBalloon(int timeoutMs, string title, string detail) { }
    }

    /// <summary>
    /// Completely isolated preview renderer.
    /// Never accesses real D:\ drive, real installed .ice snapshots, real .codex sessions, or real notifications.
    /// Writes scratch data exclusively under %TEMP% and outputs sanitized PNG images only.
    /// </summary>
    public class Preview : UI {
        [STAThread]
        public static int Main(string[] args) {
            string outputDir = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
                ? args[0]
                : Path.Combine(Local.Root, "preview");

            string tempData = Path.Combine(Path.GetTempPath(), "IceDeskPreview-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempData);
            Directory.CreateDirectory(outputDir);

            try {
                Local.Home = @"C:\Users\Demo";
                Local.Data = tempData;
                SnapshotCache.Clear();

                DateTime fixedNow = new DateTime(2026, 12, 28, 14, 30, 0);
                var clock = new FixedClock(fixedNow);
                var mockDrives = new MockDriveProvider();
                SeedSyntheticSnapshots(fixedNow, mockDrives);

                // Clean synthetic custom protection list
                Local.Save("protected.txt", "D:\\SandboxArchive\r\n");
                Local.Save("threshold", "1024");
                Local.Save("hours", "3");
                Guard.Reload();

                var mockSessions = new MockSessionSource();
                mockSessions.Turns.Add(new Turn {
                    Id = "11111111-1111-1111-1111-111111111111",
                    Title = "重构磁盘增量统计与虚拟化列表",
                    State = "运行中",
                    Start = fixedNow.AddMinutes(-16).AddSeconds(-22),
                    Last = fixedNow.AddSeconds(-4),
                    Done = 3,
                    Key = "turn-101"
                });
                mockSessions.Turns.Add(new Turn {
                    Id = "22222222-2222-2222-2222-222222222222",
                    Title = "校验重复文件回收站安全边界",
                    State = "已完成",
                    Start = fixedNow.AddHours(-1),
                    End = fixedNow.AddMinutes(-24),
                    Last = fixedNow.AddMinutes(-24),
                    Done = 2,
                    Key = "turn-099"
                });

                var notifications = new NotificationManager(new NoopNotificationPresenter(), clock, 7500);
                var runtime = new AppRuntime {
                    Clock = clock,
                    Drives = mockDrives,
                    Recycler = new NoopRecycleService(),
                    Shell = new NoopShellLauncher(),
                    ProcessProbe = new MockProcessProbe(),
                    Power = new MockPowerProvider(),
                    Screens = new MockScreenProvider(),
                    SessionSource = mockSessions,
                    Notifications = notifications,
                    EnableAutoTimers = false,
                    ShowDialogs = false
                };

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                MainApp.Tray = null;
                MainApp.Notifications = notifications;

                var drivePanel = new DrivePanel(false, runtime);
                Window dw = drivePanel.Window;
                dw.Left = -3200;
                dw.Top = 60;

                var widget = new Widget(runtime);
                Window cw = widget.Window;
                cw.Left = -3200;
                cw.Top = 60;

                // 1) Codex normal running screenshot
                widget.ApplySnapshotForPreview(mockSessions.Turns, true, false, false);
                cw.UpdateLayout();
                SnapshotImageToPath(cw, Path.Combine(outputDir, "Codex.png"));

                // 2) Codex waiting-for-approval + expanded list screenshot
                var waitTurns = new List<Turn> {
                    new Turn {
                        Id = "33333333-3333-3333-3333-333333333333",
                        Title = "执行构建脚本并核对单测结果",
                        State = "等待确认",
                        PendingCount = 2,
                        Start = fixedNow.AddMinutes(-8).AddSeconds(-15),
                        Last = fixedNow.AddSeconds(-12),
                        Done = 2,
                        Key = "turn-201"
                    },
                    new Turn {
                        Id = "11111111-1111-1111-1111-111111111111",
                        Title = "重构磁盘增量统计与虚拟化列表",
                        State = "运行中",
                        Start = fixedNow.AddMinutes(-22),
                        Last = fixedNow.AddSeconds(-5),
                        Done = 3,
                        Key = "turn-101"
                    },
                    new Turn {
                        Id = "44444444-4444-4444-4444-444444444444",
                        Title = "生成多屏 DPI 适配回归报告",
                        State = "已完成",
                        Start = fixedNow.AddHours(-2),
                        End = fixedNow.AddMinutes(-40),
                        Last = fixedNow.AddMinutes(-40),
                        Done = 1,
                        Key = "turn-088"
                    }
                };
                widget.ApplySnapshotForPreview(waitTurns, true, true, false);
                cw.UpdateLayout();
                SnapshotImageToPath(cw, Path.Combine(outputDir, "CodexWaiting.png"));

                // 3) Codex compact bar screenshot
                widget.ApplySnapshotForPreview(mockSessions.Turns, true, false, true);
                cw.UpdateLayout();
                SnapshotImageToPath(cw, Path.Combine(outputDir, "CodexCompact.png"));

                // 4) Disk panel standard pages: 0=今日增长, 1=本周增长, 2=较上次, 3=空间检查, 4=设置, 5=历史趋势
                foreach (int page in new int[] { 0, 1, 2, 3, 4, 5 }) {
                    drivePanel.NavigateToPageSync(page, 0, 0, "D");
                    dw.UpdateLayout();
                    SnapshotImageToPath(dw, Path.Combine(outputDir, "Disk" + page + ".png"));
                }

                // 5) Disk Details drill-down screenshot
                drivePanel.NavigateToPageSync(0, 0, 0, "D");
                drivePanel.OpenDetailsSync(@"D:\Workspace");
                dw.UpdateLayout();
                bool hasDetailText = Walk(dw).OfType<TextBlock>().Any(x => x.Text != null && x.Text.Contains("本层文件与小目录"));
                if (!hasDetailText) throw new Exception("Detail drill-down text missing");
                SnapshotImageToPath(dw, Path.Combine(outputDir, "DiskDetails.png"));
                Console.WriteLine("PASS isolated drill down");

                // 6) Protection error screenshot (simulate exclusive lock on protected.txt -> banner visible, zero enabled cleanup buttons!)
                using (var exclusiveLock = new FileStream(Local.FileAt("protected.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                    drivePanel.NavigateToPageSync(3, 0, 0, "D");
                    dw.UpdateLayout();
                    bool hasAlert = Walk(dw).OfType<TextBlock>().Any(x => x.Text != null && x.Text.Contains("保护名单读取异常"));
                    bool anyCleanupBtn = Walk(dw).OfType<Button>().Any(b => b.IsVisible && b.IsEnabled && (b.Content as string) == "核对副本");
                    if (!hasAlert) throw new Exception("Protection error banner missing during lock");
                    if (anyCleanupBtn) throw new Exception("Cleanup button must not be active during protection failure");
                    SnapshotImageToPath(dw, Path.Combine(outputDir, "DiskProtectionError.png"));
                    Console.WriteLine("PASS protection error state verified");
                }

                // Verify zero .ice files exist in output directory
                if (Directory.GetFiles(outputDir, "*.ice").Length > 0) {
                    throw new Exception("Preview output directory must not contain .ice snapshot files");
                }

                Console.WriteLine("PASS isolated preview rendering complete (" + outputDir + ")");
                MainApp.Quitting = true;
                dw.Close();
                cw.Close();
                return 0;
            } catch (Exception ex) {
                Console.WriteLine(ex.ToString());
                return 1;
            } finally {
                SnapshotCache.Clear();
                try {
                    if (Directory.Exists(tempData)) Directory.Delete(tempData, true);
                } catch { }
            }
        }

        private static void SeedSyntheticSnapshots(DateTime now, MockDriveProvider mockDrives) {
            long totalD = 650L * 1024L * Local.MB;
            long totalC = 300L * 1024L * Local.MB;

            // Multi-week D: history (including cross-month & single-sample day)
            var histSpecs = new[] {
                new { Time = now.AddDays(-10).Date.AddHours(10), FreeMb = 156800L },
                new { Time = now.AddDays(-10).Date.AddHours(18), FreeMb = 155900L },
                new { Time = now.AddDays(-8).Date.AddHours(11),  FreeMb = 155900L }, // single sample day
                new { Time = now.AddDays(-3).Date.AddHours(9),   FreeMb = 154200L },
                new { Time = now.AddDays(-3).Date.AddHours(20),  FreeMb = 152100L },
                new { Time = now.Date.AddHours(9),               FreeMb = 151000L }
            };

            foreach (var h in histSpecs) {
                var snap = new Snapshot {
                    Drive = @"D:\",
                    Time = h.Time,
                    Total = totalD,
                    Free = h.FreeMb * Local.MB,
                    Files = 184200,
                    Skips = 3,
                    Links = 4,
                    ScanDurationMs = 14200,
                    HashedBytes = 512L * Local.MB,
                    HashedFiles = 6,
                    UncheckedDuplicateCandidates = 0
                };
                snap.Sizes[@"D:\"] = 480000L * Local.MB;
                snap.Sizes[@"D:\Workspace"] = 62000L * Local.MB;
                snap.Sizes[@"D:\Workspace\VideoRenders"] = 24000L * Local.MB;
                snap.Sizes[@"D:\Workspace\Datasets"] = 28000L * Local.MB;
                snap.Sizes[@"D:\Workspace\BuildArtifacts"] = 8500L * Local.MB;
                snap.Sizes[@"D:\Downloads"] = 18500L * Local.MB;
                snap.Sizes[@"D:\Media"] = 95000L * Local.MB;
                snap.Sizes[@"D:\ContainerImages"] = 14200L * Local.MB;
                snap.Sizes[@"D:\OldTempExport"] = 1800L * Local.MB;
                snap.SkippedEntries.Add(new SkipEntry(@"D:\RestrictedVault", SkipReason.AccessDenied, 5));
                snap.SkippedEntries.Add(new SkipEntry(@"D:\$Recycle.Bin", SkipReason.SystemExcluded, 0));
                snap.Write();
            }

            // Latest D: snapshot with rich realistic states (grown, added, shrunk, removed, recovered-readable, duplicates, hard-link, cache)
            var latestD = new Snapshot {
                Drive = @"D:\",
                Time = now.AddMinutes(-12),
                Total = totalD,
                Free = 148200L * Local.MB,
                Files = 186940,
                Skips = 2,
                Links = 4,
                ScanDurationMs = 13850,
                HashedBytes = 768L * Local.MB,
                HashedFiles = 8,
                UncheckedDuplicateCandidates = 2,
                UncheckedReason = "已排除纯硬链接组 1 组"
            };
            latestD.Sizes[@"D:\"] = 482900L * Local.MB;
            latestD.Sizes[@"D:\Workspace"] = 65150L * Local.MB;
            latestD.Sizes[@"D:\Workspace\VideoRenders"] = 26450L * Local.MB;   // +2450 MB grown
            latestD.Sizes[@"D:\Workspace\Datasets"] = 28000L * Local.MB;
            latestD.Sizes[@"D:\Workspace\BuildArtifacts"] = 9200L * Local.MB;  // +700 MB grown
            latestD.Sizes[@"D:\Workspace\NewReleaseStage"] = 1500L * Local.MB; // +1500 MB added
            latestD.Sizes[@"D:\Downloads"] = 17900L * Local.MB;                // -600 MB shrunk
            latestD.Sizes[@"D:\Media"] = 95000L * Local.MB;
            latestD.Sizes[@"D:\ContainerImages"] = 16120L * Local.MB;          // +1920 MB grown
            latestD.Sizes[@"D:\ModelWeights"] = 2150L * Local.MB;              // +2150 MB added
            latestD.Sizes[@"D:\RestrictedVault"] = 3200L * Local.MB;           // recovered readable!
            latestD.SkippedEntries.Add(new SkipEntry(@"D:\$Recycle.Bin", SkipReason.SystemExcluded, 0));

            string fakeHash = new string('A', 64);
            var dup1 = new Candidate(@"D:\Downloads\SDK-Bundle-v2.4.zip", "重复文件", 420L * Local.MB) {
                OriginalKind = "压缩包",
                Hash = fakeHash,
                VolumeSerial = 1001,
                FileIndex = 101
            };
            var dup2 = new Candidate(@"D:\Downloads\Mirror\SDK-Bundle-v2.4.zip", "重复文件", 420L * Local.MB) {
                OriginalKind = "压缩包",
                Hash = fakeHash,
                VolumeSerial = 1001,
                FileIndex = 102
            };
            var hl1 = new Candidate(@"D:\Media\Packs\TextureSet.7z", "压缩包", 680L * Local.MB) {
                OriginalKind = "压缩包",
                VolumeSerial = 1001,
                FileIndex = 201,
                HardLinkCount = 2,
                IsHardLinkDuplicate = true
            };
            var inst = new Candidate(@"D:\Downloads\DevSuite-Setup-2026.exe", "安装包", 540L * Local.MB);
            var cache = new Candidate(@"D:\Workspace\BuildArtifacts\Cache", "大型缓存", 1280L * Local.MB);

            latestD.Items.AddRange(new Candidate[] { cache, hl1, inst, dup1, dup2 });
            mockDrives.RegisterExisting(dup1.FileName);
            mockDrives.RegisterExisting(dup2.FileName);
            mockDrives.RegisterExisting(hl1.FileName);
            mockDrives.RegisterExisting(inst.FileName);
            mockDrives.RegisterExisting(cache.FileName);
            latestD.Write();

            // Synthetic C: baseline + latest
            var c1 = new Snapshot {
                Drive = @"C:\",
                Time = now.Date.AddHours(9),
                Total = totalC,
                Free = 112180L * Local.MB,
                Files = 310200,
                Skips = 4,
                Links = 9,
                ScanDurationMs = 19400,
                HashedBytes = 128L * Local.MB,
                HashedFiles = 2,
                UncheckedDuplicateCandidates = 0
            };
            c1.Sizes[@"C:\"] = 185000L * Local.MB;
            c1.Sizes[@"C:\DevEnv"] = 24000L * Local.MB;
            c1.Write();

            var c2 = new Snapshot {
                Drive = @"C:\",
                Time = now.AddMinutes(-10),
                Total = totalC,
                Free = 112400L * Local.MB,
                Files = 310500,
                Skips = 4,
                Links = 9,
                ScanDurationMs = 18900,
                HashedBytes = 128L * Local.MB,
                HashedFiles = 2,
                UncheckedDuplicateCandidates = 0
            };
            c2.Sizes[@"C:\"] = 184800L * Local.MB;
            c2.Sizes[@"C:\DevEnv"] = 23800L * Local.MB;
            c2.Write();
        }

        private static IEnumerable<DependencyObject> Walk(DependencyObject root) {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++) {
                DependencyObject c = VisualTreeHelper.GetChild(root, i);
                yield return c;
                foreach (DependencyObject el in Walk(c)) yield return el;
            }
        }
    }
}
