// WeekCard.cs —— 「本周主线」桌面悬浮卡片
//
// 运行环境：Windows 10/11 + .NET Framework 4.8（系统自带）。界面全部用代码搭建，没有任何第三方依赖。
// 数据：程序所在目录（或环境变量 WEEKCARD_DIR 指定的目录）下的 week.md，格式见 README.md。
// 职责边界：程序只负责“显示、勾选、追加一条今日待办、归档换周”；其余内容直接改 week.md。
//
// 注意：本文件用系统自带的 csc.exe 编译，只支持 C# 5 语法
// （不要用 $"" 字符串插值、?. 、=> 表达式体、nameof、out var 等）。

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using IOPath = System.IO.Path;
using Shapes = System.Windows.Shapes;

namespace WeekCardApp
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string dataDir = Environment.GetEnvironmentVariable("WEEKCARD_DIR");
            if (string.IsNullOrEmpty(dataDir)) dataDir = AppDomain.CurrentDomain.BaseDirectory;
            dataDir = IOPath.GetFullPath(dataDir);

            // 一个程序只开一个实例（数据文件夹可以随时切换，所以按程序所在目录区分）
            bool created;
            string mutexName = "Local\\WeekCard_" +
                Math.Abs(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\').ToLowerInvariant().GetHashCode()).ToString(CultureInfo.InvariantCulture);
            using (var mutex = new Mutex(true, mutexName, out created))
            {
                if (!created) return 0;

                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
                {
                    Log(dataDir, "未处理的界面异常: " + e.Exception);
                    e.Handled = true;
                };
                try
                {
                    app.Run(new MainWindow(dataDir));
                }
                catch (Exception ex)
                {
                    Log(dataDir, "启动失败: " + ex);
                    return 1;
                }
                return 0;
            }
        }

        internal static void Log(string dir, string message)
        {
            try
            {
                File.AppendAllText(IOPath.Combine(dir, "week-card.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class TodoItem
    {
        public int Line;        // 在 WeekDoc.Lines 中的行号（从 0 起）
        public bool Done;
        public bool IsMainline; // true = 主线，false = 今日待办
        public int Index;       // 在所属小节中的序号（从 1 起）；主线编号即此值
        public int Tag;         // 关联的主线序号；0 表示没有关联
        public string Image;    // 条目里贴的图片（相对数据文件夹的路径），没有则为 null
        public string Raw;      // 解析时这一行的原文；文件被别处改过后，用它重新定位
        public string Text;
    }

    internal sealed class WeekDoc
    {
        public string Raw = null;                 // 读入时的全文
        public bool HadBom;
        public string Newline = "\r\n";
        public bool EndsWithNewline = true;
        public List<string> Lines = new List<string>();
        public string WeekId = "";                // 例如 2026-W52，取自一级标题
        public List<TodoItem> Mainlines = new List<TodoItem>();
        public List<TodoItem> Today = new List<TodoItem>();
        public int TodayStart = -1;               // “今日”标题所在行
        public int TodayEnd = -1;                 // “今日”小节的结束行（下一个标题或文件末尾）

        public string Compose()
        {
            string text = string.Join(Newline, Lines.ToArray());
            if (EndsWithNewline) text += Newline;
            return HadBom ? "\uFEFF" + text : text;
        }
    }

    internal static class WeekParser
    {
        internal static readonly Regex Item = new Regex(@"^([ \t]*)([-*+])([ \t]+)\[([ xX])\]([ \t]*)(.*)$");
        internal static readonly Regex Heading = new Regex(@"^(#{1,6})\s+(.+?)\s*$");
        internal static readonly Regex Tag = new Regex(@"^(.*?)\s*@([1-9])\s*$");
        internal static readonly Regex WeekId = new Regex(@"\b(\d{4})-W(\d{2})\b");
        internal static readonly Regex ImageLink = new Regex(@"!\[[^\]]*\]\(([^)]+)\)");

        // 小节分类：0 = 标题区（其下的顶层列表按主线处理）；1 = 主线；2 = 今日；3 = 其他（忽略）
        private static int Classify(string title)
        {
            if (title.Contains("今日") || title.Contains("今天") || title.Contains("待办")) return 2;
            if (title.Contains("主线")) return 1;
            return 3;
        }

        internal static WeekDoc Parse(string raw)
        {
            var doc = new WeekDoc();
            doc.Raw = raw;
            doc.HadBom = raw.Length > 0 && raw[0] == '\uFEFF';
            doc.Newline = raw.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";

            string body = doc.HadBom ? raw.Substring(1) : raw;
            string[] rows = body.Split('\n');
            doc.EndsWithNewline = rows.Length > 0 && rows[rows.Length - 1].Length == 0;
            int count = doc.EndsWithNewline ? rows.Length - 1 : rows.Length;
            for (int i = 0; i < count; i++) doc.Lines.Add(rows[i].TrimEnd('\r'));

            int section = 0;
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                string line = doc.Lines[i];
                if (line.Length == 0) continue;

                var h = Heading.Match(line);
                if (h.Success)
                {
                    int level = h.Groups[1].Value.Length;
                    string title = h.Groups[2].Value;
                    if (level == 1)
                    {
                        if (doc.WeekId.Length == 0)
                        {
                            var w = WeekId.Match(title);
                            if (w.Success) doc.WeekId = w.Value;
                        }
                        section = 0;
                    }
                    else
                    {
                        section = Classify(title);
                        if (section == 2) doc.TodayStart = i;
                    }
                    continue;
                }

                if (section == 3) continue;
                var m = Item.Match(line);
                if (!m.Success) continue;
                if (m.Groups[1].Value.Length > 0) continue;   // 缩进的子列表不参与

                var it = new TodoItem();
                it.Line = i;
                it.Raw = line;
                it.Done = m.Groups[4].Value != " ";
                it.IsMainline = section != 2;
                string text = m.Groups[6].Value;
                var t = Tag.Match(text);
                if (t.Success && !it.IsMainline)
                {
                    it.Text = t.Groups[1].Value.TrimEnd();
                    it.Tag = int.Parse(t.Groups[2].Value, CultureInfo.InvariantCulture);
                }
                else
                {
                    it.Text = text.Trim();
                }
                if (!it.IsMainline)
                {
                    var im = ImageLink.Match(it.Text);
                    if (im.Success)
                    {
                        it.Image = im.Groups[1].Value.Trim();
                        it.Text = ImageLink.Replace(it.Text, "").Trim();
                    }
                }
                if (it.Text.Length == 0) it.Text = it.Image != null ? "（图片）" : "（空白条目）";

                if (it.IsMainline)
                {
                    it.Index = doc.Mainlines.Count + 1;
                    doc.Mainlines.Add(it);
                }
                else
                {
                    it.Index = doc.Today.Count + 1;
                    doc.Today.Add(it);
                }
            }

            if (doc.TodayStart >= 0)
            {
                doc.TodayEnd = doc.Lines.Count;
                for (int i = doc.TodayStart + 1; i < doc.Lines.Count; i++)
                {
                    if (Heading.IsMatch(doc.Lines[i])) { doc.TodayEnd = i; break; }
                }
            }
            return doc;
        }

        // 只替换勾选框，其余字符原样保留
        internal static bool TryRewrite(string line, bool done, out string rebuilt)
        {
            var m = Item.Match(line);
            if (!m.Success) { rebuilt = null; return false; }
            rebuilt = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value
                    + (done ? "[x]" : "[ ]") + m.Groups[5].Value + m.Groups[6].Value;
            return true;
        }
    }

    // 两套配色（浅色 / 深色）。界面每次搭建时都从这里取色，所以切换主题只需要重新搭建一次。
    internal static class Theme
    {
        public static SolidColorBrush Surface, Border, Line, Field, Text, Text2, Text3;
        public static SolidColorBrush Accent, AccentSoft, OnAccent, Track, Hover, Chip, CheckBorder;
        public static SolidColorBrush Amber, AmberSoft, OnAmber;
        public static SolidColorBrush Danger, DangerSoft;
        public static Color ShadowColor;
        public static double ShadowOpacity;
        public static bool IsDark;

        private static SolidColorBrush Hex(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        public static void Apply(bool dark)
        {
            IsDark = dark;
            if (dark)
            {
                Surface = Hex("#FF1B1F2B"); Border = Hex("#FF2E3547"); Line = Hex("#FF272D3D"); Field = Hex("#FF242A39");
                Text = Hex("#FFECEFF5"); Text2 = Hex("#FFA3ACBD"); Text3 = Hex("#FF6E7789");
                Accent = Hex("#FF4FD1A5"); AccentSoft = Hex("#2E4FD1A5"); OnAccent = Hex("#FF0E221C");
                Track = Hex("#FF2C3345"); Hover = Hex("#14FFFFFF"); Chip = Hex("#FF272D3D"); CheckBorder = Hex("#FF6E7789");
                Danger = Hex("#FFFF6B6B"); DangerSoft = Hex("#33FF6B6B");
                Amber = Hex("#FFF2B657"); AmberSoft = Hex("#26F2B657"); OnAmber = Hex("#FF2A1C05");
                ShadowColor = Colors.Black; ShadowOpacity = 0.5;
            }
            else
            {
                Surface = Hex("#FFFFFFFF"); Border = Hex("#FFE3E6EB"); Line = Hex("#FFEEF0F3"); Field = Hex("#FFF3F5F8");
                Text = Hex("#FF1D2129"); Text2 = Hex("#FF5B6472"); Text3 = Hex("#FF98A1AE");
                Accent = Hex("#FF0E8A6A"); AccentSoft = Hex("#1F0E8A6A"); OnAccent = Hex("#FFFFFFFF");
                Track = Hex("#FFEBEEF2"); Hover = Hex("#0F1D2129"); Chip = Hex("#FFF0F2F5"); CheckBorder = Hex("#FFB8C0CC");
                Danger = Hex("#FFE5484D"); DangerSoft = Hex("#1FE5484D");
                Amber = Hex("#FF9A5B00"); AmberSoft = Hex("#FFFFF3DC"); OnAmber = Hex("#FFFFFFFF");
                ShadowColor = (Color)ColorConverter.ConvertFromString("#FF1D2129"); ShadowOpacity = 0.16;
            }
        }
    }

    internal sealed class MainWindow : Window
    {
        const string DataFileName = "week.md";
        const string StateFileName = "week-card.ini";
        const string AddHint = "＋ 添加一条今日待办，回车保存…";
        const string MainHint = "＋ 添加一条主线，回车保存…";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "WeekCard";
        const int WM_HOTKEY = 0x0312;
        const int WM_DISPLAYCHANGE = 0x007E;
        const int HOTKEY_ID = 0x51C0;
        const uint MOD_ALT = 0x0001;
        const uint MOD_CONTROL = 0x0002;
        const uint MOD_NOREPEAT = 0x4000;
        const uint VK_W = 0x57;
        const string NoDrag = "no-drag";

        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private string _dir;                     // 数据文件夹：week.md 和 images/ 都在这里
        private string _dataPath;
        private readonly string _statePath;       // 状态文件固定放在程序所在目录
        private readonly FontFamily _font = new FontFamily("Microsoft YaHei UI");

        private WeekDoc _doc = new WeekDoc();
        private FileSystemWatcher _watcher;
        private readonly DispatcherTimer _reloadTimer = new DispatcherTimer();
        private readonly DispatcherTimer _clock = new DispatcherTimer();   // 每分钟看一眼“是不是换周了”
        private readonly DispatcherTimer _typingTimer = new DispatcherTimer();
        private DateTime _lastTyping = DateTime.MinValue;
        private int _missingTicks;
        private string _renderedWeek = "";

        private bool _isMini;
        private bool _fadeOnIdle;              // 默认不变淡：卡片是不透明的，变淡后反而显得发灰
        private bool _topmost = true;
        private bool _dark;
        private double _idleOpacity = 0.45;       // 鼠标移开后的不透明度（右键菜单里可选 轻 / 中 / 重）
        private bool _hasHover;
        private bool _mouseDown;
        private bool _inMenu;
        private bool _positioned;
        private bool _dragged;
        private bool _hotkeyOn;
        private bool _trayHintShown;
        private bool _restHasPos;
        private double _restLeft;
        private double _restTop;
        private double _anchorRightEdge = double.NaN;   // 切换迷你条时需要保持住的右边缘
        private double _cardWidth = 320;                // 卡片宽度（像素）
        private double _cardHeight = double.NaN;        // 卡片高度（像素）；NaN = 随内容自动
        private int _resizing;                          // 正在拖动的边缘：1 右 / 2 下 / 3 右下角
        private Point _resizeStart;
        private double _resizeStartW;
        private double _resizeStartH;
        private Action _bannerAction;
        private bool _editMode;              // 编辑模式：每行出现删除按钮，点文字可以改（不随状态保存，每次启动默认关闭）
        private TextBox _editBox;            // 正在行内编辑的输入框；null 表示没有
        private TodoItem _editItem;

        private Border _root;
        private Border _normal;
        private Border _mini;
        private Border _banner;
        private Border _addFrame;
        private StackPanel _mainList;
        private StackPanel _todayList;
        private StackPanel _menuPanel;
        private TextBlock _subtitle;
        private TextBlock _count;
        private TextBlock _bannerText;
        private TextBlock _miniTitle;
        private TextBlock _miniCount;
        private TextBox _add;
        private TextBox _addMain;
        private Border _addMainFrame;
        private Popup _menuPopup;
        private Forms.NotifyIcon _tray;

        public MainWindow(string dir)
        {
            _statePath = IOPath.Combine(dir, StateFileName);
            _dir = dir;
            _dataPath = IOPath.Combine(dir, DataFileName);

            Title = "本周主线";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = null;                     // 没有背景的透明区域不拦截鼠标
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;                       // 先放到屏幕外，量好尺寸后再摆到目标位置
            Top = 0;
            Opacity = 0;
            FontFamily = _font;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            LoadState();                       // 可能把数据文件夹换成上次选的那个
            if (!TryEnsureDir(_dir))
            {
                _dir = dir;                    // 选过的文件夹用不了了，退回程序所在目录
                _dataPath = IOPath.Combine(dir, DataFileName);
                Directory.CreateDirectory(_dir);
            }
            if (!File.Exists(_dataPath)) WriteTemplateFile();
            Theme.Apply(_dark);
            Topmost = _topmost;
            BuildUi();
            BuildMenuPopup();
            LoadData(true);

            _reloadTimer.Interval = TimeSpan.FromMilliseconds(220);
            _reloadTimer.Tick += delegate { _reloadTimer.Stop(); LoadData(false); };

            // 跨过零点进入新一周时，文件没变也要重新检查一次，否则“该换周了”的提醒不会出现
            _clock.Interval = TimeSpan.FromMinutes(1);
            _clock.Tick += delegate
            {
                if (!string.Equals(CurrentWeekId(), _renderedWeek, StringComparison.Ordinal)) Render();
            };
            _clock.Start();

            // 正在输入时保持不透明；停手几秒后再按“鼠标移开”的规则变淡
            _typingTimer.Interval = TimeSpan.FromSeconds(1);
            _typingTimer.Tick += delegate
            {
                if ((DateTime.Now - _lastTyping).TotalSeconds < 4) return;
                _typingTimer.Stop();
                ApplyOpacity();
            };

            StartWatcher();

            PreviewMouseLeftButtonDown += OnPreviewMouseLeftDown;
            PreviewMouseLeftButtonUp += delegate { _mouseDown = false; ApplyOpacity(); };
            ContextMenuOpening += delegate(object s, ContextMenuEventArgs e) { e.Handled = true; };   // 不用系统默认菜单
            PreviewMouseRightButtonUp += OnPreviewMouseRightUp;
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape && _menuPopup != null && _menuPopup.IsOpen) { CloseMenu(); e.Handled = true; }
            };
            Deactivated += delegate { CloseMenu(); };
            MouseEnter += delegate { _hasHover = true; ApplyOpacity(); };
            MouseLeave += delegate { _hasHover = false; ApplyOpacity(); };
            SizeChanged += OnWindowSizeChanged;
            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;

            BuildTray();
        }

        // ---------- 界面搭建 ----------

        private static ColumnDefinition StarColumn() { return new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }; }
        private static ColumnDefinition AutoColumn() { return new ColumnDefinition { Width = GridLength.Auto }; }

        private static TextBlock MakeText(string text, double size, SolidColorBrush brush)
        {
            var t = new TextBlock { Text = text ?? "", FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap };
            t.SetValue(TextOptions.TextFormattingModeProperty, TextFormattingMode.Display);
            return t;
        }

        private static TextBlock MakeHint(string text)
        {
            var t = MakeText(text, 12, Theme.Text3);
            t.Margin = new Thickness(2, 3, 0, 6);
            return t;
        }

        private static Border MakeSeparator(double top, double bottom)
        {
            return new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(0, top, 0, bottom) };
        }

        private static Shapes.Path CheckPath(string geometry, SolidColorBrush stroke, double thickness)
        {
            return new Shapes.Path
            {
                Data = Geometry.Parse(geometry),
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private static DropShadowEffect MakeShadow()
        {
            return new DropShadowEffect
            {
                BlurRadius = 22, ShadowDepth = 5, Opacity = Theme.ShadowOpacity, Color = Theme.ShadowColor, Direction = 270
            };
        }

        // 说明：可点击的元素上不放 ToolTip。WPF 的提示框是独立弹出窗口，显示时可能挡住紧随其后的下一次点击，
        // 表现就是“第一下没反应”。按钮含义写在右键菜单里。
        private static Button MakeIconButton(string geometry, Action onClick, bool active)
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, active ? Theme.AccentSoft : Brushes.Transparent);
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            var path = new FrameworkElementFactory(typeof(Shapes.Path));
            path.SetValue(Shapes.Path.DataProperty, Geometry.Parse(geometry));
            path.SetValue(Shape.StrokeProperty, active ? Theme.Accent : Theme.Text2);
            path.SetValue(Shape.StrokeThicknessProperty, 1.5);
            path.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
            path.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
            path.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            path.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(path);

            var tpl = new ControlTemplate(typeof(Button));
            tpl.VisualTree = border;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, active ? Theme.AccentSoft : Theme.Hover));
            tpl.Triggers.Add(hover);

            var btn = new Button
            {
                Template = tpl, Width = 26, Height = 26, Cursor = Cursors.Hand,
                Focusable = false, Tag = NoDrag
            };
            btn.Click += delegate { onClick(); };
            return btn;
        }

        private void BuildUi()
        {
            _normal = BuildNormalCard();
            _mini = BuildMiniPill();
            _normal.Visibility = _isMini ? Visibility.Collapsed : Visibility.Visible;
            _mini.Visibility = _isMini ? Visibility.Visible : Visibility.Collapsed;
            var stack = new StackPanel();
            stack.Children.Add(_normal);
            stack.Children.Add(_mini);
            _root = new Border { Padding = new Thickness(22), Child = stack };
            _root.HorizontalAlignment = HorizontalAlignment.Left;
            _root.VerticalAlignment = VerticalAlignment.Top;
            Content = _root;
        }

        private Border BuildNormalCard()
        {
            var card = new Border
            {
                Background = Theme.Surface,
                BorderBrush = _editMode ? Theme.Accent : Theme.Border,   // 编辑模式下整张卡片描一圈强调色
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(0),                  // 内边距挪到内容上，让边缘的拖动条贴着卡片边
                Width = _cardWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Effect = MakeShadow()
            };
            if (!double.IsNaN(_cardHeight)) card.Height = _cardHeight;

            // 三行：头部（标题 + 提醒条）/ 中间内容（放不下时滚动）/ 底部输入框。
            // 高度固定时中间滚动；高度自动时整张卡片随内容伸缩。
            var layout = new Grid { Margin = new Thickness(16, 13, 11, 14) };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var top = new StackPanel();

            // 头部：标题 + 周次胶囊 + 编辑 / 收起 / 隐藏
            var header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            header.ColumnDefinitions.Add(StarColumn());
            header.ColumnDefinitions.Add(AutoColumn());
            header.ColumnDefinitions.Add(AutoColumn());
            header.ColumnDefinitions.Add(AutoColumn());
            header.ColumnDefinitions.Add(AutoColumn());

            var title = MakeText("本周主线", 15, Theme.Text);
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            title.Margin = new Thickness(2, 0, 0, 0);
            header.Children.Add(title);

            var weekChip = new Border
            {
                Background = Theme.Chip, CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 3, 8, 3), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            _subtitle = MakeText("", 11, Theme.Text2);
            _subtitle.TextWrapping = TextWrapping.NoWrap;
            weekChip.Child = _subtitle;
            Grid.SetColumn(weekChip, 1);
            header.Children.Add(weekChip);

            var btnEdit = MakeIconButton("M1,9 L1.6,6.4 L7,1 C7.4,0.6 8.1,0.6 8.5,1 L9,1.5 C9.4,1.9 9.4,2.6 9,3 L3.6,8.4 Z", delegate { SetEditMode(!_editMode); }, _editMode);
            Grid.SetColumn(btnEdit, 2);
            header.Children.Add(btnEdit);

            var btnMini = MakeIconButton("M0,6 H10", delegate { SetMini(true); }, false);
            Grid.SetColumn(btnMini, 3);
            header.Children.Add(btnMini);

            var btnClose = MakeIconButton("M1,1 L9,9 M9,1 L1,9", HideToTray, false);
            Grid.SetColumn(btnClose, 4);
            header.Children.Add(btnClose);

            top.Children.Add(header);

            // 提醒条：清单跨周（点它归档），或这一周还没写主线（点它直接写）
            _banner = new Border
            {
                Background = Theme.AmberSoft, CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 9, 8), Margin = new Thickness(0, 0, 0, 12),
                Cursor = Cursors.Hand, Visibility = Visibility.Collapsed, Tag = NoDrag
            };
            var bannerGrid = new Grid();
            bannerGrid.ColumnDefinitions.Add(AutoColumn());
            bannerGrid.ColumnDefinitions.Add(StarColumn());
            bannerGrid.ColumnDefinitions.Add(AutoColumn());
            var bang = new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = Theme.Amber,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 8, 0)
            };
            var bangText = MakeText("!", 11, Theme.OnAmber);
            bangText.FontWeight = FontWeights.Bold;
            bangText.HorizontalAlignment = HorizontalAlignment.Center;
            bangText.VerticalAlignment = VerticalAlignment.Center;
            bang.Child = bangText;
            bannerGrid.Children.Add(bang);
            _bannerText = MakeText("", 12, Theme.Amber);
            Grid.SetColumn(_bannerText, 1);
            bannerGrid.Children.Add(_bannerText);
            var chevron = new Shapes.Path
            {
                Data = Geometry.Parse("M1,1 L5,5 L1,9"),
                Stroke = Theme.Amber, StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0)
            };
            Grid.SetColumn(chevron, 2);
            bannerGrid.Children.Add(chevron);
            _banner.Child = bannerGrid;
            _banner.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton == MouseButton.Left && _bannerAction != null) _bannerAction();
            };
            top.Children.Add(_banner);

            layout.Children.Add(top);

            var middle = new StackPanel();
            _mainList = new StackPanel();
            middle.Children.Add(_mainList);
            _addMainFrame = null;
            _addMain = null;
            if (_editMode)
            {
                _addMainFrame = BuildAddBox(MainHint, out _addMain, AddMainline);
                _addMainFrame.Margin = new Thickness(0, 1, 0, 0);
                middle.Children.Add(_addMainFrame);
            }

            middle.Children.Add(MakeSeparator(1, 11));

            var todayHead = new Grid { Margin = new Thickness(2, 0, 4, 4) };
            todayHead.ColumnDefinitions.Add(StarColumn());
            todayHead.ColumnDefinitions.Add(AutoColumn());
            var todayLabel = MakeText("今日", 12, Theme.Text2);
            todayLabel.FontWeight = FontWeights.SemiBold;
            todayLabel.VerticalAlignment = VerticalAlignment.Center;
            todayHead.Children.Add(todayLabel);
            _count = MakeText("", 11, Theme.Text3);
            _count.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_count, 1);
            todayHead.Children.Add(_count);
            middle.Children.Add(todayHead);

            _todayList = new StackPanel();
            middle.Children.Add(_todayList);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Tag = NoDrag
            };
            scroll.Content = middle;
            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);

            // 底部输入框：外面套一圈圆角边框，聚焦时描边变强调色
            _addFrame = BuildAddBox(AddHint, out _add, AddToday);
            _add.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && Clipboard.ContainsImage())
                {
                    e.Handled = true;      // 剪贴板里是图片：存到数据文件夹，再把链接插进输入框
                    PasteImage();
                }
            };
            Grid.SetRow(_addFrame, 2);
            layout.Children.Add(_addFrame);

            // 拖动右边缘 / 下边缘 / 右下角改尺寸
            var overlay = new Grid();
            overlay.Children.Add(layout);

            var gripRight = MakeGrip(Cursors.SizeWE, 1);
            gripRight.HorizontalAlignment = HorizontalAlignment.Right;
            gripRight.VerticalAlignment = VerticalAlignment.Stretch;
            gripRight.Width = 7;
            gripRight.Margin = new Thickness(0, 12, 0, 12);
            overlay.Children.Add(gripRight);

            var gripBottom = MakeGrip(Cursors.SizeNS, 2);
            gripBottom.HorizontalAlignment = HorizontalAlignment.Stretch;
            gripBottom.VerticalAlignment = VerticalAlignment.Bottom;
            gripBottom.Height = 7;
            gripBottom.Margin = new Thickness(12, 0, 12, 0);
            overlay.Children.Add(gripBottom);

            var gripCorner = MakeGrip(Cursors.SizeNWSE, 3);
            gripCorner.HorizontalAlignment = HorizontalAlignment.Right;
            gripCorner.VerticalAlignment = VerticalAlignment.Bottom;
            gripCorner.Width = 18;
            gripCorner.Height = 18;
            overlay.Children.Add(gripCorner);

            card.Child = overlay;
            return card;
        }

        private Border BuildMiniPill()
        {
            var pill = new Border
            {
                Background = Theme.Surface,
                BorderBrush = Theme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(19),
                Padding = new Thickness(14, 9, 10, 9),
                Width = Math.Max(200, _cardWidth - 60),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Effect = MakeShadow(),
                Cursor = Cursors.Hand,
                Tag = NoDrag
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(AutoColumn());
            g.ColumnDefinitions.Add(StarColumn());
            g.ColumnDefinitions.Add(AutoColumn());

            var dot = new Ellipse { Width = 8, Height = 8, Fill = Theme.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            g.Children.Add(dot);

            _miniTitle = MakeText("", 12.5, Theme.Text);
            _miniTitle.TextWrapping = TextWrapping.NoWrap;
            _miniTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            _miniTitle.VerticalAlignment = VerticalAlignment.Center;
            _miniTitle.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(_miniTitle, 1);
            g.Children.Add(_miniTitle);

            var countChip = new Border
            {
                Background = Theme.Chip, CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 2, 7, 2), VerticalAlignment = VerticalAlignment.Center
            };
            _miniCount = MakeText("", 11, Theme.Text2);
            _miniCount.TextWrapping = TextWrapping.NoWrap;
            countChip.Child = _miniCount;
            Grid.SetColumn(countChip, 2);
            g.Children.Add(countChip);

            pill.Child = g;
            pill.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton == MouseButton.Left) SetMini(false);
            };
            return pill;
        }

        private UIElement BuildMainlineRow(TodoItem it, int index)
        {
            int total = 0, done = 0;
            foreach (var t in _doc.Today)
            {
                if (t.Tag != index) continue;
                total++;
                if (t.Done) done++;
            }

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 11) };
            grid.ColumnDefinitions.Add(AutoColumn());
            grid.ColumnDefinitions.Add(StarColumn());
            if (_editMode) grid.ColumnDefinitions.Add(AutoColumn());

            // 左侧圆点：未完成是实心编号，完成后变成对勾
            var badge = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand, Tag = NoDrag
            };
            if (it.Done)
            {
                badge.Background = Theme.Chip;
                badge.BorderBrush = Theme.Line;
                badge.BorderThickness = new Thickness(1);
                badge.Child = CheckPath("M5,10.5 L8.5,14 L15,6.5", Theme.Text3, 1.7);
            }
            else
            {
                badge.Background = Theme.Accent;
                var num = MakeText(index.ToString(CultureInfo.InvariantCulture), 11, Theme.OnAccent);
                num.FontWeight = FontWeights.SemiBold;
                num.HorizontalAlignment = HorizontalAlignment.Center;
                num.VerticalAlignment = VerticalAlignment.Center;
                badge.Child = num;
            }
            badge.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton == MouseButton.Left) ToggleItem(it);
            };
            grid.Children.Add(badge);

            var body = new StackPanel();
            var title = MakeText(it.Text, 13.5, it.Done ? Theme.Text3 : Theme.Text);
            title.FontWeight = FontWeights.Medium;
            if (it.Done) title.TextDecorations = TextDecorations.Strikethrough;
            // 主线文字点一下就能改（不用先进编辑模式）。它不再是拖动区域，拖动卡片请用标题栏或空白处
            title.Tag = NoDrag;
            title.Cursor = Cursors.IBeam;
            title.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                BeginEdit(it, title);
            };
            body.Children.Add(title);

            if (total > 0)
            {
                var barRow = new Grid { Margin = new Thickness(0, 7, 0, 0) };
                barRow.ColumnDefinitions.Add(StarColumn());
                barRow.ColumnDefinitions.Add(AutoColumn());

                double ratio = (double)done / total;
                var bar = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                if (ratio > 0) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Min(ratio, 1.0), GridUnitType.Star) });
                if (ratio < 1) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
                var fill = new Border { CornerRadius = new CornerRadius(2.5), Background = it.Done ? Theme.Text3 : Theme.Accent };
                bar.Children.Add(fill);
                if (ratio < 1)
                {
                    var rest = new Border { CornerRadius = new CornerRadius(2.5), Background = Theme.Track };
                    Grid.SetColumn(rest, 1);
                    bar.Children.Add(rest);
                }
                barRow.Children.Add(bar);

                var cnt = MakeText(done + "/" + total, 11, Theme.Text3);
                Grid.SetColumn(cnt, 1);
                barRow.Children.Add(cnt);
                body.Children.Add(barRow);
            }

            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            if (_editMode)
            {
                var del = MakeDeleteButton(it);
                Grid.SetColumn(del, 2);
                grid.Children.Add(del);
            }
            return grid;
        }

        private static Border BuildCheckVisual(bool done)
        {
            var box = new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0),
                BorderThickness = new Thickness(1.5)
            };
            if (!done)
            {
                box.BorderBrush = Theme.CheckBorder;
                box.Background = Brushes.Transparent;   // 没有背景的边框内部点不到；整块都要能点
                return box;
            }
            box.Background = Theme.Accent;
            box.BorderBrush = Theme.Accent;
            box.Child = CheckPath("M4,8.5 L7,11.5 L12.5,5", Theme.OnAccent, 1.9);
            return box;
        }

        private UIElement BuildTodayRow(TodoItem it)
        {
            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(4, 5, 4, 5),
                Margin = new Thickness(-4, 0, -3, 0),
                Cursor = Cursors.Hand,
                Tag = NoDrag
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(AutoColumn());
            g.ColumnDefinitions.Add(StarColumn());
            g.ColumnDefinitions.Add(AutoColumn());
            if (_editMode) g.ColumnDefinitions.Add(AutoColumn());

            var check = BuildCheckVisual(it.Done);
            check.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                // 编辑模式下点勾选框仍然只是勾选；点文字才是改文字
                if (_editMode && e.ChangedButton == MouseButton.Left) { e.Handled = true; ToggleItem(it); }
            };
            g.Children.Add(check);

            var cell = new StackPanel();
            var text = MakeText(it.Text, 13, it.Done ? Theme.Text3 : Theme.Text);
            text.Margin = new Thickness(0, 0, 8, 0);
            if (it.Done) text.TextDecorations = TextDecorations.Strikethrough;
            cell.Children.Add(text);
            if (it.Image != null)
            {
                var thumb = BuildThumbnail(it.Image);
                if (thumb != null) cell.Children.Add(thumb);
            }
            Grid.SetColumn(cell, 1);
            g.Children.Add(cell);

            if (it.Tag > 0 && it.Tag <= _doc.Mainlines.Count)
            {
                var chip = new Border
                {
                    Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Theme.Chip,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 2, 0)
                };
                var n = MakeText(it.Tag.ToString(CultureInfo.InvariantCulture), 10, Theme.Text2);
                n.HorizontalAlignment = HorizontalAlignment.Center;
                n.VerticalAlignment = VerticalAlignment.Center;
                chip.Child = n;
                Grid.SetColumn(chip, 2);
                g.Children.Add(chip);
            }

            if (_editMode)
            {
                var del = MakeDeleteButton(it);
                Grid.SetColumn(del, 3);
                g.Children.Add(del);
            }

            row.Child = g;
            row.MouseEnter += delegate { row.Background = Theme.Hover; };
            row.MouseLeave += delegate { row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return;
                if (_editMode) BeginEdit(it, text); else ToggleItem(it);
            };
            return row;
        }

        // ---------- 右键菜单（自绘，和卡片同一套配色） ----------

        private void BuildMenuPopup()
        {
            _menuPanel = new StackPanel();
            var box = new Border
            {
                Background = Theme.Surface, BorderBrush = Theme.Border, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(6), Width = 214,
                Child = _menuPanel
            };
            // StaysOpen=true：弹出层不抢鼠标捕获，菜单行的点击才会正常路由到行上；
            // “点到别处就关”由窗口自己的事件处理（见 CloseMenu 的各处调用）。
            // 定位用“相对窗口左上角 + 偏移”，偏移在打开时设成鼠标位置，菜单左上角就正好落在鼠标处。
            // （这里不给菜单加投影：投影会让弹出层窗口多出一圈不可控的边距，位置对不齐。）
            _menuPopup = new Popup
            {
                AllowsTransparency = true, StaysOpen = true, Placement = PlacementMode.RelativePoint,
                PlacementTarget = this, Child = box
            };
            _menuPopup.Opened += delegate { _inMenu = true; ApplyOpacity(); };
            _menuPopup.Closed += delegate { _inMenu = false; ApplyOpacity(); };
        }

        private void CloseMenu()
        {
            if (_menuPopup != null && _menuPopup.IsOpen) _menuPopup.IsOpen = false;
        }

        private Border MenuRow(string text, bool checkable, bool isChecked, string hint, Action action)
        {
            var row = new Border
            {
                Background = Brushes.Transparent, CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 0, 10, 0), Height = 32, Cursor = Cursors.Hand
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            g.ColumnDefinitions.Add(StarColumn());
            g.ColumnDefinitions.Add(AutoColumn());

            if (checkable)
            {
                var check = CheckPath("M1,5.5 L4.5,9 L11,2.5", Theme.Accent, 1.8);
                check.HorizontalAlignment = HorizontalAlignment.Left;
                check.Visibility = isChecked ? Visibility.Visible : Visibility.Hidden;
                g.Children.Add(check);
            }
            var tb = MakeText(text, 12.5, Theme.Text);
            tb.TextWrapping = TextWrapping.NoWrap;
            tb.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(tb, 1);
            g.Children.Add(tb);
            if (hint != null)
            {
                var h = MakeText(hint, 11, Theme.Text3);
                h.TextWrapping = TextWrapping.NoWrap;
                h.VerticalAlignment = VerticalAlignment.Center;
                h.Margin = new Thickness(14, 0, 0, 0);
                Grid.SetColumn(h, 2);
                g.Children.Add(h);
            }
            row.Child = g;
            row.MouseEnter += delegate { row.Background = Theme.Hover; };
            row.MouseLeave += delegate { row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += delegate
            {
                _menuPopup.IsOpen = false;
                action();
            };
            return row;
        }

        private Border MenuSeparator()
        {
            return new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(8, 5, 8, 5) };
        }

        private Border MenuInfo(string text)
        {
            var tb = MakeText(text, 11, Theme.Text3);
            tb.TextWrapping = TextWrapping.NoWrap;
            tb.TextTrimming = TextTrimming.CharacterEllipsis;
            tb.Margin = new Thickness(8, 4, 10, 4);
            return new Border { Child = tb };
        }

        private void OpenMenu(Point at)
        {
            _menuPanel.Children.Clear();
            _menuPanel.Children.Add(MenuInfo("数据文件夹：" + _dir));
            _menuPanel.Children.Add(MenuSeparator());
            _menuPanel.Children.Add(MenuRow(_isMini ? "展开卡片" : "收起为迷你条", false, false, null, delegate { SetMini(!_isMini); }));
            _menuPanel.Children.Add(MenuRow("新增今日待办…", false, false, null, FocusAdd));
            _menuPanel.Children.Add(MenuSeparator());
            _menuPanel.Children.Add(MenuRow("打开 week.md", false, false, null, OpenDataFile));
            _menuPanel.Children.Add(MenuRow("打开数据文件夹", false, false, null, OpenFolder));
            _menuPanel.Children.Add(MenuRow("选择数据文件夹…", false, false, null, ChooseDataFolder));
            _menuPanel.Children.Add(MenuRow("卡片尺寸…", false, false, null, ShowSizeDialog));
            _menuPanel.Children.Add(MenuRow("归档并开启新的一周…", false, false, null, ArchiveAndStartNewWeek));
            _menuPanel.Children.Add(MenuSeparator());
            _menuPanel.Children.Add(MenuRow("编辑模式（改文字 / 删除）", true, _editMode, null, delegate { SetEditMode(!_editMode); }));
            _menuPanel.Children.Add(MenuRow("始终置顶", true, Topmost, null, delegate { Topmost = !Topmost; _topmost = Topmost; SaveState(); }));
            _menuPanel.Children.Add(MenuRow("鼠标移开时自动变淡", true, _fadeOnIdle, null, delegate { _fadeOnIdle = !_fadeOnIdle; SaveState(); ApplyOpacity(); }));
            if (_fadeOnIdle)
            {
                _menuPanel.Children.Add(MenuRow("　变淡程度：" + FadeLevelName(_idleOpacity), false, false,
                    ((int)Math.Round(_idleOpacity * 100)).ToString(CultureInfo.InvariantCulture) + "%",
                    delegate { _idleOpacity = NextFadeLevel(_idleOpacity); SaveState(); ApplyOpacity(); }));
            }
            _menuPanel.Children.Add(MenuRow("开机自动启动", true, IsAutoStart(), null, delegate { SetAutoStart(!IsAutoStart()); }));
            _menuPanel.Children.Add(MenuRow("深色外观", true, _dark, null, delegate { SetDark(!_dark); }));
            _menuPanel.Children.Add(MenuSeparator());
            _menuPanel.Children.Add(MenuRow("隐藏到托盘", false, false, "Ctrl+Alt+W", HideToTray));
            _menuPanel.Children.Add(MenuRow("退出", false, false, null, delegate { Application.Current.Shutdown(); }));

            _menuPopup.HorizontalOffset = at.X;
            _menuPopup.VerticalOffset = at.Y;
            _menuPopup.IsOpen = true;
        }

        private void NoteTyping()
        {
            _lastTyping = DateTime.Now;
            _typingTimer.Stop();
            _typingTimer.Start();
            ApplyOpacity();
        }

        // 在输入框里按 Ctrl+V 且剪贴板里是图片：把图片存成 <数据文件夹>\images\日期-时间.png，并把 Markdown 链接插到光标处
        private void PasteImage()
        {
            BitmapSource img = null;
            try { if (Clipboard.ContainsImage()) img = Clipboard.GetImage(); }
            catch (Exception ex) { Program.Log(IOPath.GetDirectoryName(_statePath), "读取剪贴板图片失败: " + ex.Message); }
            if (img == null) return;

            string imagesDir = IOPath.Combine(_dir, "images");
            string stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
            string name = stamp + ".png";
            string full = IOPath.Combine(imagesDir, name);
            for (int k = 2; File.Exists(full); k++)
            {
                name = stamp + "-" + k + ".png";
                full = IOPath.Combine(imagesDir, name);
            }
            try
            {
                Directory.CreateDirectory(imagesDir);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0)));
                using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(fs);
                }
            }
            catch (Exception ex)
            {
                Program.Log(IOPath.GetDirectoryName(_statePath), "保存粘贴的图片失败: " + ex.Message);
                MessageBox.Show(this, "保存图片失败：" + ex.Message, "本周主线", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            InsertAtCaret("![](images/" + name + ")");
        }

        private void InsertAtCaret(string text)
        {
            if (_add.Text == AddHint) { _add.Text = ""; _add.Foreground = Theme.Text; }   // 还是提示文字：先清掉
            int at = _add.SelectionStart;
            if (at < 0 || at > _add.Text.Length) at = _add.Text.Length;
            string before = _add.Text.Substring(0, at);
            string insert = (before.Length > 0 && !before.EndsWith(" ", StringComparison.Ordinal)) ? " " + text : text;
            _add.Text = before + insert + _add.Text.Substring(at);
            _add.SelectionStart = at + insert.Length;
            _add.SelectionLength = 0;
            _add.Focus();
        }

        // 待办里贴的图片：显示成小缩略图，点一下用系统默认程序打开。只接受数据文件夹里面的相对路径。
        private UIElement BuildThumbnail(string relativePath)
        {
            try
            {
                string root = IOPath.GetFullPath(_dir).TrimEnd('\\') + "\\";
                string full = IOPath.GetFullPath(IOPath.Combine(_dir, relativePath.Replace('/', '\\')));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                if (!File.Exists(full)) return null;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;   // 读进内存就放开文件，不占着它
                bmp.DecodePixelHeight = 72;
                bmp.UriSource = new Uri(full);
                bmp.EndInit();
                bmp.Freeze();

                var img = new Image { Source = bmp, Height = 36, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
                var frame = new Border
                {
                    CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = img,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 1),
                    Cursor = Cursors.Hand, Tag = NoDrag
                };
                frame.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    if (e.ChangedButton != MouseButton.Left) return;
                    try { Process.Start(full); }
                    catch (Exception ex) { Program.Log(IOPath.GetDirectoryName(_statePath), "打开图片失败: " + ex.Message); }
                };
                return frame;
            }
            catch (Exception) { return null; }
        }

        private void ChooseDataFolder()
        {
            var dlg = new Forms.FolderBrowserDialog();
            dlg.Description = "选择存放 week.md（主线 + 今日待办）和图片的文件夹";
            dlg.ShowNewFolderButton = true;
            try { if (Directory.Exists(_dir)) dlg.SelectedPath = _dir; }
            catch { }
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;

            string target;
            try { target = IOPath.GetFullPath(dlg.SelectedPath); }
            catch { return; }
            if (string.Equals(target.TrimEnd('\\'), IOPath.GetFullPath(_dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;

            bool existing = false, copied = false;
            try
            {
                Directory.CreateDirectory(target);
                string newData = IOPath.Combine(target, DataFileName);
                if (File.Exists(newData)) existing = true;
                else if (File.Exists(_dataPath)) { File.Copy(_dataPath, newData); copied = true; }
            }
            catch (Exception ex)
            {
                Program.Log(IOPath.GetDirectoryName(_statePath), "切换数据文件夹失败: " + ex.Message);
                MessageBox.Show(this, "这个文件夹用不了：" + ex.Message, "数据文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SwitchDataFolder(target);
            MessageBox.Show(this,
                "数据文件夹已切换到：\n\n" + target + "\n\n" +
                (existing ? "这里已经有一份 week.md，直接使用它。" : (copied ? "原来的 week.md 已复制过来。" : "这里还没有 week.md，已新建一份空白清单。")),
                "数据文件夹", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void SwitchDataFolder(string target)
        {
            StopWatcher();
            _dir = target;
            _dataPath = IOPath.Combine(target, DataFileName);
            _doc = new WeekDoc();
            _missingTicks = 0;
            LoadData(true);
            StartWatcher();
            SaveState();
        }

        // ---------- 输入框、尺寸 ----------

        // “输入一行、回车保存”的输入框。主线（编辑模式下）和今日各有一个。
        private Border BuildAddBox(string hint, out TextBox box, Action<string> onEnter)
        {
            bool placeholder = true;
            var frame = new Border
            {
                Background = Theme.Field, CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent,
                Margin = new Thickness(0, 10, 0, 0), Tag = NoDrag
            };
            var tb = new TextBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(9, 7, 9, 7),
                FontSize = 12.5,
                Foreground = Theme.Text3,
                CaretBrush = Theme.Text,
                Text = hint,
                Tag = NoDrag
            };
            tb.GotKeyboardFocus += delegate
            {
                frame.BorderBrush = Theme.Accent;
                if (placeholder) { tb.Text = ""; tb.Foreground = Theme.Text; placeholder = false; }
            };
            tb.LostKeyboardFocus += delegate
            {
                frame.BorderBrush = Brushes.Transparent;
                if (tb.Text.Length == 0) { tb.Text = hint; tb.Foreground = Theme.Text3; placeholder = true; }
            };
            tb.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    if (!placeholder) onEnter(tb.Text);
                    tb.Text = "";
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    Keyboard.ClearFocus();
                    e.Handled = true;
                }
            };
            tb.PreviewKeyDown += delegate(object s, KeyEventArgs e) { NoteTyping(); };
            tb.TextChanged += delegate { NoteTyping(); };
            frame.Child = tb;
            box = tb;
            return frame;
        }

        private void AddMainline(string input)
        {
            string text = input.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0) return;
            if (!EnsureFresh()) return;

            int insertAt;
            if (_doc.Mainlines.Count > 0)
            {
                insertAt = _doc.Mainlines[_doc.Mainlines.Count - 1].Line + 1;
            }
            else
            {
                int heading = -1;
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    var h = WeekParser.Heading.Match(_doc.Lines[i]);
                    if (h.Success && h.Groups[1].Value.Length > 1 && h.Groups[2].Value.Contains("主线")) { heading = i; break; }
                }
                if (heading >= 0)
                {
                    insertAt = heading + 1;
                }
                else
                {
                    // 没有“主线”小节：在标题之后新建一个
                    insertAt = 0;
                    while (insertAt < _doc.Lines.Count
                        && (_doc.Lines[insertAt].Length == 0 || _doc.Lines[insertAt].StartsWith("# ", StringComparison.Ordinal))) insertAt++;
                    _doc.Lines.Insert(insertAt, "## 主线");
                    if (insertAt + 1 < _doc.Lines.Count && _doc.Lines[insertAt + 1].Length > 0) _doc.Lines.Insert(insertAt + 1, "");
                    insertAt++;
                }
            }
            _doc.Lines.Insert(insertAt, "- [ ] " + text);
            if (insertAt > 0 && insertAt + 1 < _doc.Lines.Count
                && WeekParser.Heading.IsMatch(_doc.Lines[insertAt + 1])
                && _doc.Lines[insertAt - 1].Length > 0)
            {
                _doc.Lines.Insert(insertAt + 1, "");
            }
            CommitAndRefresh();
        }

        private void FocusAddMain()
        {
            if (!_editMode) SetEditMode(true);
            Show();
            Activate();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { if (_addMain != null) _addMain.Focus(); }));
        }

        private static double Clamp(double v, double min, double max) { return Math.Max(min, Math.Min(max, v)); }

        private void ApplySize()
        {
            if (_normal != null)
            {
                _normal.Width = _cardWidth;
                _normal.Height = double.IsNaN(_cardHeight) ? double.NaN : _cardHeight;
            }
            if (_mini != null) _mini.Width = Math.Max(200, _cardWidth - 60);
        }

        // 变宽 / 变高之后如果伸出了屏幕，收回来
        private void KeepOnScreen()
        {
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source == null) return;
            UpdateLayout();
            double scale = source.CompositionTarget.TransformToDevice.M11;
            var work = Forms.Screen.FromHandle(source.Handle).WorkingArea;
            Point bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
            if (bottomRight.X > work.Right) Left -= (bottomRight.X - work.Right) / scale;
            if (bottomRight.Y > work.Bottom) Top -= (bottomRight.Y - work.Bottom) / scale;
        }

        // 卡片边缘的拖动条：右边缘改宽，下边缘改高，右下角两者都改
        private Border MakeGrip(Cursor cursor, int mode)
        {
            var grip = new Border { Background = Brushes.Transparent, Cursor = cursor, Tag = NoDrag };
            grip.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                _resizing = mode;
                _resizeStart = PointToScreen(e.GetPosition(this));
                _resizeStartW = _cardWidth;
                _resizeStartH = double.IsNaN(_cardHeight) ? _normal.ActualHeight : _cardHeight;
                grip.CaptureMouse();
            };
            grip.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (_resizing != mode || e.LeftButton != MouseButtonState.Pressed) return;
                var source = PresentationSource.FromVisual(this) as HwndSource;
                double scale = source == null ? 1.0 : source.CompositionTarget.TransformToDevice.M11;
                Point now = PointToScreen(e.GetPosition(this));
                double dx = (now.X - _resizeStart.X) / scale;
                double dy = (now.Y - _resizeStart.Y) / scale;
                if (mode == 1 || mode == 3) _cardWidth = Clamp(_resizeStartW + dx, 240, 900);   // 右边缘跟着鼠标走，左边缘不动
                if (mode == 2 || mode == 3) _cardHeight = Clamp(_resizeStartH + dy, 160, 1200);  // 下边缘跟着鼠标走，上边缘不动
                ApplySize();
            };
            grip.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (_resizing != mode) return;
                _resizing = 0;
                grip.ReleaseMouseCapture();
                KeepOnScreen();
                SaveState();
            };
            return grip;
        }

        private static TextBox MakeNumberBox(string text)
        {
            return new TextBox
            {
                Text = text, Width = 76, FontSize = 13, Padding = new Thickness(7, 4, 7, 4),
                Background = Theme.Field, Foreground = Theme.Text, BorderThickness = new Thickness(0), CaretBrush = Theme.Text
            };
        }

        // “卡片尺寸”对话框：直接填像素，或按长宽比定高
        private void ShowSizeDialog()
        {
            var dlg = new Window
            {
                Title = "卡片尺寸", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false,
                FontFamily = _font, FontSize = 13, Background = Theme.Surface, Foreground = Theme.Text
            };
            var panel = new StackPanel { Margin = new Thickness(18), MinWidth = 320 };
            var heading = MakeText("卡片尺寸", 14, Theme.Text);
            heading.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(heading);

            var rowW = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var lblW = MakeText("宽", 13, Theme.Text2);
            lblW.Width = 30;
            lblW.VerticalAlignment = VerticalAlignment.Center;
            rowW.Children.Add(lblW);
            var boxW = MakeNumberBox(_cardWidth.ToString("0", CultureInfo.InvariantCulture));
            rowW.Children.Add(boxW);
            var unitW = MakeText("像素", 12, Theme.Text3);
            unitW.Margin = new Thickness(8, 0, 0, 0);
            unitW.VerticalAlignment = VerticalAlignment.Center;
            rowW.Children.Add(unitW);
            panel.Children.Add(rowW);

            var rowH = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var lblH = MakeText("高", 13, Theme.Text2);
            lblH.Width = 30;
            lblH.VerticalAlignment = VerticalAlignment.Center;
            rowH.Children.Add(lblH);
            var boxH = MakeNumberBox(double.IsNaN(_cardHeight) ? "" : _cardHeight.ToString("0", CultureInfo.InvariantCulture));
            rowH.Children.Add(boxH);
            var unitH = MakeText("像素", 12, Theme.Text3);
            unitH.Margin = new Thickness(8, 0, 0, 0);
            unitH.VerticalAlignment = VerticalAlignment.Center;
            rowH.Children.Add(unitH);
            var auto = new CheckBox
            {
                Content = "自动（随内容）", IsChecked = double.IsNaN(_cardHeight),
                Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
            };
            rowH.Children.Add(auto);
            panel.Children.Add(rowH);
            // 填了高度就自动取消“自动”；勾上“自动”就把高度清空
            boxH.TextChanged += delegate { if (boxH.Text.Trim().Length > 0 && auto.IsChecked == true) auto.IsChecked = false; };
            auto.Checked += delegate { boxH.Text = ""; };

            var rowR = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var lblR = MakeText("按比例定高", 12, Theme.Text3);
            lblR.VerticalAlignment = VerticalAlignment.Center;
            lblR.Margin = new Thickness(0, 0, 8, 0);
            rowR.Children.Add(lblR);
            string[] ratioNames = { "4:3", "1:1", "16:9", "3:4" };
            double[] ratios = { 4.0 / 3.0, 1.0, 16.0 / 9.0, 3.0 / 4.0 };
            for (int i = 0; i < ratioNames.Length; i++)
            {
                var b = new Button { Content = ratioNames[i], Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(8, 3, 8, 3), MinWidth = 48 };
                double ratio = ratios[i];
                b.Click += delegate
                {
                    double w;
                    if (!double.TryParse(boxW.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out w)) w = _cardWidth;
                    w = Clamp(w, 240, 900);
                    boxW.Text = w.ToString("0", CultureInfo.InvariantCulture);
                    boxH.Text = Math.Round(w / ratio).ToString("0", CultureInfo.InvariantCulture);
                    auto.IsChecked = false;
                };
                rowR.Children.Add(b);
            }
            panel.Children.Add(rowR);

            var note = MakeText("宽 240–900，高 160–1200。高度选“自动”时卡片随内容伸缩。也可以直接拖卡片的右边缘、下边缘或右下角改尺寸。", 11.5, Theme.Text3);
            note.Margin = new Thickness(0, 12, 0, 0);
            note.MaxWidth = 310;
            panel.Children.Add(note);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var btnReset = new Button { Content = "恢复默认", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 18, 0) };
            var btnCancel = new Button { Content = "取消", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            var btnOk = new Button { Content = "确定", Padding = new Thickness(12, 5, 12, 5), IsDefault = true };
            buttons.Children.Add(btnReset);
            buttons.Children.Add(btnCancel);
            buttons.Children.Add(btnOk);
            panel.Children.Add(buttons);
            dlg.Content = panel;

            btnReset.Click += delegate { boxW.Text = "320"; boxH.Text = ""; auto.IsChecked = true; };
            btnOk.Click += delegate { dlg.DialogResult = true; };
            dlg.ContentRendered += delegate { boxW.Focus(); boxW.SelectAll(); };   // 打开就能直接敲宽度

            if (dlg.ShowDialog() != true) return;

            double width, height;
            if (!double.TryParse(boxW.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out width)) width = _cardWidth;
            _cardWidth = Clamp(width, 240, 900);
            if (auto.IsChecked == true)
            {
                _cardHeight = double.NaN;
            }
            else
            {
                if (!double.TryParse(boxH.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out height))
                    height = double.IsNaN(_cardHeight) ? _normal.ActualHeight : _cardHeight;
                _cardHeight = Clamp(height, 160, 1200);
            }
            ApplySize();
            KeepOnScreen();
            SaveState();
        }

        // ---------- 编辑模式：改文字、删除条目 ----------

        private void SetEditMode(bool on)
        {
            if (_editMode == on) return;
            if (_editBox != null) CancelEdit();
            _editMode = on;
            BuildUi();
            Render();
        }

        private Border MakeDeleteButton(TodoItem it)
        {
            var icon = new Shapes.Path
            {
                Data = Geometry.Parse("M2.5,2.5 L8.5,8.5 M8.5,2.5 L2.5,8.5"),
                Stroke = Theme.Text3, StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var btn = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, -1, 0, 0),
                Cursor = Cursors.Hand, Tag = NoDrag, Child = icon
            };
            btn.MouseEnter += delegate { btn.Background = Theme.DangerSoft; icon.Stroke = Theme.Danger; };
            btn.MouseLeave += delegate { btn.Background = Brushes.Transparent; icon.Stroke = Theme.Text3; };
            btn.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                DeleteItem(it);
            };
            return btn;
        }

        // 把这一行的文字换成输入框：回车或点到别处保存，Esc 放弃
        private void BeginEdit(TodoItem it, TextBlock label)
        {
            if (_editBox != null) return;
            var parent = label.Parent as Panel;
            if (parent == null) return;
            int index = parent.Children.IndexOf(label);
            if (index < 0) return;

            var box = new TextBox
            {
                Text = it.Text, FontSize = label.FontSize, FontWeight = label.FontWeight,
                Foreground = Theme.Text, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3), CaretBrush = Theme.Text, Tag = NoDrag,
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var frame = new Border
            {
                Background = Theme.Field, CornerRadius = new CornerRadius(6),
                BorderBrush = Theme.Accent, BorderThickness = new Thickness(1.5),
                Margin = new Thickness(-7, -4, 0, -4), Child = box, Tag = NoDrag
            };
            _editBox = box;
            _editItem = it;
            parent.Children.RemoveAt(index);
            parent.Children.Insert(index, frame);

            box.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                NoteTyping();
                if (e.Key == Key.Enter) { e.Handled = true; CommitEdit(); }
                else if (e.Key == Key.Escape) { e.Handled = true; CancelEdit(); }
            };
            box.LostKeyboardFocus += delegate { if (ReferenceEquals(_editBox, box)) CommitEdit(); };
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate
            {
                if (!ReferenceEquals(_editBox, box)) return;
                box.Focus();       // 光标落在刚才点击的位置，直接改那一处
            }));
        }

        private void CommitEdit()
        {
            var box = _editBox;
            var it = _editItem;
            if (box == null || it == null) return;
            _editBox = null;
            _editItem = null;

            string text = box.Text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0 || string.Equals(text, it.Text, StringComparison.Ordinal))
            {
                Render();              // 没改（或清空了）就当取消
                LoadData(false);
                return;
            }
            if (!LocateLine(it)) { LoadData(false); Render(); return; }
            var m = WeekParser.Item.Match(_doc.Lines[it.Line]);
            if (!m.Success) { Render(); return; }

            // 只换文字部分：勾选框、@N 标记、图片链接都原样保留
            string suffix = "";
            if (!it.IsMainline)
            {
                if (it.Tag > 0) suffix += " @" + it.Tag.ToString(CultureInfo.InvariantCulture);
                if (it.Image != null) suffix += " ![](" + it.Image + ")";
            }
            _doc.Lines[it.Line] = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value
                + (it.Done ? "[x]" : "[ ]") + m.Groups[5].Value + text + suffix;
            CommitAndRefresh();
        }

        private void CancelEdit()
        {
            if (_editBox == null) return;
            _editBox = null;
            _editItem = null;
            Render();
            LoadData(false);
        }

        private void DeleteItem(TodoItem it)
        {
            if (_editBox != null) CancelEdit();
            if (it.IsMainline)
            {
                string ask = "删除主线「" + it.Text + "」？\n\n它后面的主线编号会前移，@N 标记对应的主线随之变化。";
                if (MessageBox.Show(this, ask, "删除主线", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            }
            if (!LocateLine(it)) { LoadData(false); Render(); return; }
            _doc.Lines.RemoveAt(it.Line);
            CommitAndRefresh();
        }

        // 文件可能被编辑器或 AI 改过：先确认磁盘内容，必要时按“这一行的原文”重新定位；找不到就放弃本次操作，绝不盲改
        private bool LocateLine(TodoItem it)
        {
            if (it == null || it.Raw == null) return false;
            string disk;
            try { disk = ReadText(_dataPath); }
            catch (IOException) { return false; }
            if (!string.Equals(disk, _doc.Raw, StringComparison.Ordinal)) _doc = WeekParser.Parse(disk);

            if (it.Line >= 0 && it.Line < _doc.Lines.Count
                && string.Equals(_doc.Lines[it.Line], it.Raw, StringComparison.Ordinal)) return true;

            int found = -1, count = 0;
            for (int i = 0; i < _doc.Lines.Count; i++)
            {
                if (!string.Equals(_doc.Lines[i], it.Raw, StringComparison.Ordinal)) continue;
                found = i;
                count++;
            }
            if (count != 1) return false;
            it.Line = found;
            return true;
        }

        // 变淡程度：轻 70% / 中 45% / 重 25% 不透明度
        private static string FadeLevelName(double v) { return v > 0.575 ? "轻" : (v > 0.35 ? "中" : "重"); }
        private static double NextFadeLevel(double v) { return v > 0.575 ? 0.45 : (v > 0.35 ? 0.25 : 0.7); }

        private void OnPreviewMouseRightUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Right) return;
            e.Handled = true;
            // 要在松开右键时打开：按下时打开，弹出层自己的鼠标捕获会在松键时把它立刻关掉
            if (_menuPopup.IsOpen) CloseMenu(); else OpenMenu(e.GetPosition(this));
        }

        private void SetDark(bool dark)
        {
            if (_dark == dark) return;
            _dark = dark;
            Theme.Apply(dark);
            BuildUi();
            BuildMenuPopup();
            Render();
            SaveState();
        }

        private void BuildTray()
        {
            try
            {
                _tray = new Forms.NotifyIcon();
                _tray.Icon = MakeTrayIcon();
                _tray.Text = "本周主线（双击显示 / 隐藏）";
                _tray.Visible = true;
                _tray.MouseDoubleClick += delegate { ToggleVisible(); };
                var menu = new Forms.ContextMenu();
                menu.MenuItems.Add("显示 / 隐藏", delegate { ToggleVisible(); });
                menu.MenuItems.Add("-");
                menu.MenuItems.Add("退出", delegate { Application.Current.Shutdown(); });
                _tray.ContextMenu = menu;
            }
            catch (Exception ex)
            {
                Program.Log(_dir, "托盘图标创建失败: " + ex.Message);
                _tray = null;
            }
        }

        private static Drawing.Icon MakeTrayIcon()
        {
            using (var bmp = new Drawing.Bitmap(32, 32))
            {
                using (var g = Drawing.Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Drawing.Color.FromArgb(255, 255, 255, 255));
                    using (var br = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 14, 138, 106)))
                    {
                        g.FillEllipse(br, 9, 9, 14, 14);
                    }
                    using (var pen = new Drawing.Pen(Drawing.Color.FromArgb(255, 227, 230, 235)))
                    {
                        g.DrawRectangle(pen, 0, 0, 31, 31);
                    }
                }
                return Drawing.Icon.FromHandle(bmp.GetHicon());
            }
        }

        // ---------- 渲染 ----------

        private void Render()
        {
            if (_editBox != null) return;      // 正在行内编辑，先不重建列表，免得把输入框弄丢
            _renderedWeek = CurrentWeekId();

            int total = _doc.Today.Count;
            int done = 0;
            foreach (var t in _doc.Today) if (t.Done) done++;

            string range = WeekRangeText();
            _subtitle.Text = range;
            _count.Text = total == 0 ? "" : done + "/" + total + " 完成";

            bool stale = IsStale();
            bool noMain = _doc.Mainlines.Count == 0;
            _bannerAction = null;
            if (stale)
            {
                _bannerText.Text = "清单还停在 " + range + "。点这里归档，并开启新的一周";
                _bannerAction = ArchiveAndStartNewWeek;
            }
            else if (noMain)
            {
                _bannerText.Text = "这周还没有主线。点这里直接写，或告诉我";
                _bannerAction = FocusAddMain;
            }
            _banner.Visibility = _bannerAction != null ? Visibility.Visible : Visibility.Collapsed;

            _mainList.Children.Clear();
            for (int i = 0; i < _doc.Mainlines.Count; i++) _mainList.Children.Add(BuildMainlineRow(_doc.Mainlines[i], i + 1));

            _todayList.Children.Clear();
            if (total == 0)
            {
                _todayList.Children.Add(MakeHint("今天还没有待办，在下面加一条。"));
            }
            else
            {
                for (int i = 0; i < _doc.Today.Count; i++) _todayList.Children.Add(BuildTodayRow(_doc.Today[i]));
            }

            string first = null;
            foreach (var m in _doc.Mainlines)
            {
                if (m.Done) continue;
                first = m.Index + "  " + m.Text;
                break;
            }
            if (first == null && done < total)
            {
                foreach (var t in _doc.Today)
                {
                    if (t.Done) continue;
                    first = t.Text;
                    break;
                }
            }
            bool allDone = first == null && total > 0;
            if (first == null) first = allDone ? "今天都做完了" : "本周主线";
            _miniTitle.Text = first;
            _miniTitle.Foreground = allDone ? Theme.Accent : Theme.Text;
            _miniCount.Text = total == 0 ? "0/0" : done + "/" + total;
        }

        // ---------- 数据读写 ----------

        private bool TryEnsureDir(string path)
        {
            try { Directory.CreateDirectory(path); return true; }
            catch (Exception ex)
            {
                Program.Log(IOPath.GetDirectoryName(_statePath), "数据文件夹不可用: " + ex.Message);
                return false;
            }
        }

        private void StopWatcher()
        {
            if (_watcher == null) return;
            try { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); }
            catch { }
            _watcher = null;
        }

        private void StartWatcher()
        {
            StopWatcher();
            _watcher = new FileSystemWatcher(_dir, DataFileName);
            _watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size;
            FileSystemEventHandler onChange = delegate { ScheduleReload(220); };
            RenamedEventHandler onRename = delegate { ScheduleReload(220); };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Deleted += onChange;
            _watcher.Renamed += onRename;
            _watcher.EnableRaisingEvents = true;
        }

        private static string ReadText(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, new UTF8Encoding(true), true))
            {
                return sr.ReadToEnd();
            }
        }

        private static void WriteAtomically(string path, string text, bool bom)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(bom));
            try
            {
                File.Replace(tmp, path, null);
            }
            catch (Exception)
            {
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        private void WriteTemplateFile()
        {
            int year, week;
            IsoWeekOf(DateTime.Now, out year, out week);
            string text = string.Format(CultureInfo.InvariantCulture,
                "# 本周主线 · {0:0000}-W{1:00}\r\n\r\n## 主线\r\n\r\n## 今日\r\n", year, week);
            WriteAtomically(_dataPath, text, false);
        }

        private void ScheduleReload(int milliseconds)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate { ScheduleReload(milliseconds); }));
                return;
            }
            _reloadTimer.Stop();
            _reloadTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            _reloadTimer.Start();
        }

        private void LoadData(bool initial)
        {
            string raw;
            try
            {
                if (!File.Exists(_dataPath))
                {
                    if (initial) WriteTemplateFile();
                    else if (++_missingTicks < 3) { ScheduleReload(600); return; }   // 可能只是编辑器“另存”过程中的瞬间缺失
                    else { _missingTicks = 0; WriteTemplateFile(); }
                }
                _missingTicks = 0;
                raw = ReadText(_dataPath);
            }
            catch (IOException)
            {
                ScheduleReload(500);
                return;
            }
            catch (UnauthorizedAccessException ex)
            {
                Program.Log(_dir, "读取 week.md 被拒绝: " + ex.Message);
                return;
            }

            if (string.Equals(raw, _doc.Raw, StringComparison.Ordinal)) return;
            _doc = WeekParser.Parse(raw);
            Render();
        }

        // 写回前先确认磁盘上的文件没被别人（编辑器 / AI）改过；改过就先刷新，本次操作不落盘，避免覆盖丢内容
        private bool EnsureFresh()
        {
            try
            {
                if (string.Equals(ReadText(_dataPath), _doc.Raw, StringComparison.Ordinal)) return true;
            }
            catch (IOException) { return false; }
            LoadData(false);
            return false;
        }

        private void CommitAndRefresh()
        {
            string text = _doc.Compose();
            try
            {
                WriteAtomically(_dataPath, text, _doc.HadBom);
            }
            catch (Exception ex)
            {
                Program.Log(_dir, "写回 week.md 失败: " + ex.Message);
                LoadData(false);
                return;
            }
            _doc = WeekParser.Parse(text);
            Render();
        }

        private void ToggleItem(TodoItem it)
        {
            if (_editBox != null) CommitEdit();
            if (!LocateLine(it)) { LoadData(false); Render(); return; }
            string rebuilt;
            if (it.Line < 0 || it.Line >= _doc.Lines.Count) return;
            if (!WeekParser.TryRewrite(_doc.Lines[it.Line], !it.Done, out rebuilt)) return;
            _doc.Lines[it.Line] = rebuilt;
            CommitAndRefresh();
        }

        private void AddToday(string input)
        {
            string text = input.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0) return;
            text = Regex.Replace(text, @"^[-*+]\s*\[.\]\s*", "");   // 用户自己打了 "- [ ] " 也不重复
            if (text.Length == 0) return;
            if (!EnsureFresh()) return;

            if (_doc.TodayStart < 0)
            {
                if (_doc.Lines.Count > 0 && _doc.Lines[_doc.Lines.Count - 1].Length > 0) _doc.Lines.Add("");
                _doc.Lines.Add("## 今日");
                _doc.TodayStart = _doc.Lines.Count - 1;
                _doc.TodayEnd = _doc.Lines.Count;
            }
            int insertAt = _doc.TodayEnd;
            for (int i = _doc.TodayEnd - 1; i > _doc.TodayStart; i--)
            {
                if (WeekParser.Item.IsMatch(_doc.Lines[i])) { insertAt = i + 1; break; }
            }
            _doc.Lines.Insert(insertAt, "- [ ] " + text);
            if (insertAt + 1 < _doc.Lines.Count
                && WeekParser.Heading.IsMatch(_doc.Lines[insertAt + 1])
                && _doc.Lines[insertAt - 1].Length > 0)
            {
                _doc.Lines.Insert(insertAt + 1, "");
            }
            CommitAndRefresh();
        }

        private void ArchiveAndStartNewWeek()
        {
            if (!File.Exists(_dataPath)) return;
            string stem = _doc.WeekId.Length > 0 ? "week-" + _doc.WeekId : "week-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            string archiveDir = IOPath.Combine(_dir, "archive");
            string target = IOPath.Combine(archiveDir, stem + ".md");
            for (int k = 2; File.Exists(target); k++)
            {
                target = IOPath.Combine(archiveDir, stem + "-" + k + ".md");
            }
            string ask = string.Format(CultureInfo.InvariantCulture,
                "当前的 week.md（{0} 条主线、{1} 条今日待办）会原样移到：\n\n{2}\n\n然后新建一份空白的新周清单（主线需要重新写；旧内容都保留在归档里，不会丢）。\n\n确定继续？",
                _doc.Mainlines.Count, _doc.Today.Count, target);
            if (MessageBox.Show(this, ask, "归档并开启新的一周", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(archiveDir);
                File.Move(_dataPath, target);
                WriteTemplateFile();
            }
            catch (Exception ex)
            {
                Program.Log(_dir, "归档失败: " + ex);
                MessageBox.Show(this, "归档失败：" + ex.Message, "本周主线", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            _missingTicks = 0;
            LoadData(false);
        }

        // ---------- 周次计算（ISO 8601） ----------

        private static int MondayIndex(DateTime d) { return ((int)d.DayOfWeek + 6) % 7; }   // 周一 = 0 … 周日 = 6

        private static void IsoWeekOf(DateTime date, out int year, out int week)
        {
            DateTime thursday = date.Date.AddDays(3 - MondayIndex(date));
            year = thursday.Year;
            DateTime jan4 = new DateTime(year, 1, 4);
            DateTime firstMonday = jan4.AddDays(-MondayIndex(jan4));
            week = (int)((thursday - firstMonday).Days / 7) + 1;
        }

        private static DateTime MondayOfIsoWeek(int year, int week)
        {
            DateTime jan4 = new DateTime(year, 1, 4);
            return jan4.AddDays(-MondayIndex(jan4)).AddDays(7 * (week - 1));
        }

        private static bool TryParseWeekId(string id, out int year, out int week)
        {
            year = 0; week = 0;
            var m = WeekParser.WeekId.Match(id ?? "");
            if (!m.Success) return false;
            year = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            week = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return week >= 1 && week <= 53;
        }

        private string CurrentWeekId()
        {
            int year, week;
            IsoWeekOf(DateTime.Now, out year, out week);
            return string.Format(CultureInfo.InvariantCulture, "{0:0000}-W{1:00}", year, week);
        }

        private bool IsStale()
        {
            return _doc.WeekId.Length > 0 && !string.Equals(_doc.WeekId, CurrentWeekId(), StringComparison.Ordinal);
        }

        private string WeekRangeText()
        {
            int year, week;
            if (!TryParseWeekId(_doc.WeekId, out year, out week)) IsoWeekOf(DateTime.Now, out year, out week);
            DateTime monday = MondayOfIsoWeek(year, week);
            return string.Format(CultureInfo.InvariantCulture, "W{0:00} · {1:MM/dd}–{2:MM/dd}", week, monday, monday.AddDays(6));
        }

        // ---------- 窗口行为 ----------

        private double TargetOpacity()
        {
            if (_hasHover || _mouseDown || _inMenu) return 1.0;
            if ((DateTime.Now - _lastTyping).TotalSeconds < 4) return 1.0;   // 正在输入时不淡出
            if (_fadeOnIdle) return _idleOpacity;
            return _isMini ? 0.92 : 1.0;
        }

        private void ApplyOpacity()
        {
            if (!_positioned || !IsVisible) return;
            var anim = new DoubleAnimation(Opacity, TargetOpacity(), new Duration(TimeSpan.FromMilliseconds(200)));
            anim.EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, anim);
        }

        private void SetMini(bool mini)
        {
            if (_isMini == mini) return;
            // 以所在显示器为准：窗口中心在屏幕右半边，就保持右边缘不动
            bool keepRight = true;
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source != null)
            {
                double centerX = PointToScreen(new Point(ActualWidth / 2, 0)).X;
                var workArea = Forms.Screen.FromHandle(source.Handle).WorkingArea;
                keepRight = centerX > workArea.Left + workArea.Width / 2.0;
            }
            _anchorRightEdge = keepRight ? Left + ActualWidth : double.NaN;
            _isMini = mini;
            _normal.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
            _mini.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
            ApplyOpacity();
            SaveState();
            // 尺寸万一没变，别让锚点留到以后误用
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(delegate { _anchorRightEdge = double.NaN; }));
        }

        private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!double.IsNaN(_anchorRightEdge) && e.WidthChanged)
            {
                Left = _anchorRightEdge - ActualWidth;   // 靠右放置时，收起 / 展开都保持右边缘不动
                _anchorRightEdge = double.NaN;
            }
            if (_isMini || !e.HeightChanged) return;

            // 内容变高后如果超出了屏幕底部，自动往上收
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source == null) return;
            Point bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
            var work = Forms.Screen.FromHandle(source.Handle).WorkingArea;
            if (bottomRight.Y > work.Bottom)
            {
                double scale = source.CompositionTarget.TransformToDevice.M11;
                Top += (work.Bottom - bottomRight.Y) / scale;
            }
            SaveState();
        }

        private void FocusAdd()
        {
            if (_isMini) SetMini(false);
            Show();
            Activate();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { _add.Focus(); }));
        }

        private void HideToTray()
        {
            CloseMenu();
            Hide();
            if (!_trayHintShown && _tray != null)
            {
                _trayHintShown = true;
                try { _tray.ShowBalloonTip(2500, "本周主线", "已隐藏。按 Ctrl+Alt+W 或双击托盘图标唤回。", Forms.ToolTipIcon.Info); }
                catch { }
            }
        }

        private void ToggleVisible()
        {
            if (IsVisible) HideToTray();
            else { Show(); Activate(); }
        }

        private void OpenDataFile()
        {
            try { Process.Start("notepad.exe", "\"" + _dataPath + "\""); }
            catch (Exception ex) { Program.Log(_dir, "打开 week.md 失败: " + ex.Message); }
        }

        private void OpenFolder()
        {
            try { Process.Start("explorer.exe", "\"" + _dir + "\""); }
            catch (Exception ex) { Program.Log(_dir, "打开文件夹失败: " + ex.Message); }
        }

        private string ExePath { get { return Assembly.GetEntryAssembly().Location; } }

        private bool IsAutoStart()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    var v = k == null ? null : k.GetValue(RunValue) as string;
                    return v != null && v.Trim('"').Equals(ExePath, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        private void SetAutoStart(bool on)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunValue, "\"" + ExePath + "\"");
                    else k.DeleteValue(RunValue, false);
                }
            }
            catch (Exception ex)
            {
                Program.Log(_dir, "设置开机启动失败: " + ex.Message);
            }
        }

        private static bool IsNoDrag(DependencyObject src)
        {
            var d = src;
            while (d != null && !(d is Visual)) d = LogicalTreeHelper.GetParent(d);
            while (d != null)
            {
                var fe = d as FrameworkElement;
                if (fe != null && (fe.Tag as string) == NoDrag) return true;
                d = VisualTreeHelper.GetParent(d);
            }
            return false;
        }

        private void OnPreviewMouseLeftDown(object sender, MouseButtonEventArgs e)
        {
            if (_menuPopup != null && _menuPopup.IsOpen)
            {
                CloseMenu();          // 菜单开着时，点卡片任意位置先关菜单（这一下不触发别的动作）
                e.Handled = true;
                return;
            }
            _mouseDown = true;
            if (e.ChangedButton != MouseButton.Left || IsNoDrag(e.OriginalSource as DependencyObject)) return;
            try
            {
                DragMove();
                _dragged = true;
            }
            catch (InvalidOperationException) { }
            _mouseDown = false;
            SaveState();
            ApplyOpacity();
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            if (source == null) return;
            source.AddHook(HwndHook);
            _hotkeyOn = RegisterHotKey(source.Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_W);
            if (!_hotkeyOn) Program.Log(_dir, "全局热键 Ctrl+Alt+W 注册失败（可能已被其他程序占用）");
        }

        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                ToggleVisible();
                handled = true;
                return IntPtr.Zero;
            }
            // 注：透明边缘的点击穿透由系统按像素透明度处理（实测卡片外沿约 3px 阴影以外的点击会落到下面的窗口），
            // 这里不需要再处理 WM_NCHITTEST。
            if (msg == WM_DISPLAYCHANGE)
            {
                // 显示器配置变了：如果窗口已经不在可见范围内，挪回主屏右上角
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                {
                    if (!IsVisible || !_positioned || !IsOffScreen(Left, Top)) return;
                    Rect work = SystemParameters.WorkArea;
                    Left = work.Right - ActualWidth - 22;
                    Top = work.Top + 22;
                    SaveState();
                }));
            }
            return IntPtr.Zero;
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            if (_positioned) return;
            _positioned = true;
            UpdateLayout();

            Rect work = SystemParameters.WorkArea;
            if (_restHasPos && !IsOffScreen(_restLeft, _restTop))
            {
                Left = _restLeft;
                Top = _restTop;
            }
            else
            {
                Left = work.Right - ActualWidth - 22;
                Top = work.Top + 22;
            }
            Opacity = TargetOpacity();
        }

        private bool IsOffScreen(double left, double top)
        {
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
            return left < vl - ActualWidth * 0.5 || left > vl + vw - ActualWidth * 0.5
                || top < vt - ActualHeight * 0.5 || top > vt + vh - ActualHeight * 0.5;
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            try { StopWatcher(); }
            catch { }
            try
            {
                if (_clock != null) _clock.Stop();
                if (_typingTimer != null) _typingTimer.Stop();
            }
            catch { }
            try
            {
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            }
            catch { }
            try
            {
                if (_hotkeyOn)
                {
                    var source = (HwndSource)PresentationSource.FromVisual(this);
                    if (source != null) UnregisterHotKey(source.Handle, HOTKEY_ID);
                }
            }
            catch { }
        }

        // ---------- 状态保存（位置、迷你条、置顶、淡出、外观） ----------

        private void LoadState()
        {
            try
            {
                if (!File.Exists(_statePath)) return;
                foreach (var raw in File.ReadAllLines(_statePath, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    double num;
                    switch (key)
                    {
                        case "left":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) { _restLeft = num; _restHasPos = true; }
                            break;
                        case "top":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) _restTop = num;
                            break;
                        case "mini": _isMini = val == "1"; break;
                        case "fade": _fadeOnIdle = val != "0"; break;
                        case "topmost": _topmost = val != "0"; break;
                        case "dark": _dark = val == "1"; break;
                        case "card_width":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) _cardWidth = Clamp(num, 240, 900);
                            break;
                        case "card_height":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) _cardHeight = Clamp(num, 160, 1200);
                            break;
                        case "data_dir":
                            if (val.Length > 0) { _dir = val; _dataPath = IOPath.Combine(val, DataFileName); }
                            break;
                        case "idle_opacity":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) _idleOpacity = Math.Max(0.2, Math.Min(1.0, num));
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Program.Log(_dir, "读取状态文件失败: " + ex.Message);
            }
        }

        private void SaveState()
        {
            if (!_positioned) return;
            var sb = new StringBuilder();
            sb.AppendLine("# 本周主线卡片的状态文件；删除它即可恢复默认位置");
            sb.AppendLine("left=" + (_dragged ? Left.ToString("0.##", CultureInfo.InvariantCulture) : ""));
            sb.AppendLine("top=" + (_dragged ? Top.ToString("0.##", CultureInfo.InvariantCulture) : ""));
            sb.AppendLine("mini=" + (_isMini ? "1" : "0"));
            sb.AppendLine("fade=" + (_fadeOnIdle ? "1" : "0"));
            sb.AppendLine("topmost=" + (_topmost ? "1" : "0"));
            sb.AppendLine("dark=" + (_dark ? "1" : "0"));
            sb.AppendLine("idle_opacity=" + _idleOpacity.ToString("0.##", CultureInfo.InvariantCulture));
            sb.AppendLine("data_dir=" + _dir);
            sb.AppendLine("card_width=" + _cardWidth.ToString("0.##", CultureInfo.InvariantCulture));
            sb.AppendLine("card_height=" + (double.IsNaN(_cardHeight) ? "" : _cardHeight.ToString("0.##", CultureInfo.InvariantCulture)));
            try { File.WriteAllText(_statePath, sb.ToString(), new UTF8Encoding(false)); }
            catch (Exception ex) { Program.Log(_dir, "保存状态失败: " + ex.Message); }
        }
    }
}
