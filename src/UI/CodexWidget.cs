using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using F = System.Windows.Forms;

namespace Ice {
    public sealed class Widget : MainApp {
        private readonly AppRuntime _rt;
        private readonly ISessionSource _sessions;
        private readonly NotificationManager _notifications;

        private Window _w;
        private Border _frameBorder;
        private StackPanel _fullBody, _list;
        private Grid _compactBar;
        private TextBlock _state, _clock, _running, _waiting, _done, _label, _footer, _privacyBadge;
        private TextBlock _cState, _cClock, _cCounts;
        private Ellipse _dot, _halo, _cDot, _cHalo;
        private Button _compactBtn, _foldBtn, _privacyBtn;

        private bool _busy;
        private bool _ready;
        private bool _expanded;
        private bool _compact;
        private bool _silenced;
        private bool _hideTitles;
        private bool _privacyMode;
        private bool _topmost;
        private bool _fullscreenAvoid;
        private bool _hiddenByFullscreen;
        private double _windowOpacity;
        private int _timeout;
        private string _lastTone = "";
        private string _namesSignature = "";

        private List<Turn> _rows = new List<Turn>();
        private DateTime _resumeGraceUntil = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _alertedStale = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _alertedApproval = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _waitEpochBySession = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public Window Window { get { return _w; } }

        public Widget() : this(new AppRuntime { Notifications = Notifications }) { }

        public Widget(AppRuntime runtime) {
            _rt = runtime ?? new AppRuntime();
            _sessions = _rt.SessionSource ?? new Sessions(_rt.Clock, _rt.ProcessProbe);
            _notifications = _rt.Notifications ?? Notifications;

            _silenced = Local.Flag("silent", false);
            _timeout = Local.Number("idle", 10, 1, 120);
            _compact = Local.Flag("widget.compact", false);
            _hideTitles = Local.Flag("widget.hideTitle", false);
            _privacyMode = Local.Flag("widget.privacy", false);
            _topmost = Local.Flag("widget.topmost", true);
            _fullscreenAvoid = Local.Flag("widget.fullscreenHide", true);
            int opPct = Local.Number("widget.opacity", 94, 55, 100);
            _windowOpacity = opPct / 100.0;

            if (_notifications != null) {
                _notifications.IsSilencedProvider = delegate { return _silenced || _privacyMode; };
                _notifications.DetailRedactor = delegate(NotificationItem item) {
                    if ((_hideTitles || _privacyMode) && item != null && item.TargetKind == "Codex") {
                        return "点击返回对应会话";
                    }
                    return item != null ? item.Detail : "";
                };
                _notifications.FallbackClickAction = delegate {
                    _expanded = true;
                    if (_compact) SetCompact(false);
                    if (ShowPanel != null) ShowPanel();
                    RefreshList();
                };
            }

            _w = Shell("Codex 任务", 292, _compact ? 48 : 226, true);
            _w.WindowStartupLocation = WindowStartupLocation.Manual;
            _w.Topmost = _topmost;
            _w.Opacity = _windowOpacity;

            RestoreWindowPosition();

            var rootStack = new StackPanel();
            _frameBorder = Frame(rootStack, _compact ? 10 : 16);
            _w.Content = _frameBorder;

            BuildCompactBar(rootStack);
            BuildFullCard(rootStack);
            ApplyModeLayout();

            _w.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e) {
                if (!Quitting) {
                    e.Cancel = true;
                    _w.Hide();
                }
            };

            ShowPanel = delegate {
                _hiddenByFullscreen = false;
                ClampCurrentWindow();
                _w.Show();
                _w.Topmost = _topmost;
            };

            OnSystemResume = delegate {
                _sessions.NotifySystemResume();
                _resumeGraceUntil = _sessions.ResumeGraceUntil;
                Paint();
            };

            OnDisplayChanged = delegate {
                ClampCurrentWindow();
            };

            BuildTrayMenu();

            _w.Show();
            if (_rt.EnableAutoTimers) {
                Tick(1, OnUiSecondTick);
                Tick(3, Poll);
                Poll();
            }
        }

