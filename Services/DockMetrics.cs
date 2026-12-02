using System;

namespace DeskDock.Services
{
    /// <summary>
    /// 收纳区的格子尺寸。桌面上的面板和设置里的预览共用这一份 ——
    /// 以前两边各写一套 `max(图标 + 30, 80)`，改一处忘一处，
    /// 调完预览看着对、桌面上又是另一个样。
    ///
    /// 手机桌面的「齐」不是靠逐个调间距，而是所有东西共用一套格子：
    /// 图标的列中心间距恒定，外框宽度一定是格子的整数倍再加一对对称的半格留白。
    /// 这里照这个来：
    ///
    ///   格宽 = 图标 + 间隙(图标 × 0.32)
    ///   内边距 = 间隙 ÷ 2      ← 首末图标到边框正好半个间距，视觉上最匀
    ///   面板宽 = 列数 × 格宽 + 间隙
    ///
    /// 旧公式 `max(图标 + 30, 80)` 的问题：那个 80 的下限让 44px 图标的间隙变成
    /// 36（0.82 倍图标）、96px 图标却是 30（0.31 倍），同一桌面上几块面板疏密差一倍；
    /// 而且格宽随各面板自己的图标大小变，并排摆着图标列永远对不上。
    /// </summary>
    internal static class DockMetrics
    {
        /// <summary>水平间隙 ÷ 图标边长。0.32 是按手机桌面的观感定的。</summary>
        public const double GapRatioX = 0.32;

        /// <summary>行间隙 ÷ 图标边长（图标到下一行图标之间除文字外的余量）。</summary>
        public const double GapRatioY = 0.26;

        private const double GapMinX = 14;
        private const double GapMaxX = 28;
        private const double GapMinY = 12;
        private const double GapMaxY = 24;

        /// <summary>格子的内边距（DIP）。必须和 DockItemVisual 里 Border 的 Padding 一致。</summary>
        public const double CellPadX = 4;
        public const double CellPadY = 6;

        /// <summary>
        /// 全局设置里滑块的下限，不是拍脑袋定的：
        ///
        /// 格宽 = 图标 + 间隙，而格子左右各有 4 的内边距 —— 间隙小于 8 时格子装不下图标，
        /// 图标会顶出格子压到隔壁列上（拉到 2 时实测就是这样，看起来像图标缺了一块）。
        /// 上下还多一道账：格子高度里「图标到名称」只留了 6，而名称行上方实际要 5、
        /// 加上下两处内边距各 6，最小要 6+6+5-6 = 11 才不裁。取 12 留 1px 余量。
        /// </summary>
        public const double MinGapX = CellPadX * 2;      // 8
        public const double MinGapY = 12;

        /// <summary>滑块的上限，和设置窗里的 Maximum 保持一致。</summary>
        public const double MaxGapX = 48;
        public const double MaxGapY = 40;

        /// <summary>名称行高度。DockWindow 里也有一份同名常量，改的时候两处一起改。</summary>
        public const double TitleHeight = 22;

        /// <summary>图标底边到名称顶边的距离。名称紧贴图标，不跟着整体缩放。</summary>
        public const double LabelGap = 6;

        /// <summary>名称行高 = 字号 × 1.2（雅黑的行高比例）。</summary>
        public const double LineHeight = 1.2;

        /// <summary>
        /// 水平间隙。全局设置里调过就用那个固定值（0 表示跟随图标大小自动算）。
        /// 这是「整块面板跟着变宽变窄」的唯一开关 —— 面板宽 = 列数 × 格宽 + 间隙，
        /// 间隙一变，宽高、文字可用宽度、拖拽吸附的步长全部同步过去，不需要另外改。
        /// </summary>
        public static double GapX(double icon)
        {
            double custom = Prefs.GapX;
            // 手工值也要钳一遍：老配置里可能存着 2、3 这种会裁图标的数，
            // 光靠滑块下限挡不住已经落盘的值。
            if (custom > 0) return Clamp(custom, MinGapX, MaxGapX);
            return Clamp(icon * GapRatioX, GapMinX, GapMaxX);
        }

        public static double GapY(double icon)
        {
            double custom = Prefs.GapY;
            if (custom > 0) return Clamp(custom, MinGapY, MaxGapY);
            return Clamp(icon * GapRatioY, GapMinY, GapMaxY);
        }

        /// <summary>左右内边距：半个格间隙。取整是为了让面板宽度落在整数像素上。</summary>
        public static double PadX(double icon) => Math.Round(GapX(icon) / 2);

        public static double PadY(double icon) => Math.Round(GapY(icon) / 2);

        /// <summary>
        /// 格宽。取整 —— 格线吸附要拿它当步长，非整数步长累积到十几列之后
        /// 会差出 1px，吸附就变成「差一点点就是吸不上」。
        /// </summary>
        public static double CellWidth(double icon) => Math.Round(icon + GapX(icon));

        public static double CellHeight(double icon) => Math.Round(icon + LabelGap + LabelFont(icon) * LineHeight + GapY(icon));

        /// <summary>
        /// 名称字号。比例取 0.21 而不是 0.27 —— 0.27 是跟着图标等比放大的，
        /// 图标从 36 调到 48，格子宽了 13px、字也大了 3px，能显示的字数一点没变，
        /// 名字照样截断，只是整体一起变大。
        /// 手机桌面的字号大约是图标的 0.18–0.2 倍，按这个来才能放下五六个字。
        /// </summary>
        public static double LabelFont(double icon) => Clamp(icon * 0.21, 9, 13);

        public static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
    }
}
