using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using F = System.Windows.Forms;

namespace Ice {
    public interface IClock {
        DateTime Now { get; }
        DateTime Today { get; }
        DateTime UtcNow { get; }
    }

    public sealed class SystemClock : IClock {
        public static readonly SystemClock Instance = new SystemClock();
        public DateTime Now { get { return DateTime.Now; } }
        public DateTime Today { get { return DateTime.Today; } }
        public DateTime UtcNow { get { return DateTime.UtcNow; } }
    }

    public sealed class FixedClock : IClock {
        private DateTime _now;
        public FixedClock(DateTime now) { _now = now; }
        public DateTime Now { get { return _now; } }
        public DateTime Today { get { return _now.Date; } }
        public DateTime UtcNow { get { return _now.ToUniversalTime(); } }
        public void Set(DateTime now) { _now = now; }
        public void Advance(TimeSpan delta) { _now = _now.Add(delta); }
    }

    public sealed class DriveStatusInfo {
        public string Drive;
        public bool Available;
        public long FreeBytes;
        public long TotalBytes;
        public DriveType Kind;
    }

    public interface IDriveProvider {
        string[] GetDriveLetters();
        DriveStatusInfo GetDriveStatus(string driveLetter);
        bool DirectoryExists(string path);
        bool FileExists(string path);
        string LegacyReportsDirectory { get; }
    }

    public sealed class RealDriveProvider : IDriveProvider {
        public static readonly RealDriveProvider Instance = new RealDriveProvider();

        public string[] GetDriveLetters() {
            var letters = new List<string>();
            foreach (string letter in new[] { "C", "D" }) {
                var status = GetDriveStatus(letter);
                if (status.Available && status.Kind == DriveType.Fixed) letters.Add(letter);
            }
            if (letters.Count == 0) letters.Add(Path.GetPathRoot(Environment.SystemDirectory).Substring(0, 1));
            return letters.ToArray();
        }

        public DriveStatusInfo GetDriveStatus(string driveLetter) {
            try {
                var di = new DriveInfo(driveLetter);
                if (!di.IsReady) {
                    return new DriveStatusInfo { Drive = driveLetter, Available = false, Kind = di.DriveType };
                }
                return new DriveStatusInfo {
                    Drive = driveLetter,
                    Available = true,
                    FreeBytes = di.TotalFreeSpace,
                    TotalBytes = di.TotalSize,
                    Kind = di.DriveType
                };
            } catch {
                return new DriveStatusInfo { Drive = driveLetter, Available = false, Kind = DriveType.Unknown };
            }
        }

        public bool DirectoryExists(string path) { return Directory.Exists(path); }
        public bool FileExists(string path) { return File.Exists(path); }
        public string LegacyReportsDirectory {
            get {
                string p = Path.Combine(Local.Data, "reports");
                return Directory.Exists(p) ? p : null;
            }
        }
    }

    public enum RecycleOutcome {
        Success,
        Cancelled,
        RecycleBinUnavailable,
        IdentityChanged,
        BackupChanged,
        Protected,
        ProtectionUnavailable,
        HardLinkConflict,
        GroupBusy,
        Failed
    }

    public sealed class RecycleResult {
        public RecycleOutcome Outcome;
        public string Message;
        public string TargetPath;
        public string BackupPath;

        public bool Succeeded { get { return Outcome == RecycleOutcome.Success; } }
    }

    public interface IRecycleService {
        RecycleResult SendToRecycleBin(string path, Func<bool> preDeleteValidator);
    }

    public interface IShellLauncher {
        void OpenPath(string path);
        void OpenFolderOrSelect(string path);
        bool OpenUri(string uri);
    }

    public sealed class RealShellLauncher : IShellLauncher {
        public static readonly RealShellLauncher Instance = new RealShellLauncher();

        public void OpenPath(string path) {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        public void OpenFolderOrSelect(string path) {
            if (Directory.Exists(path)) {
                OpenPath(path);
            } else if (File.Exists(path)) {
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
            } else {
                MessageBox.Show("路径已变动，请重新扫描。", "磁盘监控");
            }
        }

        public bool OpenUri(string uri) {
            try {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                return true;
            } catch (Exception ex) {
                Local.LogError("OpenUri " + uri, ex);
                return false;
            }
        }
    }

    public interface IProcessProbe {
        bool IsCodexHostRunning(string source);
        bool FocusCodexWindow();
    }

    public sealed class RealProcessProbe : IProcessProbe {
        public static readonly RealProcessProbe Instance = new RealProcessProbe();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr h);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr h, int mode);

        public bool IsCodexHostRunning(string source) {
            try {
                string[] names;
                if (string.Equals(source, "vscode", StringComparison.OrdinalIgnoreCase)) {
                    names = new string[] { "Code", "Codex", "codex" };
                } else if (string.Equals(source, "cli", StringComparison.OrdinalIgnoreCase)) {
                    names = new string[] { "codex", "Codex", "node", "WindowsTerminal", "pwsh", "powershell", "cmd" };
                } else {
                    names = new string[] { "Codex", "codex", "Code" };
                }
                for (int i = 0; i < names.Length; i++) {
                    Process[] procs = Process.GetProcessesByName(names[i]);
                    bool any = procs.Length > 0;
                    for (int j = 0; j < procs.Length; j++) {
                        try { procs[j].Dispose(); } catch { }
                    }
                    if (any) return true;
                }
                return false;
            } catch {
                // Unknown: assume running to avoid false "process exited" warnings.
                return true;
            }
        }

