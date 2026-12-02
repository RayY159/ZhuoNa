using System;
using System.Windows;
using System.Windows.Media;

namespace DeskDock.Services
{
    /// <summary>面板的一套画法：底、高光、描边、文字色、悬停色。</summary>
    internal sealed class PanelLook
    {
        public Brush Background;
        public Brush Sheen;
        public Brush Edge;
        public Color Label;
        public Brush Hover;
        /// <summary>
        /// 面板很透（&lt;35%）时文字要不要加一层 1px 对比描边。
        /// 底色几乎透光，文字直接压在壁纸上，浅壁纸会糊掉 —— 描边不用 Effect，
        /// 只是一层偏移的暗色文字，静态绘制，零额外开销。
        /// </summary>
        public bool OutlineLabel;
    }

    /// <summary>
    /// 收纳区面板的配色算法。桌面上的真窗口和设置里的实时预览共用同一份，
    /// 保证「预览里看到的」就是「桌面上得到的」。
    ///
    /// 只用两种手段表达层次：同色相 10% 的明暗渐变（160°）+ 1px 描边。
    /// 不产生任何 Effect —— 常驻窗口挂 DropShadowEffect 会让 WPF 每帧重绘。
    /// </summary>
    internal static class PanelVisuals
    {
        public static Color Parse(string hex, Color fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex))
                    return (Color)ColorConverter.ConvertFromString(hex);
            }
            catch { }
            return fallback;
        }

        public static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromRgb(
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// <summary>相对亮度 0~1，用来看底色是深是浅。</summary>
        public static double Luminance(Color c) =>
            (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

        public static PanelLook Build(string colorHex, double opacity)
        {
            Color baseColor = Parse(colorHex, Colors.White);
            double op = Math.Max(0.0, Math.Min(1.0, opacity));

            var look = new PanelLook();

            // 底：同一色相，左上亮 10%、右下暗 6%，160° 走向
            var bg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.75, 1)
            };
            bg.GradientStops.Add(new GradientStop(Mix(baseColor, Colors.White, 0.10), 0.0));
            bg.GradientStops.Add(new GradientStop(baseColor, 0.58));
            bg.GradientStops.Add(new GradientStop(Mix(baseColor, Colors.Black, 0.06), 1.0));
            bg.Opacity = op;
            bg.Freeze();
            look.Background = bg;

            // 文字色跟着底色亮度走：浅底深字，深底白字
            bool lightBg = Luminance(baseColor) > 0.55 && op >= 0.2;
            look.Label = lightBg ? Color.FromRgb(0x1C, 0x1E, 0x21) : Colors.White;
            look.OutlineLabel = op < 0.35;

            // 悬停：墨 5.5% / 白 10%
            look.Hover = Freeze(new SolidColorBrush(lightBg
                ? Color.FromArgb(14, 0, 0, 0)
                : Color.FromArgb(26, 255, 255, 255)));

            // 左上高光（磨砂感），56% 处收干净
            var sheen = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.55, 1)
            };
            byte sheenAlpha = (byte)(lightBg ? 0x2A : 0x38);
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb(sheenAlpha, 255, 255, 255), 0));
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.6));
            sheen.Freeze();
            look.Sheen = sheen;

            // 1px 描边：浅底用墨 12%，深底用白 32%
            look.Edge = Freeze(new SolidColorBrush(lightBg
                ? Color.FromArgb(0x1F, 0, 0, 0)
                : Color.FromArgb(0x52, 255, 255, 255)));

            return look;
        }

        private static Brush Freeze(Brush b)
        {
            b.Freeze();
            return b;
        }
    }
}
