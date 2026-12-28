using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using F = System.Windows.Forms;

namespace Ice {
    public sealed class PanelRowItem {
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public string Path { get; set; }
        public string SizeText { get; set; }
        public Brush SizeBrush { get; set; }
        public Brush AccentBrush { get; set; }
        public string BadgeText { get; set; }
        public Brush BadgeFg { get; set; }
        public Brush BadgeBg { get; set; }
        public Visibility BadgeVisibility { get; set; }
        public string SecondBadgeText { get; set; }
        public Brush SecondBadgeFg { get; set; }
        public Brush SecondBadgeBg { get; set; }
        public Visibility SecondBadgeVisibility { get; set; }
        public string ToolTipText { get; set; }
        public Visibility DetailsVisibility { get; set; }
        public Visibility OpenVisibility { get; set; }
        public Visibility CleanupVisibility { get; set; }
        public bool CleanupEnabled { get; set; }
        public string CleanupLabel { get; set; }
        public Candidate CandidateRef { get; set; }
        public Candidate BackupRef { get; set; }
        public bool IsDirRow { get; set; }
        public long SortSize { get; set; }
        public long SortDelta { get; set; }
    }

    internal sealed class DriveCardSummary {
        public string Drive;
        public bool Available;
        public long FreeBytes;
        public long TotalBytes;
        public bool HasTodayBaseline;
        public long TodayUsedDelta;
    }

    internal sealed class DrillState {
        public string Path;
        public double ScrollOffset;
    }

    public sealed class DrivePanel : MainApp {
        private readonly AppRuntime _rt;
        private readonly DuplicateCoordinator _dupCoord = new DuplicateCoordinator();
        private readonly string[] _drives;

        private Window _w;
        private StackPanel _cards, _subBar, _alertHost, _scanCtrl, _staticContent;
        private DockPanel _tabsHost;
        private Border _noteBanner;
        private ScrollViewer _staticScroll;
        private ListBox _virtualList;
        private TextBlock _status, _note, _listSummary;
        private TextBox _searchBox;
        private Button _scanOneBtn, _scanAllBtn, _pauseBtn, _cancelBtn, _clearSearchBtn;
        private DispatcherTimer _searchDebounce;

        private int _page;
        private int _growthCategory; // 0=增长与新增, 1=新增, 2=增长, 3=减少, 4=消失, 5=不可比
        private int _cleanupFilter;  // 0=全部, 1=重复文件, 2=安装包, 3=压缩包, 4=大型缓存
        private int _sortMode;       // 0=按变化, 1=按大小, 2=按路径
        private string _searchQuery = "";
        private string _selected;

        private Scan _engine;
        private DateTime _next;
        private int _threshold;
        private int _interval;
        private bool _batteryThrottle;
        private string _msg = "";
        private bool _loaded;

        private Snapshot _view;
        private Snapshot _baseline;
        private GrowthReport _lastReport;
        private ProtectionSnapshot _protection;
        private int _renderRequestId;

        private readonly Stack<DrillState> _parents = new Stack<DrillState>();
        private readonly Dictionary<string, Snapshot> _latest = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DriveCardSummary> _cardSummaries = new Dictionary<string, DriveCardSummary>(StringComparer.OrdinalIgnoreCase);
        private readonly ScanScheduler _scheduler = new ScanScheduler();

        public Window Window { get { return _w; } }
        public ScanScheduler Scheduler { get { return _scheduler; } }

        public DrivePanel(bool tray) : this(tray, new AppRuntime { Notifications = Notifications }) { }

        public DrivePanel(bool tray, AppRuntime runtime) {
            _rt = runtime ?? new AppRuntime();
            _drives = _rt.Drives.GetDriveLetters();
            _selected = _drives.Contains("D") ? "D" : (_drives.Length > 0 ? _drives[0] : "C");

            _threshold = Local.Number("threshold", 1024, 16, 1048576);
            _interval = Local.Number("hours", 3, 1, 24);
            _batteryThrottle = Local.Flag("batteryThrottle", true);
            _next = _rt.Clock.Now;

            Rect area = SystemParameters.WorkArea;
            _w = Shell("磁盘空间监控", Math.Min(920, area.Width - 16), Math.Min(700, area.Height - 24), false);

            var wrap = new DockPanel();
            _w.Content = Frame(wrap, 22);

            // ---- Top Header ----
            var header = new StackPanel();
            DockPanel.SetDock(header, Dock.Top);
            wrap.Children.Add(header);

            var logo = Row();
            var dotMark = Add(logo, new Border {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(4.5),
                Background = Grad("#A2F5FF", "#68DDF5", 45),
                VerticalAlignment = VerticalAlignment.Center
            }, 0, 2, 10, 0);
            Add(logo, T("磁盘空间", 20.5, ink, true));
            Add(logo, SoftPill("ICE · STORAGE", cyan, "#2460B8DC", 10), 10, 2);

            var ctrl = Row();
            _scanCtrl = Add(ctrl, Row());
            _scanOneBtn = Add(_scanCtrl, Btn("扫描当前盘", delegate { StartScan(false); }, true));
            _scanAllBtn = Add(_scanCtrl, Btn("全部扫描", delegate { StartScan(true); }), 7);
            _pauseBtn = Add(_scanCtrl, AmberBtn("暂停", TogglePause), 7);
            _cancelBtn = Add(_scanCtrl, DangerBtn("取消", CancelScan), 7);
            _pauseBtn.Visibility = Visibility.Collapsed;
            _cancelBtn.Visibility = Visibility.Collapsed;

            Add(ctrl, GhostBtn("设置", delegate { _parents.Clear(); _page = 4; RequestRender(); }), 10);
            var close = Add(ctrl, GhostBtn("×", delegate { _w.Hide(); }), 6);
            close.Padding = new Thickness(10, 5, 10, 5);
            close.FontSize = 13;
            close.ToolTip = "收起到托盘";

            Add(header, Pair(logo, ctrl));
            Drag(_w, logo);

            _cards = Add(header, Row(), 0, 14);
            _tabsHost = Add(header, new DockPanel(), 0, 13);
            _alertHost = Add(header, new StackPanel(), 0, 8, 0, 0);

            _note = T("", 11.5, sub);
            _note.TextWrapping = TextWrapping.Wrap;
            _noteBanner = Add(header, new Border {
                Child = _note,
                CornerRadius = new CornerRadius(9),
                Background = B("#5A102036"),
                BorderBrush = B("#284668"),
                BorderThickness = new Thickness(0.7),
                Padding = new Thickness(11, 6.5, 11, 6.5)
            }, 0, 9, 0, 6);

            // Search / filter / sort sub-toolbar
            _subBar = Add(header, new StackPanel(), 0, 2, 0, 8);

            // ---- Bottom Footer ----
            var footerSep = new Border { Height = 1, Background = B("#246894BD"), Margin = new Thickness(0, 8, 0, 8) };
            var footerStack = new StackPanel();
            footerStack.Children.Add(footerSep);
            _status = T("", 11.5, muted);
            string legacyReports = _rt.Drives.LegacyReportsDirectory;
            Button footerBtn = GhostBtn(
                legacyReports != null ? "打开旧版报告" : "打开记录目录",
                delegate { _rt.Shell.OpenFolderOrSelect(legacyReports ?? Local.Data); });
            footerBtn.Padding = new Thickness(11, 5, 11, 5);
            footerStack.Children.Add(Pair(_status, footerBtn));
            DockPanel.SetDock(footerStack, Dock.Bottom);
            wrap.Children.Add(footerStack);

            // ---- Main Body (Virtualized ListBox OR Static ScrollViewer for Settings/Trend/Empty) ----
            var bodyHost = new Grid();
            wrap.Children.Add(bodyHost);

            _virtualList = CreateVirtualizedListBox();
            bodyHost.Children.Add(_virtualList);

            _staticContent = new StackPanel();
            _staticScroll = new ScrollViewer {
                Content = _staticContent,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed
            };
            bodyHost.Children.Add(_staticScroll);

            _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _searchDebounce.Tick += delegate {
                _searchDebounce.Stop();
                RequestRender();
            };

            _w.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e) {
                if (!Quitting) {
                    e.Cancel = true;
                    _w.Hide();
                }
            };

            ShowPanel = delegate {
                RequestRender();
                _w.Show();
                _w.Activate();
            };
            ExitAction = delegate {
                if (_engine != null) _engine.RequestCancel();
            };

            if (Tray != null && Tray.ContextMenuStrip != null) {
                Menu("查看磁盘空间", ShowPanel);
                Menu("扫描全部盘", delegate { StartScan(true); });
                Menu("提醒与保护名单", delegate { _parents.Clear(); _page = 4; ShowPanel(); });
                Menu("打开记录目录", delegate { _rt.Shell.OpenFolderOrSelect(Local.Data); });
            }

            foreach (string d in _drives) {
                DriveStatusInfo st = _rt.Drives.GetDriveStatus(d);
                _cardSummaries[d] = new DriveCardSummary {
                    Drive = d,
                    Available = st.Available,
                    FreeBytes = st.FreeBytes,
                    TotalBytes = st.TotalBytes
                };
            }

