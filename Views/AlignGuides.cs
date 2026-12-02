using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 拖动收纳区时的对齐参考线。
    ///
    /// 桌面上有几个收纳区之后，「差不多对齐」是看不出来的：差 3px 的两个面板
    /// 并排摆着，看着就是歪的，而且每次拖都歪一点。这里在拖动时把当前这块的
    /// 左/中/右、上/中/下和其他收纳区、以及屏幕工作区的同名线比对一遍，
    /// 8px 以内就吸过去，并画一条线说明「跟谁对齐了」。
    ///
    /// 为什么用独立的小窗口画线：收纳区是挂在桌面上的窗口，客户区只有自己那么大，
    /// 线要横跨整块屏幕，只能在它外面另开窗口。每个方向常驻一个 1px 的透明窗口，
    /// 拖动时只改位置 —— 拖动过程中新建窗口会有明显的一顿。
    /// </summary>
    internal static class AlignGuides
    {
        /// <summary>差这么多（物理像素）以内就吸附。太小吸不住，太大像被粘住。</summary>
        private const double Threshold = 8;

        /// <summary>
        /// 格线吸附比边框吸附紧一点：边框对齐是「看着齐」，格线对齐是「图标列共线」，
        /// 后者更需要精确落位，阈值松了会在两格之间来回跳。
        /// </summary>
        private const double GridThreshold = 6;

        private static GuideLine _v;
        private static GuideLine _h;

        // 每帧都会算一遍，列表复用，不在拖动里分配
        private static readonly List<double> _xs = new List<double>(24);
        private static readonly List<double> _ys = new List<double>(24);

        /// <summary>其他面板的格线（物理像素）。只有格宽相同的面板才互相贡献。</summary>
        private static readonly List<double> _grid = new List<double>(96);

        /// <summary>提前把两个线窗口建好（收纳区第一次显示时调）。</summary>
        public static void Prewarm()
        {
            Ensure();
        }

        /// <summary>
        /// 按参考线修正这一帧的位置，并把线摆出来。没有可对齐的就只把线收起来。
        /// 位置一律是屏幕物理像素，和 Cfg.X/Y 同一套坐标。
        /// </summary>
        public static void Apply(DockWindow self, ref double x, ref double y)
        {
            if (self == null) return;

            // 参考线是锦上添花：这里出任何问题都不该让拖动变卡或者卡死。
            try { ApplyCore(self, ref x, ref y); }
            catch { Hide(); }
        }

        private static void ApplyCore(DockWindow self, ref double x, ref double y)
        {

            self.ScreenRect(out _, out _, out double w, out double h);

            _xs.Clear();
            _ys.Clear();
            _grid.Clear();

            double myStep = self.GridStepPhysical;

            foreach (var other in App.OpenDocks)
            {
                if (other == null || ReferenceEquals(other, self)) continue;

                other.ScreenRect(out double ox, out double oy, out double ow, out double oh);
                _xs.Add(ox); _xs.Add(ox + ow / 2); _xs.Add(ox + ow);
                _ys.Add(oy); _ys.Add(oy + oh / 2); _ys.Add(oy + oh);

                // 格线：只有和自己格宽一致（图标大小相同）的面板才谈得上「图标列共线」。
                // 两块面板格宽不同时硬吸，只会让它们错开半格，比不吸更难看。
                double step = other.GridStepPhysical;
                if (step <= 8 || Math.Abs(step - myStep) >= 1.0) continue;

                // 从左边再往左留两格、往右铺到它自己的列数再多两格：
                // 拖动时面板通常贴在它左右两侧，这个范围够覆盖了。
                for (int n = -2; n <= other.GridColumns + 2; n++)
                    _grid.Add(ox + n * step);
            }

            // 屏幕边缘也算参考线：贴边、居中是最常要的两种摆法
            var wa = Native.WorkAreaNear(x, y, w, h);
            _xs.Add(wa.Left); _xs.Add((wa.Left + wa.Right) / 2.0); _xs.Add(wa.Right);
            _ys.Add(wa.Top); _ys.Add((wa.Top + wa.Bottom) / 2.0); _ys.Add(wa.Bottom);

            bool hitX = Nearest(_xs, x, x + w / 2, x + w, out double dx, out double lineX);
            bool hitY = Nearest(_ys, y, y + h / 2, y + h, out double dy, out double lineY);

            // 格线只比左边：面板左沿落在别人的某条格线上，两边的图标列自然共线。
            // 中线和右边不参与 —— 让它们也吸格线，会出现「看着对齐了，图标却差半格」。
            double gdx = 0, gline = 0;
            bool hitGrid = false;
            foreach (double g in _grid)
            {
                double d = g - x;
                if (Math.Abs(d) > GridThreshold) continue;
                if (hitGrid && Math.Abs(d) >= Math.Abs(gdx)) continue;
                gdx = d;
                gline = g;
                hitGrid = true;
            }

            // 边框和格线都命中时取更近的那个：贴屏幕边、贴别的面板边仍然照旧可用。
            if (hitGrid && (!hitX || Math.Abs(gdx) < Math.Abs(dx)))
            {
                dx = gdx;
                lineX = gline;
                hitX = true;
            }

            if (hitX) x += dx;
            if (hitY) y += dy;

            if (hitX || hitY) Ensure();

            if (hitX) _v.Place(lineX, wa.Top, 1, wa.Height);
            else _v?.HideLine();

            if (hitY) _h.Place(wa.Left, lineY, wa.Width, 1);
            else _h?.HideLine();
        }

        public static void Hide()
        {
            _v?.HideLine();
            _h?.HideLine();
        }

        /// <summary>
        /// 在三条边里找出离参考线最近的一条；超出阈值返回 false。
        /// <paramref name="delta"/> 是「要移动多少才对齐」，<paramref name="line"/> 是那条线的坐标。
        /// </summary>
        private static bool Nearest(List<double> targets,
                                    double e1, double e2, double e3,
                                    out double delta, out double line)
        {
            delta = 0;
            line = 0;

            double best = Threshold + 1;
            for (int i = 0; i < targets.Count; i++)
            {
                double t = targets[i];

                for (int k = 0; k < 3; k++)
                {
                    double e = k == 0 ? e1 : k == 1 ? e2 : e3;
                    double d = t - e;

                    if (Math.Abs(d) >= Math.Abs(best)) continue;

                    best = d;
                    line = t;
                }
            }

            if (Math.Abs(best) > Threshold) return false;

            delta = best;
            return true;
        }

        private static void Ensure()
        {
            if (_v != null) return;

            _v = new GuideLine(DashBrush(vertical: true));
            _h = new GuideLine(DashBrush(vertical: false));

            _v.HideLine();
            _h.HideLine();
        }

        /// <summary>
        /// 白色虚线的笔刷。线窗只有 1px 宽/高，虚线靠平铺的图案画：
        /// 竖线按「1 宽 × 周期高」铺一格，横线按「周期宽 × 1 高」铺一格。
        /// </summary>
        private static Brush DashBrush(bool vertical)
        {
            const double On = 5;        // 实线段
            const double Period = 9;    // 一个周期（剩下的是空隙）

            Rect tile = vertical ? new Rect(0, 0, 1, Period) : new Rect(0, 0, Period, 1);
            Rect dash = vertical ? new Rect(0, 0, 1, On) : new Rect(0, 0, On, 1);

            var drawing = new DrawingGroup();
            drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(dash)));

            var brush = new DrawingBrush(drawing)
            {
                Viewbox = tile,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewport = tile,
                ViewportUnits = BrushMappingMode.Absolute,
                TileMode = TileMode.Tile,
                Stretch = Stretch.Fill,
                Opacity = 0.95,
            };
            brush.Freeze();
            return brush;
        }

        /// <summary>一条 1px 的线，靠 SetWindowPos 直接按物理像素摆放。</summary>
        private sealed class GuideLine : Window
        {
            private const int GWL_EXSTYLE = -20;
            private const long WS_EX_TRANSPARENT = 0x00000020;
            private const long WS_EX_TOOLWINDOW = 0x00000080;
            private const long WS_EX_NOACTIVATE = 0x08000000;

            private const uint SWP_NOSIZE = 0x0001;
            private const uint SWP_NOZORDER = 0x0004;
            private const uint SWP_NOACTIVATE = 0x0010;
            private const uint SWP_SHOWWINDOW = 0x0040;
            private const uint SWP_HIDEWINDOW = 0x0080;

            private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

            public GuideLine(Brush ink)
            {
                WindowStyle = WindowStyle.None;
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                ShowInTaskbar = false;
                ShowActivated = false;
                ResizeMode = ResizeMode.NoResize;
                Topmost = true;
                Focusable = false;
                IsHitTestVisible = false;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = -20000;
                Top = -20000;
                Width = 1;
                Height = 1;
                Content = new Rectangle
                {
                    Fill = ink,
                    IsHitTestVisible = false
                };

                // 建出句柄；建完立刻挪出去藏起来，等第一帧对齐时再摆。
                // 这里不能 Hide() —— 那会让 WPF 认为窗口不可见，
                // 之后 SetWindowPos(SWP_SHOWWINDOW) 摆出来的可能是一张空壳。
                Show();
            }

            /// <summary>
            /// 变成「点不着、抢不了焦点、不进 Alt+Tab」的层。
            /// 不这么做的话，线本身会接住拖动时的那一下点击，还会从桌面上抢走激活。
            /// </summary>
            protected override void OnSourceInitialized(EventArgs e)
            {
                base.OnSourceInitialized(e);

                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                long ex = Native.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                Native.SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                    new IntPtr(ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
            }

            private IntPtr Hwnd => new WindowInteropHelper(this).Handle;

            public void Place(double x, double y, double w, double h)
            {
                if (Hwnd == IntPtr.Zero) return;

                Native.SetWindowPos(Hwnd, HWND_TOPMOST,
                    (int)Math.Round(x), (int)Math.Round(y),
                    Math.Max(1, (int)Math.Round(w)), Math.Max(1, (int)Math.Round(h)),
                    SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }

            public void HideLine()
            {
                if (Hwnd == IntPtr.Zero) return;

                Native.SetWindowPos(Hwnd, IntPtr.Zero,
                    0, 0, 1, 1,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
            }
        }
    }
}
