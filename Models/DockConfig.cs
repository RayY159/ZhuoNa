using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace DeskDock.Models
{
    /// <summary>
    /// 新建收纳区的出厂值。只在这一处定义 —— 右键菜单、设置窗的「恢复默认」、
    /// 新建收纳区、配置迁移全部引用这里，避免默认值散落成三四个魔法数字。
    /// </summary>
    public static class DockDefaults
    {
        public const int Columns = 4;
        public const double IconSize = 64;
        /// <summary>默认 15%：几乎只剩图标和 1px 描边，压在壁纸上不抢眼。</summary>
        public const double Opacity = 0.15;
        public const string ColorHex = "#FFFFFF";
        public const double Radius = 20;
        /// <summary>配置结构版本，用来做一次性迁移。</summary>
        public const int Ver = 1;
    }

    /// <summary>收纳区里的一个图标项。</summary>
    public class DockItemConfig : INotifyPropertyChanged
    {
        private string _name = "";
        private string _path = "";

        public string Name
        {
            get => _name;
            set { if (_name != value) { _name = value; Changed(nameof(Name)); } }
        }

        public string Path
        {
            get => _path;
            set { if (_path != value) { _path = value; Changed(nameof(Path)); } }
        }

        /// <summary>
        /// 搬进收纳区之前它在哪个文件夹。解散时按原路放回去 ——
        /// 从「桌面\工具\」收进来的就该回「桌面\工具\」，不该一律丢到桌面根目录。
        /// 只做引用（没搬过）的项这里是 null。
        /// </summary>
        public string Origin { get; set; }

        /// <summary>
        /// 这一项是「为文件夹现造的快捷方式」：仓库里躺着的是一个 .lnk，
        /// 它指向的文件夹始终在原地，一个字节都没动过。
        ///
        /// 解散 / 移出时，这个 .lnk 和其它东西一样**搬回桌面**，不删除。
        /// 原因很简单：用户已经用习惯了这一格，程序替他把快捷方式删掉，他会找不到东西。
        /// 多出来的那个 .lnk 他自己随时可以删 —— 但删除这个决定不该由程序做。
        /// </summary>
        public bool Link { get; set; }

        /// <summary>
        /// 仅 <see cref="Link"/> 项使用：这个快捷方式指向哪儿。
        /// 用途是去重（同一个文件夹拖两次别出两个图标）和「打开所在位置」。
        /// 不用 Origin 兼任，是因为 Origin 的语义是「搬走前所在目录」，
        /// 混用会让还原逻辑把文件夹当成被搬走的文件。
        /// </summary>
        public string Target { get; set; }

        public DockItemConfig() { }

        public DockItemConfig(string name, string path)
        {
            _name = name;
            _path = path;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }

    /// <summary>一个收纳区（对应一个独立的桌面窗口）。坐标单位：屏幕物理像素。</summary>
    public class DockConfig : INotifyPropertyChanged
    {
        private string _name = "AI";

        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                Changed(nameof(Name));
                Changed(nameof(DisplayName));
            }
        }

        /// <summary>
        /// 侧栏列表里显示的名字。名字允许清空（面板上就不显示标题），
        /// 但侧栏那一行总要有个能认的字，不然看起来像空的。
        /// </summary>
        public string DisplayName => string.IsNullOrWhiteSpace(_name) ? "未命名" : _name;

        public double X { get; set; } = 120;
        public double Y { get; set; } = 120;

        /// <summary>配置版本。1 = 默认透明度 15%。</summary>
        public int Ver { get; set; }

        public int Columns { get; set; } = DockDefaults.Columns;
        public double IconSize { get; set; } = DockDefaults.IconSize;

        /// <summary>背景不透明度：0 = 完全透明（只剩图标），1 = 完全不透明。</summary>
        public double Opacity { get; set; } = DockDefaults.Opacity;

        /// <summary>面板底色，默认白。</summary>
        public string ColorHex { get; set; } = DockDefaults.ColorHex;

        /// <summary>圆角半径（DIP）。</summary>
        public double Radius { get; set; } = DockDefaults.Radius;

        public bool Locked { get; set; }
        public bool ShowTitle { get; set; } = true;

        public List<DockItemConfig> Items { get; set; } = new List<DockItemConfig>();

        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }
}