            _protection = Guard.Reload();
            _scheduler.HydrateFromDisk(_drives);
            foreach (string d in _drives) {
                DriveScheduleRecord rec = _scheduler.GetOrCreate(d);
                if (rec.LastValidBaselineTime != DateTime.MinValue) {
                    _latest[d] = new Snapshot {
                        Drive = d + @":\",
                        Time = rec.LastValidBaselineTime,
                        Free = rec.LastValidBaselineFree
                    };
                }
            }

            NotificationManager diskNotif = _rt.Notifications ?? Notifications;
            if (diskNotif != null && diskNotif.FallbackClickAction == null) {
                diskNotif.FallbackClickAction = ShowPanel;
            }

            _loaded = true;
            ComputeNext();
            UpdateStatus();

            if (!tray) {
                RequestRender();
                _w.Show();
            }

            if (_rt.EnableAutoTimers) {
                Work(delegate {
                    var loadedLatest = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
                    foreach (string d in _drives) {
                        Snapshot s = Snapshot.LatestBaselineSafe(d, 0).Value;
                        if (s != null && s.IsBaselineEligible) {
                            loadedLatest[d] = new Snapshot { Time = s.Time, Free = s.Free, Total = s.Total, Drive = s.Drive };
                        }
                    }
                    Post(delegate {
                        foreach (var kv in loadedLatest) {
                            _latest[kv.Key] = kv.Value;
                            _scheduler.SetValidBaseline(kv.Key, kv.Value.Time, kv.Value.Free);
                        }
                        ComputeNext();
                        UpdateStatus();
                        Schedule();
                    });
                });
                Tick(1, UpdateStatus);
                Tick(60, Schedule);
            }
        }

        // ---- Internal test / preview control helpers (zero reflection needed!) ----
        public void NavigateToPageSync(int pageIndex, int growthCat = 0, int cleanupFilter = 0, string drive = null) {
            if (!string.IsNullOrEmpty(drive)) _selected = drive;
            _parents.Clear();
            _page = pageIndex;
            _growthCategory = growthCat;
            _cleanupFilter = cleanupFilter;
            RenderSyncForPreview();
        }

        public void OpenDetailsSync(string dirPath) {
            if (_view == null) {
                _view = Snapshot.LatestSafe(_selected, 2).Value;
            }
            if (_view != null) {
                _parents.Push(new DrillState { Path = dirPath, ScrollOffset = 0 });
                RenderDetailsSync(dirPath);
            }
        }

        private ListBox CreateVirtualizedListBox() {
            var lb = new ListBox {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ItemContainerStyle = GetCleanListBoxItemStyle(),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0, 0, 4, 0)
            };
            VirtualizingStackPanel.SetIsVirtualizing(lb, true);
            VirtualizingStackPanel.SetVirtualizationMode(lb, VirtualizationMode.Recycling);
            VirtualizingStackPanel.SetScrollUnit(lb, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(lb, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(lb, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(lb, ScrollBarVisibility.Auto);

            string templateXaml =
                "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>"
                + "<DataTemplate.Resources>"
                + "  <Style TargetType='Button'>"
                + "    <Setter Property='Template'>"
                + "      <Setter.Value>"
                + "        <ControlTemplate TargetType='Button'>"
                + "          <Border Name='edge' CornerRadius='8' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' Padding='{TemplateBinding Padding}'>"
                + "            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
                + "          </Border>"
                + "          <ControlTemplate.Triggers>"
                + "            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='edge' Property='Background' Value='#3D648D'/><Setter TargetName='edge' Property='BorderBrush' Value='#82ECFC'/><Setter Property='Foreground' Value='White'/></Trigger>"
                + "            <Trigger Property='IsPressed' Value='True'><Setter TargetName='edge' Property='Opacity' Value='0.78'/></Trigger>"
                + "            <Trigger Property='IsEnabled' Value='False'><Setter TargetName='edge' Property='Opacity' Value='0.36'/></Trigger>"
                + "          </ControlTemplate.Triggers>"
                + "        </ControlTemplate>"
                + "      </Setter.Value>"
                + "    </Setter>"
                + "  </Style>"
                + "</DataTemplate.Resources>"
                + "<Border Name='rowCard' CornerRadius='12' Background='#A6172940' BorderBrush='#345072' BorderThickness='0.8' Padding='0,10,12,10' Margin='0,0,5,7' ToolTip='{Binding ToolTipText}'>"
                + "  <Border.Style>"
                + "    <Style TargetType='Border'>"
                + "      <Style.Triggers>"
                + "        <Trigger Property='IsMouseOver' Value='True'>"
                + "          <Setter Property='Background' Value='#D4203856'/>"
                + "          <Setter Property='BorderBrush' Value='#6294C2'/>"
                + "        </Trigger>"
                + "      </Style.Triggers>"
                + "    </Style>"
                + "  </Border.Style>"
                + "  <DockPanel LastChildFill='True'>"
                + "    <Border DockPanel.Dock='Left' Width='3' CornerRadius='1.5' Background='{Binding AccentBrush}' Margin='9,2,11,2'/>"
                + "    <StackPanel DockPanel.Dock='Right' Orientation='Horizontal' VerticalAlignment='Center' Margin='12,0,0,0'>"
                + "      <TextBlock Text='{Binding SizeText}' Foreground='{Binding SizeBrush}' FontSize='13' FontWeight='SemiBold' VerticalAlignment='Center' Margin='0,0,14,0'/>"
                + "      <Button Content='明细' Tag='{Binding}' Visibility='{Binding DetailsVisibility}' Cursor='Hand' Foreground='#E6F2FF' Background='#88213752' BorderBrush='#3E5C80' BorderThickness='0.75' Padding='11,5,11,5' Margin='0,0,6,0' FontSize='11.5'/>"
                + "      <Button Content='打开目录' Tag='{Binding}' Visibility='{Binding OpenVisibility}' Cursor='Hand' Foreground='#D7E7F8' Background='#661E324B' BorderBrush='#365273' BorderThickness='0.75' Padding='11,5,11,5' FontSize='11.5'/>"
                + "      <Button Content='{Binding CleanupLabel}' Tag='{Binding}' Visibility='{Binding CleanupVisibility}' IsEnabled='{Binding CleanupEnabled}' Cursor='Hand' Foreground='#FFE9CC' Background='#CC4D3922' BorderBrush='#FFC680' BorderThickness='0.8' Padding='11,5,11,5' Margin='6,0,0,0' FontSize='11.5'/>"
                + "    </StackPanel>"
                + "    <StackPanel VerticalAlignment='Center'>"
                + "      <StackPanel Orientation='Horizontal' VerticalAlignment='Center'>"
                + "        <TextBlock Text='{Binding Title}' Foreground='#F4F9FF' FontSize='13' FontWeight='SemiBold' TextTrimming='CharacterEllipsis' MaxWidth='330' VerticalAlignment='Center'/>"
                + "        <Border Visibility='{Binding BadgeVisibility}' Background='{Binding BadgeBg}' CornerRadius='5' Padding='6.5,1.5,6.5,1.5' Margin='8,0,0,0' VerticalAlignment='Center'>"
                + "          <TextBlock Text='{Binding BadgeText}' Foreground='{Binding BadgeFg}' FontSize='10' FontWeight='SemiBold'/>"
                + "        </Border>"
                + "        <Border Visibility='{Binding SecondBadgeVisibility}' Background='{Binding SecondBadgeBg}' CornerRadius='5' Padding='6.5,1.5,6.5,1.5' Margin='6,0,0,0' VerticalAlignment='Center'>"
                + "          <TextBlock Text='{Binding SecondBadgeText}' Foreground='{Binding SecondBadgeFg}' FontSize='10' FontWeight='SemiBold'/>"
                + "        </Border>"
                + "      </StackPanel>"
                + "      <TextBlock Text='{Binding Subtitle}' Foreground='#9EB7D2' FontSize='11' TextTrimming='CharacterEllipsis' Margin='0,3.5,0,0'/>"
                + "    </StackPanel>"
                + "  </DockPanel>"
                + "</Border>"
                + "</DataTemplate>";

            lb.ItemTemplate = (DataTemplate)XamlReader.Parse(templateXaml);
            lb.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowButtonClicked));
            return lb;
        }

        private void OnRowButtonClicked(object sender, RoutedEventArgs e) {
            var btn = e.OriginalSource as Button;
            if (btn == null) return;
            var row = btn.Tag as PanelRowItem;
            if (row == null) return;

            string text = btn.Content as string ?? "";
            if (text == "明细") {
                double offset = GetListScrollOffset();
                _parents.Push(new DrillState { Path = row.Path, ScrollOffset = offset });
                RequestRender();
            } else if (text == "打开目录") {
                _rt.Shell.OpenFolderOrSelect(row.Path);
            } else if (row.CandidateRef != null && row.BackupRef != null) {
                StartRecycle(row.CandidateRef, row.BackupRef);
            }
        }

        private double GetListScrollOffset() {
            ScrollViewer sv = FindScrollViewer(_virtualList);
            return sv != null ? sv.VerticalOffset : 0;
        }

        private void SetListScrollOffset(double offset) {
            Post(delegate {
                ScrollViewer sv = FindScrollViewer(_virtualList);
                if (sv != null) sv.ScrollToVerticalOffset(offset);
            });
        }

