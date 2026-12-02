using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace DeskDock.Services
{
    internal enum DesktopAttachMode
    {
        /// <summary>把桌面窗口设为收纳区的 owner（默认，大多数系统可用）。</summary>
        Owned,
        /// <summary>把收纳区变成桌面窗口的子窗口（owner 挂不上时的兜底）。</summary>
        Child,
        /// <summary>不挂桌面，普通置顶窗口（仅调试用）。</summary>
        None
    }

    /// <summary>
    /// 让收纳区“住在桌面上”。两条硬性要求：
    ///   1) 有别的程序窗口在前时，收纳区被完全遮住 —— 看不见、点不到；
    ///   2) Win+D 回到桌面时收纳区不会被隐藏 / 不会跑到别的程序前面。
    ///
    /// 默认用 Owned（owner = Progman）：窗口仍是正常顶层窗口，DWM 正常合成、
    /// 硬件加速、可点击；而 z-order 永远贴着桌面，Win+D 把桌面提到最前时它会一起露出来。
    ///
    /// 这一层是三处系统行为的合流，最容易在「换一台电脑」时出问题，所以每一条都
    /// 有验证和兜底，见 Attach / EnsureZOrder / FixIfFloating 的注释。
    /// </summary>
    internal static class DesktopHost
    {
        private static IntPtr _host = IntPtr.Zero;

        /// <summary>重入闸门：同一时刻只允许一条「提到桌面层之上」的重排在路上。</summary>
        private static int _raising;

        /// <summary>
        /// 正在执行本程序自己发起的 SetWindowPos。放在 UI 线程上计数即可 ——
        /// SetWindowPos 对同线程窗口是同步的，CHANGING 一定在计数非零期间到达。
        /// 大于 0 表示「这次排序是我要的」，0 表示外部（系统 / WPF / 别的程序）在动它。
        /// </summary>
        private static int _selfAdjust;

        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        public static DesktopAttachMode Mode { get; set; } = ResolveMode();

        private static DesktopAttachMode ResolveMode()
        {
            string m = (Environment.GetEnvironmentVariable("ZHUONA_MODE")
                ?? Environment.GetEnvironmentVariable("PANEDESK_MODE")
                ?? Environment.GetEnvironmentVariable("DESKDOCK_MODE") ?? "").ToLowerInvariant();
            if (m == "none") return DesktopAttachMode.None;
            if (m == "child") return DesktopAttachMode.Child;
            return DesktopAttachMode.Owned;
        }

        public static IntPtr Host
        {
            get
            {
                // 缓存的那个窗口可能被资源管理器重启销毁，也可能「当初拿到的是个子窗口」
                // —— 后者会让 SetWindowPos 的参照物失效（见 Native.TopLevelOf），必须重新找。
                if (_host != IntPtr.Zero && Native.IsWindow(_host) && Native.IsTopLevel(_host)) return _host;
                _host = Locate();
                return _host;
            }
        }

        /// <summary>桌面宿主客户区左上角在屏幕坐标中的位置。</summary>
        public static void GetOrigin(out int x, out int y)
        {
            var h = Host;
            if (h != IntPtr.Zero && Native.GetWindowRect(h, out Native.RECT r))
            {
                x = Mode == DesktopAttachMode.Child ? r.Left : 0;
                y = Mode == DesktopAttachMode.Child ? r.Top : 0;
                return;
            }
            x = 0;
            y = 0;
        }

        /// <summary>
        /// 同上，但按「这一个窗口」的实际形态判断。
        ///
        /// owner 挂不上会退成子窗口（见 Attach），而子窗口的坐标是相对父窗口的 ——
        /// 全局 Mode 还写着 Owned，照它算就会把面板挪到屏幕外的位置去。
        /// 所以定位一律走这个重载，别用全局 Mode 猜。
        /// </summary>
        public static void GetOrigin(IntPtr hWnd, out int x, out int y)
        {
            var host = Host;
            if (IsChildOfHost(hWnd) && Native.GetWindowRect(host, out Native.RECT r))
            {
                x = r.Left;
                y = r.Top;
                return;
            }
            x = 0;
            y = 0;
        }

        /// <summary>
        /// 找桌面窗口。返回值**一定是顶层窗口**：
        /// 有的系统上桌面图标那层 SHELLDLL_DefView 挂在 WorkerW 里，而 WorkerW 又是
        /// Progman 的子窗口 —— 拿它当 owner 还能挂上，但拿它当 SetWindowPos 的参照物
        /// 会被系统直接忽略，收纳区就留在 z 序最顶上不动，也就是「跑到其他软件前面」。
        /// </summary>
        // ---------------- 桌面层「顶边」 ----------------

        private static IntPtr _layerTop = IntPtr.Zero;
        private static long _layerTopAt;

        /// <summary>
        /// 桌面那一层（Progman / 图标层 SHELLDLL_DefView / 壁纸和各种 WorkerW）里
        /// **z 序最高**的那一扇窗口。
        ///
        /// 收纳区必须插到它上面，而不是插到 Progman 上面 —— 这两者不是一回事：
        ///   · 有的系统上图标层挂在 Progman 里，Progman 就是桌面层最顶；
        ///   · 有的系统上 Progman 是空的，图标层挂在某个 WorkerW 里，而 WorkerW 是
        ///     Progman 的**兄弟窗口、排在 Progman 之上**。这时把面板插到 Progman 上面，
        ///     它就被壁纸/图标层盖住了。
        ///
        /// 后一种情况下窗口可见、位置正确、owner 也对（owner 是 Progman），所以
        /// 可见性检查、最小化检查、owner 检查全都认为「一切正常」—— 唯独屏幕上没有。
        /// 这就是「Win+D 之后有几个收纳区不见了」「换台电脑就跑到别的软件前面」的共同根源：
        /// 参照物选错了，z 序本身没算错。
        /// </summary>
        public static IntPtr DesktopLayerTop()
        {
            // 排查开关：把它设成 "host" 就退回旧行为（以 Progman 为参照物），
            // 用来复现「Win+D 之后有几个收纳区不见了」。正常运行时不要设。
            if (Environment.GetEnvironmentVariable("ZHUONA_LAYERTOP") == "host"
                || Environment.GetEnvironmentVariable("PANEDESK_LAYERTOP") == "host"
                || Environment.GetEnvironmentVariable("DESKDOCK_LAYERTOP") == "host") return Host;

            long now = Environment.TickCount64;
            if (_layerTop != IntPtr.Zero && now - _layerTopAt < 250 && Native.IsWindow(_layerTop))
                return _layerTop;

            IntPtr best = IntPtr.Zero;
            for (IntPtr w = Native.GetTopWindow(IntPtr.Zero), n = 0;
                 w != IntPtr.Zero && n++ < 1024;
                 w = Native.GetWindow(w, Native.GW_HWNDNEXT))
            {
                if (!IsDesktopSurface(w)) continue;

                // 只认**可见的**桌面层窗口。不可见的那几扇 WorkerW 不遮挡任何东西，
                // 却常常排在 z 序很前面 —— 拿它们当参照会把整个收纳区一起往前带，
                // 反而容易压到别的程序上面（就是「跑到其他软件前面」那一条）。
                if (!Native.IsWindowVisible(w)) continue;

                best = w;          // 从最前面往后走，第一个可见的就是可见范围里最高的
                break;
            }

            if (best == IntPtr.Zero) best = Host;
            _layerTop = best;
            _layerTopAt = now;
            return best;
        }

        /// <summary>让「桌面层顶边」的缓存立即作废（层级变了之后调）。</summary>
        public static void InvalidateLayerTop()
        {
            _layerTop = IntPtr.Zero;
            _layerTopAt = 0;
        }

        /// <summary>
        /// SetWindowPos 的 hwndInsertAfter 值：把窗口放到「桌面层顶边」的**正上方**。
        ///
        /// 这个 API 的参数名容易看反：hwndInsertAfter 是「排在新窗口前面（z 序更高）
        /// 的那一扇」，传 layerTop 进去，新窗口就落在 layerTop **下面**，不是上面。
        ///
        /// 以前一直传 layerTop，平时之所以看着没问题，是因为窗口的 owner 就是 Progman，
        /// 而系统强制 owned 窗口不能低于 owner —— 这层「顺手一拉」把错误抵消了。
        /// 一旦图标层换到独立的 WorkerW 里（Win+D、壁纸切换、换一台电脑），
        /// layerTop 就不是 owner 了，面板真的被插到图标层下面，于是又出现
        /// 「Win+D 之后有几个收纳区不见了」。
        ///
        /// 正确锚点是 layerTop 上方紧邻的那一扇；它已经是 z 序最前时返回 0（=HWND_TOP）。
        /// 不跳过自家面板：插在自家面板之后仍在桌面层之上，还能保持收纳区之间的相对顺序，
        /// 否则每次纠正都会把当前这块顶到其他收纳区上面，几张面板轮流冒头。
        /// </summary>
        public static IntPtr DesktopLayerAnchor()
        {
            IntPtr top = DesktopLayerTop();
            if (top == IntPtr.Zero) return IntPtr.Zero;
            return Native.GetWindow(top, Native.GW_HWNDPREV);
        }

        /// <summary>这扇窗口是不是「桌面画面本身」（壁纸 / 图标层）。</summary>
        private static bool IsDesktopSurface(IntPtr w)
        {
            switch (Native.ClassNameOf(w))
            {
                case "Progman":
                case "WorkerW":
                case "SHELLDLL_DefView":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 面板是不是被「桌面画面本身」盖住了。
        ///
        /// 判据是纯 z 序：从面板往上（更靠前的方向）走，第一个可见的非自家窗口
        /// 如果是桌面层（Progman / WorkerW / 图标层），说明壁纸或图标盖到了面板上面。
        /// 命中别的程序不算异常：收纳区本来就待在桌面那一层，任何普通窗口盖住它都正常。
        ///
        /// 以前这里用 WindowFromPoint 取九个点问「这个像素上是谁」。对着透明窗口
        /// 这条根本走不通 —— 面板里图标与图标之间的空白会把鼠标「穿」到下面的
        /// SysListView32，GetAncestor 一归就归到 Progman，于是每一处空白都被判成
        /// 「被图标层盖住」。留白越宽、列数越多，采样点落空的概率越高；落在图标上
        /// 的那几个面板不报，落在空隙上的报 —— 用户看到的就是「随机有几个收纳区
        /// 一会儿显示一会儿消失」。检测报错后 RaiseAboveDesktopLayer 又按错误锚点重排，
        /// 透明窗口每次重排都要重新合成，于是整块屏幕都在闪。
        /// </summary>
        public static bool IsCoveredByDesktopLayer(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !Native.IsWindow(hWnd)) return false;
            if (!Native.IsWindowVisible(hWnd)) return false;

            // 子窗口模式：z 序由父窗口决定，被父窗口的绘制内容覆盖是正常形态
            if (IsChildOfHost(hWnd)) return false;

            for (IntPtr w = Native.GetWindow(hWnd, Native.GW_HWNDPREV), n = 0;
                 w != IntPtr.Zero && n++ < 512;
                 w = Native.GetWindow(w, Native.GW_HWNDPREV))
            {
                if (!Native.IsWindowVisible(w)) continue;        // 不可见的不遮挡任何东西
                if (Native.IsOwnProcessWindow(w)) continue;      // 自家的其它收纳区
                return IsDesktopSurface(w);                     // 第一扇压在上面的窗口说了算
            }
            return false;
        }

        /// <summary>强制把面板提到「桌面层顶边」正上方。检测到被封面时用。</summary>
        public static void RaiseAboveDesktopLayer(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || Mode == DesktopAttachMode.None) return;
            if (IsChildOfHost(hWnd)) return;

            // 重入保护：SetWindowPos 会同步走一圈 WM_WINDOWPOSCHANGING/CHANGED，
            // 而 CHANGED 里还有一条即时纠正。没有这个闸门时，「提上去 → 触发消息 →
            // 再提一次」会连成一条几十次重排的链，透明窗口每排一次都要重新合成，
            // 屏幕上就是整排收纳区一起闪。
            if (Interlocked.CompareExchange(ref _raising, 1, 0) != 0) return;

            try
            {
                InvalidateLayerTop();
                IntPtr anchor = DesktopLayerAnchor();
                BeginAdjust();
                try
                {
                    Native.SetWindowPos(hWnd, anchor, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                }
                finally { EndAdjust(); }
            }
            finally { Interlocked.Exchange(ref _raising, 0); }
        }

        /// <summary>
        /// 拦掉「隐藏窗口」这个动作本身。
        ///
        /// 系统的「显示桌面」对窗口做的两件事是「最小化」和「隐藏」。最小化走
        /// WM_SYSCOMMAND / WM_SIZE 能拦，隐藏只在 WM_WINDOWPOSCHANGING 里有一个
        /// SWP_HIDEWINDOW 标志位 —— 把这一位抹掉，窗口就从来不会真的消失，
        /// 不用等「藏起来再救回来」那一套（那中间是看得见的空档）。
        /// </summary>
        public static void KeepVisible(IntPtr lParam)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((wp.flags & Native.SWP_HIDEWINDOW) == 0) return;

            wp.flags &= ~Native.SWP_HIDEWINDOW;
            wp.flags |= Native.SWP_SHOWWINDOW;
            Marshal.StructureToPtr(wp, lParam, false);
        }

        private static IntPtr Locate()
        {
            IntPtr progman = Native.FindWindow("Progman", null);

            if (progman != IntPtr.Zero)
            {
                IntPtr defView = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero) return Native.TopLevelOf(progman);
            }

            if (progman != IntPtr.Zero)
            {
                // 让资源管理器把图标层挪到独立的 WorkerW 里（壁纸轮播那套机制），
                // 之后再找一次。找不到也不影响，下面还有兜底。
                Native.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 800, out _);

                IntPtr defView = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero) return Native.TopLevelOf(progman);
            }

            IntPtr found = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                if (Native.FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found != IntPtr.Zero) return Native.TopLevelOf(found);
            return Native.TopLevelOf(progman);
        }

        public static bool Attach(IntPtr hWnd)
        {
            if (Mode == DesktopAttachMode.None) return false;

            IntPtr host = Host;
            if (hWnd == IntPtr.Zero || host == IntPtr.Zero) return false;

            // 先摘掉「总在最前」。早期版本 / 别的入口留下的 WS_EX_TOPMOST 会让它
            // 不管怎么排 z 序都压在普通窗口上面，光靠排序纠正不过来。
            Native.SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

            if (Mode == DesktopAttachMode.Child) return AttachAsChild(hWnd);
            if (AttachAsOwned(hWnd)) return true;

            // owner 挂不上（系统把 SetWindowLongPtr 挡了、或窗口已经变成别的形态）：
            // 退成「桌面子窗口」。子窗口永远跟着父窗口，不会被普通窗口盖住也不会
            // 跑到前面去，代价是只能画在桌面图标层之下/之上，位置以父窗口为坐标原点
            // —— GetOrigin 里已经按这个分支算了。
            Diag.Log("attach owned failed for " + hWnd + "，改用桌面子窗口方式");
            return AttachAsChild(hWnd);
        }

        /// <summary>owner = 桌面窗口。</summary>
        private static bool AttachAsOwned(IntPtr hWnd)
        {
            IntPtr host = Host;
            if (hWnd == IntPtr.Zero || host == IntPtr.Zero) return false;

            long style = (long)Native.GetWindowLongPtr(hWnd, Native.GWL_STYLE);
            style &= ~(long)Native.WS_CHILD;
            style |= Native.WS_POPUP | Native.WS_VISIBLE;
            Native.SetWindowLongPtr(hWnd, Native.GWL_STYLE, (IntPtr)style);

            Native.SetWindowLongPtr(hWnd, Native.GWLP_HWNDPARENT, host);

            // 关键：插到桌面窗口「正上方一层」，而不是 z-order 最顶。
            // 传 IntPtr.Zero（=HWND_TOP）会让它盖在普通窗口之上，
            // 于是程序开着别的窗口启动时，收纳区会浮在人家前面 —— 那就违背了
            // “不在桌面时看不见”这条要求。
            BeginAdjust();
            try
            {
                Native.SetWindowPos(hWnd, DesktopLayerAnchor(), 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE |
                    Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW);
            }
            finally { EndAdjust(); }

            if (Native.GetWindow(hWnd, Native.GW_OWNER) == host) return true;

            // 有的系统上窗口还在隐藏状态时设的 owner 不生效，真正显示之后再设一次。
            Native.ShowWindow(hWnd, Native.SW_SHOWNOACTIVATE);
            Native.SetWindowLongPtr(hWnd, Native.GWLP_HWNDPARENT, host);

            BeginAdjust();
            try
            {
                Native.SetWindowPos(hWnd, DesktopLayerAnchor(), 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
            }
            finally { EndAdjust(); }

            return Native.GetWindow(hWnd, Native.GW_OWNER) == host;
        }

        /// <summary>
        /// 拦在源头：把「面板想改 z 序」的请求一律改写成「贴着桌面」。
        ///
        /// 为什么需要这个：收纳区的 owner 是桌面窗口，而 Windows 有一条内置行为 ——
        /// 当 owner 被激活时（右键桌面、点一下桌面、某些程序退出），系统会把它的
        /// owned 窗口一起提到**普通窗口层的最顶上**。于是右键桌面的瞬间，几个收纳区
        /// 会突然浮到所有程序上面；等看门狗下一拍把它们压回桌面层，看起来就是
        /// 「一会儿显示一会儿消失」。
        ///
        /// 事后纠正总要等一拍，期间已经是错的；这里在 WM_WINDOWPOSCHANGING 里
        /// 直接把 hwndInsertAfter 改成桌面宿主，窗口从一开始就没浮起来过。
        ///
        /// 关键分界：**只批准本程序自己发起的 z 序变更**。外部（系统、WPF、别的程序）
        /// 发来的一律抹成 SWP_NOZORDER —— 不是「改成另一个位置」，而是根本不改。
        /// 因为「改写目标」这条路走不通：桌面层上方紧挨着的往往就是本程序的另一块面板，
        /// 拿它当锚点，A 改到 B 下面、B 又改到 A 下面，几个面板在 z 序里轮流换位，
        /// 永不收敛。透明窗口每次换位都要重新合成，屏幕上就是所有收纳区一起闪。
        /// </summary>
        public static void ClampZOrder(IntPtr lParam)
        {
            if (Mode == DesktopAttachMode.None) return;
            IntPtr host = Host;
            if (host == IntPtr.Zero) return;

            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((wp.flags & Native.SWP_NOZORDER) != 0) return;      // 这次不求改 z 序

            // 子窗口：z 序相对父窗口客户区，由父窗口那套规则管，不该被改成桌面层锚点
            if (IsChildOfHost(wp.hwnd)) return;

            // 外来的排序请求：原地不动就是最安全的答案。
            // 窗口本来就贴在桌面层上，任何「往上提」都是错的，「往下压」又可能压到
            // 壁纸下面；拒绝掉，位置和层级都不变，不会有一帧中间态。
            if (Volatile.Read(ref _selfAdjust) == 0)
            {
                if (Diag.Enabled)
                    Diag.Log("z-order reject: " + wp.hwndInsertAfter + " (external)");
                wp.flags |= Native.SWP_NOZORDER;
                wp.hwndInsertAfter = IntPtr.Zero;
                Marshal.StructureToPtr(wp, lParam, false);
                return;
            }

            // 自家发起的：锚点是「桌面层顶边正上方那一扇」，不是 layerTop 本身
            // —— 传 layerTop 会把窗口插到它下面（见 DesktopLayerAnchor 的说明）。
            IntPtr anchor = DesktopLayerAnchor();
            if (wp.hwndInsertAfter == anchor) return;                // 已经贴着桌面层

            if (Diag.Enabled)
                Diag.Log("z-order clamp: " + wp.hwndInsertAfter + " -> anchor(" + anchor + ")");

            wp.hwndInsertAfter = anchor;
            wp.flags |= Native.SWP_NOACTIVATE;                      // 排序别顺手激活它
            Marshal.StructureToPtr(wp, lParam, false);
        }

        /// <summary>包住本程序自己发起的那几次 SetWindowPos，让 ClampZOrder 放行。</summary>
        private static void BeginAdjust() => Interlocked.Increment(ref _selfAdjust);
        private static void EndAdjust() => Interlocked.Decrement(ref _selfAdjust);

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        /// <summary>
        /// 桌面那一层自带的窗口。它们夹在收纳区和桌面之间是正常的：
        /// 比如壁纸那层 WorkerW、任务栏、Alt+Tab 的预览窗 —— 收纳区本来就该在
        /// 任务栏下面、在 WorkerW 上面，不能因为它们在中间就判定「浮空了」。
        /// </summary>
        private static bool IsShellInfrastructure(IntPtr w)
        {
            switch (Native.ClassNameOf(w))
            {
                case "Progman":
                case "WorkerW":
                case "SHELLDLL_DefView":
                case "SysShadow":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "TaskListThumbnailWnd":
                case "ForegroundStaging":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 面板是不是老老实实"贴着桌面那一摞"。
        ///
        /// 判据只有一条：从它往下（z 序更低的方向）一直走到桌面宿主，中间**只允许**
        /// 出现本程序自己的面板（多个收纳区会叠成一摞，那是正常的）、桌面自带的
        /// 那些窗口（任务栏、WorkerW 等）和不可见窗口。
        /// 一旦夹进别的程序的可见窗口，说明它被顶到人家上面去了 —— 本该被人家遮住的
        /// 位置露在外面，这才需要压回去。
        /// </summary>
        private static bool IsRestingOnDesktop(IntPtr hWnd, IntPtr host)
        {
            // 终点是「桌面层最顶那一扇」，不是宿主窗口本身：宿主（Progman）之上
            // 还可能压着壁纸/图标层，插到宿主正上方并不等于没被盖住。
            IntPtr top = DesktopLayerTop();
            if (top == IntPtr.Zero) top = host;

            // ① 上面不能压着「桌面画面本身」。
            //    这是「Win+D 之后有几个收纳区不见了」的真正形态：面板下方一切正常，
            //    上方却被一扇可见的 WorkerW（壁纸/图标层）盖住。只看下方永远发现不了。
            for (IntPtr w = Native.GetWindow(hWnd, Native.GW_HWNDPREV), n = 0;
                 w != IntPtr.Zero && n++ < 512;
                 w = Native.GetWindow(w, Native.GW_HWNDPREV))
            {
                if (!Native.IsWindowVisible(w)) continue;
                if (Native.IsOwnProcessWindow(w)) continue;
                if (IsDesktopSurface(w)) return false;      // 被壁纸/图标层压住
                break;                                       // 普通窗口在上面：正常
            }

            // ② 下方要能一直走到桌面层。
            if (Native.GetWindow(hWnd, Native.GW_HWNDNEXT) == top) return true;   // 最常见的正常态

            // 780 个顶层窗口的量级，走满也就几百次 API 调用；这里再兜一个上限，
            // 免得某种异常情况让它长时间占着 UI 线程。
            for (IntPtr w = Native.GetWindow(hWnd, Native.GW_HWNDNEXT), n = 0;
                 w != IntPtr.Zero && n++ < 512;
                 w = Native.GetWindow(w, Native.GW_HWNDNEXT))
            {
                if (w == top) return true;
                if (w == host) return true;
                if (!Native.IsWindowVisible(w)) continue;      // 不可见的不遮挡任何东西
                if (Native.IsOwnProcessWindow(w)) continue;     // 自家的其它收纳区
                if (IsShellInfrastructure(w)) continue;         // 桌面/任务栏那一层
                return false;
            }
            return false;
        }

        /// <summary>
        /// 把收纳区钉回「桌面正上方一层」。
        ///
        /// 这里的关键是"只在真的浮空时才动手"，而不是每个 tick 都无条件 SetWindowPos。
        /// 以前正是无条件调用的：多个收纳区彼此会互相顶替 —— A 被压到桌面正上方，
        /// B 就变成不紧邻桌面，下一个 tick 又把 B 压过去…… 于是每 2 秒就有两三扇窗口
        /// 重排一次 z 序。透明窗口（AllowsTransparency）每次 z 序变化都要重新合成，
        /// 表现就是面板"一会儿显示一会儿消失"地闪，而且正好每 2 秒一次。
        /// </summary>
        public static void EnsureZOrder(IntPtr hWnd)
        {
            if (Mode == DesktopAttachMode.None) return;
            IntPtr host = Host;
            if (hWnd == IntPtr.Zero || host == IntPtr.Zero) return;

            // 子窗口模式：位置由父窗口决定，没有「浮空」这个概念
            if (IsChildOfHost(hWnd)) return;                       // 子窗口跟着父窗口走

            if (IsRestingOnDesktop(hWnd, host)) return;

            Diag.Log("z-order fix: " + hWnd + " 浮在别的窗口之上，压回桌面层");
            BeginAdjust();
            try
            {
                Native.SetWindowPos(hWnd, DesktopLayerAnchor(), 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            finally { EndAdjust(); }
        }

        /// <summary>
        /// 即时纠正：在 WM_WINDOWPOSCHANGED 里调用。
        ///
        /// 看门狗 1 秒一拍，但「收纳区突然浮到别的程序前面」往往是被系统一次性
        /// 提上去的，等下一拍就意味着最多 1 秒的穿帮。z 序刚变完的这一刻就检查、
        /// 不对就立刻压回去，用户看不到中间态。
        /// 判断成本很低（正常情况走一步就撞到桌面窗口），不会拖慢拖动。
        /// </summary>
        public static void FixIfFloating(IntPtr hWnd, ref bool guard)
        {
            if (guard || Mode == DesktopAttachMode.None) return;
            IntPtr host = Host;
            if (hWnd == IntPtr.Zero || host == IntPtr.Zero || !Native.IsWindow(hWnd)) return;
            if (!Native.IsWindowVisible(hWnd)) return;
            if (IsChildOfHost(hWnd)) return;

            guard = true;
            try
            {
                // 自己刚把窗口藏起来（退出流程）时不做任何事
                if (DesktopHost.IsRestingOnDesktop(hWnd, host)) return;

                Diag.Log("z-order 即时纠正: " + hWnd);
                BeginAdjust();
                try
                {
                    Native.SetWindowPos(hWnd, DesktopLayerAnchor(), 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                }
                finally { EndAdjust(); }
            }
            catch (Exception ex)
            {
                Diag.Log("z-order fix failed: " + ex.Message);
            }
            finally { guard = false; }
        }

        /// <summary>parent = 桌面窗口（子窗口）。</summary>
        private static bool AttachAsChild(IntPtr hWnd)
        {
            IntPtr host = Host;
            if (hWnd == IntPtr.Zero || host == IntPtr.Zero) return false;

            if (IsChildOfHost(hWnd)) return true;

            long style = (long)Native.GetWindowLongPtr(hWnd, Native.GWL_STYLE);
            style &= ~(long)Native.WS_POPUP;
            style |= Native.WS_CHILD | Native.WS_VISIBLE;
            Native.SetWindowLongPtr(hWnd, Native.GWL_STYLE, (IntPtr)style);

            long ex = (long)Native.GetWindowLongPtr(hWnd, Native.GWL_EXSTYLE);
            ex |= Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLongPtr(hWnd, Native.GWL_EXSTYLE, (IntPtr)ex);

            Native.SetParent(hWnd, host);

            BeginAdjust();
            try
            {
                Native.SetWindowPos(hWnd, IntPtr.Zero /*HWND_TOP*/, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE |
                    Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW);
            }
            finally { EndAdjust(); }

            return IsChildOfHost(hWnd);
        }

        /// <summary>
        /// 这个窗口现在是不是「桌面窗口的子窗口」（兜底形态）。
        ///
        /// 必须连 WS_CHILD 一起判断：对 owner 形态的顶层窗口，`GetParent` 返回的是
        /// **owner**（也就是桌面窗口），只看它会把所有收纳区都当成子窗口，
        /// 于是坐标凭空多算一次桌面窗口的原点、z 序纠正也会被提前 return 掉。
        /// </summary>
        public static bool IsChildOfHost(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            long style = (long)Native.GetWindowLongPtr(hWnd, Native.GWL_STYLE);
            if ((style & Native.WS_CHILD) == 0) return false;

            IntPtr host = Host;
            return host != IntPtr.Zero && Native.GetParent(hWnd) == host;
        }

        /// <summary>
        /// 窗口是否还挂在当前桌面宿主上（资源管理器重启后会失效，owner 挂不上时也会失效）。
        /// 子窗口和 owner 两种形态都算健康 —— 具体用哪种由 Attach 决定，这里只回答
        /// 「它是不是还属于桌面那一层」。
        /// </summary>
        public static bool IsHealthy(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !Native.IsWindow(hWnd)) return false;

            IntPtr host = Host;
            if (host == IntPtr.Zero) return false;

            if (IsChildOfHost(hWnd)) return true;
            return Native.GetWindow(hWnd, Native.GW_OWNER) == host;
        }

        /// <summary>调试用：打印桌面窗口层级。</summary>
        public static void DumpHierarchy()
        {
            if (!Diag.Enabled) return;

            IntPtr host = Host;
            Diag.Log("== hierarchy: host=" + host + " (" + Native.ClassNameOf(host) + ")" +
                     " topLevel=" + Native.IsTopLevel(host) + " mode=" + Mode);

            Native.EnumChildWindows(host, (h, l) =>
            {
                Native.GetWindowRect(h, out Native.RECT r);
                Diag.Log("   child hwnd=" + h + " " + Native.ClassNameOf(h) +
                         " rect=" + r.Left + "," + r.Top + "," + r.Right + "," + r.Bottom +
                         " vis=" + Native.IsWindowVisible(h));
                return true;
            }, IntPtr.Zero);
        }
    }
}
