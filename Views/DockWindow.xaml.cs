using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeskDock.Models;
using DeskDock.Services;
using Microsoft.Win32;

namespace DeskDock.Views
{
    public partial class DockWindow : Window
    {
        // 内边距和格子尺寸统一走 DockMetrics：面板宽度必须是格宽的整数倍再加
        // 一对对称的半格留白，几个面板并排时图标列才落得到同一套竖线上。
        private const double TitleH = 22;     // 名称行高度
        private const double MinIcon = 36;
        private const double MaxIcon = 128;
        private const double MinRadius = 0;
        private const double MaxRadius = 40;

        private double PadX => DockMetrics.PadX(IconSize);
        private double PadY => DockMetrics.PadY(IconSize);

        public DockConfig Cfg { get; }

        private PanelLook _look;
        private Brush _hoverBrush = Brushes.Transparent;

        /// <summary>本窗口用到的图标。重建格子时直接取，不再走磁盘/Shell ——
        /// 拖动缩放时每秒会重建几十次，这一步省下来就是实打实的 CPU。</summary>
        private readonly Dictionary<string, ImageSource> _icons =
            new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>_icons 里那批位图是按哪个像素档取的；档位变了要整批重取。</summary>
        private int _iconBucket = -1;

        /// <summary>重建合并器：连续改动（拖滑块/滚轮缩放）只在静默 28ms 后画一次。</summary>
        private DispatcherTimer _refreshTimer;

        private Point _dragCursorStart;
        private double _dragWinX, _dragWinY;
        private bool _dragging;
        private bool _moved;
        private DockItemConfig _downItem;

        private bool _resizing;
        private double _resizeStartIcon;
        private Point _resizeStartCursor;

