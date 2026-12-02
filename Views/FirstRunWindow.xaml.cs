using System.Windows;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 「要不要现在生成恢复文件」的提醒。第一次打开、以及每次更新 / 重装之后各出现一次。
    ///
    /// 两个出口：选文件夹生成、这次不用。放哪由用户定，默认从桌面起步 ——
    /// 之前直接扔桌面，桌面一乱那个脚本就找不着了。
    /// </summary>
    public partial class FirstRunWindow : Window
    {
        private FirstRunWindow()
        {
            InitializeComponent();

            DetailLabel.Text = "以后想换地方，在「全局设置 → 恢复文件」里重新生成即可。";
        }

        /// <summary>true = 现在生成；false = 这次不用。</summary>
        public static bool Ask()
        {
            var w = new FirstRunWindow();

            // 和另外几个小窗一样不挂 owner：主界面挂在桌面宿主下，
            // 那种窗口当 owner 会互相抢激活。无主 + Topmost 更稳。
            w.Loaded += (s, e) =>
            {
                w.Topmost = true;
                w.Activate();
            };

            return w.ShowDialog() == true;
        }

        private void Make_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private void Skip_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
