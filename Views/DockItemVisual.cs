using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskDock.Models;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 一个图标的画法（图标 + 名称）。桌面上的收纳区和设置里的预览共用这一份，
    /// 保证「预览里长什么样，桌面上就是什么样」。
    /// </summary>
    internal static class DockItemVisual
    {
        private static readonly FontFamily UiFont = new FontFamily("Microsoft YaHei UI");

        public static Border CreateCell(DockItemConfig item, ImageSource icon, double iconSize,
                                        double labelFont, double cellWidth, double cornerRadius,
                                        PanelLook look)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(cornerRadius),
                Background = Brushes.Transparent,
                Padding = new Thickness(DockMetrics.CellPadX, DockMetrics.CellPadY,
                                        DockMetrics.CellPadX, DockMetrics.CellPadY),
                Tag = item,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = string.IsNullOrWhiteSpace(item.Name) ? item.Path : item.Name
            };

            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var img = new Image
            {
                Source = icon,
                Width = iconSize,
                Height = iconSize,
                Stretch = Stretch.Uniform
            };
            // 圆角已经烘焙进位图（IconService 里做的），这里不再挂 Clip：
            // 每个 Image 的几何裁剪在软件渲染下各留一份遮罩表面，
            // 40 个图标实测多占 4MB 以上，纯属白花。
            // 位图取的时候就已经是「显示像素」大小，这里基本是 1:1 贴上去。
            // 用 HighQuality 反而会触发软件渲染下的多级重采样缓存（实测 40 个图标多占
            // 10MB 以上），Linear 在 1:1 场景下像素完全一致。
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
            stack.Children.Add(img);
            stack.Children.Add(BuildLabel(item.Name, labelFont, cellWidth, look));

            border.Child = stack;
            return border;
        }

        /// <summary>
        /// 名称行。面板很透的时候文字直接压在壁纸上，这里在背后叠一层偏移 0.9px 的
        /// 暗色同名文字当对比边 —— 纯静态绘制，不用 Effect、不用投影。
        /// </summary>
        private static Grid BuildLabel(string text, double labelFont, double cellWidth, PanelLook look)
        {
            // 名称可以占满整个格子，只留 4px 余量：格子宽度就是相邻两列的中心距，
            // 文字宽不超过它就不会和隔壁的名字撞上。以前留 12，格宽 50 时只剩 38，
            // 「常用配置」这种四个字的名字会被截成「常用配…」。
            double maxWidth = Math.Max(40, cellWidth - 4);

            var host = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 5, 0, 0)
            };

            if (look.OutlineLabel)
            {
                var halo = MakeText(text, labelFont, maxWidth,
                    Freeze(new SolidColorBrush(Color.FromArgb(0x5C, 0, 0, 0))));
                halo.RenderTransform = new TranslateTransform(0.9, 0.9);
                host.Children.Add(halo);
            }

            host.Children.Add(MakeText(text, labelFont, maxWidth,
                Freeze(new SolidColorBrush(look.Label))));
            return host;
        }

        private static TextBlock MakeText(string text, double fontSize, double maxWidth, Brush fore)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontFamily = UiFont,
                Foreground = fore,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                MaxWidth = maxWidth,
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }

        private static Brush Freeze(Brush b)
        {
            b.Freeze();
            return b;
        }
    }
}