        public bool FocusCodexWindow() {
            try {
                Process[] procs = Process.GetProcessesByName("Codex");
                try {
                    foreach (Process p in procs) {
                        if (p.MainWindowHandle != IntPtr.Zero) {
                            ShowWindowAsync(p.MainWindowHandle, 9);
                            SetForegroundWindow(p.MainWindowHandle);
                            return true;
                        }
                    }
                } finally {
                    foreach (Process p in procs) {
                        try { p.Dispose(); } catch { }
                    }
                }
            } catch (Exception ex) {
                Local.LogError("FocusCodexWindow", ex);
            }
            return false;
        }
    }

    public interface IPowerStatusProvider {
        bool IsOnBattery { get; }
    }

    public sealed class RealPowerStatusProvider : IPowerStatusProvider {
        public static readonly RealPowerStatusProvider Instance = new RealPowerStatusProvider();
        public bool IsOnBattery {
            get {
                try {
                    return F.SystemInformation.PowerStatus.PowerLineStatus == F.PowerLineStatus.Offline;
                } catch {
                    return false;
                }
            }
        }
    }

    public sealed class ScreenWorkArea {
        public string DeviceName;
        public bool Primary;
        public Rect DipWorkArea;
        public Rect PixelBounds;
    }

    public interface IScreenProvider {
        List<ScreenWorkArea> GetScreens(double fallbackDpiX, double fallbackDpiY);
        bool IsForegroundFullscreenOnMonitor(Window window);
    }

    public sealed class RealScreenProvider : IScreenProvider {
        public static readonly RealScreenProvider Instance = new RealScreenProvider();

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(System.Drawing.Point pt, uint dwFlags);

        public List<ScreenWorkArea> GetScreens(double fallbackDpiX, double fallbackDpiY) {
            var list = new List<ScreenWorkArea>();
            try {
                foreach (F.Screen s in F.Screen.AllScreens) {
                    double scaleX = fallbackDpiX <= 0 ? 1.0 : fallbackDpiX;
                    double scaleY = fallbackDpiY <= 0 ? 1.0 : fallbackDpiY;
                    try {
                        var center = new System.Drawing.Point(
                            s.Bounds.Left + s.Bounds.Width / 2,
                            s.Bounds.Top + s.Bounds.Height / 2);
                        IntPtr mon = MonitorFromPoint(center, 2);
                        uint dx, dy;
                        if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx > 0 && dy > 0) {
                            scaleX = dx / 96.0;
                            scaleY = dy / 96.0;
                        }
                    } catch {
                        // Fall back to provided scale.
                    }

                    var wa = s.WorkingArea;
                    list.Add(new ScreenWorkArea {
                        DeviceName = s.DeviceName,
                        Primary = s.Primary,
                        DipWorkArea = new Rect(
                            wa.Left / scaleX,
                            wa.Top / scaleY,
                            wa.Width / scaleX,
                            wa.Height / scaleY),
                        PixelBounds = new Rect(s.Bounds.Left, s.Bounds.Top, s.Bounds.Width, s.Bounds.Height)
                    });
                }
            } catch {
                Rect wa = SystemParameters.WorkArea;
                list.Add(new ScreenWorkArea {
                    DeviceName = "PRIMARY",
                    Primary = true,
                    DipWorkArea = wa,
                    PixelBounds = wa
                });
            }
            return list;
        }

        public bool IsForegroundFullscreenOnMonitor(Window window) {
            try {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;

                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == (uint)Process.GetCurrentProcess().Id) return false;

                var cls = new System.Text.StringBuilder(128);
                GetClassName(fg, cls, cls.Capacity);
                string clsName = cls.ToString();
                if (clsName == "Progman" || clsName == "WorkerW" || clsName == "Shell_TrayWnd" || clsName == "Shell_SecondaryTrayWnd") {
                    return false;
                }

                RECT r;
                if (!GetWindowRect(fg, out r)) return false;

                var pt = new System.Drawing.Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                F.Screen fgScreen = F.Screen.FromPoint(pt);
                if (fgScreen == null) return false;

                bool coversScreen = r.Left <= fgScreen.Bounds.Left + 2
                    && r.Top <= fgScreen.Bounds.Top + 2
                    && r.Right >= fgScreen.Bounds.Right - 2
                    && r.Bottom >= fgScreen.Bounds.Bottom - 2;
                if (!coversScreen) return false;

                if (window != null) {
                    var helper = new System.Windows.Interop.WindowInteropHelper(window);
                    if (helper.Handle != IntPtr.Zero) {
                        F.Screen wScreen = F.Screen.FromHandle(helper.Handle);
                        if (wScreen != null && !string.Equals(wScreen.DeviceName, fgScreen.DeviceName, StringComparison.OrdinalIgnoreCase)) {
                            return false;
                        }
                    }
                }
                return true;
            } catch {
                return false;
            }
        }
    }
}