        private void BuildCompactBar(Panel parent) {
            _compactBar = new Grid { Height = 28 };
            var left = Row();

            var mark = Add(left, new Grid { Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center });
            _cHalo = Add(mark, new Ellipse { Fill = B(cyan), Opacity = 0.28 });
            _cDot = Add(mark, new Ellipse { Fill = B(cyan), Width = 7.5, Height = 7.5 });

            _cState = Add(left, T("连接中", 12, cyan, true), 7);
            _cClock = Add(left, T("00:00", 13.5, ink, true), 9);
            _cClock.FontFamily = new FontFamily("Consolas");
            _cCounts = Add(left, T("0·0·0", 10.5, muted), 9);
            left.Cursor = Cursors.SizeAll;
            left.MouseLeftButtonDown += OnDragStart;

            var right = Row();
            var expandBtn = Add(right, GhostBtn("▴", delegate { SetCompact(false); }));
            expandBtn.Padding = new Thickness(7, 2, 7, 2);
            expandBtn.FontSize = 11;
            expandBtn.ToolTip = "展开完整卡片";

            var hideBtn = Add(right, GhostBtn("−", delegate { _w.Hide(); }), 4);
            hideBtn.Padding = expandBtn.Padding;
            hideBtn.FontSize = 11;
            hideBtn.ToolTip = "收起到托盘";

            _compactBar.Children.Add(Pair(left, right));
            parent.Children.Add(_compactBar);
        }

        private void BuildFullCard(Panel parent) {
            _fullBody = new StackPanel();

            var head = Row();
            var mark = Add(head, new Grid { Width = 19, Height = 19 });
            _halo = Add(mark, new Ellipse { Fill = B(cyan), Opacity = 0.28 });
            _dot = Add(mark, new Ellipse { Fill = B(cyan), Width = 8.5, Height = 8.5 });
            Add(head, T("Codex", 15.5, ink, true), 8);
            _privacyBadge = Add(head, T("隐私", 9.5, amber, true), 7, 1);
            _privacyBadge.Visibility = (_privacyMode || _hideTitles) ? Visibility.Visible : Visibility.Collapsed;
            head.Cursor = Cursors.SizeAll;
            head.MouseLeftButtonDown += OnDragStart;

            var icons = Row();
            _privacyBtn = Add(icons, GhostBtn("隐", TogglePrivacyQuick, _privacyMode));
            _privacyBtn.Padding = new Thickness(6.5, 2.5, 6.5, 2.5);
            _privacyBtn.FontSize = 10.5;
            _privacyBtn.ToolTip = "切换答辩隐私模式（隐藏标题并静音）";

            _compactBtn = Add(icons, GhostBtn("▾", delegate { SetCompact(true); }), 4);
            _compactBtn.Padding = new Thickness(7, 2.5, 7, 2.5);
            _compactBtn.FontSize = 10.5;
            _compactBtn.ToolTip = "折叠为紧凑条";

            _foldBtn = Add(icons, GhostBtn("≡", delegate { _expanded = !_expanded; RefreshList(); }), 4);
            _foldBtn.Padding = new Thickness(7.5, 2.5, 7.5, 2.5);
            _foldBtn.ToolTip = "展开/收起会话列表";

            var hide = Add(icons, GhostBtn("−", delegate { _w.Hide(); }), 4);
            hide.Padding = new Thickness(7.5, 2.5, 7.5, 2.5);
            hide.ToolTip = "收起到托盘";

            Add(_fullBody, Pair(head, icons));

            _state = T("正在连接", 14, cyan, true);
            _clock = T("00:00", 22, ink, true);
            _clock.FontFamily = new FontFamily("Consolas");
            var focus = Add(_fullBody, Pair(_state, _clock), 0, 11);
            focus.Cursor = Cursors.Hand;
            focus.MouseLeftButtonUp += delegate { Jump(_rows.FirstOrDefault()); };

            _label = Add(_fullBody, T("读取本机任务记录…", 11.5, sub), 0, 3);
            _label.Cursor = Cursors.Hand;
            _label.MouseLeftButtonUp += delegate { Jump(_rows.FirstOrDefault()); };

            var counters = Add(_fullBody, new UniformGrid { Columns = 3 }, 0, 12);
            _running = Counter(counters, "运行中", cyan, 0);
            _waiting = Counter(counters, "待确认", amber, 6);
            _done = Counter(counters, "今日完成", green, 6);

            Add(_fullBody, new Border { Height = 1, Background = B("#2280C4F0") }, 0, 10, 0, 0);
            _footer = Add(_fullBody, T("", 10.5, muted), 0, 7);
            _list = Add(_fullBody, new StackPanel(), 0, 7);

            parent.Children.Add(_fullBody);
        }

