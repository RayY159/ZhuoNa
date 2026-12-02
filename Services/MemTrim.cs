using System;
using System.Runtime;
using System.Runtime.InteropServices;

namespace DeskDock.Services
{
    /// <summary>
    /// 空闲时把工作集还给系统。
    ///
    /// 任务管理器「内存」那一列读的是**专用工作集**（Private Working Set），
    /// 也就是这个进程此刻真正占着物理内存的私有页。一个常驻桌面的收纳区，
    /// 99.9% 的时间什么都不做，这些页留着纯属浪费 —— 系统也不急着回收，
    /// 因为「没有内存压力」。
    ///
    /// 这里做两件事：先把死掉的位图真正收干净（GC + LOH 压缩），再用
    /// EmptyWorkingSet 让这些页回到待命列表。下次真要画的时候会按需换回来，
    /// 代价是第一次交互多几毫秒，肉眼无感。
    ///
    /// 只在「自己闲着」的时候做：正在拖窗口、拖滑块时回收，反而会把手感拖坏。
    /// </summary>
    internal static class MemTrim
    {
        /// <summary>最近一次用户跟我们交互的时刻（TickCount）。</summary>
        private static int _lastTouch = Environment.TickCount;

        /// <summary>闲多久才算“真的没事干”。拖动中的回收会把手感拖坏。</summary>
        private const int IdleMs = 20000;

        /// <summary>
        /// 工作集低于这个水位就不动它。
        ///
        /// 白白回收没意义：一次重绘之后工作集会自己爬回 30~40MB（软件渲染要重新
        /// 踩一遍位图和布局），但这只是“刚画过”，不是“常驻”。所以定个水位 ——
        /// 只有明显涨上来了才收，平时一个 syscall 就完事，不做强制 GC。
        /// </summary>
        private const long HighWater = 20L * 1024 * 1024;

        public static void Touch() => _lastTouch = Environment.TickCount;

        private static bool Idle => unchecked(Environment.TickCount - _lastTouch) >= IdleMs;

        /// <summary>定时器用：闲着、而且确实涨上来了，才回收。</summary>
        public static void TrimIfIdle()
        {
            if (!Idle) return;
            try { if (Environment.WorkingSet < HighWater) return; } catch { }
            Trim();
        }

        public static void Trim()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;

                EmptyWorkingSet(GetCurrentProcess());
            }
            catch { }
        }

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
    }
}