        public DockWindow(DockConfig cfg)
        {
            Cfg = cfg;
            InitializeComponent();

            if (Environment.GetEnvironmentVariable("DESKDOCK_OPAQUE") == "1")
            {
                AllowsTransparency = false;
                Background = new SolidColorBrush(Color.FromRgb(0x33, 0x37, 0x44));
            }

            TitleText.Text = Cfg.Name;
            TitleHalo.Text = Cfg.Name;
            // 拖放：AllowDrop 在 XAML 里已开，这里只是把 OLE 目标真正挂上窗口
            AllowDrop = true;
            BuildBackground();
            BuildGrid();
            ApplyLayout();

            SourceInitialized += (s, e) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource src)
                    src.AddHook(WndProc);
                if (DesktopHost.Mode == DesktopAttachMode.None)
                {
                    Topmost = true;
                    Left = Cfg.X;
                    Top = Cfg.Y;
                }
                else
                {
                    bool ok = DesktopHost.Attach(Handle);
                    if (!ok) Diag.Log("attach failed: " + Cfg.Name + " hwnd=" + Handle +
                                      " host=" + DesktopHost.Host +
                                      " (" + Native.ClassNameOf(DesktopHost.Host) + ")");
                    ApplyPosition();
                }
                DumpState("source-initialized");
            };
            Loaded += (s, e) =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    ApplyPosition();
                    DumpState("loaded");
                }), DispatcherPriority.Loaded);

                // 对齐线是独立的小窗口，建一次要几十毫秒；放在启动后建好，
                // 免得第一次拖动时先顿一下再跟手。
                Dispatcher.BeginInvoke(new Action(AlignGuides.Prewarm),
                    DispatcherPriority.ApplicationIdle);
            };
        }

        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_SHOWWINDOW = 0x0018;
        private const int WM_SIZE = 0x0005;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SIZE_MINIMIZED = 1;
        private const int SC_MINIMIZE = 0xF020;

        /// <summary>窗口正在关（退出 / 重建）。这之后不允许再把自己「救」回来。</summary>
        private bool _closing;

        /// <summary>z 序纠正的递归闸门：SetWindowPos 会再发一轮 CHANGED，别套娃。</summary>
        private bool _fixingZ;

        /// <summary>
        /// 点击时不激活窗口。否则点一下它就被提到最前，跑到普通窗口上面去，
        /// “不在桌面时就看不到”这条就破了。
        ///
        /// 另外这里还兜住三件事，都是「Win+D 回桌面之后有的收纳区不见了」的成因：
        ///   · 系统的「显示桌面」会对窗口发 WM_MINIMIZE（走 WM_SYSCOMMAND 或
        ///     WM_SIZE/SIZE_MINIMIZED 两条路）—— 直接拒绝，收纳区本来就该一直待在桌面上；
        ///   · 有的系统改成 ShowWindow(SW_HIDE)，我们收到 WM_SHOWWINDOW(FALSE) 就把它显示回来；
        ///   · z 序刚被系统改完（WM_WINDOWPOSCHANGED）就立刻检查，浮起来当场压回去。
        /// 这三条都是「当场纠正」，不依赖看门狗那一拍。
        /// </summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }

            // 拒绝最小化：最小值化后 WPF 的透明窗口什么都不画，看起来就是「消失」。
            if (msg == WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == SC_MINIMIZE)
            {
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_SIZE && wParam.ToInt32() == SIZE_MINIMIZED)
            {
                handled = true;               // 别让 WPF 真的按「最小化」重排一遍
                RestoreNow("minimized");
                return IntPtr.Zero;
            }

            if (msg == WM_SHOWWINDOW && wParam == IntPtr.Zero)
            {
                handled = true;
                RestoreNow("hidden");
                return IntPtr.Zero;
            }

            // 桌面被激活时，系统会把「贴着桌面的窗口」一起提到普通窗口的最上面 ——
            // 收纳区就会突然浮在所有程序前面，过一拍又被看门狗压回去，看起来一闪一闪。
            // 直接在消息里把 z 序改回「贴着桌面」，从源头掐掉这次上浮。
            if (msg == WM_WINDOWPOSCHANGING)
            {
                DesktopHost.ClampZOrder(lParam);
                if (!_closing) DesktopHost.KeepVisible(lParam);
            }

            // 改完了再看一眼：有的系统上「提上去」不是从我们的消息里发起的
            // （系统内部重排），抓不到 CHANGING，只能靠 CHANGED 当场纠回来。
            if (msg == WM_WINDOWPOSCHANGED)
                DesktopHost.FixIfFloating(hwnd, ref _fixingZ);

            // 插拔显示器 / 改分辨率 / 改缩放比例。两个消息都只在系统设置真的变了
            // 才来，处理一次几十毫秒，可以放心在这儿重建。
            // 必须晚一轮再处理：DPI 的新值要等 WPF 自己处理完 WM_DPICHANGED 才读得到。
            if (msg == WM_DPICHANGED || msg == WM_DISPLAYCHANGE)
                Dispatcher.BeginInvoke(new Action(OnMonitorChanged), DispatcherPriority.Loaded);

            return IntPtr.Zero;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            _closing = true;
            base.OnClosing(e);
        }

        /// <summary>
        /// 立即把窗口摆回桌面层。在窗口消息里同步调用。
        ///
        /// 和以前的区别有两点：
        ///   · 不再往 Dispatcher 队列里排 —— 排队意味着至少多等一拍，那一拍就是
        ///     用户看到的「空档」；
        ///   · 不再因为「桌面宿主这一瞬间不可见」就放弃。宿主正在重建（显示桌面、
        ///     资源管理器刷新）时恰恰最需要把窗口摆正；以前这一放弃，窗口就永远
        ///     保持被藏起来的状态，而它的一切窗口状态看起来又都是正常的。
        /// </summary>
        private void RestoreNow(string why)
        {
            if (_closing || !IsLoaded) return;

            // 退出流程里窗口也「变不可见」，这时候不该再把自己救回来
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

            Diag.Log("restore dock \"" + Cfg.Name + "\" (" + why + ")");
            RestoreDesktopLayer();
        }

        /// <summary>
        /// 把窗口弄回「桌面上、该在的位置」。被系统最小化 / 藏起来之后调用。
        ///
        /// 顺序有讲究：先让它显示（顺便取消最小化），再确认它仍挂在桌面宿主上，
        /// 把位置写回去，最后确认它没有被壁纸/图标层盖住。少了倒数第二步的话，
        /// 窗口会按 WPF 自己记的位置出现 —— 而那个位置从来没被同步过（位置一直是
        /// 用 SetWindowPos 直接改的），于是几个收纳区会一起挤到同一个默认坐标上，
        /// 看起来就像「跳到了另一个收纳区」。
        /// </summary>
        public void RestoreDesktopLayer()
        {
            if (_closing) return;
            IntPtr h = Handle;
            if (h == IntPtr.Zero || !Native.IsWindow(h)) return;

            if (!Native.IsWindowVisible(h) || Native.IsIconic(h))
                Native.ShowWindow(h, Native.SW_SHOWNOACTIVATE);

            DesktopHost.Attach(h);
            ApplyPosition();

            // 桌面层可能刚刚重排过（图标层换到另一个 WorkerW 里），
            // 光挂回宿主还不够 —— 得确认没被它盖住。
            DesktopHost.RaiseAboveDesktopLayer(h);
        }

        /// <summary>
        /// 换屏之后重贴一次：图标按新屏的像素密度重取（否则被系统拉伸会糊），
        /// 位置按新屏重新夹一次（否则外接屏一拔，收纳区就留在不存在的坐标上）。
        /// </summary>
        private void OnMonitorChanged()
        {
            Native.InvalidateMonitors();
            _icons.Clear();
            _iconBucket = -1;
            RefreshAll();
        }

        private void DumpState(string stage)
        {
            if (!Diag.Enabled) return;
            IntPtr h = Handle;
            Native.GetWindowRect(h, out Native.RECT r);
            var style = (long)Native.GetWindowLongPtr(h, Native.GWL_STYLE);
            var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
            IntPtr parent = Native.GetParent(h);

            Diag.Log($"[{stage}] cfg={Cfg.Name} hwnd={h} parent={parent}({Native.ClassNameOf(parent)}) " +
                     $"owner={Native.GetWindow(h, Native.GW_OWNER)}({Native.ClassNameOf(Native.GetWindow(h, Native.GW_OWNER))}) " +
                     $"host={DesktopHost.Host}({Native.ClassNameOf(DesktopHost.Host)}) " +
                     $"rect={r.Left},{r.Top},{r.Right},{r.Bottom} visible={Native.IsWindowVisible(h)} " +
                     $"style=0x{style:X} ex=0x{ex:X} " +
                     $"wpfW={Width:F0}/{ActualWidth:F0} wpfH={Height:F0}/{ActualHeight:F0} " +
                     $"opacity={Opacity} allowTransparent={AllowsTransparency} scale={Scale:F2}");
        }

        public IntPtr Handle => new WindowInteropHelper(this).Handle;

        private double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;

        // ---------------- 尺寸计算 ----------------

        private int Columns => Math.Max(1, Math.Min(18, Cfg.Columns));

        private int Rows => Math.Max(1, (Cfg.Items.Count + Columns - 1) / Columns);

        private double IconSize => Math.Max(MinIcon, Math.Min(MaxIcon, Cfg.IconSize));

        private double LabelFont => DockMetrics.LabelFont(IconSize);

        private double CellWidth => DockMetrics.CellWidth(IconSize);

        private double CellHeight => DockMetrics.CellHeight(IconSize);

        /// <summary>
        /// 格宽换算成屏幕物理像素。拖动吸附要拿它当步长：Cfg.X 是物理像素，
        /// 格宽是 DIP，125%/150% 缩放下差一倍多，不换算会吸到隔壁半格上。
        /// </summary>
        public double GridStepPhysical => CellWidth * Scale;

        /// <summary>面板里一共有几列，格线最多画到这么远。</summary>
        public int GridColumns => Columns;

        // ---------------- 视觉构建 ----------------

        private static Brush Freeze(Brush b)
        {
            b.Freeze();
            return b;
        }

        private double Radius => Math.Max(MinRadius, Math.Min(MaxRadius, Cfg.Radius));

        private void BuildBackground()
        {
            PanelLook look = PanelVisuals.Build(Cfg.ColorHex, Cfg.Opacity);
            _look = look;

            if (Environment.GetEnvironmentVariable("DESKDOCK_DEBUGCOLOR") == "1")
            {
                PanelBg.Background = Brushes.Magenta;
                PanelSheen.Background = Brushes.Transparent;
                return;
            }

            PanelBg.Background = look.Background;
            PanelSheen.Background = look.Sheen;
            PanelEdge.BorderBrush = look.Edge;

            // 文字/图标名跟着底色亮度走：浅底深字，深底白字
            _hoverBrush = look.Hover;

            // 全透明时不要高光/描边，否则看着还是有一层“底”
            var vis = Cfg.Opacity < 0.04 ? Visibility.Collapsed : Visibility.Visible;
            PanelSheen.Visibility = vis;
            PanelEdge.Visibility = vis;

            EmptyHint.Foreground = Freeze(new SolidColorBrush(Color.FromArgb(0xB0, look.Label.R, look.Label.G, look.Label.B)));
            GripPath.Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0x70, look.Label.R, look.Label.G, look.Label.B)));

            // 名称在面板外，直接压在壁纸上：跟着同一套配色走，很透时补一层对比边
            TitleText.Foreground = Freeze(new SolidColorBrush(look.Label));
            // 名称整行关掉时对比边也要一起关，否则透明面板下方会单独冒出一行暗字
            TitleHalo.Visibility = Cfg.ShowTitle && look.OutlineLabel
                ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>圆角应用到面板各层。</summary>
        private void ApplyRadius()
        {
            var cr = new CornerRadius(Radius);
            Panel.CornerRadius = cr;
            PanelBg.CornerRadius = cr;
            PanelSheen.CornerRadius = cr;
            PanelEdge.CornerRadius = cr;

            // 拖放时的虚线框要跟面板同一个圆角，否则圆角面板上会套一个方框
            DropOverlay.RadiusX = Radius;
            DropOverlay.RadiusY = Radius;
        }

        private void BuildGrid()
        {
            ItemGrid.Children.Clear();
            ItemGrid.RowDefinitions.Clear();
            ItemGrid.ColumnDefinitions.Clear();

            int cols = Columns;
            int rows = Rows;

            for (int i = 0; i < cols; i++)
                ItemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CellWidth) });
            for (int i = 0; i < rows; i++)
                ItemGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CellHeight) });

            ItemGrid.Width = cols * CellWidth;
            ItemGrid.Height = rows * CellHeight;

            for (int i = 0; i < Cfg.Items.Count; i++)
            {
                var item = Cfg.Items[i];

                var border = DockItemVisual.CreateCell(item, IconFor(item), IconSize, LabelFont, CellWidth,
                    Math.Max(6, Math.Min(12, Radius * 0.6)), _look);

                border.MouseEnter += (s, e) => border.Background = _hoverBrush;
                border.MouseLeave += (s, e) => border.Background = Brushes.Transparent;

                Grid.SetRow(border, i / cols);
                Grid.SetColumn(border, i % cols);
                ItemGrid.Children.Add(border);
            }

            EmptyHint.Visibility = Cfg.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MakeDropAware(Panel);
        }

        /// <summary>
        /// WPF 判断「这里能不能放」时，只认鼠标正下方那一个元素的 AllowDrop，
        /// 不会往上找父级（见 OleDropTarget.GetCurrentTarget）。
        /// 面板里的底、格子、图标、文字都会各自命中，所以要逐个打开 —— 
        /// 否则拖到图标上就会被判成「不接受」，表现为拖进去毫无反应。
        /// </summary>
        private static void MakeDropAware(DependencyObject root)
        {
            if (root is UIElement ue && !ue.AllowDrop) ue.AllowDrop = true;

            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++) MakeDropAware(VisualTreeHelper.GetChild(root, i));
        }

        /// <summary>立刻画一次，并取消还没到点的合并请求。</summary>
        private void FlushRefresh()
        {
            if (_refreshTimer != null) _refreshTimer.Stop();
            RefreshAll();
        }

        /// <summary>图标只在第一次用到时取一次，之后重建格子是纯内存操作。</summary>
        private ImageSource IconFor(DockItemConfig item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Path)) return null;

            // 按「这一屏实际要多少像素」取图：44px 的图标不该占着一张 256px 的位图。
            int px = (int)Math.Round(IconSize * DpiScale);
            int bucket = IconService.BucketFor(px);

            // 换了显示尺寸，旧位图对新尺寸不是太小就是白占内存 —— 本窗口这一批整批丢掉。
            // 注意这里是「精确像素」做 key，拖滑块时每变 1px 都会重取一次，
            // 所以重建必须走 ScheduleRefresh 合并，否则每个鼠标移动都要跑一遍取图。
            if (bucket != _iconBucket)
            {
                _icons.Clear();
                _iconBucket = bucket;
            }

            if (_icons.TryGetValue(item.Path, out var cached)) return cached;

            var img = IconService.Get(item.Path, px);
            _icons[item.Path] = img;
            return img;
        }

        private double DpiScale
        {
            get
            {
                try { return VisualTreeHelper.GetDpi(this).DpiScaleX; }
                catch { return 1.0; }
            }
        }

        private void ApplyLayout()
        {
            // 全局开关优先：全局设置了「隐藏所有名字」，单个收纳区自己的「显示名称」
            // 就不再起作用 —— 否则两个开关互相打架，用户不知道信谁。
            bool showTitle = Cfg.ShowTitle && !Prefs.HideAllTitles;

            TitleRow.Height = new GridLength(showTitle ? TitleH : 0);
            TitleText.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
            TitleHalo.Visibility = showTitle && _look != null && _look.OutlineLabel
                ? Visibility.Visible : Visibility.Collapsed;

            BuildGrid();
            ApplyRadius();

            Width = Columns * CellWidth + PadX * 2;
            Height = Rows * CellHeight + PadY * 2 + (showTitle ? TitleH : 0);
            Panel.Cursor = Cfg.Locked ? Cursors.Arrow : Cursors.SizeAll;
            ResizeGrip.IsHitTestVisible = !Cfg.Locked;

            Diag.Log($"[layout] cfg={Cfg.Name} cols={Columns} rows={Rows} cell={CellWidth:F1}x{CellHeight:F1} " +
                     $"icon={IconSize:F1} font={LabelFont:F1} grid={ItemGrid.Width:F1}x{ItemGrid.Height:F1} " +
                     $"win={Width:F1}x{Height:F1} dpi={DpiScale:F2}");
        }

        // 悬停时露出右下角缩放手柄
        private void Panel_MouseEnter(object sender, MouseEventArgs e)
        {
            MemTrim.Touch();
            if (Cfg.Locked) return;
            ResizeGrip.Opacity = 1;
            ResizeGrip.IsHitTestVisible = true;
        }

        private void Panel_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_resizing) return;
            ResizeGrip.Opacity = 0;
            ResizeGrip.IsHitTestVisible = false;
        }

        /// <summary>外部改了 Cfg 之后调用：重建视觉并重新定位。</summary>
        public void RefreshAll()
        {
            TitleText.Text = Cfg.Name;
            TitleHalo.Text = Cfg.Name;
            BuildBackground();
            ApplyLayout();
            Dispatcher.BeginInvoke(new Action(ApplyPosition), DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 连续变化（拖滑块、滚轮缩放）时用这个：28ms 内的多次请求合并成一次重画。
        /// 直接把每次鼠标移动都丢给 RefreshAll 会把 CPU 拉起来，手感却没有区别。
        /// </summary>
        public void ScheduleRefresh()
        {
            if (_refreshTimer == null)
            {
                _refreshTimer = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(28)
                };
                _refreshTimer.Tick += (s, e) =>
                {
                    _refreshTimer.Stop();
                    RefreshAll();
                };
            }
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
        }

        /// <summary>托盘「刷新全部图标」：丢掉图标缓存（程序换了图标才会变）。</summary>
        public void RefreshIcons()
        {
            _icons.Clear();
            _iconBucket = -1;
            IconService.ClearMemory();
            RefreshAll();
        }

        public void SetName(string name)
        {
            TitleText.Text = name ?? "";
            TitleHalo.Text = name ?? "";
        }

        public void RefreshAppearance()
        {
            BuildBackground();
            BuildGrid();
        }

        public void RefreshCursor()
        {
            Panel.Cursor = Cfg.Locked ? Cursors.Arrow : Cursors.SizeAll;

            // 锁上之后右下角的缩放手柄要立刻收起来，别让它还亮着却拖不动
            ResizeGrip.IsHitTestVisible = !Cfg.Locked;
            if (Cfg.Locked)
            {
                ResizeGrip.Opacity = 0;
                if (_resizing) EndResize();
            }
        }

        // ---------------- 定位（多显示器） ----------------
        //
        // 位置永远用「屏幕物理像素」存，不存「第几块屏」。显示器数量、排列、
        // 主副屏、缩放比例都会变（拔掉外接屏、接投影、改 125%/150%），
        // 存索引一改就全错位；存坐标 + 每次按「离它最近的那块屏」重新夹一次，
        // 怎么变都能落回某块屏里。

        /// <summary>窗口在屏幕上的矩形（物理像素）。对齐参考线用它当基准。</summary>
        public void ScreenRect(out double x, out double y, out double w, out double h)
        {
            PhysicalSize(out w, out h);
            x = Cfg.X;
            y = Cfg.Y;
        }

        /// <summary>窗口现在的物理像素尺寸。</summary>
        private void PhysicalSize(out double w, out double h)
        {
            double scale = Scale <= 0 ? 1 : Scale;
            w = (ActualWidth > 1 ? ActualWidth : Width) * scale;
            h = (ActualHeight > 1 ? ActualHeight : Height) * scale;
        }

        /// <summary>
        /// 落地位置。夹的策略分两种，因为两件事的诉求正好相反：
        ///
        ///   · 拖动中：要能**拖过两块屏的交界**。所以不做硬夹 —— 只有整块面板
        ///     快看不见了（露出不到 1/4）才拉回最近的屏。硬夹的话，窗口一压到
        ///     交界线就会被“最近的那块屏”弹回去，永远拖不过去。
        ///   · 摆放定下来（启动、改完设置、插拔显示器）：允许跨屏摆放，
        ///     但至少要有一大半在屏上；只剩个角在外面就拉回来。
        /// </summary>
        private void Place(double x, double y, bool dragging)
        {
            PhysicalSize(out double w, out double h);
            double minVisible = dragging ? 0.25 : 0.6;

            if (Native.VisibleRatio(x, y, w, h) < minVisible)
                Native.ClampToMonitor(ref x, ref y, w, h);

            // 取整后落盘。格宽乘上 DPI 缩放常常是 94.5 这种非整数，吸附会算出半像素；
            // 直接存进配置的话，下一次吸附又拿它当基准，误差会一格一格累积，
            // 拖几次之后整排面板就整体偏了半像素，边缘看着发虚。
            Cfg.X = Math.Round(x);
            Cfg.Y = Math.Round(y);

            DesktopHost.GetOrigin(Handle, out int ox, out int oy);
            Native.SetWindowPos(Handle, IntPtr.Zero,
                (int)Math.Round(Cfg.X - ox), (int)Math.Round(Cfg.Y - oy),
                0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        public void ApplyPosition()
        {
            if (Handle == IntPtr.Zero) return;
            Place(Cfg.X, Cfg.Y, false);
        }

        /// <summary>拖动时用：直接把屏幕坐标写进 Cfg 并移动窗口（可跨屏）。</summary>
        private void MoveTo(double screenX, double screenY) => Place(screenX, screenY, true);

        /// <summary>
        /// 整个人搬到下一块显示器，在新屏上居中。
        /// 按「先左后上」的顺序循环，两块屏来回切就是 A→B→A。
        /// </summary>
        public void MoveToNextMonitor()
        {
            var areas = Native.AllWorkAreas();
            if (areas.Length < 2)
            {
                MessageBox.Show("现在只接了一块显示器。\n接上外接屏（或投影）之后，这里就能一键把收纳区挪过去。",
                    "ZhuoNa 桌纳", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            PhysicalSize(out double w, out double h);

            double cx = Cfg.X + w / 2;
            double cy = Cfg.Y + h / 2;

            int cur = 0;
            for (int i = 0; i < areas.Length; i++)
            {
                if (cx >= areas[i].Left && cx < areas[i].Right &&
                    cy >= areas[i].Top && cy < areas[i].Bottom) { cur = i; break; }
            }

            var next = areas[(cur + 1) % areas.Length];
            double x = next.Left + (next.Width - w) / 2;
            double y = next.Top + (next.Height - h) / 2;

            // 新屏要是比面板还小，居中会两边都露出去 —— 贴左上角更可用
            Native.ClampToMonitor(ref x, ref y, w, h);
            Cfg.X = x;
            Cfg.Y = y;

            ApplyPosition();     // 里面会再判一次可见比例
            App.SaveDebounced();
        }

        // ---------------- 鼠标交互 ----------------

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonDown(e);
            MemTrim.Touch();
            App.NoteTouched(Cfg);

            var cursor = Native.CursorPosition();

            // 右下角手柄：拖拽整体缩放
            if (!Cfg.Locked && IsInside(e.OriginalSource, ResizeGrip))
            {
                _resizing = true;
                _resizeStartIcon = Cfg.IconSize;
                _resizeStartCursor = new Point(cursor.X, cursor.Y);
                _downItem = null;
                CaptureMouse();
                return;
            }

            _downItem = FindItem(e.OriginalSource);
            _dragCursorStart = new Point(cursor.X, cursor.Y);
            _dragWinX = Cfg.X;
            _dragWinY = Cfg.Y;
            _moved = false;
            _dragging = !Cfg.Locked;

            if (_dragging) CaptureMouse();
        }

        private static bool IsInside(object source, DependencyObject target)
        {
            var dep = source as DependencyObject;
            while (dep != null)
            {
                if (ReferenceEquals(dep, target)) return true;
                dep = VisualTreeHelper.GetParent(dep) ?? LogicalTreeHelper.GetParent(dep);
            }
            return false;
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);

            if (_resizing)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { EndResize(); return; }

                var cursor = Native.CursorPosition();
                double d = (cursor.X - _resizeStartCursor.X) + (cursor.Y - _resizeStartCursor.Y);
                double next = Math.Max(MinIcon, Math.Min(MaxIcon, _resizeStartIcon + d * 0.22));

                if (Math.Abs(next - Cfg.IconSize) >= 1)
                {
                    Cfg.IconSize = next;
                    ScheduleRefresh();
                }
                return;
            }

            if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;

            var c2 = Native.CursorPosition();
            double dx = c2.X - _dragCursorStart.X;
            double dy = c2.Y - _dragCursorStart.Y;

            if (!_moved && Math.Abs(dx) + Math.Abs(dy) < 4) return;
            _moved = true;

            double nx = _dragWinX + dx;
            double ny = _dragWinY + dy;

            // 和其他收纳区 / 屏幕边缘差得不多时吸过去，并画出那条线。
            // 吸附发生在「写进 Cfg 之前」，所以松手存下来的就是对完齐的位置。
            AlignGuides.Apply(this, ref nx, ref ny);

            MoveTo(nx, ny);
        }

        private void EndResize()
        {
            _resizing = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            ResizeGrip.Opacity = 0;
            ResizeGrip.IsHitTestVisible = false;
            FlushRefresh();
            App.SaveDebounced();
        }

        protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonUp(e);

            if (_resizing) { EndResize(); return; }

            if (IsMouseCaptured) ReleaseMouseCapture();

            if (_dragging) AlignGuides.Hide();
            _dragging = false;

            if (_moved)
            {
                _moved = false;
                App.SaveDebounced();
                return;
            }

            if (_downItem != null) Launch(_downItem);
            _downItem = null;
        }

        protected override void OnPreviewMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseRightButtonUp(e);
            var item = FindItem(e.OriginalSource);
            var menu = item != null ? BuildItemMenu(item) : BuildDockMenu();
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            MemTrim.Touch();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                Cfg.IconSize = Math.Max(MinIcon, Math.Min(MaxIcon, Cfg.IconSize + (e.Delta > 0 ? 4 : -4)));
                ScheduleRefresh();
                App.SaveDebounced();
                e.Handled = true;
            }
            else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                Cfg.Opacity = Math.Max(0.0, Math.Min(1.0, Cfg.Opacity + (e.Delta > 0 ? 0.05 : -0.05)));
                RefreshAppearance();
                App.SaveDebounced();
                e.Handled = true;
            }
        }

        private DockItemConfig FindItem(object source)
        {
            var dep = source as DependencyObject;
            while (dep != null)
            {
                if (dep is FrameworkElement fe && fe.Tag is DockItemConfig cfg) return cfg;
                dep = VisualTreeHelper.GetParent(dep) ?? LogicalTreeHelper.GetParent(dep);
            }
            return null;
        }

        // ---------------- 拖放：收进来 = 从桌面移走 ----------------
        //
        // 这是这个程序真正的核心动作：把桌面上的快捷方式拖进收纳区，桌面上那个
        // 图标就消失了，东西只存在于收纳区；解散收纳区再原样放回桌面。
        // 搬的是**原来那个文件本身**（不复制、不新建），所以图标、双击行为、
        // 右键属性都和桌面上那个一模一样，只是它躺的文件夹换了。
        //
        // 两个容易踩空的点：
        //   1) WPF 只认鼠标正下方那一个元素的 AllowDrop，不会往上找父级，
        //      所以面板里的每一层都要打开（MakeDropAware）；
        //   2) 拖放期回报 Copy 而不是 Move。回报 Copy 的意义是让资源管理器
        //      「别动源文件」，搬家的活儿由我们自己干 —— 回报 Move 的话
        //      explorer 也会去删源文件，两边抢着删容易一起出错。

        private static bool HasDroppableFiles(DragEventArgs e) =>
            e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);

        /// <summary>
        /// 这一次拖动里有没有文件夹。只在这里判断一次，OnDragOver 每几十毫秒触发一次，
        /// 每次都去问拖动源要数据既慢又没必要。
        /// </summary>
        private static bool HasFolder(DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] files)) return false;

            for (int i = 0; i < files.Length; i++)
                if (Directory.Exists(files[i])) return true;

            return false;
        }

        private bool _dragHasFolder;

        private const string EmptyIdleText = "把快捷方式拖到这里";

        private void ShowDropState(bool on, bool folder = false)
        {
            DropOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

            if (!on)
            {
                DropPill.Visibility = Visibility.Collapsed;
                if (Cfg.Items.Count == 0) EmptyHint.Text = EmptyIdleText;
                return;
            }

            // 文件拖进来是「搬走」，文件夹拖进来只是「建个入口」—— 结果完全相反，
            // 桌面上的文件夹还在原处。这件事必须当场说，事后再解释就晚了。
            // 空面板中间没有图标压着，直接用那句空提示说；有图标时用胶囊，免得挡图标。
            if (Cfg.Items.Count == 0)
            {
                EmptyHint.Text = folder ? "松开只建快捷方式，文件夹不动" : "松开即可收进来";
                DropPill.Visibility = Visibility.Collapsed;
                return;
            }

            if (folder)
            {
                // 面板宽窄差别很大（1 列 vs 8 列，能差三倍），一句话得有两个长度。
                // 窄的时候宁可用短的，也别让 WPF 在「快捷方|式」中间断行。
                double textW = ActualWidth - PillChrome;
                DropPillText.Text = textW >= 150 ? "只建快捷方式，不动原文件夹" : "只建快捷方式";
                DropPill.MaxWidth = Math.Max(110, ActualWidth - 12);
                DropPill.Visibility = Visibility.Visible;
            }
            else
            {
                DropPill.Visibility = Visibility.Collapsed;
            }
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            if (!HasDroppableFiles(e)) return;

            _dragHasFolder = HasFolder(e);
            ShowDropState(true, _dragHasFolder);
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (!HasDroppableFiles(e)) return;

            if (DropOverlay.Visibility != Visibility.Visible) ShowDropState(true, _dragHasFolder);
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        protected override void OnDragLeave(DragEventArgs e)
        {
            base.OnDragLeave(e);
            _dragHasFolder = false;
            ShowDropState(false);
        }

        protected override void OnDrop(DragEventArgs e)
        {
            base.OnDrop(e);
            ShowDropState(false);

            if (!HasDroppableFiles(e)) return;

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;

            // 先把结果回报给系统，让 explorer 那一侧的拖放流程彻底结束，
            // 再动手搬文件。当场搬的话，拖放源此刻可能还攥着文件句柄，
            // 移动会撞共享冲突 —— 表现就是「拖进去了，桌面上那个还在」。
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;

            Dispatcher.BeginInvoke(new Action(() => ImportDropped(files)), DispatcherPriority.Background);
        }

        private void ImportDropped(string[] files)
        {
            int added = 0;
            foreach (var f in files)
                if (AddFile(f, false)) added++;

            if (added > 0)
            {
                FlushRefresh();
                App.SaveDebounced();
            }
        }

        /// <summary>
        /// 收下一个图标项。返回 false 表示不存在或已经在收纳区里。
        ///
        /// 两种东西待遇不同，这是有意的：
        ///   · 文件 / 快捷方式 —— 从桌面**搬**进仓库，桌面上的图标随之消失；
        ///   · 文件夹         —— **一个字节都不搬**，只在仓库里放一个指向它的 .lnk。
        /// 文件夹可能是几十 G 的工程目录或素材库，搬它既慢又容易失败，
        /// 而用户要的只是「在这里点一下就进去」，不是「把它挪个地方」。
        /// </summary>
        public bool AddFile(string path, bool refresh = true)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            string full;
            try { full = Path.GetFullPath(path); }
            catch { return false; }

            bool isDir = Directory.Exists(full);
            if (!isDir && !File.Exists(full)) return false;

            // 同一个东西拖两次就忽略，免得一排重复图标。
            // 文件夹要去重「它指向的那个文件夹」，而不是仓库里那个 .lnk 的路径 ——
            // 否则同一个文件夹拖两次会在仓库生成两个 lnk、面板上出现两个一样的图标。
            if (Cfg.Items.Any(i => string.Equals(i.Path, full, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (isDir && Cfg.Items.Any(i => i.Link &&
                    string.Equals(i.Target, full, StringComparison.OrdinalIgnoreCase)))
                return false;

            string name = isDir
                ? new DirectoryInfo(full).Name
                : Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(full);

            if (isDir) return AddFolder(name, full, refresh);

            string stored = DockStore.Import(Cfg.Id, full);
            bool moved = !string.Equals(stored, full, StringComparison.OrdinalIgnoreCase);

            Cfg.Items.Add(new DockItemConfig(name, stored)
            {
                // 记下原路：解散/移出时按原处放回去
                Origin = moved ? Path.GetDirectoryName(full) : null
            });
            if (refresh)
            {
                RefreshAll();
                App.SaveDebounced();
            }
            return true;
        }

        /// <summary>文件夹：只建快捷方式，原文件夹原地不动。</summary>
        private bool AddFolder(string name, string dir, bool refresh)
        {
            string lnk = DockStore.LinkFolder(Cfg.Id, dir);

            if (lnk == null)
            {
                // 建不出 .lnk（COM 被组策略挡了之类）就退回「直接引用这个文件夹」。
                // 效果一样能点开，只是仓库里没有它自己的副本，解散时也没东西可删。
                Cfg.Items.Add(new DockItemConfig(name, dir));
                Diag.Log("folder link unavailable, fallback to reference: " + dir);
            }
            else
            {
                Cfg.Items.Add(new DockItemConfig(name, lnk)
                {
                    Link = true,
                    Target = dir,
                    // Origin 故意留空：这个文件夹从来没被搬动过，
                    // 记一个「原处」会让解散逻辑把它当成待归还的文件。
                    Origin = null
                });
                ShowFolderToast();
            }

            if (refresh)
            {
                RefreshAll();
                App.SaveDebounced();
            }
            return true;
        }

        // ---------------- 轻提示 ----------------

        /// <summary>
        /// 胶囊 / 提示条本身吃掉的宽度：左右各留 6 给面板圆角，再加 Border 的左右内边距 11。
        /// 算文字可用宽必须把它扣掉，否则 MaxWidth 看着够、实际还是换行。
        /// </summary>
        private const double PillChrome = 34;

        private DispatcherTimer _toastTimer;

        /// <summary>
        /// 面板底部一句话，5 秒后自己淡出。
        /// 不用 MessageBox：拖一个文件夹就弹窗确认，连着拖三个就要点三次「确定」，
        /// 比不说还烦。这里只报告结果，不要求操作。
        /// </summary>
        private void ShowToast(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            ToastText.Text = text;
            Toast.MaxWidth = Math.Max(110, ActualWidth - 12);
            Toast.Visibility = Visibility.Visible;
            Toast.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));

            if (_toastTimer == null)
            {
                // 5 秒：这句话是「文件夹没被搬走」的交代，短了根本读不完
                _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _toastTimer.Tick += (s, e) =>
                {
                    _toastTimer.Stop();
                    var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240));
                    fade.Completed += (s2, e2) => Toast.Visibility = Visibility.Collapsed;
                    Toast.BeginAnimation(OpacityProperty, fade);
                };
            }

            _toastTimer.Stop();
            _toastTimer.Start();
        }

        /// <summary>
        /// 收进文件夹之后那句交代。必须把「不会移动文件位置」说全 ——
        /// 这是用户把文件夹拖进来时唯一担心的事。窄面板放不下一行就在标点处断成两行，
        /// 交给 WPF 自动折行会断在「快捷方|式」这种地方。
        /// </summary>
        private void ShowFolderToast()
        {
            string text = (ActualWidth - PillChrome) >= 290
                ? "只会创建文件夹的快捷方式，不会移动文件位置"
                : "只会创建文件夹的快捷方式\n不会移动文件位置";

            ShowToast(text);
        }

        // ---------------- 菜单 ----------------
        //
        // 分工只有一条，避免两套入口各改一半：
        //   · 右键菜单 = **动作**（收东西、改名、新建、解散、挪屏、开设置、退出）
        //   · 设置窗   = **参数**（每行数量、图标大小、底色、不透明度、圆角、锁定、名称）
        // 外观参数曾经在右键菜单里也有一份（图标大小 / 每行数量 / 不透明度 / 底色 /
        // 圆角 / 恢复默认 / 锁定 / 显示名称 八项子菜单），和设置窗完全重复：
        // 两处各改一半的代码，任何一处漏改就是两个入口行为不一致。
        // 现在参数只在设置窗改；要快调大小仍然有 Ctrl+滚轮、Ctrl 之外 Shift+滚轮调透明度。
        // 唯一的例外是「每行数量」：见下面 BuildDockMenu 里的注释，它太常临时改，值得占一行菜单。

        private static MenuItem Mi(string header, Action click, bool isChecked = false, bool checkable = false)
        {
            var mi = new MenuItem { Header = header };
            if (checkable)
            {
                mi.IsCheckable = true;
                mi.IsChecked = isChecked;
            }
            if (click != null) mi.Click += (s, e) => click();
            return mi;
        }

        private ContextMenu BuildDockMenu()
        {
            MemTrim.Touch();
            App.NoteTouched(Cfg);

            var cm = new ContextMenu();

            var title = new MenuItem
            {
                Header = string.IsNullOrWhiteSpace(Cfg.Name) ? "收纳区" : Cfg.Name,
                IsEnabled = false,
                FontWeight = FontWeights.Bold
            };
            cm.Items.Add(title);
            cm.Items.Add(new Separator());

            cm.Items.Add(Mi("添加程序或快捷方式…", AddFilesByDialog));

            if (Native.AllWorkAreas().Length > 1)
                cm.Items.Add(Mi("移到下一个显示器", MoveToNextMonitor));

            // 锁定是个「动作」，不是外观参数：摆在右键里最顺手（先把位置钉死，
            // 再放心拖图标）。菜单文字直接写成「下一步能做的事」——锁着就显示解锁。
            cm.Items.Add(Mi(Cfg.Locked ? "解锁此收纳区位置" : "锁定此收纳区位置", () =>
            {
                Cfg.Locked = !Cfg.Locked;
                RefreshCursor();
                App.SaveDebounced();
            }));

            // 「每行数量」是唯一放回右键的外观参数：想临时竖着排一列（每行 1 个）、
            // 或者塞进窄边条时改成 2 个，开设置窗再找滑块太重。
            // 其余参数仍然只在设置窗改 —— 两个入口各改一半，漏改一处就是两套行为。
            var cols = new MenuItem { Header = "每行数量" };
            for (int n = 1; n <= 18; n++)
            {
                int v = n;
                var mi = new MenuItem { Header = n + " 个", IsCheckable = true, IsChecked = Columns == n };
                mi.Click += (s, e) =>
                {
                    Cfg.Columns = v;
                    FlushRefresh();
                    App.SaveDebounced();
                };
                cols.Items.Add(mi);
            }
            cm.Items.Add(cols);

            cm.Items.Add(new Separator());
            cm.Items.Add(Mi("重命名此收纳区…", () =>
            {
                string name = PromptWindow.Ask(this, "重命名收纳区", "名称", Cfg.Name);
                if (name != null)
                {
                    Cfg.Name = name;
                    SetName(name);
                    App.SaveDebounced();
                }
            }));
            cm.Items.Add(Mi("新建收纳区", () => App.CreateDock(Cfg)));
            cm.Items.Add(Mi("解散此收纳区…", () => App.DisbandDock(this, true)));

            cm.Items.Add(new Separator());
            cm.Items.Add(Mi("全部设置…", () => App.ShowSettings()));
            cm.Items.Add(Mi("退出 ZhuoNa 桌纳", () => App.Quit()));

            return cm;
        }

        private ContextMenu BuildItemMenu(DockItemConfig item)
        {
            bool stored = DockStore.IsInStore(item.Path);

            var cm = new ContextMenu();
            cm.Items.Add(Mi("打开", () => Launch(item)));

            // 「所在位置」永远指用户脑子里那个位置 —— 文件夹项就带他去看原文件夹，
            // 而不是我们仓库里那个 .lnk 躺着的目录（那个目录对他没意义）。
            cm.Items.Add(Mi("打开所在位置", () => RevealInExplorer(
                item.Link && !string.IsNullOrEmpty(item.Target) ? item.Target : item.Path)));

            cm.Items.Add(new Separator());
            cm.Items.Add(Mi("重命名…", () =>
            {
                string name = PromptWindow.Ask(this, "重命名图标", "名称", item.Name);
                if (name != null)
                {
                    item.Name = name;
                    RefreshAll();
                    App.SaveDebounced();
                }
            }));

            // 「还回桌面」和整区解散是同一个问题：落到原来的子文件夹，还是摊到桌面根目录。
            // 单项操作就别再弹窗问一遍了 —— 菜单里直接摆成两个选项，点哪个走哪条。
            // 公共桌面（%PUBLIC%\Desktop）也算「桌面根目录」：桌面上那些安装程序装的图标
            // 本来就在那儿，把它当子文件夹会平白多出一个没意义的选择。
            if (item.Link)
            {
                // 文件夹项：原文件夹一直在原地，仓库里只有一枚我们造的 .lnk。
                // 移出 = 把这枚 .lnk 放到桌面上，不删 —— 用户用惯了这一格，
                // 程序替他删掉，他下次就找不着了。
                cm.Items.Add(Mi("放回桌面（文件夹本身还在原处）",
                    () => RemoveItem(item, RestoreMode.Desktop)));
            }
            else if (stored)
            {
                bool hasOrigin = !string.IsNullOrWhiteSpace(item.Origin) && Directory.Exists(item.Origin);
                bool originIsDesk = DockStore.IsDesktopRoot(item.Origin);

                if (hasOrigin && !originIsDesk)
                {
                    cm.Items.Add(Mi("放回原处（" + OriginLabel(item.Origin) + "）",
                        () => RemoveItem(item, RestoreMode.Origin)));
                    cm.Items.Add(Mi("放到桌面（从收纳区移出）",
                        () => RemoveItem(item, RestoreMode.Desktop)));
                }
                else
                {
                    cm.Items.Add(Mi("放回桌面（从收纳区移出）",
                        () => RemoveItem(item, RestoreMode.Origin)));
                }
            }
            else
            {
                cm.Items.Add(Mi("从这里移出（文件留在原处）",
                    () => RemoveItem(item, RestoreMode.Ask)));
            }

            cm.Items.Add(new Separator());
            cm.Items.Add(Mi("添加程序或快捷方式…", AddFilesByDialog));
            return cm;
        }

        /// <summary>把原文件夹写成一句人能读的话：桌面下的显示「桌面\工具」，其它只报个名字。</summary>
        private static string OriginLabel(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return "原文件夹";

            string desk = DockStore.DesktopDir();
            if (desk != null && origin.StartsWith(desk.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                return "桌面\\" + origin.Substring(desk.TrimEnd('\\').Length).TrimStart('\\');

            try
            {
                string name = Path.GetFileName(origin.TrimEnd('\\'));
                return string.IsNullOrWhiteSpace(name) ? "原文件夹" : name;
            }
            catch { return "原文件夹"; }
        }

        /// <summary>
        /// 移出一个图标。**任何情况下都不删文件** —— 包括我们给文件夹造的那个 .lnk。
        ///   · 文件在仓库里（原件或文件夹快捷方式）：先搬回桌面，再摘掉这一格；
        ///     只摘格子不还文件的话，它就永远躺在我们自己的目录里，用户既看不见也找不回来；
        ///   · 文件不在仓库里（程序 exe、桌面外的引用）：本来就没搬过，直接摘格子。
        /// 搬不回去就什么都不动，并告诉用户为什么。
        /// </summary>
        private void RemoveItem(DockItemConfig item, RestoreMode mode)
        {
            if (DockStore.IsInStore(item.Path))
            {
                // 文件夹快捷方式没有「原处」—— 那个 .lnk 是我们现造的，一律落桌面根目录。
                string origin = item.Link ? null : item.Origin;
                var landing = item.Link ? RestoreMode.Desktop : mode;

                if (DockStore.RestoreToDesktop(item.Path, origin, landing) == null)
                {
                    MessageBox.Show("没能把它放回桌面（文件可能正被别的程序占用）。\n关掉占用它的程序再试一次。",
                        "ZhuoNa 桌纳", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            Cfg.Items.Remove(item);

            // 东西都搬走了就把空目录收掉，别留下一堆空文件夹
            if (!Cfg.Items.Any(i => DockStore.IsInStore(i.Path)))
                DockStore.DropDir(Cfg.Id);

            FlushRefresh();
            App.SaveDebounced();
        }

        private void AddFilesByDialog()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要放进收纳区的程序或快捷方式",
                Multiselect = true,
                Filter = "程序与快捷方式|*.exe;*.lnk;*.url;*.bat;*.cmd;*.msc|所有文件|*.*"
            };
            if (dlg.ShowDialog(this) == true)
            {
                foreach (var f in dlg.FileNames) AddFile(f, false);
                RefreshAll();
                App.SaveDebounced();
            }
        }

        // ---------------- 打开 ----------------

        private void Launch(DockItemConfig item)
        {
            try
            {
                if (!File.Exists(item.Path) && !Directory.Exists(item.Path)) return;

                var psi = new ProcessStartInfo(item.Path) { UseShellExecute = true };
                string dir = Path.GetDirectoryName(item.Path);
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("打开失败：" + ex.Message, "ZhuoNa 桌纳", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RevealInExplorer(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            }
            catch { }
        }
    }
}