        private void BuildTrayMenu() {
            if (Tray == null || Tray.ContextMenuStrip == null) return;
            Menu("显示悬浮窗", ShowPanel);
            Menu("打开当前会话", delegate { Jump(_rows.FirstOrDefault()); });
            Menu("切换紧凑条模式", delegate { SetCompact(!_compact); });
            Menu("切换答辩隐私模式（隐藏标题+静音）", TogglePrivacyQuick);
            Menu("隐藏/显示会话标题", delegate {
                _hideTitles = !_hideTitles;
                Local.Save("widget.hideTitle", _hideTitles ? "1" : "0");
                if (_hideTitles && _notifications != null) {
                    _notifications.RedactQueuedDetails(delegate(NotificationItem item) {
                        return item != null && item.TargetKind == "Codex" ? "点击返回对应会话" : (item != null ? item.Detail : "");
                    });
                }
                Paint();
                RefreshList();
            });
            Menu("切换置顶显示", delegate {
                _topmost = !_topmost;
                _w.Topmost = _topmost;
                Local.Save("widget.topmost", _topmost ? "1" : "0");
                Paint();
            });
            Menu("切换全屏避让（PPT/视频/游戏）", delegate {
                _fullscreenAvoid = !_fullscreenAvoid;
                Local.Save("widget.fullscreenHide", _fullscreenAvoid ? "1" : "0");
                if (!_fullscreenAvoid && _hiddenByFullscreen) {
                    _hiddenByFullscreen = false;
                    _w.Show();
                }
            });

            Tray.ContextMenuStrip.Items.Add(new F.ToolStripSeparator());
            foreach (int op in new int[] { 100, 94, 80, 65 }) {
                int pct = op;
                Menu("透明度  " + pct + "%", delegate {
                    _windowOpacity = pct / 100.0;
                    _w.Opacity = _windowOpacity;
                    Local.Save("widget.opacity", pct.ToString());
                });
            }

            Tray.ContextMenuStrip.Items.Add(new F.ToolStripSeparator());
            foreach (int minutes in new int[] { 5, 10, 20, 30 }) {
                int m = minutes;
                Menu("无进展提醒  " + m + " 分钟", delegate {
                    _timeout = m;
                    Local.Save("idle", m.ToString());
                    Paint();
                });
            }
            Menu("切换通知静音", delegate {
                _silenced = !_silenced;
                Local.Save("silent", _silenced ? "1" : "0");
                if (_silenced && _notifications != null) {
                    _notifications.ClearPendingAndActive();
                }
                Paint();
            });
            Menu("重置悬浮窗位置", delegate {
                var screens = GetCurrentScreens();
                Point p = WindowPositioner.ComputeDefaultPosition(screens, _w.Width, _w.Height);
                _w.Left = p.X;
                _w.Top = p.Y;
                Local.Save("widget.pos", "");
                ShowPanel();
            });
            Menu("隐藏悬浮窗", delegate { _w.Hide(); });
        }

        private List<ScreenWorkArea> GetCurrentScreens() {
            double sx, sy;
            WindowPositioner.GetDpiScale(_w, out sx, out sy);
            return _rt.Screens.GetScreens(sx, sy);
        }

        private void RestoreWindowPosition() {
            var screens = GetCurrentScreens();
            Point pos = WindowPositioner.RestorePosition(Local.Read("widget.pos"), screens, _w.Width, _w.Height);
            _w.Left = pos.X;
            _w.Top = pos.Y;
        }