        private void ComputeNext() {
            DateTime now = _rt.Clock.Now;
            foreach (var kv in _latest) {
                if (kv.Value != null && kv.Value.Time != DateTime.MinValue) {
                    _scheduler.SetValidBaseline(kv.Key, kv.Value.Time, kv.Value.Free);
                }
            }
            _next = _scheduler.ComputeNextTime(_drives, now, _interval, _rt.Power.IsOnBattery, _batteryThrottle);
        }

        private void Schedule() {
            if (_engine != null) return;
            DateTime now = _rt.Clock.Now;
            List<string> dueDrives = _scheduler.GetDueDrives(
                _drives,
                now,
                _interval,
                _threshold * Local.MB,
                _rt.Drives,
                _rt.Power.IsOnBattery,
                _batteryThrottle);
            if (dueDrives.Count > 0) {
                StartScanDrives(dueDrives.ToArray());
            }
        }

        private void StartScan(bool allDrives) {
            string[] order = allDrives
                ? new string[] { _selected }.Concat(_drives.Where(d => !string.Equals(d, _selected, StringComparison.OrdinalIgnoreCase))).ToArray()
                : new string[] { _selected };
            StartScanDrives(order);
        }

        private void StartScanDrives(string[] order) {
            if (!_loaded || _engine != null || order == null || order.Length == 0) return;
            var sc = new Scan {
                ThrottleOnBattery = _batteryThrottle,
                PowerProvider = _rt.Power
            };
            _engine = sc;
            UpdateScanButtons(true);
            _msg = "";

            int limit = _threshold;

            Work(delegate {
                bool failed = false;
                bool degradedAny = false;
                bool cancelled = false;
                var failedDrives = new List<string>();
                var degradedDrives = new List<string>();

                for (int idx = 0; idx < order.Length; idx++) {
                    string d = order[idx];
                    try {
                        Snapshot old = Snapshot.LatestBaselineSafe(d, 2).Value;
                        Snapshot s = sc.Run(d + @":\");
                        ScanQualityAssessment qa = s.IsDegraded
                            ? new ScanQualityAssessment { IsDegraded = true, Reason = s.QualityReason }
                            : SnapshotComparer.EvaluateScanQuality(old, s);
                        GrowthReport report = qa.IsDegraded ? null : SnapshotComparer.Compare(old, s, limit * Local.MB);

                        if (qa.IsDegraded) {
                            degradedAny = true;
                            degradedDrives.Add(d);
                        }

                        DateTime attemptNow = _rt.Clock.Now;
                        Post(delegate {
                            if (!qa.IsDegraded) {
                                _latest[d] = new Snapshot { Time = s.Time, Free = s.Free, Total = s.Total, Drive = s.Drive };
                                _scheduler.RecordAttempt(d, ScanAttemptOutcome.Succeeded, s.Time, s);
                            } else {
                                _scheduler.RecordAttempt(d, ScanAttemptOutcome.Degraded, attemptNow, null);
                                _msg = d + " 盘扫描覆盖下降（已沿用上次有效基线，30 分钟后仅重试该盘）：" + qa.Reason;
                                Local.Log("[WARN] " + d + " scan quality degraded: " + qa.Reason);
                            }

                            if (!qa.IsDegraded && report != null && report.TotalIncreasedCount > 0) {
                                DirChange first = report.Increased[0];
                                string folder = first.Path;
                                string detail = (folder.Length > 58 ? "…" + folder.Substring(folder.Length - 56) : folder)
                                    + "   " + Local.Size(first.DeltaBytes, true);
                                string targetDrive = d;
                                NotificationManager mgr = _rt.Notifications ?? Notifications;
                                if (mgr != null) {
                                    mgr.Enqueue(
                                        d + " 盘有 " + report.FormatAlertCount() + "目录增长超过阈值",
                                        detail,
                                        "Disk",
                                        d,
                                        delegate { _selected = targetDrive; _parents.Clear(); _page = 2; ShowPanel(); },
                                        "disk|" + d + "|" + s.Time.Ticks,
                                        false);
                                }
                                Local.Log(d + " growth alerts realCount=" + report.TotalIncreasedCount + " max=" + first.DeltaBytes);
                            }
                        });
                    } catch (OperationCanceledException) {
                        cancelled = true;
                        DateTime cancelNow = _rt.Clock.Now;
                        for (int rem = idx; rem < order.Length; rem++) {
                            string cancelDrive = order[rem];
                            Post(delegate { _scheduler.RecordAttempt(cancelDrive, ScanAttemptOutcome.Cancelled, cancelNow, null); });
                        }
                        break;
                    } catch (Exception ex) {
                        failed = true;
                        failedDrives.Add(d);
                        DateTime failNow = _rt.Clock.Now;
                        Post(delegate { _scheduler.RecordAttempt(d, ScanAttemptOutcome.Failed, failNow, null); });
                        Local.LogError("Scan failed on " + d, ex);
                    }
                }

                Post(delegate {
                    _engine = null;
                    UpdateScanButtons(false);
                    ComputeNext();
                    if (cancelled) {
                        _msg = "扫描已取消，已保留上一次完整快照（20 分钟内不自动重扫）";
                    } else if (failed) {
                        _msg = string.Join("、", failedDrives) + " 盘扫描失败，15 分钟后仅重试异常盘";
                    } else if (degradedAny) {
                        _msg = string.Join("、", degradedDrives) + " 盘覆盖下降，已保留上次基线，30 分钟后仅重试异常盘";
                    }
                    UpdateStatus();
                    if (_w.IsVisible && _page != 4) RequestRender();
                });
            });
        }

        private void TogglePause() {
            if (_engine == null) return;
            if (_engine.Paused) {
                _engine.Resume();
                _pauseBtn.Content = "暂停";
            } else {
                _engine.Pause();
                _pauseBtn.Content = "继续";
            }
            UpdateStatus();
        }

        private void CancelScan() {
            if (_engine == null) return;
            _engine.RequestCancel();
            _cancelBtn.IsEnabled = false;
            _pauseBtn.IsEnabled = false;
            _status.Text = "正在取消扫描并保留现有快照…";
        }

        private void UpdateScanButtons(bool scanning) {
            _scanOneBtn.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
            _scanAllBtn.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
            _pauseBtn.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
            _cancelBtn.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
            _pauseBtn.IsEnabled = scanning;
            _cancelBtn.IsEnabled = scanning;
            _pauseBtn.Content = "暂停";
        }

        private void UpdateStatus() {
            if (_engine != null) {
                _status.Text = (_engine.Paused ? "扫描已暂停   " : "正在扫描   ") + _engine.Status;
                SetTip(Tray, _status.Text);
                return;
            }
            string batt = (_batteryThrottle && _rt.Power.IsOnBattery) ? "  ·  电池模式节流" : "";
            string text = !string.IsNullOrEmpty(_msg)
                ? _msg
                : ("每 " + _interval + " 小时扫描   ·   下次 " + _next.ToString("HH:mm") + "   ·   阈值 " + _threshold + " MB" + batt);
            _status.Text = text;
            SetTip(Tray, "磁盘监控 · " + text);
        }

        private void RenderHeaderChrome() {
            _cards.Children.Clear();
            _tabsHost.Children.Clear();
            _alertHost.Children.Clear();

            double cardW = (_w.Width - 58) / Math.Max(1, _drives.Length);
            for (int idx = 0; idx < _drives.Length; idx++) {
                string id = _drives[idx];
                bool isSel = string.Equals(id, _selected, StringComparison.OrdinalIgnoreCase);
                var panel = new StackPanel();
                var card = Add(_cards, new Border {
                    Child = panel,
                    CornerRadius = new CornerRadius(15),
                    Padding = new Thickness(16, 14, 16, 14),
                    Width = cardW,
                    Cursor = Cursors.Hand,
                    Background = isSel ? (Brush)Grad("#E2214364", "#D0162D48", 35) : (Brush)Grad("#B0182B44", "#A4122237", 35),
                    BorderBrush = isSel ? (Brush)Grad("#9CF3FF", "#4E95B8", 25) : B("#334E70"),
                    BorderThickness = new Thickness(isSel ? 1.25 : 0.85)
                }, idx > 0 ? 14 : 0);

                card.MouseLeftButtonDown += delegate {
                    _selected = id;
                    _parents.Clear();
                    if (_page == 4) _page = 0;
                    RequestRender();
                };

                DriveCardSummary cardSum;
                _cardSummaries.TryGetValue(id, out cardSum);
                if (cardSum != null && cardSum.Available && cardSum.TotalBytes > 0) {
                    var titleLeft = Row();
                    Add(titleLeft, T(id + " 盘", 14.5, ink, true));
                    if (isSel) Add(titleLeft, SoftPill("当前查看", cyan, "#2A82ECFC", 9.5), 8, 1);

                    FrameworkElement deltaEl;
                    if (!cardSum.HasTodayBaseline) {
                        deltaEl = SoftPill("等待今日基线", muted, "#268CA6C2", 10.5);
                    } else {
                        bool grew = cardSum.TodayUsedDelta > 0;
                        deltaEl = SoftPill(
                            "今日 " + Local.Size(cardSum.TodayUsedDelta, true),
                            grew ? amber : green,
                            grew ? "#2AFFC680" : "#266DF0CA",
                            11);
                    }
                    Add(panel, Pair(titleLeft, deltaEl));

                    double usedRatio = Math.Max(0.0, Math.Min(1.0, 1.0 - cardSum.FreeBytes / (double)cardSum.TotalBytes));
                    var valRow = Row();
                    Add(valRow, T(Local.Size(cardSum.FreeBytes), 24, ink, true));
                    Add(valRow, T("可用", 11.5, sub), 7, 7);
                    var capInfo = T("已用 " + (usedRatio * 100.0).ToString("0.0") + "%  ·  共 " + Local.Size(cardSum.TotalBytes), 11, muted);
                    Add(panel, Pair(valRow, capInfo), 0, 6);

                    var prog = Add(panel, new Grid { Height = 7 }, 0, 11);
                    Add(prog, new Border { Background = B("#26405E"), CornerRadius = new CornerRadius(3.5) });
                    Brush barBrush = usedRatio >= 0.88
                        ? (Brush)Grad("#FFC680", "#FF8B98", 0)
                        : (id == "D" ? (Brush)Grad("#62C8F8", "#94F5FF", 0) : (Brush)Grad("#87A8FF", "#82ECFC", 0));
                    Add(prog, new Border {
                        Background = barBrush,
                        CornerRadius = new CornerRadius(3.5),
                        Width = Math.Max(6, (card.Width - 34) * usedRatio),
                        HorizontalAlignment = HorizontalAlignment.Left
                    });
                } else {
                    Add(panel, T(id + " 盘", 14.5, ink, true));
                    Add(panel, T("该盘符当前不可用", 12, muted), 0, 10);
                }
            }

            // Unified frosted segmented bar for primary views + quiet right-aligned open drive button
            var segRow = Row();
            string[] tabNames = new string[] { "今日增长", "本周增长", "较上次", "空间检查", "历史趋势" };
            int[] tabIndices = new int[] { 0, 1, 2, 3, 5 };
            for (int i = 0; i < tabNames.Length; i++) {
                int tab = tabIndices[i];
                bool active = (_page == tab && _parents.Count == 0);
                Add(segRow, SegmentTab(tabNames[i], delegate { _parents.Clear(); _page = tab; RequestRender(); }, active), i > 0 ? 3 : 0);
            }
            var segBar = GlassTrough(segRow, 12, 4, 4);
            segBar.HorizontalAlignment = HorizontalAlignment.Left;

            var openDriveBtn = GhostBtn("打开 " + _selected + " 盘  ↗", delegate { _rt.Shell.OpenFolderOrSelect(_selected + @":\"); });
            openDriveBtn.Padding = new Thickness(12, 7, 12, 7);
            DockPanel.SetDock(openDriveBtn, Dock.Right);
            _tabsHost.Children.Add(openDriveBtn);
            _tabsHost.Children.Add(segBar);

            // Protection error banner (Item 01)
            if (_protection != null && !_protection.IsHealthy) {
                var alertRow = new DockPanel();
                var retryBtn = DangerBtn("重试读取", delegate {
                    _protection = Guard.Reload();
                    RequestRender();
                });
                DockPanel.SetDock(retryBtn, Dock.Right);
                alertRow.Children.Add(retryBtn);

                var msgStack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                Add(msgStack, T("保护名单读取异常 · 已暂停全部清理与覆盖保存", 12.5, coral, true));
                var desc = Add(msgStack, T(_protection.ErrorDetail, 11, "#FFD6DC"), 0, 3);
                desc.TextWrapping = TextWrapping.Wrap;
                alertRow.Children.Add(msgStack);

                var banner = Box(alertRow, "#DD401A28", 11, 12);
                banner.BorderBrush = B(coral);
                banner.BorderThickness = new Thickness(1);
                _alertHost.Children.Add(banner);
            }
        }

        private void RequestRender() {
            int reqId = Interlocked.Increment(ref _renderRequestId);
            _protection = Guard.Reload();
            RenderHeaderChrome();

            if (_page == 4) {
                ShowStaticMode();
                RenderSettings();
                return;
            }

            string drive = _selected;
            int page = _page;
            int growthCat = _growthCategory;
            int cleanupFilter = _cleanupFilter;
            int sortMode = _sortMode;
            string query = _searchQuery;
            string drillPath = _parents.Count > 0 ? _parents.Peek().Path : null;
            ProtectionSnapshot protSnap = _protection;
            DateTime today = _rt.Clock.Today;

            _note.Text = "正在后台加载 " + drive + " 盘快照…";

            Work(delegate {
                try {
                    object payload = BuildViewPayload(drive, page, growthCat, cleanupFilter, sortMode, query, drillPath, protSnap, today);
                    Post(delegate {
                        if (reqId != _renderRequestId) return;
                        ApplyViewPayload(payload);
                    });
                } catch (Exception ex) {
                    Local.LogError("DrivePanel async load " + drive + " p=" + page, ex);
                    Post(delegate {
                        if (reqId != _renderRequestId) return;
                        ShowStaticMode();
                        _subBar.Children.Clear();
                        _note.Text = "加载 " + drive + " 盘视图失败，现有页面已保留。";
                        _staticContent.Children.Clear();
                        var boxContent = new StackPanel();
                        Add(boxContent, T("读取数据时出错：" + ex.Message, 12.5, coral, true));
                        Add(boxContent, Btn("重试加载", RequestRender, true), 0, 10);
                        Add(_staticContent, Box(boxContent, panel, 18));
                    });
                }
            });
        }

        private void RenderSyncForPreview() {
            _protection = Guard.Reload();
            RenderHeaderChrome();
            if (_page == 4) {
                ShowStaticMode();
                RenderSettings();
                return;
            }
            string drillPath = _parents.Count > 0 ? _parents.Peek().Path : null;
            object payload = BuildViewPayload(_selected, _page, _growthCategory, _cleanupFilter, _sortMode, _searchQuery, drillPath, _protection, _rt.Clock.Today);
            ApplyViewPayload(payload);
        }

        private void RenderDetailsSync(string dirPath) {
            _protection = Guard.Reload();
            RenderHeaderChrome();
            object payload = BuildViewPayload(_selected, _page, _growthCategory, _cleanupFilter, _sortMode, _searchQuery, dirPath, _protection, _rt.Clock.Today);
            ApplyViewPayload(payload);
        }

        private sealed class LoadedViewPayload {
            public int Page;
            public string Drive;
            public string DrillPath;
            public Snapshot Current;
            public Snapshot Baseline;
            public GrowthReport Report;
            public List<WeeklyTrendGroup> TrendWeeks;
            public List<PanelRowItem> Rows = new List<PanelRowItem>();
            public int CorruptSkipped;
            public int DegradedSkipped;
            public Snapshot LatestDegradedObs;
            public int[] CleanupCounts;
            public long DirectBytes;
            public int TotalKids;
            public long DrillTotalBytes;
            public string NoteText;
            public string EmptyText;
            public ProtectionSnapshot ProtSnap;
            public Dictionary<string, DriveCardSummary> CardSummaries = new Dictionary<string, DriveCardSummary>(StringComparer.OrdinalIgnoreCase);
        }

        private Dictionary<string, DriveCardSummary> ComputeCardSummaries(DateTime today) {
            var map = new Dictionary<string, DriveCardSummary>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _drives.Length; i++) {
                string d = _drives[i];
                DriveStatusInfo st = _rt.Drives.GetDriveStatus(d);
                var sum = new DriveCardSummary {
                    Drive = d,
                    Available = st.Available,
                    FreeBytes = st.FreeBytes,
                    TotalBytes = st.TotalBytes
                };
                if (st.Available && st.TotalBytes > 0) {
                    var hist = Snapshot.HistorySafe(d);
                    Snapshot start = hist.Value.LastOrDefault(v => v.Time.Date == today);
                    if (start != null) {
                        sum.HasTodayBaseline = true;
                        sum.TodayUsedDelta = (st.TotalBytes - st.FreeBytes) - (start.Total - start.Free);
                    }
                }
                map[d] = sum;
            }
            return map;
        }

        private object BuildViewPayload(
            string drive,
            int page,
            int growthCat,
            int cleanupFilter,
            int sortMode,
            string query,
            string drillPath,
            ProtectionSnapshot protSnap,
            DateTime today) {

            var payload = new LoadedViewPayload {
                Page = page,
                Drive = drive,
                DrillPath = drillPath,
                ProtSnap = protSnap ?? Guard.Reload(),
                CardSummaries = ComputeCardSummaries(today)
            };
            protSnap = payload.ProtSnap;

            if (page == 5) {
                var histBatch = Snapshot.HistorySafe(drive);
                payload.CorruptSkipped = histBatch.CorruptFilesSkipped;
                payload.TrendWeeks = TrendBuilder.Build(histBatch.Value);
                payload.NoteText = "按本地日期统计已用空间变化（周一开始新的一周）。仅使用实际采样首尾时刻，缺失日期与单次采样不推算。";
                if (payload.CorruptSkipped > 0) {
                    payload.NoteText += "   ·   已跳过 " + payload.CorruptSkipped + " 份损坏快照";
                }
                return payload;
            }

            var latestBatch = Snapshot.LatestBaselineSafe(drive, 2);
            payload.CorruptSkipped += latestBatch.CorruptFilesSkipped;
            payload.DegradedSkipped += latestBatch.DegradedSkipped;
            payload.LatestDegradedObs = latestBatch.LatestDegradedObservation;
            Snapshot current = latestBatch.Value;
            payload.Current = current;

            if (current == null) {
                payload.NoteText = "正在准备 " + drive + " 盘基线" + (payload.CorruptSkipped > 0 ? ("（已跳过 " + payload.CorruptSkipped + " 份损坏快照）") : "");
                payload.EmptyText = "首次扫描结束后，这里会显示目录占用与增长变化。";
                return payload;
            }

            if (!string.IsNullOrEmpty(drillPath)) {
                Snapshot prevForDrill = ResolveBaseline(drive, page, current, today, ref payload.CorruptSkipped);
                payload.Baseline = prevForDrill;
                BuildDetailsRows(payload, drillPath, query, sortMode, protSnap);
                return payload;
            }

            if (page == 3) {
                BuildCleanupRows(payload, current, cleanupFilter, query, sortMode, protSnap);
                return payload;
            }

            Snapshot prev = ResolveBaseline(drive, page, current, today, ref payload.CorruptSkipped);
            payload.Baseline = prev;
            GrowthReport report = SnapshotComparer.Compare(prev, current, Local.MB);
            payload.Report = report;
            BuildGrowthRows(payload, report, current, prev, growthCat, query, sortMode, protSnap);
            return payload;
        }

        private Snapshot ResolveBaseline(string drive, int page, Snapshot current, DateTime today, ref int corruptSkipped) {
            if (page == 2) {
                var prevBatch = Snapshot.PreviousSafe(drive, current.SourcePath, 2);
                corruptSkipped += prevBatch.CorruptFilesSkipped;
                return prevBatch.Value;
            }
            DateTime startAt = page == 0 ? today : TrendBuilder.WeekStartMonday(today);
            var sinceBatch = Snapshot.SinceSafe(drive, startAt, 2);
            corruptSkipped += sinceBatch.CorruptFilesSkipped;
            return sinceBatch.Value;
        }

        private void BuildGrowthRows(
            LoadedViewPayload payload,
            GrowthReport report,
            Snapshot current,
            Snapshot prev,
            int growthCat,
            string query,
            int sortMode,
            ProtectionSnapshot protSnap) {

            string timeStr = current.Time.ToString("MM/dd HH:mm");
            string spanSummary;
            if (!report.HasBaseline) {
                spanSummary = "单次基线 " + timeStr + "（暂无可比早期快照）";
            } else {
                string startFmt = prev.Time.Year == current.Time.Year ? "MM/dd HH:mm" : "yyyy/MM/dd HH:mm";
                spanSummary = prev.Time.ToString(startFmt) + " 至 " + timeStr
                    + "   ·   盘符净变化 " + Local.Size(report.VolumeUsedDelta, true)
                    + (report.LogicalDeltaAvailable ? ("   ·   扫描逻辑 " + Local.Size(report.LogicalSizeDelta, true)) : "");
            }

            string telemetry = "跳过 " + current.Skips + " 目录 / " + current.Links + " 链接";
            if (current.ScanDurationMs >= 0) {
                telemetry += " · 耗时 " + (current.ScanDurationMs / 1000.0).ToString("0.0") + "s";
            }
            if (current.CoverageKnown) {
                telemetry += " · 覆盖 " + (current.CoverageRatio * 100.0).ToString("0.#") + "%";
            } else {
                telemetry += " · 旧版格式(3201)";
            }
            if (payload.CorruptSkipped > 0) {
                telemetry += " · 已跳过 " + payload.CorruptSkipped + " 份损坏快照";
            }
            if (payload.DegradedSkipped > 0 && payload.LatestDegradedObs != null) {
                telemetry += " · 已跳过 " + payload.DegradedSkipped + " 份低质量观测(" + payload.LatestDegradedObs.Time.ToString("MM/dd HH:mm") + ")";
            }
            if (report.QualityDegraded) {
                telemetry += " · ⚠ " + report.QualityNote;
            }
            payload.NoteText = spanSummary + "    |    " + telemetry;

            if (!report.HasBaseline) {
                // Show top-level directories of current baseline
                var topDirs = current.Sizes
                    .Where(x => x.Key.Length > 3 && x.Key.IndexOf('\\', 3) < 0)
                    .Select(x => MakeDirRow(x.Key, x.Value, 0, Local.Size(x.Value), sub, null, null, "", protSnap))
                    .ToList();
                payload.Rows = ApplySearchAndSort(topDirs, query, sortMode == 0 ? 1 : sortMode);
                if (payload.Rows.Count == 0) payload.EmptyText = "暂无目录记录。";
                return;
            }

            List<DirChange> source;
            switch (growthCat) {
                case 1: source = report.Added; break;
                case 2: source = report.Grown; break;
                case 3: source = report.Shrunk; break;
                case 4: source = report.Removed; break;
                case 5: source = report.Uncomparable; break;
                default: source = report.Increased; break;
            }

            if (source.Count == 0 && growthCat == 0 && string.IsNullOrWhiteSpace(query)) {
                // Friendly fallback: show largest top-level directories when no growth >= 1 MB
                var fallback = current.Sizes
                    .Where(x => x.Key.Length > 3 && x.Key.IndexOf('\\', 3) < 0)
                    .OrderByDescending(x => x.Value)
                    .Take(40)
                    .Select(x => MakeDirRow(x.Key, x.Value, 0, Local.Size(x.Value), sub, "当前占用", muted, "", protSnap))
                    .ToList();
                payload.Rows = fallback;
                return;
            }

            var rows = new List<PanelRowItem>(source.Count);
            for (int i = 0; i < source.Count; i++) {
                DirChange dc = source[i];
                string tone = dc.Kind == ChangeKind.Shrunk || dc.Kind == ChangeKind.Removed
                    ? green
                    : (dc.IsComparable ? amber : blue);
                string sizeStr;
                if (dc.Kind == ChangeKind.RecoveredReadable) sizeStr = Local.Size(dc.NewBytes) + "（恢复）";
                else if (dc.Kind == ChangeKind.UncertainAdded) sizeStr = Local.Size(dc.NewBytes) + "（可能新增）";
                else if (dc.Kind == ChangeKind.BecameUnreadable) sizeStr = Local.Size(dc.OldBytes) + "（未读到）";
                else sizeStr = Local.Size(dc.DeltaBytes, true);
                bool canDrill = dc.Kind != ChangeKind.Removed && dc.Kind != ChangeKind.BecameUnreadable && current.Sizes.ContainsKey(dc.Path);
                rows.Add(MakeDirRow(
                    dc.Path,
                    dc.NewBytes > 0 ? dc.NewBytes : dc.OldBytes,
                    dc.DeltaBytes,
                    sizeStr,
                    tone,
                    dc.BadgeText,
                    tone,
                    dc.Note,
                    protSnap,
                    canDrill));
            }
            payload.Rows = ApplySearchAndSort(rows, query, sortMode);
            if (payload.Rows.Count == 0) payload.EmptyText = "当前筛选条件下没有匹配的目录。";
        }

        private void BuildDetailsRows(
            LoadedViewPayload payload,
            string dirPath,
            string query,
            int sortMode,
            ProtectionSnapshot protSnap) {

            Snapshot current = payload.Current;
            Snapshot prev = payload.Baseline;
            long total;
            current.Sizes.TryGetValue(dirPath, out total);
            payload.DrillTotalBytes = total;

            List<string> kidKeys = current.GetDirectChildren(dirPath);
            payload.TotalKids = kidKeys.Count;

            // Share the exact same comparability/coverage/legacy-3201 logic as overview!
            Dictionary<string, DirChange> childChanges = SnapshotComparer.CompareDirectChildren(prev, current, kidKeys, Local.MB);

            long kidsSum = 0;
            var rows = new List<PanelRowItem>(kidKeys.Count);
            for (int i = 0; i < kidKeys.Count; i++) {
                string k = kidKeys[i];
                long curVal;
                if (!current.Sizes.TryGetValue(k, out curVal)) continue;
                kidsSum += curVal;

                DirChange dc;
                childChanges.TryGetValue(k, out dc);

                string sizeText = Local.Size(curVal);
                string tone = sub;
                string badge = null;
                string extraNote = "";
                long sortDelta = 0;

                if (dc != null) {
                    badge = dc.BadgeText;
                    extraNote = dc.Note ?? "";
                    if (dc.IsComparable) {
                        sizeText += "   " + Local.Size(dc.DeltaBytes, true);
                        tone = dc.DeltaBytes > 0 ? amber : green;
                        sortDelta = Math.Abs(dc.DeltaBytes);
                    } else {
                        tone = blue;
                        sortDelta = Math.Abs(dc.DeltaBytes);
                    }
                }
                rows.Add(MakeDirRow(k, curVal, sortDelta, sizeText, tone, badge, tone, extraNote, protSnap, true));
            }

            payload.DirectBytes = Math.Max(0, total - kidsSum);
            payload.NoteText = "目录明细   ·   " + dirPath;
            payload.Rows = ApplySearchAndSort(rows, query, sortMode);
            if (payload.Rows.Count == 0) payload.EmptyText = "该目录下没有符合条件的子目录。";
        }

        private void BuildCleanupRows(
            LoadedViewPayload payload,
            Snapshot current,
            int filter,
            string query,
            int sortMode,
            ProtectionSnapshot protSnap) {

            string[] kinds = new string[] { "全部", "重复文件", "安装包", "压缩包", "大型缓存" };
            int[] counts = new int[kinds.Length];
            var aliveItems = new List<Candidate>(current.Items.Count);

            for (int i = 0; i < current.Items.Count; i++) {
                Candidate c = current.Items[i];
                bool exists = c.Kind == "大型缓存"
                    ? _rt.Drives.DirectoryExists(c.FileName)
                    : _rt.Drives.FileExists(c.FileName);
                if (!exists) continue;
                aliveItems.Add(c);
                counts[0]++;
                for (int k = 1; k < kinds.Length; k++) {
                    if (c.Kind == kinds[k]) { counts[k]++; break; }
                }
            }
            payload.CleanupCounts = counts;

            string hashSummary = current.HashedFiles >= 0
                ? ("已校验 " + current.HashedFiles + " 个文件（" + Local.Size(current.HashedBytes) + "）")
                : "同盘同大小包 ≥ 8 MB 按 SHA-256 核对（单轮上限 4 GB）";
            if (current.UncheckedDuplicateCandidates > 0) {
                hashSummary += "  ·  未校验 " + current.UncheckedDuplicateCandidates + " 项"
                    + (!string.IsNullOrEmpty(current.UncheckedReason) ? ("（" + current.UncheckedReason + "）") : "");
            } else if (!string.IsNullOrEmpty(current.UncheckedReason)) {
                hashSummary += "  ·  " + current.UncheckedReason;
            }
            payload.NoteText = hashSummary + "  ·  大包 ≥ 100 MB  ·  缓存 ≥ 256 MB";

            var filtered = aliveItems
                .Where(c => filter == 0 || c.Kind == kinds[filter])
                .OrderByDescending(c => c.Kind == "重复文件")
                .ThenBy(c => c.Hash)
                .ThenByDescending(c => c.Bytes)
                .ToList();

            var rows = new List<PanelRowItem>(filtered.Count);
            for (int i = 0; i < filtered.Count; i++) {
                Candidate a = filtered[i];
                bool locked = Guard.IsPathLocked(a.FileName, protSnap);
                Candidate backup = null;
                if (a.Kind == "重复文件" && !a.IsHardLinkDuplicate) {
                    backup = aliveItems.FirstOrDefault(x =>
                        x != a
                        && string.Equals(x.Hash, a.Hash, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(x.FileName, a.FileName, StringComparison.OrdinalIgnoreCase)
                        && !a.IsSamePhysicalFile(x));
                }

                bool canShowCleanup = backup != null && !locked && protSnap != null && protSnap.CanCleanup;
                bool groupBusy = !string.IsNullOrEmpty(a.Hash) && _dupCoord.IsGroupBusy(a.Hash);

                string badge2 = null;
                string badge2Color = green;
                if (locked) { badge2 = "已保护"; badge2Color = green; }
                else if (a.IsHardLinkDuplicate) { badge2 = "硬链接同文件"; badge2Color = blue; }

                string subtitle = a.FileName;
                if (backup != null) {
                    subtitle += "   ·   保留副本：" + PathUtil.LeafName(backup.FileName);
                }

                rows.Add(new PanelRowItem {
                    Title = PathUtil.LeafName(a.FileName),
                    Subtitle = subtitle,
                    Path = a.FileName,
                    SizeText = Local.Size(a.Bytes),
                    SizeBrush = B(a.Kind == "重复文件" ? cyan : sub),
                    AccentBrush = B(a.Kind == "重复文件" ? cyan : (a.Kind == "大型缓存" ? blue : "#4E6E94")),
                    BadgeText = a.Kind,
                    BadgeFg = B(a.Kind == "重复文件" ? cyan : blue),
                    BadgeBg = B(a.Kind == "重复文件" ? "#2882ECFC" : "#269EC0FF"),
                    BadgeVisibility = Visibility.Visible,
                    SecondBadgeText = badge2 ?? "",
                    SecondBadgeFg = B(badge2Color),
                    SecondBadgeBg = B(locked ? "#246DF0CA" : "#269EC0FF"),
                    SecondBadgeVisibility = string.IsNullOrEmpty(badge2) ? Visibility.Collapsed : Visibility.Visible,
                    ToolTipText = locked ? ("受保护路径，仅可查看\n" + a.FileName) : a.FileName,
                    DetailsVisibility = Visibility.Collapsed,
                    OpenVisibility = Visibility.Visible,
                    CleanupVisibility = canShowCleanup ? Visibility.Visible : Visibility.Collapsed,
                    CleanupEnabled = canShowCleanup && !groupBusy,
                    CleanupLabel = groupBusy ? "校验中…" : "核对副本",
                    CandidateRef = a,
                    BackupRef = backup,
                    IsDirRow = false,
                    SortSize = a.Bytes,
                    SortDelta = a.Bytes
                });
            }

            payload.Rows = ApplySearchAndSort(rows, query, sortMode == 0 ? 1 : sortMode);
            if (payload.Rows.Count == 0) payload.EmptyText = "本次扫描范围内没有匹配项。";
        }

        private PanelRowItem MakeDirRow(
            string path,
            long sizeBytes,
            long deltaBytes,
            string sizeText,
            string toneHex,
            string badgeText,
            string badgeColorHex,
            string extraNote,
            ProtectionSnapshot protSnap,
            bool canDrill = true) {

            bool locked = Guard.IsPathLocked(path, protSnap);
            string subLine = path;
            if (!string.IsNullOrEmpty(extraNote)) {
                subLine = extraNote + "   ·   " + path;
            }
            string badgeBg = badgeColorHex == amber ? "#28FFC680"
                : (badgeColorHex == green ? "#246DF0CA"
                : (badgeColorHex == blue ? "#289EC0FF" : "#2882ECFC"));
            string accentHex = toneHex == amber ? amber
                : (toneHex == green ? green
                : (toneHex == blue ? blue : (toneHex == cyan ? cyan : "#47658A")));
            return new PanelRowItem {
                Title = PathUtil.LeafName(path),
                Subtitle = subLine,
                Path = path,
                SizeText = sizeText,
                SizeBrush = B(toneHex),
                AccentBrush = B(accentHex),
                BadgeText = badgeText ?? "",
                BadgeFg = B(badgeColorHex ?? cyan),
                BadgeBg = B(badgeBg),
                BadgeVisibility = string.IsNullOrEmpty(badgeText) ? Visibility.Collapsed : Visibility.Visible,
                SecondBadgeText = locked ? "已保护" : "",
                SecondBadgeFg = B(green),
                SecondBadgeBg = B("#226DF0CA"),
                SecondBadgeVisibility = locked ? Visibility.Visible : Visibility.Collapsed,
                ToolTipText = (locked ? "受保护，只可查看\n" : "") + path + (string.IsNullOrEmpty(extraNote) ? "" : ("\n" + extraNote)),
                DetailsVisibility = canDrill ? Visibility.Visible : Visibility.Collapsed,
                OpenVisibility = Visibility.Visible,
                CleanupVisibility = Visibility.Collapsed,
                CleanupEnabled = false,
                CleanupLabel = "",
                IsDirRow = true,
                SortSize = sizeBytes,
                SortDelta = Math.Abs(deltaBytes)
            };
        }

        private static List<PanelRowItem> ApplySearchAndSort(List<PanelRowItem> input, string query, int sortMode) {
            IEnumerable<PanelRowItem> seq = input;
            if (!string.IsNullOrWhiteSpace(query)) {
                string q = query.Trim();
                seq = seq.Where(r =>
                    (r.Path != null && r.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (r.Title != null && r.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (r.Subtitle != null && r.Subtitle.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0));
            }

            if (sortMode == 1) {
                return seq.OrderByDescending(r => r.SortSize).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (sortMode == 2) {
                return seq.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
            }
            return seq.OrderByDescending(r => r.SortDelta).ThenByDescending(r => r.SortSize).ToList();
        }

        private void ApplyViewPayload(object rawPayload) {
            var p = rawPayload as LoadedViewPayload;
            if (p == null) return;

            if (p.ProtSnap != null) _protection = p.ProtSnap;
            if (p.CardSummaries != null && p.CardSummaries.Count > 0) {
                foreach (var kv in p.CardSummaries) _cardSummaries[kv.Key] = kv.Value;
                RenderHeaderChrome();
            }

            _view = p.Current;
            _baseline = p.Baseline;
            _lastReport = p.Report;
            _note.Text = p.NoteText ?? "";
            _note.ToolTip = p.DrillPath;
            _subBar.Children.Clear();

            if (p.Page == 5) {
                ShowStaticMode();
                RenderTrend(p.TrendWeeks);
                return;
            }

            if (p.Current == null) {
                ShowStaticMode();
                _staticContent.Children.Clear();
                Add(_staticContent, Box(T(p.EmptyText ?? "暂无数据", 13, sub), panel, 22));
                return;
            }

            // Build contextual sub-bar (soft sub-filter chips so they never compete with the primary tab bar!)
            if (!string.IsNullOrEmpty(p.DrillPath)) {
                var nav = Row();
                Add(nav, Btn("‹  返回", delegate {
                    DrillState popped = _parents.Count > 0 ? _parents.Pop() : null;
                    RequestRender();
                    if (popped != null && popped.ScrollOffset > 0) SetListScrollOffset(popped.ScrollOffset);
                }), 0, 0, 8);
                Add(nav, GhostBtn("打开目录", delegate { _rt.Shell.OpenFolderOrSelect(p.DrillPath); }), 0, 0, 12);
                Add(nav, T("本层文件与小目录 " + Local.Size(p.DirectBytes) + "  ·  " + p.TotalKids + " 个子目录", 11.5, sub));
                Add(_subBar, Pair(nav, SoftPill("当前占用  " + Local.Size(p.DrillTotalBytes), cyan, "#2A82ECFC", 12)), 0, 0, 4, 7);
            } else if (p.Page == 3 && p.CleanupCounts != null) {
                string[] kinds = new string[] { "全部", "重复文件", "安装包", "压缩包", "大型缓存" };
                var pills = Row();
                for (int i = 0; i < kinds.Length; i++) {
                    int k = i;
                    Add(pills, SoftChip(kinds[i] + "  " + p.CleanupCounts[i], delegate { _cleanupFilter = k; RequestRender(); }, _cleanupFilter == k), 0, 0, 6);
                }
                Add(_subBar, pills, 0, 0, 0, 7);
            } else if (p.Report != null && p.Report.HasBaseline) {
                var r = p.Report;
                string incLabel = r.IsTruncated ? ("增长与新增 ≥" + r.TotalIncreasedCount) : ("增长与新增 " + r.TotalIncreasedCount);
                string[] cats = new string[] {
                    incLabel,
                    "新增 " + r.Added.Count,
                    "增长 " + r.Grown.Count,
                    "减少 " + r.Shrunk.Count,
                    "消失 " + r.Removed.Count,
                    "不可比 " + r.Uncomparable.Count
                };
                var pills = Row();
                for (int i = 0; i < cats.Length; i++) {
                    int c = i;
                    Add(pills, SoftChip(cats[i], delegate { _growthCategory = c; RequestRender(); }, _growthCategory == c), 0, 0, 6);
                }
                Add(_subBar, pills, 0, 0, 0, 7);
            }

            // Search + Sort toolbar
            Add(_subBar, BuildSearchSortBar(p.Rows.Count), 0, 0, 4, 2);

            if (p.Rows.Count == 0) {
                ShowStaticMode();
                _staticContent.Children.Clear();
                Add(_staticContent, Box(T(p.EmptyText ?? "没有匹配的条目。", 13, sub), panel, 22));
                return;
            }

            ShowVirtualMode();
            _virtualList.ItemsSource = p.Rows;
        }

        private FrameworkElement BuildSearchSortBar(int shownCount) {
            var left = Row();
            var searchBorder = new Border {
                CornerRadius = new CornerRadius(10),
                Background = B("#9A0C182B"),
                BorderBrush = B("#345072"),
                BorderThickness = new Thickness(0.85),
                Padding = new Thickness(10, 4.5, 7, 4.5),
                Width = 280
            };
            var searchInner = new DockPanel();
            UIElement icon = SearchGlyph("#799EC4");
            DockPanel.SetDock(icon, Dock.Left);
            searchInner.Children.Add(icon);

            _clearSearchBtn = new Button {
                Content = "×",
                FontSize = 11.5,
                Foreground = B(muted),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Padding = new Thickness(4, 0, 4, 0),
                Visibility = string.IsNullOrEmpty(_searchQuery) ? Visibility.Collapsed : Visibility.Visible
            };
            _clearSearchBtn.Click += delegate {
                _searchQuery = "";
                RequestRender();
            };
            DockPanel.SetDock(_clearSearchBtn, Dock.Right);
            searchInner.Children.Add(_clearSearchBtn);

            var inputHost = new Grid();
            var placeholder = new TextBlock {
                Text = "搜索路径或目录名…",
                FontSize = 11.5,
                Foreground = B("#6A87A8"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1, 0, 0, 0),
                IsHitTestVisible = false,
                Visibility = string.IsNullOrEmpty(_searchQuery) ? Visibility.Visible : Visibility.Collapsed
            };
            _searchBox = new TextBox {
                Text = _searchQuery,
                FontSize = 12,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = B(ink),
                CaretBrush = B(cyan),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _searchBox.TextChanged += delegate {
                _searchQuery = _searchBox.Text ?? "";
                bool empty = string.IsNullOrEmpty(_searchQuery);
                placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                _clearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                _searchDebounce.Stop();
                _searchDebounce.Start();
            };
            inputHost.Children.Add(placeholder);
            inputHost.Children.Add(_searchBox);
            searchInner.Children.Add(inputHost);
            searchBorder.Child = searchInner;
            Add(left, searchBorder, 0, 0, 12);

            _listSummary = Add(left, T("共 " + shownCount + " 项", 11, muted));

            var sortRow = Row();
            string[] sortNames = new string[] { "按变化", "按大小", "按路径" };
            for (int i = 0; i < sortNames.Length; i++) {
                int sm = i;
                var sb = Add(sortRow, SoftChip(sortNames[i], delegate { _sortMode = sm; RequestRender(); }, _sortMode == sm), i > 0 ? 3 : 0);
                sb.Padding = new Thickness(10, 4, 10, 4);
                sb.FontSize = 11;
            }
            var sortTrough = GlassTrough(sortRow, 10, 3, 3);
            return Pair(left, sortTrough);
        }

        private void ShowVirtualMode() {
            _virtualList.Visibility = Visibility.Visible;
            _staticScroll.Visibility = Visibility.Collapsed;
        }

        private void ShowStaticMode() {
            _virtualList.Visibility = Visibility.Collapsed;
            _staticScroll.Visibility = Visibility.Visible;
        }

        private void RenderTrend(List<WeeklyTrendGroup> weeks) {
            _staticContent.Children.Clear();
            if (weeks == null || weeks.Count == 0) {
                Add(_staticContent, Box(T("暂无历史记录", 13, sub), panel, 22));
                return;
            }

            foreach (WeeklyTrendGroup wk in weeks) {
                string wkRange = wk.WeekStart.Month == wk.WeekEnd.Month
                    ? wk.WeekStart.ToString("yyyy/MM/dd") + " 周"
                    : (wk.WeekStart.ToString("MM/dd") + " – " + wk.WeekEnd.ToString("MM/dd") + " 跨月周");
                var wkLeft = Row();
                Add(wkLeft, T(wkRange, 13, cyan, true));
                if (wk.MissingDaysInSpan > 0) {
                    Add(wkLeft, SoftPill("缺 " + wk.MissingDaysInSpan + " 天未采样", muted, "#228CA6C2", 10), 10, 0);
                }
                string wkDeltaText = wk.IsSingleSample ? "单次采样" : Local.Size(wk.UsedDelta, true);
                string wkFg = wk.IsSingleSample ? muted : (wk.UsedDelta <= 0 ? green : amber);
                string wkBg = wk.IsSingleSample ? "#228CA6C2" : (wk.UsedDelta <= 0 ? "#246DF0CA" : "#26FFC680");
                Add(_staticContent, Pair(wkLeft, SoftPill(wkDeltaText, wkFg, wkBg, 11)), 2, 10, 8, 7);

                foreach (DailyTrendRow day in wk.Days) {
                    var row = Row();
                    var dateTb = Add(row, T(day.Date.ToString("MM/dd"), 13, ink, true));
                    dateTb.Width = 52;
                    string span = day.IsSingleSample
                        ? (day.LastTime.ToString("HH:mm") + "（单次）")
                        : (day.FirstTime.ToString("HH:mm") + " – " + day.LastTime.ToString("HH:mm"));
                    var spanTb = Add(row, T(span, 11.5, sub), 10);
                    spanTb.Width = 118;

                    var meter = Add(row, new Grid { Width = 170, Height = 6.5, VerticalAlignment = VerticalAlignment.Center }, 12);
                    Add(meter, new Border { Background = B("#26405E"), CornerRadius = new CornerRadius(3.25) });
                    double usedRatio = day.LatestTotal > 0 ? Math.Max(0.0, Math.Min(1.0, 1.0 - day.LatestFree / (double)day.LatestTotal)) : 0;
                    Add(meter, new Border {
                        Background = Grad("#80A9FF", "#82ECFC", 0),
                        CornerRadius = new CornerRadius(3.25),
                        Width = Math.Max(5, 170 * usedRatio),
                        HorizontalAlignment = HorizontalAlignment.Left
                    });

                    Add(row, T("可用 " + Local.Size(day.LatestFree), 11.5, sub), 18);
                    string rightText = day.IsSingleSample ? "单次采样" : Local.Size(day.UsedDelta, true);
                    string rightFg = day.IsSingleSample ? muted : (day.UsedDelta <= 0 ? green : amber);
                    string rightBg = day.IsSingleSample ? "#208CA6C2" : (day.UsedDelta <= 0 ? "#226DF0CA" : "#24FFC680");
                    Add(_staticContent, Box(Pair(row, SoftPill(rightText, rightFg, rightBg, 11.5)), "#A4162840", 11, 11), 0, 0, 6, 6);
                }
            }
        }

        private void StartRecycle(Candidate target, Candidate backup) {
            ProtectionSnapshot snap = Guard.Reload();
            _protection = snap;
            if (!snap.CanCleanup) {
                RenderHeaderChrome();
                if (_rt.ShowDialogs) MessageBox.Show(_w, snap.ErrorDetail, "保护名单异常", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (Guard.IsPathLocked(target.FileName, snap) || !Guard.Plain(target.FileName)) {
                if (_rt.ShowDialogs) MessageBox.Show(_w, "文件受保护或属性已变化，无法处理。", "核对重复文件");
                RequestRender();
                return;
            }
            if (_dupCoord.IsGroupBusy(target.Hash)) {
                if (_rt.ShowDialogs) MessageBox.Show(_w, "该重复文件组正在核对处理中，请稍候。", "核对重复文件");
                return;
            }

            if (_rt.ShowDialogs) {
                MessageBoxResult confirm = MessageBox.Show(
                    _w,
                    "将这份重复文件移入回收站？（绝不会永久删除）\n\n待移入回收站：\n" + target.FileName
                    + "\n\n保留副本：\n" + backup.FileName
                    + "\n\n文件大小：" + Local.Size(target.Bytes)
                    + "\n确认后将重新核对两份文件的 SHA-256、卷标识与文件 ID。",
                    "核对重复文件",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes) return;
            }

            // Lock UI indicator immediately
            RequestRender();

            Work(delegate {
                RecycleResult result = _dupCoord.ExecuteVerifiedRecycle(target, backup, _rt.Recycler, null, null);
                Post(delegate {
                    if (result.Succeeded && _view != null) {
                        SyncSnapshotAfterRecycle(_view, target);
                    }
                    if (_rt.ShowDialogs) {
                        MessageBoxImage img = result.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning;
                        MessageBox.Show(_w, result.Message, result.Succeeded ? "已移入回收站" : "未处理", MessageBoxButton.OK, img);
                    }
                    RequestRender();
                });
            });
        }

        public static void SyncSnapshotAfterRecycle(Snapshot snapshot, Candidate recycled) {
            if (snapshot == null || recycled == null) return;
            snapshot.Items.RemoveAll(c =>
                string.Equals(PathUtil.NormalizeOrRaw(c.FileName), PathUtil.NormalizeOrRaw(recycled.FileName), StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(recycled.Hash)) {
                var remaining = snapshot.Items
                    .Where(c => string.Equals(c.Hash, recycled.Hash, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var distinctPhysical = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < remaining.Count; i++) {
                    Candidate c = remaining[i];
                    distinctPhysical.Add(c.HasPhysicalIdentity
                        ? (c.VolumeSerial.ToString("X8") + ":" + c.FileIndex.ToString("X16"))
                        : PathUtil.NormalizeOrRaw(c.FileName));
                }
                if (distinctPhysical.Count < 2) {
                    for (int i = 0; i < remaining.Count; i++) {
                        Candidate c = remaining[i];
                        c.Kind = !string.IsNullOrEmpty(c.OriginalKind) ? c.OriginalKind : "压缩包";
                        if (c.Bytes < 100L * Local.MB) {
                            snapshot.Items.Remove(c);
                        }
                    }
                }
            }
        }

        private TextBox Field(StackPanel p, int val) {
            var tb = new TextBox {
                Text = val.ToString(),
                FontSize = 13,
                Width = 68,
                Background = Brushes.Transparent,
                Foreground = B(ink),
                BorderThickness = new Thickness(0),
                CaretBrush = B(cyan),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            var box = new Border {
                Child = tb,
                CornerRadius = new CornerRadius(9),
                Background = B("#9A0C182B"),
                BorderBrush = B("#38567A"),
                BorderThickness = new Thickness(0.85),
                Padding = new Thickness(10, 5, 8, 5),
                Margin = new Thickness(8, 0, 8, 0)
            };
            p.Children.Add(box);
            return tb;
        }

        private void RenderSettings() {
            _subBar.Children.Clear();
            _staticContent.Children.Clear();
            _note.Text = "只在磁盘监控运行期间采样。可用空间快速减少时会提前扫描，两次自动扫描至少间隔 20 分钟。";

            var prefsCard = new StackPanel();
            Add(prefsCard, T("扫描与提醒策略", 13.5, cyan, true), 0, 0, 0, 10);
            var prefsRow = Add(prefsCard, Row(), 0, 0, 0, 10);
            Add(prefsRow, T("单目录增长", 12.5, ink));
            TextBox sizeBox = Field(prefsRow, _threshold);
            Add(prefsRow, T("MB 提醒     每", 12.5, ink));
            TextBox hrsBox = Field(prefsRow, _interval);
            Add(prefsRow, T("小时扫描", 12.5, ink));

            var battCheck = new CheckBox {
                Content = "电池模式节流（使用电池时放缓扫描并延后定时任务）",
                IsChecked = _batteryThrottle,
                Foreground = B(sub),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            Add(prefsCard, battCheck, 0, 2, 0, 2);

            Add(prefsRow, Btn("保存设置", delegate {
                int a, b;
                if (!int.TryParse(sizeBox.Text, out a) || a < 16 || a > 1048576 || !int.TryParse(hrsBox.Text, out b) || b < 1 || b > 24) {
                    MessageBox.Show(_w, "请输入 16 至 1048576 MB，间隔 1 至 24 小时。", "设置");
                    return;
                }
                _threshold = a;
                _interval = b;
                _batteryThrottle = battCheck.IsChecked == true;
                Local.Save("threshold", a.ToString());
                Local.Save("hours", b.ToString());
                Local.Save("batteryThrottle", _batteryThrottle ? "1" : "0");
                ComputeNext();
                UpdateStatus();
                if (_rt.EnableAutoTimers) Schedule();
                RequestRender();
            }, true), 18);

            Add(_staticContent, Box(prefsCard, "#A8162840", 16, 14), 0, 2, 6, 14);

            ProtectionSnapshot snap = _protection ?? Guard.Reload();
            var addBtn = Btn("＋  添加文件夹", delegate {
                using (var dlg = new F.FolderBrowserDialog { Description = "选取需要保护的文件夹（支持盘符根目录）", ShowNewFolderButton = false }) {
                    if (dlg.ShowDialog() == F.DialogResult.OK) {
                        ProtectionSaveResult res = Guard.AddCustomRoot(dlg.SelectedPath, snap.Version);
                        if (res.Outcome != ProtectionSaveOutcome.Saved && _rt.ShowDialogs) {
                            MessageBox.Show(_w, res.Message, "保护名单");
                        }
                        RequestRender();
                    }
                }
            });
            addBtn.IsEnabled = snap.CanModify;
            if (!snap.CanModify) addBtn.ToolTip = "保护名单读取失败，已禁用覆盖保存";

            Add(_staticContent, Pair(T("保护名单", 14.5, ink, true), addBtn), 2, 0, 8, 5);
            Add(_staticContent, T("内置实验、科研、虚拟机及系统目录保护。只统计占用，严禁从此面板清理。", 11.5, sub), 2, 0, 0, 10);

            if (snap.CustomRoots != null && snap.CustomRoots.Length > 0) {
                foreach (string p in snap.CustomRoots) {
                    string folder = p;
                    var rmBtn = GhostBtn("取消自定义保护", delegate {
                        ProtectionSaveResult res = Guard.RemoveCustomRoot(folder, snap.Version);
                        if (res.Outcome != ProtectionSaveOutcome.Saved && _rt.ShowDialogs) {
                            MessageBox.Show(_w, res.Message, "保护名单");
                        }
                        RequestRender();
                    });
                    rmBtn.IsEnabled = snap.CanModify;
                    rmBtn.Padding = new Thickness(10, 4.5, 10, 4.5);
                    Add(_staticContent, Box(Pair(T(folder, 12, ink, true), rmBtn), "#A6182C46", 10, 10), 0, 0, 6, 6);
                }
            } else {
                Add(_staticContent, T(snap.IsHealthy ? "当前无自定义保护路径。" : "正在保留上次有效保护状态（当前无法读取配置文件）。", 11.5, muted), 2, 0, 0, 8);
            }

            var builtCard = new StackPanel();
            for (int i = 0; i < Guard.Defaults.Length; i++) {
                string d = Guard.Defaults[i];
                Add(builtCard, Pair(T(d, 11.5, sub), SoftPill("内置保护", green, "#206DF0CA", 10)), 2, i > 0 ? 6 : 0, 2, 0);
            }
            Add(_staticContent, Box(builtCard, "#7813233A", 12, 12), 0, 6, 6, 6);
        }
    }
}
