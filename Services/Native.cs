using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskDock.Services
{
    internal static class Native
    {
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const int GWLP_HWNDPARENT = -8;
        public const int GW_OWNER = 4;
        public const int GW_HWNDNEXT = 2;
        public const int GW_HWNDPREV = 3;

        public const int WS_CHILD = 0x40000000;
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_VISIBLE = 0x10000000;

        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_LAYERED = 0x00080000;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const uint SWP_HIDEWINDOW = 0x0080;

        public const uint GA_ROOT = 2;

        public const int SW_SHOWNOACTIVATE = 4;

        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);

        /// <summary>DWM 把窗口「cloak」掉：所有窗口 API 都说它可见，但屏幕上就是不画。</summary>
        public const int DWMWA_CLOAKED = 14;

        /// <summary>
        /// 窗口是不是被 DWM 暂时遮起来了（切虚拟桌面、某些 shell 过渡动画会这样）。
        /// 这种状态下 IsWindowVisible 返回 true、位置尺寸也都正常，唯独画面不出现 ——
        /// 光看窗口状态永远发现不了，必须问 DWM。
        /// </summary>
        public static bool IsCloaked(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            try
            {
                return DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int v, 4) == 0 && v != 0;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        /// <summary>这个窗口是不是本进程自己的（判断「夹在中间的是不是自家面板」用）。</summary>
        public static bool IsOwnProcessWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hWnd, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

        /// <summary>
        /// 通知 Shell 某类图标失效，让它重读。
        ///
        /// 用在「桌面快捷方式刚建好 / 刚补上图标」之后：资源管理器有图标缓存，
        /// 不喊一声的话，桌面上那张白纸要等下次登录或者手动 F5 才会变成新图标。
        /// </summary>
        public static void NotifyIconRefresh()
        {
            const int SHCNE_ASSOCCHANGED = 0x08000000;
            const uint SHCNF_IDLIST = 0x0000;

            try { SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero); }
            catch { }
        }

        /// <summary>
        /// 只让资源管理器丢掉「某一个文件」的图标缓存。
        ///
        /// SHCNE_ASSOCCHANGED 是全局广播，资源管理器收到后往往只刷新类型关联，
        /// 不会重新去 exe 里抽那张图 —— 结果就是 exe 换了图标、桌面上还是旧脸。
        /// SHCNE_UPDATEITEM 指名道姓，才会按路径重新取一次。
        /// </summary>
        public static void NotifyItem(string path)
        {
            const int SHCNE_UPDATEITEM = 0x00002000;
            const uint SHCNF_PATHW = 0x0005;

            if (string.IsNullOrWhiteSpace(path)) return;
            try { SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, path, null); }
            catch { }
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, string item2);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFO info);

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

        public delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr lprc, IntPtr data);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        // ---------- structs ----------

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X, Y;
            public POINT(int x, int y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        public static RECT GetPrimaryWorkArea()
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            IntPtr mon = MonitorFromPoint(new POINT(0, 0), 1 /*MONITOR_DEFAULTTOPRIMARY*/);
            if (GetMonitorInfo(mon, ref mi)) return mi.rcWork;

            return new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }

        // ---------------- 多显示器 ----------------
        //
        // 桌面是跨显示器的一整块虚拟屏幕，所以「位置」一律用屏幕物理像素存，
        // 不存「第几块屏」。屏的数量、分辨率、主副关系随时会变（拔掉外接、
        // 投影、改缩放），存索引的话一改就全错位；存坐标 + 每次按最近的屏
        // 重新夹一次，怎么变都能落回某块屏里。

        public const uint MONITOR_DEFAULTTONEAREST = 2;

        public static RECT WorkAreaOfMonitor(IntPtr mon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi)) return mi.rcWork;
            return GetPrimaryWorkArea();
        }

        /// <summary>离这个矩形最近（重叠面积最大）的那块屏的工作区。</summary>
        public static RECT WorkAreaNear(double x, double y, double w, double h)
        {
            var r = new RECT
            {
                Left = (int)Math.Round(x),
                Top = (int)Math.Round(y),
                Right = (int)Math.Round(x + w),
                Bottom = (int)Math.Round(y + h)
            };
            return WorkAreaOfMonitor(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST));
        }

        /// <summary>
        /// 所有屏的工作区，按「先左后上」排序 —— 遍历显示器时顺序稳定。
        ///
        /// 缓存起来：拖动时每一帧都要判断“还在不在屏上”，而 EnumDisplayMonitors
        /// 是一次系统调用。显示器变化时由 DockWindow 收到 WM_DISPLAYCHANGE 再失效。
        /// </summary>
        private static RECT[] _areas;

        public static RECT[] AllWorkAreas()
        {
            if (_areas != null) return _areas;

            var list = new System.Collections.Generic.List<RECT>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, hdc, lprc, data) =>
            {
                list.Add(WorkAreaOfMonitor(mon));
                return true;
            }, IntPtr.Zero);

            if (list.Count == 0) list.Add(GetPrimaryWorkArea());
            list.Sort((a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Top.CompareTo(b.Top));
            _areas = list.ToArray();
            return _areas;
        }

        public static void InvalidateMonitors() => _areas = null;

        /// <summary>光标所在那块屏的工作区（新建收纳区用）。</summary>
        public static RECT WorkAreaAtCursor() => WorkAreaOfMonitor(
            MonitorFromPoint(CursorPosition(), MONITOR_DEFAULTTONEAREST));

        /// <summary>
        /// 这个矩形有多大比例落在「某块屏的工作区」里（0~1，按面积算）。
        ///
        /// 拖动时不能硬把窗口夹进单块屏 —— 那样一碰到两块屏的交界就会被弹回来，
        /// 根本拖不过去。所以先用它算“还看得见多少”，只有快看不见了才去夹。
        /// </summary>
        public static double VisibleRatio(double x, double y, double w, double h)
        {
            if (w <= 0 || h <= 0) return 1;

            double covered = 0;
            foreach (var wa in AllWorkAreas())
            {
                double ix = Math.Min(x + w, wa.Right) - Math.Max(x, wa.Left);
                double iy = Math.Min(y + h, wa.Bottom) - Math.Max(y, wa.Top);
                if (ix > 0 && iy > 0) covered += ix * iy;
            }

            double r = covered / (w * h);
            return r > 1 ? 1 : r;
        }

        /// <summary>
        /// 把窗口位置夹进「离它最近的那块屏」，不是主屏。
        /// 窗口比工作区还大时贴左上角，宁可溢出右边也不往负坐标顶。
        /// </summary>
        public static void ClampToMonitor(ref double x, ref double y, double w, double h)
        {
            var wa = WorkAreaNear(x, y, w, h);

            double maxX = wa.Right - w;
            x = maxX <= wa.Left ? wa.Left : Math.Max(wa.Left, Math.Min(x, maxX));

            double maxY = wa.Bottom - h;
            y = maxY <= wa.Top ? wa.Top : Math.Max(wa.Top, Math.Min(y, maxY));
        }

        public static POINT CursorPosition()
        {
            GetCursorPos(out POINT p);
            return p;
        }

        public static string ClassNameOf(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>
        /// 任意窗口所属的顶层窗口。子窗口会一路找到根 —— 桌面上那层 WorkerW
        /// 在某些系统上是 Progman 的子窗口，而 SetWindowPos 只认顶层窗口当参照物，
        /// 拿子窗口当 hwndInsertAfter 会被直接忽略，窗口就留在 z 序最顶上不动了。
        /// </summary>
        public static IntPtr TopLevelOf(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(hWnd, GA_ROOT);
            return root != IntPtr.Zero ? root : hWnd;
        }

        public static bool IsTopLevel(IntPtr hWnd) =>
            hWnd != IntPtr.Zero && GetAncestor(hWnd, GA_ROOT) == hWnd;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        /// <summary>
        /// 系统 DPI 缩放（1.0 / 1.25 / 1.5 …）。新建收纳区要按工作区的物理像素居中，
        /// 而格子尺寸是 DIP，中间必须过这一道换算。
        /// 取不到就按 1.0 算 —— 顶多居中偏一点，不会崩。
        /// </summary>
        public static double SystemDpiScale()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                return dpi >= 48 ? dpi / 96.0 : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }
    }
}