        private void ClampCurrentWindow() {
            var screens = GetCurrentScreens();
            ScreenWorkArea target = WindowPositioner.FindContainingOrNearest(screens, _w.Left, _w.Top, _w.Width, _w.Height);
            Point clamped = WindowPositioner.ClampToWorkArea(target.DipWorkArea, _w.Left, _w.Top, _w.Width, _w.Height);
            _w.Left = clamped.X;
            _w.Top = clamped.Y;
        }

        private void OnDragStart(object sender, MouseButtonEventArgs e) {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try {
                _w.DragMove();
                var screens = GetCurrentScreens();
                string serialized = WindowPositioner.SerializePosition(Local.Read("widget.pos"), screens, _w.Left, _w.Top, _w.Width, _w.Height);
                Local.Save("widget.pos", serialized);
            } catch { }
        }

        public void SetCompact(bool compact) {
            _compact = compact;
            Local.Save("widget.compact", _compact ? "1" : "0");
            ApplyModeLayout();
            Paint();
        }

        public void SetPrivacyForPreview(bool hideTitles, bool privacyMode) {
            _hideTitles = hideTitles;
            _privacyMode = privacyMode;
            Paint();
            RefreshList();
        }

        public void ApplySnapshotForPreview(List<Turn> turns, bool accessible, bool expanded = false, bool compact = false) {
            _rows = turns ?? new List<Turn>();
            _ready = true;
            _expanded = expanded;
            _compact = compact;
            ApplyModeLayout();
            Paint(accessible);
            RefreshList();
        }

        private void TogglePrivacyQuick() {
            _privacyMode = !_privacyMode;
            Local.Save("widget.privacy", _privacyMode ? "1" : "0");
            if (_privacyMode && _notifications != null) {
                // Immediately drop any queued or active plaintext notifications and never replay them later
                _notifications.ClearPendingAndActive();
            }
            Paint();
            RefreshList();
        }

        private void ApplyModeLayout() {
            _compactBar.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
            _fullBody.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
            var outerGrid = _frameBorder.Child as Grid;
            if (outerGrid != null && outerGrid.Children.Count >= 2) {
                var contentPad = outerGrid.Children[1] as Border;
                if (contentPad != null) contentPad.Padding = new Thickness(_compact ? 10 : 16);
            }
            _frameBorder.CornerRadius = new CornerRadius(_compact ? 16 : 21);
            if (_compact) {
                _w.Height = 48;
            } else {
                RefreshList();
            }
            ClampCurrentWindow();
        }

        private TextBlock Counter(Panel p, string title, string color, double leftMargin) {
            var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            TextBlock value = Add(col, T("0", 18.5, color, true));
            value.HorizontalAlignment = HorizontalAlignment.Center;
            TextBlock lbl = Add(col, T(title, 10.5, sub), 0, 2);
            lbl.HorizontalAlignment = HorizontalAlignment.Center;

            var tile = new Border {
                Child = col,
                CornerRadius = new CornerRadius(10),
                Background = B("#68192E4A"),
                BorderBrush = B("#2C486A"),
                BorderThickness = new Thickness(0.75),
                Padding = new Thickness(6, 7, 6, 7),
                Margin = new Thickness(leftMargin, 0, 0, 0)
            };
            p.Children.Add(tile);
            return value;
        }

        private void Jump(Turn t) {
            Guid g;
            if (t != null && Guid.TryParse(t.Id, out g)) {
                if (_rt.Shell.OpenUri("codex://threads/" + g.ToString())) return;
            }
            if (_rt.ProcessProbe != null && _rt.ProcessProbe.FocusCodexWindow()) return;
            if (_rt.ShowDialogs) {
                MessageBox.Show("还没有找到可打开的 Codex 会话。", "Codex 任务");
            }
        }

        private void OnUiSecondTick() {
            if (_fullscreenAvoid) {
                bool fs = _rt.Screens.IsForegroundFullscreenOnMonitor(_w);
                if (fs && _w.IsVisible) {
                    _hiddenByFullscreen = true;
                    _w.Hide();
                } else if (!fs && _hiddenByFullscreen) {
                    _hiddenByFullscreen = false;
                    _w.Show();
                    _w.Topmost = _topmost;
                }
            }
            Paint();
        }

