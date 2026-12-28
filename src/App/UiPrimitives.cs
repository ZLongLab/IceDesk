using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using F = System.Windows.Forms;

namespace Ice {
    public class UI {
        // Refined glacial ice-blue frosted glass palette
        public const string ink = "#F4F9FF";
        public const string sub = "#B6CBE2";
        public const string muted = "#839DBB";
        public const string cyan = "#82ECFC";
        public const string green = "#6DF0CA";
        public const string blue = "#9EC0FF";
        public const string amber = "#FFC680";
        public const string coral = "#FF8B98";
        public const string panel = "#B8172940";
        public const string panelHover = "#D6203755";
        public const string dark = "#D80E1B2E";
        public const string line = "#344E6E";
        public const string glassLine = "#5E86AE";

        private static readonly Dictionary<string, SolidColorBrush> Palette = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
        private static ControlTemplate _btnTemplate;
        private static ControlTemplate _pillTemplate;
        private static ControlTemplate _ghostTemplate;
        private static ControlTemplate _softChipTemplate;
        private static Style _scrollBarStyle;
        private static Style _listBoxItemStyle;

        public static SolidColorBrush B(string hex) {
            SolidColorBrush b;
            if (!Palette.TryGetValue(hex, out b)) {
                b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                b.Freeze();
                Palette[hex] = b;
            }
            return b;
        }

        public static LinearGradientBrush Grad(string hex1, string hex2, double angleDeg = 0) {
            double rad = angleDeg * Math.PI / 180.0;
            var g = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(hex1),
                (Color)ColorConverter.ConvertFromString(hex2),
                new Point(0, 0),
                new Point(Math.Cos(rad), Math.Sin(rad)));
            g.Freeze();
            return g;
        }

        public static StackPanel Row() {
            return new StackPanel { Orientation = Orientation.Horizontal };
        }

