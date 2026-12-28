using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using D = System.Drawing;
using F = System.Windows.Forms;

namespace Ice {
    public sealed class AppRuntime {
        public IClock Clock = SystemClock.Instance;
        public IDriveProvider Drives = RealDriveProvider.Instance;
        public IRecycleService Recycler = WindowsRecycleService.Instance;
        public IShellLauncher Shell = RealShellLauncher.Instance;
        public IProcessProbe ProcessProbe = RealProcessProbe.Instance;
        public IPowerStatusProvider Power = RealPowerStatusProvider.Instance;
        public IScreenProvider Screens = RealScreenProvider.Instance;
        public ISessionSource SessionSource;
        public NotificationManager Notifications;
        public bool EnableAutoTimers = true;
        public bool ShowDialogs = true;
    }

    internal sealed class TrayNotificationPresenter : INotificationPresenter {
        private readonly F.NotifyIcon _tray;
        public TrayNotificationPresenter(F.NotifyIcon tray) { _tray = tray; }
        public void ShowBalloon(int timeoutMs, string title, string detail) {
            if (_tray == null) return;
            try {
                _tray.ShowBalloonTip(timeoutMs, title ?? "IceDesk", detail ?? "", F.ToolTipIcon.Info);
            } catch (Exception ex) {
                Local.LogError("ShowBalloonTip", ex);
            }
        }
    }

    public class MainApp : UI {
        public static F.NotifyIcon Tray;
        public static NotificationManager Notifications;
        public static Action ShowPanel, ExitAction, OnSystemResume, OnDisplayChanged;
        public static bool Quitting;

        private static Mutex _single;
        private static EventWaitHandle _signal;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static void Notify(
            string title,
            string detail,
            Action click = null,
            string targetKind = "App",
            string targetId = "",
            string dedupeKey = null,
            bool silenced = false) {

            if (Notifications == null) return;
            Notifications.Enqueue(
                title,
                detail,
                targetKind,
                targetId,
                click ?? ShowPanel,
                dedupeKey,
                silenced);
        }

        public static F.ToolStripMenuItem Menu(string title, Action action) {
            if (Tray == null || Tray.ContextMenuStrip == null) return null;
            return (F.ToolStripMenuItem)Tray.ContextMenuStrip.Items.Add(title, null, delegate {
                try {
                    if (action != null) action();
                } catch (Exception ex) {
                    Local.LogError("TrayMenu " + title, ex);
                }
            });
        }

        private static D.Icon MakeIcon(bool disk) {
            using (var m = new D.Bitmap(64, 64))
            using (var g = D.Graphics.FromImage(m)) {
                g.SmoothingMode = D.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(D.Color.Transparent);
                using (var fill = new D.SolidBrush(D.Color.FromArgb(18, 38, 62)))
                using (var pen = new D.Pen(disk ? D.Color.FromArgb(124, 232, 248) : D.Color.FromArgb(154, 185, 255), 5.5f)) {
                    g.FillEllipse(fill, 3, 3, 58, 58);
                    g.DrawEllipse(pen, 4, 4, 56, 56);
                    if (disk) {
                        g.DrawLine(pen, 17, 44, 17, 31);
                        g.DrawLine(pen, 32, 44, 32, 17);
                        g.DrawLine(pen, 47, 44, 47, 24);
                    } else {
                        g.DrawLines(pen, new D.Point[] {
                            new D.Point(12, 33),
                            new D.Point(24, 33),
                            new D.Point(29, 17),
                            new D.Point(36, 47),
                            new D.Point(41, 33),
                            new D.Point(52, 33)
                        });
                    }
                }
                IntPtr hIcon = m.GetHicon();
                try {
                    using (var temp = D.Icon.FromHandle(hIcon)) {
                        return (D.Icon)temp.Clone();
                    }
                } finally {
                    DestroyIcon(hIcon);
                }
            }
        }

        [STAThread]
        private static void Main(string[] args) {
            Local.ConfigureFromArgs(args);
            Directory.CreateDirectory(Local.Data);

            bool disk = !args.Any(a => string.Equals(a, "/codex", StringComparison.OrdinalIgnoreCase));
            string tag = disk ? "Disk" : "Codex";

            bool first;
            _single = new Mutex(true, @"Local\IceDesk." + tag + ".v1", out first);
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IceDesk.Show." + tag);
            if (!first) {
                if (!args.Any(a => string.Equals(a, "/tray", StringComparison.OrdinalIgnoreCase))) {
                    _signal.Set();
                }
                return;
            }

            PowerModeChangedEventHandler powerHandler = delegate(object s, PowerModeChangedEventArgs e) {
                if (e.Mode == PowerModes.Resume) {
                    Local.Log(tag + " system resume detected");
                    Post(delegate {
                        if (OnSystemResume != null) OnSystemResume();
                    });
                }
            };

            EventHandler displayHandler = delegate {
                Local.Log(tag + " display settings changed");
                Post(delegate {
                    if (OnDisplayChanged != null) OnDisplayChanged();
                });
            };

            try {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e) {
                    Local.LogError(tag + " UI unhandled", e.Exception);
                    e.Handled = true;
                };

                Tray = new F.NotifyIcon {
                    Text = disk ? "磁盘空间监控" : "Codex 任务",
                    Icon = MakeIcon(disk),
                    ContextMenuStrip = new F.ContextMenuStrip(),
                    Visible = true
                };

                Notifications = new NotificationManager(new TrayNotificationPresenter(Tray), SystemClock.Instance, 7500);

                Tray.MouseClick += delegate(object s, F.MouseEventArgs e) {
                    if (e.Button == F.MouseButtons.Left && ShowPanel != null) ShowPanel();
                };
                Tray.BalloonTipClicked += delegate {
                    if (Notifications != null) Notifications.HandleBalloonClicked();
                };
                Tray.BalloonTipClosed += delegate {
                    if (Notifications != null) Notifications.HandleBalloonClosed();
                };

                var runtime = new AppRuntime {
                    Notifications = Notifications,
                    EnableAutoTimers = true,
                    ShowDialogs = true
                };

                if (disk) {
                    bool trayOnly = args.Any(a => string.Equals(a, "/tray", StringComparison.OrdinalIgnoreCase));
                    new DrivePanel(trayOnly, runtime);
                } else {
                    new Widget(runtime);
                }

                Tray.ContextMenuStrip.Items.Add(new F.ToolStripSeparator());
                Menu(disk ? "退出磁盘监控" : "退出任务悬浮窗", delegate {
                    Quitting = true;
                    if (ExitAction != null) ExitAction();
                    app.Shutdown();
                });

                SystemEvents.PowerModeChanged += powerHandler;
                SystemEvents.DisplaySettingsChanged += displayHandler;

                app.Exit += delegate {
                    Quitting = true;
                    SystemEvents.PowerModeChanged -= powerHandler;
                    SystemEvents.DisplaySettingsChanged -= displayHandler;
                    if (Tray != null) {
                        Tray.Visible = false;
                        Tray.Dispose();
                    }
                };

                Tick(1, delegate {
                    if (_signal.WaitOne(0) && ShowPanel != null) ShowPanel();
                    if (Notifications != null) Notifications.Tick();
                });

                Local.Log(tag + " started (data=" + Local.Data + ")");
                app.Run();
            } catch (Exception x) {
                Local.LogError(tag + " fatal", x);
                Environment.ExitCode = 1;
            } finally {
                try { _single.ReleaseMutex(); } catch { }
            }
        }
    }
}