        private void Poll() {
            if (_busy) return;
            _busy = true;
            Work(delegate {
                try {
                    SessionPollResult res = _sessions.PollWithEvents();
                    Post(delegate {
                        _busy = false;
                        _resumeGraceUntil = res.ResumeGraceUntil;
                        UpdateFromPoll(res);
                    });
                } catch (Exception ex) {
                    Local.LogError("Widget.Poll", ex);
                    Post(delegate {
                        _busy = false;
                        Paint(false);
                    });
                }
            });
        }

        private void EnqueueCodexNotice(string title, string detail, Turn target, string dedupeKey, bool silenced) {
            NotificationManager mgr = _notifications ?? Notifications;
            if (mgr == null) return;
            mgr.Enqueue(
                title,
                detail,
                "Codex",
                target != null ? target.Id : "",
                delegate { Jump(target); },
                dedupeKey,
                silenced);
        }

        public void UpdateFromPoll(SessionPollResult res) {
            DateTime now = _rt.Clock.Now;
            PruneAlertCaches(now);

            bool effectiveSilenced = _silenced || _privacyMode;
            List<Turn> current = res.Turns ?? new List<Turn>();

            // 1) Process exact event-based turn completions (never misses fast complete -> new turn!)
            if (_ready && res.Events != null) {
                for (int i = 0; i < res.Events.Count; i++) {
                    TurnEvent ev = res.Events[i];
                    if (ev.Kind != TurnEventKind.Completed) continue;
                    Turn target = current.FirstOrDefault(x => string.Equals(x.Id, ev.SessionId, StringComparison.OrdinalIgnoreCase))
                        ?? new Turn { Id = ev.SessionId, Title = ev.Title };
                    string detail = (_hideTitles || _privacyMode)
                        ? "点击返回对应会话"
                        : ((string.IsNullOrEmpty(target.Title) ? "会话" : target.Title) + " · 点击返回");
                    EnqueueCodexNotice("Codex · 任务已完成", detail, target, ev.DedupeKey, effectiveSilenced);
                }
            }

            // 2) Process approval-waiting and stale-progress notifications per session
            for (int i = 0; i < current.Count; i++) {
                Turn t = current[i];
                Turn old = _rows.FirstOrDefault(o => string.Equals(t.Id, o.Id, StringComparison.OrdinalIgnoreCase));

                if (t.State == "等待确认") {
                    bool newlyEnteredWait = old == null || old.State != "等待确认";
                    int epoch;
                    _waitEpochBySession.TryGetValue(t.Id ?? "", out epoch);
                    if (newlyEnteredWait) {
                        epoch++;
                        _waitEpochBySession[t.Id ?? ""] = epoch;
                    }

                    bool signatureChanged = !string.IsNullOrEmpty(t.PendingSignature)
                        && (old == null || !string.Equals(t.PendingSignature, old.PendingSignature, StringComparison.Ordinal));
                    bool countIncreased = old != null && t.PendingCount > old.PendingCount;

                    if (newlyEnteredWait || signatureChanged || countIncreased) {
                        string apKey = !string.IsNullOrEmpty(t.PendingSignature)
                            ? (t.Id + "|wait|" + t.Key + "|sig:" + t.PendingSignature)
                            : (t.Id + "|wait|" + t.Key + "|ep:" + epoch + "|cnt:" + t.PendingCount);
                        if (!_alertedApproval.ContainsKey(apKey)) {
                            _alertedApproval[apKey] = now;
                            Turn target = t;
                            string detail = (_hideTitles || _privacyMode)
                                ? "点击返回对应会话"
                                : ((string.IsNullOrEmpty(t.Title) ? "会话" : t.Title) + " · 点击确认");
                            EnqueueCodexNotice(
                                t.PendingCount > 1 ? ("Codex · 有 " + t.PendingCount + " 个请求等你确认") : "Codex · 有一个问题等你确认",
                                detail,
                                target,
                                apKey,
                                effectiveSilenced);
                        }
                    }
                }

                if (t.Stale(_timeout, now, _resumeGraceUntil)) {
                    string staleKey = t.Id + "|stale|" + t.Key + "|" + t.LastProgress.Ticks;
                    if (!_alertedStale.ContainsKey(staleKey)) {
                        _alertedStale[staleKey] = now;
                        Turn target = t;
                        string detail = (_hideTitles || _privacyMode)
                            ? "点击查看对应会话"
                            : ((string.IsNullOrEmpty(t.Title) ? "会话" : t.Title) + " · 点击查看");
                        EnqueueCodexNotice(
                            "Codex · 已超过 " + _timeout + " 分钟无新进展",
                            detail,
                            target,
                            staleKey,
                            effectiveSilenced);
                    }
                }
            }

            _rows = current;
            _ready = true;
            Paint(res.Accessible);

            string sig = string.Join(",", _rows.Select(t => t.Id + "|" + t.State + "|" + t.PendingCount + "|" + t.Title));
            if (sig != _namesSignature) {
                _namesSignature = sig;
                RefreshList();
            }
        }