        public static TextBlock T(string text, double size = 13, string color = ink, bool bold = false) {
            return new TextBlock {
                Text = text ?? "",
                FontSize = size,
                Foreground = B(color),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        public static T1 Add<T1>(Panel p, T1 element, double left = 0, double top = 0, double right = 0, double bottom = 0)
            where T1 : FrameworkElement {
            element.Margin = new Thickness(left, top, right, bottom);
            p.Children.Add(element);
            return element;
        }

        public static DockPanel Pair(UIElement leftEl, UIElement rightEl) {
            var p = new DockPanel();
            DockPanel.SetDock(rightEl, Dock.Right);
            p.Children.Add(rightEl);
            p.Children.Add(leftEl);
            return p;
        }

        public static Border Box(UIElement child, string color = panel, double padding = 14, double radius = 14) {
            return new Border {
                Child = child,
                CornerRadius = new CornerRadius(radius),
                Background = B(color),
                Padding = new Thickness(padding),
                BorderBrush = B("#385476"),
                BorderThickness = new Thickness(0.85)
            };
        }

        public static Border GlassTrough(UIElement child, double radius = 12, double padH = 4, double padV = 4) {
            return new Border {
                Child = child,
                CornerRadius = new CornerRadius(radius),
                Background = B("#8C0B1728"),
                BorderBrush = B("#314B6B"),
                BorderThickness = new Thickness(0.85),
                Padding = new Thickness(padH, padV, padH, padV),
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        public static Border Badge(string text, string fgHex, string bgHex, double fontSize = 10.5) {
            var tb = T(text, fontSize, fgHex, true);
            return new Border {
                Child = tb,
                CornerRadius = new CornerRadius(6),
                Background = B(bgHex),
                BorderBrush = B(fgHex),
                BorderThickness = new Thickness(0.5),
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        public static Border SoftPill(string text, string fgHex, string bgHex, double fontSize = 11) {
            var tb = T(text, fontSize, fgHex, true);
            return new Border {
                Child = tb,
                CornerRadius = new CornerRadius(8),
                Background = B(bgHex),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        public static UIElement SearchGlyph(string colorHex = "#7FA4C8") {
            var p = new System.Windows.Shapes.Path {
                Data = Geometry.Parse("M 6.5,1 A 5.5,5.5 0 1 0 6.5,12 A 5.5,5.5 0 1 0 6.5,1 Z M 10.6,10.6 L 14,14"),
                Stroke = B(colorHex),
                StrokeThickness = 1.45,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 15,
                Height = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1, 1, 6, 0)
            };
            return p;
        }

        public static ControlTemplate GetButtonTemplate() {
            if (_btnTemplate == null) {
                _btnTemplate = (ControlTemplate)XamlReader.Parse(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>"
                    + "<Border Name='edge' CornerRadius='9' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' Padding='{TemplateBinding Padding}'>"
                    + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
                    + "</Border>"
                    + "<ControlTemplate.Triggers>"
                    + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='edge' Property='Background' Value='#3D648D'/><Setter TargetName='edge' Property='BorderBrush' Value='#82ECFC'/><Setter Property='Foreground' Value='White'/></Trigger>"
                    + "<Trigger Property='IsPressed' Value='True'><Setter TargetName='edge' Property='Opacity' Value='0.82'/></Trigger>"
                    + "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='edge' Property='Opacity' Value='0.36'/></Trigger>"
                    + "</ControlTemplate.Triggers>"
                    + "</ControlTemplate>");
            }
            return _btnTemplate;
        }

        public static ControlTemplate GetPillTemplate() {
            if (_pillTemplate == null) {
                _pillTemplate = (ControlTemplate)XamlReader.Parse(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>"
                    + "<Border Name='edge' CornerRadius='9' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' Padding='{TemplateBinding Padding}'>"
                    + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
                    + "</Border>"
                    + "<ControlTemplate.Triggers>"
                    + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='edge' Property='Background' Value='#2E4E72'/><Setter Property='Foreground' Value='#FFFFFF'/></Trigger>"
                    + "<Trigger Property='IsPressed' Value='True'><Setter TargetName='edge' Property='Opacity' Value='0.82'/></Trigger>"
                    + "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='edge' Property='Opacity' Value='0.38'/></Trigger>"
                    + "</ControlTemplate.Triggers>"
                    + "</ControlTemplate>");
            }
            return _pillTemplate;
        }

        public static ControlTemplate GetSoftChipTemplate() {
            if (_softChipTemplate == null) {
                _softChipTemplate = (ControlTemplate)XamlReader.Parse(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>"
                    + "<Border Name='edge' CornerRadius='8' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' Padding='{TemplateBinding Padding}'>"
                    + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
                    + "</Border>"
                    + "<ControlTemplate.Triggers>"
                    + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='edge' Property='Background' Value='#365D85'/><Setter TargetName='edge' Property='BorderBrush' Value='#6FC6DF'/><Setter Property='Foreground' Value='#FFFFFF'/></Trigger>"
                    + "<Trigger Property='IsPressed' Value='True'><Setter TargetName='edge' Property='Opacity' Value='0.8'/></Trigger>"
                    + "</ControlTemplate.Triggers>"
                    + "</ControlTemplate>");
            }
            return _softChipTemplate;
        }

        public static ControlTemplate GetGhostTemplate() {
            if (_ghostTemplate == null) {
                _ghostTemplate = (ControlTemplate)XamlReader.Parse(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>"
                    + "<Border Name='edge' CornerRadius='7' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' Padding='{TemplateBinding Padding}'>"
                    + "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>"
                    + "</Border>"
                    + "<ControlTemplate.Triggers>"
                    + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='edge' Property='Background' Value='#387CE8F8'/><Setter Property='Foreground' Value='#FFFFFF'/></Trigger>"
                    + "<Trigger Property='IsPressed' Value='True'><Setter TargetName='edge' Property='Opacity' Value='0.75'/></Trigger>"
                    + "</ControlTemplate.Triggers>"
                    + "</ControlTemplate>");
            }
            return _ghostTemplate;
        }

        public static Button Btn(string title, Action action, bool on = false, bool pill = false) {
            var b = new Button {
                Content = title,
                FontSize = 12,
                FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = B(on ? "#081726" : ink),
                Background = on ? (Brush)Grad("#8EF2FF", "#6BDFF5", 20) : B("#B8233954"),
                BorderBrush = B(on ? "#B8F8FF" : "#3E5D82"),
                BorderThickness = new Thickness(0.8),
                Template = pill ? GetPillTemplate() : GetButtonTemplate(),
                Cursor = Cursors.Hand,
                Padding = new Thickness(13, 6.5, 13, 6.5),
                VerticalAlignment = VerticalAlignment.Center
            };
            b.Click += delegate {
                try {
                    if (action != null) action();
                } catch (Exception x) {
                    Local.LogError("Button click " + title, x);
                    MessageBox.Show(x.Message, "IceDesk");
                }
            };
            return b;
        }

        public static Button SegmentTab(string title, Action action, bool active) {
            var b = new Button {
                Content = title,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = B(active ? "#071828" : "#B5CBE2"),
                Background = active ? (Brush)Grad("#8CF0FF", "#6EDEF4", 15) : Brushes.Transparent,
                BorderBrush = active ? B("#BEF9FF") : Brushes.Transparent,
                BorderThickness = new Thickness(active ? 0.7 : 0),
                Template = GetPillTemplate(),
                Cursor = Cursors.Hand,
                Padding = new Thickness(13, 6, 13, 6),
                VerticalAlignment = VerticalAlignment.Center
            };
            b.Click += delegate {
                try { if (action != null) action(); }
                catch (Exception x) { Local.LogError("Tab click " + title, x); }
            };
            return b;
        }

        public static Button SoftChip(string title, Action action, bool active) {
            var b = new Button {
                Content = title,
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = B(active ? "#94F1FF" : "#A2BAD4"),
                Background = B(active ? "#3868CCE6" : "#441D324D"),
                BorderBrush = B(active ? "#7CE8F8" : "#2D4768"),
                BorderThickness = new Thickness(active ? 0.85 : 0.65),
                Template = GetSoftChipTemplate(),
                Cursor = Cursors.Hand,
                Padding = new Thickness(10, 4.5, 10, 4.5),
                VerticalAlignment = VerticalAlignment.Center
            };
            b.Click += delegate {
                try { if (action != null) action(); }
                catch (Exception x) { Local.LogError("Chip click " + title, x); }
            };
            return b;
        }

        public static Button GhostBtn(string title, Action action, bool highlighted = false) {
            var b = new Button {
                Content = title,
                FontSize = 11.5,
                FontWeight = highlighted ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = B(highlighted ? amber : "#B4CAE2"),
                Background = B(highlighted ? "#38FFC27A" : "#18FFFFFF"),
                BorderBrush = B(highlighted ? "#88FFC27A" : "#22FFFFFF"),
                BorderThickness = new Thickness(0.6),
                Template = GetGhostTemplate(),
                Cursor = Cursors.Hand,
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
            b.Click += delegate {
                try { if (action != null) action(); }
                catch (Exception x) { Local.LogError("Ghost click " + title, x); }
            };
            return b;
        }

        public static Button DangerBtn(string title, Action action) {
            var b = Btn(title, action, false, false);
            b.Background = B("#CC4E2434");
            b.BorderBrush = B("#FF8B98");
            b.Foreground = B("#FFE0E4");
            return b;
        }

        public static Button AmberBtn(string title, Action action) {
            var b = Btn(title, action, false, false);
            b.Background = B("#CC4D3922");
            b.BorderBrush = B("#FFC680");
            b.Foreground = B("#FFE9CC");
            return b;
        }

        public static Style GetSlimScrollBarStyle() {
            if (_scrollBarStyle == null) {
                _scrollBarStyle = (Style)XamlReader.Parse(
                    "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>"
                    + "<Setter Property='Width' Value='6'/>"
                    + "<Setter Property='MinWidth' Value='6'/>"
                    + "<Setter Property='Background' Value='Transparent'/>"
                    + "<Setter Property='Template'>"
                    + "<Setter.Value>"
                    + "<ControlTemplate TargetType='ScrollBar'>"
                    + "<Grid Background='Transparent' Margin='1,2,1,2'>"
                    + "<Track x:Name='PART_Track' IsDirectionReversed='True'>"
                    + "<Track.Thumb>"
                    + "<Thumb>"
                    + "<Thumb.Template>"
                    + "<ControlTemplate TargetType='Thumb'>"
                    + "<Border x:Name='thumb' CornerRadius='3' Background='#4C82B6DC'/>"
                    + "<ControlTemplate.Triggers>"
                    + "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='thumb' Property='Background' Value='#B882ECFC'/></Trigger>"
                    + "</ControlTemplate.Triggers>"
                    + "</ControlTemplate>"
                    + "</Thumb.Template>"
                    + "</Thumb>"
                    + "</Track.Thumb>"
                    + "</Track>"
                    + "</Grid>"
                    + "</ControlTemplate>"
                    + "</Setter.Value>"
                    + "</Setter>"
                    + "</Style>");
            }
            return _scrollBarStyle;
        }

        public static Style GetCleanListBoxItemStyle() {
            if (_listBoxItemStyle == null) {
                _listBoxItemStyle = (Style)XamlReader.Parse(
                    "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ListBoxItem'>"
                    + "<Setter Property='Padding' Value='0'/>"
                    + "<Setter Property='Margin' Value='0'/>"
                    + "<Setter Property='HorizontalContentAlignment' Value='Stretch'/>"
                    + "<Setter Property='Background' Value='Transparent'/>"
                    + "<Setter Property='FocusVisualStyle' Value='{x:Null}'/>"
                    + "<Setter Property='Template'>"
                    + "<Setter.Value>"
                    + "<ControlTemplate TargetType='ListBoxItem'>"
                    + "<ContentPresenter/>"
                    + "</ControlTemplate>"
                    + "</Setter.Value>"
                    + "</Setter>"
                    + "</Style>");
            }
            return _listBoxItemStyle;
        }

        public static Window Shell(string title, double width, double height, bool mini) {
            var w = new Window {
                Title = title,
                Width = width,
                Height = height,
                Background = Brushes.Transparent,
                AllowsTransparency = true,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = !mini,
                Topmost = mini,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                ShowActivated = !mini,
                UseLayoutRounding = true
            };
            TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(w, TextRenderingMode.ClearType);
            w.Resources[typeof(ScrollBar)] = GetSlimScrollBarStyle();
            w.KeyDown += delegate(object s, KeyEventArgs e) {
                if (e.Key == Key.Escape) w.Hide();
            };
            return w;
        }

        public static Border Frame(UIElement wrap, int pad) {
            // Seamless frosted glacier shell: deep glacial base + organic radial top-left frost sheen + luminous rim
            var host = new Grid();

            var ambientSheen = new Border {
                CornerRadius = new CornerRadius(21),
                IsHitTestVisible = false
            };
            var radial = new RadialGradientBrush {
                GradientOrigin = new Point(0.18, 0.0),
                Center = new Point(0.18, 0.0),
                RadiusX = 0.72,
                RadiusY = 0.62
            };
            radial.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#22B6F2FF"), 0.0));
            radial.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#0C7CCCF2"), 0.45));
            radial.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#00000000"), 1.0));
            radial.Freeze();
            ambientSheen.Background = radial;
            host.Children.Add(ambientSheen);

            var contentPad = new Border {
                Padding = new Thickness(pad),
                Child = wrap
            };
            host.Children.Add(contentPad);

            var outer = new Border {
                CornerRadius = new CornerRadius(21),
                BorderThickness = new Thickness(1.05),
                Child = host
            };

            var bg = new LinearGradientBrush { StartPoint = new Point(0.05, 0), EndPoint = new Point(0.88, 1) };
            bg.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#F01D3554"), 0.0));
            bg.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#F512233B"), 0.45));
            bg.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#F80B1526"), 1.0));
            bg.Freeze();
            outer.Background = bg;

            var borderBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            borderBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#C49DF0FF"), 0.0));
            borderBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#62547DA6"), 0.46));
            borderBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#3D324E70"), 1.0));
            borderBrush.Freeze();
            outer.BorderBrush = borderBrush;

            return outer;
        }

        public static void Drag(Window w, UIElement handle) {
            handle.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed && !(e.Source is Button)) {
                    try { w.DragMove(); } catch { }
                }
            };
        }

        public static void SetTip(F.NotifyIcon tray, string title) {
            if (tray == null) return;
            string s = title ?? "";
            tray.Text = s.Substring(0, Math.Min(62, s.Length));
        }

        public static void SnapshotImageToPath(Window w, string outputPath) {
            w.UpdateLayout();
            double dpiX, dpiY;
            WindowPositioner.GetDpiScale(w, out dpiX, out dpiY);
            int pxW = Math.Max(1, (int)Math.Round(w.ActualWidth * dpiX));
            int pxH = Math.Max(1, (int)Math.Round(w.ActualHeight * dpiY));
            var b = new RenderTargetBitmap(pxW, pxH, 96.0 * dpiX, 96.0 * dpiY, PixelFormats.Pbgra32);
            b.Render(w);
            string dir = System.IO.Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var f = File.Create(outputPath)) {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(b));
                enc.Save(f);
            }
        }

        public static void Work(Action a) {
            var t = new Thread(new ThreadStart(delegate {
                try {
                    a();
                } catch (Exception x) {
                    Local.LogError("BackgroundWork", x);
                }
            })) {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            t.Start();
        }

        public static void Post(Action a) {
            Application app = Application.Current;
            if (app != null && !app.Dispatcher.HasShutdownStarted) {
                app.Dispatcher.BeginInvoke(a);
            }
        }

        public static DispatcherTimer Tick(int seconds, Action action) {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            t.Tick += delegate { action(); };
            t.Start();
            return t;
        }

        public static ScrollViewer FindScrollViewer(DependencyObject root) {
            if (root == null) return null;
            var sv = root as ScrollViewer;
            if (sv != null) return sv;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++) {
                ScrollViewer found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }
    }

    public static class WindowPositioner {
        public static void GetDpiScale(Visual visual, out double scaleX, out double scaleY) {
            scaleX = 1.0;
            scaleY = 1.0;
            try {
                if (visual != null) {
                    PresentationSource src = PresentationSource.FromVisual(visual);
                    if (src != null && src.CompositionTarget != null) {
                        Matrix m = src.CompositionTarget.TransformToDevice;
                        if (m.M11 > 0 && m.M22 > 0) {
                            scaleX = m.M11;
                            scaleY = m.M22;
                        }
                    }
                }
            } catch {
                scaleX = 1.0;
                scaleY = 1.0;
            }
        }

        public static ScreenWorkArea FindContainingOrNearest(List<ScreenWorkArea> screens, double left, double top, double width, double height) {
            if (screens == null || screens.Count == 0) {
                Rect wa = SystemParameters.WorkArea;
                return new ScreenWorkArea { DeviceName = "PRIMARY", Primary = true, DipWorkArea = wa, PixelBounds = wa };
            }

            double cx = left + width / 2.0;
            double cy = top + height / 2.0;

            for (int i = 0; i < screens.Count; i++) {
                Rect r = screens[i].DipWorkArea;
                if (cx >= r.Left && cx <= r.Right && cy >= r.Top && cy <= r.Bottom) {
                    return screens[i];
                }
            }

            ScreenWorkArea primary = screens.FirstOrDefault(s => s.Primary);
            return primary ?? screens[0];
        }

        public static Point ClampToWorkArea(Rect area, double left, double top, double width, double height, double margin = 6.0) {
            double maxLeft = Math.Max(area.Left + margin, area.Right - width - margin);
            double maxTop = Math.Max(area.Top + margin, area.Bottom - height - margin);
            double clampedX = Math.Max(area.Left + margin, Math.Min(left, maxLeft));
            double clampedY = Math.Max(area.Top + margin, Math.Min(top, maxTop));
            return new Point(clampedX, clampedY);
        }

        public static Point ComputeDefaultPosition(List<ScreenWorkArea> screens, double width, double height) {
            ScreenWorkArea primary = (screens != null ? screens.FirstOrDefault(s => s.Primary) : null)
                ?? (screens != null && screens.Count > 0 ? screens[0] : null);
            Rect area = primary != null ? primary.DipWorkArea : SystemParameters.WorkArea;
            double x = area.Right - width - 24;
            double y = area.Top + Math.Max(20, (area.Height - height) * 0.53);
            return ClampToWorkArea(area, x, y, width, height);
        }

        public static Point RestorePosition(string rawSaved, List<ScreenWorkArea> screens, double width, double height) {
            if (string.IsNullOrWhiteSpace(rawSaved) || screens == null || screens.Count == 0) {
                return ComputeDefaultPosition(screens, width, height);
            }

            string[] lines = rawSaved.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i].Trim();
                if (line.StartsWith("screen=", StringComparison.OrdinalIgnoreCase)) {
                    string[] parts = line.Substring(7).Split('|');
                    double sx, sy;
                    if (parts.Length == 3
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out sx)
                        && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out sy)) {
                        ScreenWorkArea match = screens.FirstOrDefault(
                            sc => string.Equals(sc.DeviceName, parts[0], StringComparison.OrdinalIgnoreCase));
                        if (match != null) {
                            return ClampToWorkArea(match.DipWorkArea, sx, sy, width, height);
                        }
                    }
                }
            }

            string[] legacy = lines[0].Split('|');
            double x, y;
            if (legacy.Length == 2
                && double.TryParse(legacy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                && double.TryParse(legacy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) {
                for (int i = 0; i < screens.Count; i++) {
                    Rect r = screens[i].DipWorkArea;
                    if (x + width * 0.25 >= r.Left && x + width * 0.75 <= r.Right
                        && y + height * 0.25 >= r.Top && y + height * 0.75 <= r.Bottom) {
                        return ClampToWorkArea(r, x, y, width, height);
                    }
                }
            }

            return ComputeDefaultPosition(screens, width, height);
        }

        public static string SerializePosition(string existingRaw, List<ScreenWorkArea> screens, double left, double top, double width, double height) {
            ScreenWorkArea cur = FindContainingOrNearest(screens, left, top, width, height);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(existingRaw)) {
                string[] lines = existingRaw.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++) {
                    string line = lines[i].Trim();
                    if (line.StartsWith("screen=", StringComparison.OrdinalIgnoreCase)) {
                        string[] parts = line.Substring(7).Split('|');
                        if (parts.Length == 3) map[parts[0]] = line;
                    }
                }
            }

            string invX = left.ToString("0.#", CultureInfo.InvariantCulture);
            string invY = top.ToString("0.#", CultureInfo.InvariantCulture);
            if (cur != null && !string.IsNullOrEmpty(cur.DeviceName)) {
                map[cur.DeviceName] = "screen=" + cur.DeviceName + "|" + invX + "|" + invY;
            }

            var output = new List<string> { invX + "|" + invY };
            output.AddRange(map.Values);
            return string.Join("\r\n", output);
        }
    }
}
