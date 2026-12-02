using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskDock.Models;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 设置窗里的实时预览：用真实尺寸把面板画一遍，再整体缩到卡片大小。
    ///
    /// 不写第二套「小号版式」——那样图标大小、每行数量、圆角在预览里都会失真。
    /// 这里是 1:1 画完再等比缩放（只缩小、不放大），
    /// 所以预览里看到的字号比例、留白关系就是桌面上的样子。
    /// </summary>
    public partial class DockPreview : UserControl
    {

        public DockPreview()
        {
            InitializeComponent();
        }

        /// <summary>预览用的是真实尺寸，取图也要按真实像素来，否则大图标会糊。</summary>
        private double Dpi
        {
            get
            {
                try { return VisualTreeHelper.GetDpi(this).DpiScaleX; }
                catch { return 1.0; }
            }
        }

        public void Render(DockConfig cfg)
        {
            Host.Children.Clear();
            if (cfg == null) return;

            PanelLook look = PanelVisuals.Build(cfg.ColorHex, cfg.Opacity);

            double icon = Math.Max(36, Math.Min(128, cfg.IconSize));
            double font = DockMetrics.LabelFont(icon);
            double cellW = DockMetrics.CellWidth(icon);
            double cellH = DockMetrics.CellHeight(icon);
            double padX = DockMetrics.PadX(icon);
            double padY = DockMetrics.PadY(icon);
            double radius = Math.Max(0, Math.Min(40, cfg.Radius));

            int cols = Math.Max(1, Math.Min(18, cfg.Columns));
            int rows = Math.Max(1, (cfg.Items.Count + cols - 1) / cols);

            double panelW = cols * cellW + padX * 2;
            double panelH = rows * cellH + padY * 2;

            var grid = new Grid
            {
                Width = cols * cellW,
                Height = rows * cellH,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            for (int c = 0; c < cols; c++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cellW) });
            for (int r = 0; r < rows; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cellH) });

            for (int i = 0; i < cfg.Items.Count; i++)
            {
                var cell = DockItemVisual.CreateCell(cfg.Items[i],
                    IconService.Get(cfg.Items[i].Path, (int)Math.Round(icon * Dpi)),
                    icon, font, cellW, Math.Max(6, Math.Min(12, radius * 0.6)), look);
                cell.Cursor = null;
                cell.ToolTip = null;
                Grid.SetRow(cell, i / cols);
                Grid.SetColumn(cell, i % cols);
                grid.Children.Add(cell);
            }

            var content = new Grid { Margin = new Thickness(padX, padY, padX, padY) };
            if (cfg.Items.Count == 0)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "把程序拖进来",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xB0, look.Label.R, look.Label.G, look.Label.B)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else
            {
                content.Children.Add(grid);
            }

            var layer = new Grid();
            bool faint = cfg.Opacity < 0.04;
            if (!faint)
            {
                layer.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(radius),
                    Background = look.Sheen,
                    IsHitTestVisible = false
                });
            }
            layer.Children.Add(content);

            var panel = new Border
            {
                Width = panelW,
                Height = panelH,
                CornerRadius = new CornerRadius(radius),
                Background = look.Background,
                BorderBrush = faint ? Brushes.Transparent : look.Edge,
                BorderThickness = new Thickness(1),
                Child = layer
            };

            // 只缩小不放大：小面板就保持原尺寸，不要为了填满卡片把图标糊大
            Host.Children.Add(new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = panel
            });
        }
    }
}