        private void PruneAlertCaches(DateTime now) {
            DateTime cutoff = now.AddHours(-24);
            PruneMap(_alertedStale, cutoff);
            PruneMap(_alertedApproval, cutoff);
        }

        private static void PruneMap(Dictionary<string, DateTime> map, DateTime cutoff) {
            if (map.Count == 0) return;
            var oldKeys = map.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
            for (int i = 0; i < oldKeys.Count; i++) map.Remove(oldKeys[i]);
        }

        private string MaskTitle(Turn t, int index) {
            if (t == null) return "等待新的 Codex 任务";
            if (_privacyMode || _hideTitles) {
                return index == 0 ? "当前会话（已隐藏标题）" : ("会话 #" + (index + 1));
            }
            return string.IsNullOrWhiteSpace(t.Title) ? ("会话 #" + (index + 1)) : t.Title;
        }

        private void RefreshList() {
            if (_compact) return;
            _list.Children.Clear();
            int n = 0;
            if (_expanded && _rows.Count > 0) {
                var col = new StackPanel();
                n = Math.Min(5, _rows.Count);
                var sc = new ScrollViewer {
                    Height = 40 * n,
                    Content = col,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                _list.Children.Add(sc);

                for (int i = 0; i < _rows.Count; i++) {
                    Turn item = _rows[i];
                    string shownTitle = MaskTitle(item, i);
                    TextBlock titleTb = T(shownTitle, 11.5, ink);
                    titleTb.ToolTip = (_privacyMode || _hideTitles) ? "隐私模式下隐藏标题" : item.Title;

                    string stText = item.State == "等待确认" && item.PendingCount > 1
                        ? ("待确认(" + item.PendingCount + ")")
                        : item.State;
                    string stColor = item.State == "等待确认" ? amber
                        : (item.State == "运行中" ? cyan
                        : (item.State == "已完成" ? green
                        : (item.State == "状态未知" ? coral : sub)));

                    var titleRow = Row();
                    Add(titleRow, new Ellipse { Width = 6, Height = 6, Fill = B(stColor), VerticalAlignment = VerticalAlignment.Center }, 0, 0, 7, 0);
                    Add(titleRow, titleTb);
                    var rowPanel = Pair(titleRow, T("  " + stText, 10.5, stColor, item.Active));
                    var rowBox = Box(rowPanel, "#7C182B46", 8, 9);
                    rowBox.BorderBrush = B("#2E4B6E");
                    rowBox.Margin = new Thickness(0, 0, 3, 5);
                    rowBox.Cursor = Cursors.Hand;
                    rowBox.MouseLeftButtonUp += delegate { Jump(item); };
                    col.Children.Add(rowBox);
                }
            }
            _w.Height = 230 + n * 43;
            ClampCurrentWindow();
        }

        private void Paint() {
            Paint(_sessions.Accessible);
        }

        private void Paint(bool accessible) {
            if (!_ready && accessible) return;
            DateTime now = _rt.Clock.Now;
            Turn t = _rows.FirstOrDefault();
            bool inGrace = _resumeGraceUntil != DateTime.MinValue && now < _resumeGraceUntil;
            bool stale = t != null && t.Stale(_timeout, now, _resumeGraceUntil);

            string stateText;
            string tone;
            if (!accessible) {
                stateText = "日志不可用";
                tone = coral;
            } else if (t == null) {
                stateText = "当前空闲";
                tone = sub;
            } else if (t.State == "状态未知") {
                stateText = "状态未知";
                tone = coral;
            } else if (t.State == "等待确认") {
                stateText = t.PendingCount > 1 ? ("等待确认 (" + t.PendingCount + ")") : "等待确认";
                tone = amber;
            } else if (stale) {
                stateText = "暂无新进展";
                tone = amber;
            } else if (t.State == "运行中" && inGrace) {
                stateText = "唤醒同步中";
                tone = cyan;
            } else if (t.State == "运行中") {
                stateText = "运行中";
                tone = cyan;
            } else if (t.State == "已完成") {
                stateText = "已完成";
                tone = green;
            } else {
                stateText = t.State;
                tone = sub;
            }

            if (tone != _lastTone) {
                Brush brush = B(tone);
                _dot.Fill = _halo.Fill = _cDot.Fill = _cHalo.Fill = brush;
                _halo.BeginAnimation(UIElement.OpacityProperty, null);
                _cHalo.BeginAnimation(UIElement.OpacityProperty, null);
                if (tone == cyan || tone == amber) {
                    var anim = new DoubleAnimation(0.14, 0.56, TimeSpan.FromSeconds(tone == cyan ? 1.25 : 0.9)) {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    _halo.BeginAnimation(UIElement.OpacityProperty, anim);
                    _cHalo.BeginAnimation(UIElement.OpacityProperty, anim);
                }
                _lastTone = tone;
            }

            TimeSpan elapsed = (t == null || t.Start == DateTime.MinValue)
                ? TimeSpan.Zero
                : ((t.Active ? now : (t.End != DateTime.MinValue ? t.End : t.LastEvent)) - t.Start);
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            string clockStr = (elapsed.TotalHours >= 1 ? ((int)elapsed.TotalHours + ":") : "") + elapsed.ToString(@"mm\:ss");

            int runCnt = _rows.Count(x => x.State == "运行中");
            int waitCnt = _rows.Count(x => x.State == "等待确认");
            int doneCnt = _rows.Sum(x => x.Done);

            // Full view
            _state.Foreground = B(tone);
            _state.Text = stateText;
            _clock.Text = clockStr;
            _label.Text = MaskTitle(t, 0);
            _label.ToolTip = t == null ? "" : ((_privacyMode || _hideTitles) ? "已隐藏标题 · 点击打开" : (t.Title + " · 点击打开"));
            _privacyBadge.Visibility = (_privacyMode || _hideTitles) ? Visibility.Visible : Visibility.Collapsed;
            _privacyBadge.Text = _privacyMode ? "答辩隐私" : "隐标题";

            _running.Text = runCnt.ToString();
            _waiting.Text = waitCnt.ToString();
            _done.Text = doneCnt.ToString();

            string footLeft;
            if (!string.IsNullOrEmpty(_sessions.HealthWarning)) {
                footLeft = _sessions.HealthWarning;
            } else if (_sessions.Errors > 0) {
                footLeft = "部分会话暂时无法读取";
            } else if (t != null && !string.IsNullOrEmpty(t.StatusDetail)) {
                footLeft = t.StatusDetail;
            } else if (_privacyMode) {
                footLeft = "答辩隐私模式（已静音）";
            } else if (_silenced) {
                footLeft = "通知已静音";
            } else {
                footLeft = "无进展 " + _timeout + " 分钟提醒" + (_topmost ? "" : " · 非置顶");
            }

            string footRight = t == null
                ? "本地监听"
                : ("进展 " + (t.LastProgress != DateTime.MinValue ? t.LastProgress : t.LastEvent).ToString("HH:mm:ss"));
            _footer.Text = footLeft + "  ·  " + footRight;

            // Compact bar
            _cState.Foreground = B(tone);
            _cState.Text = stateText;
            _cClock.Text = clockStr;
            _cCounts.Text = runCnt + "·" + waitCnt + "·" + doneCnt;

            SetTip(Tray, "Codex · " + stateText + "  " + clockStr);
        }
    }
}
