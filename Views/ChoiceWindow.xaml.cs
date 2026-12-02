using System.Windows;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 一个「二选一 + 取消」的模态小窗。目前只有一处用途：解散收纳区时问
    /// 「里面的快捷方式放回原来的文件夹，还是摊到桌面根目录」。
    ///
    /// 不用 MessageBox 是因为它只有 Yes/No/Cancel 三个语义固定的按钮，
    /// 而这里要的是两个都能读懂的动词（放回原处 / 放到桌面），
    /// 顺便还能挂一个「以后别再问我」。
    /// </summary>
    public partial class ChoiceWindow : Window
    {
        private RestoreMode _picked = RestoreMode.Origin;

        private ChoiceWindow()
        {
            InitializeComponent();
        }

        /// <summary>
        /// 弹出选择。返回 null = 用户取消（调用方什么都别做）。
        /// <paramref name="remember"/> 回传「以后都按这个」是否被勾上。
        /// </summary>
        public static RestoreMode? Ask(string title, string body, bool allowRemember, out bool remember)
        {
            remember = false;

            var w = new ChoiceWindow();
            w.TitleLabel.Text = title;
            w.BodyLabel.Text = body;
            w.Remember.Visibility = allowRemember ? Visibility.Visible : Visibility.Collapsed;

            // 收纳区是挂在桌面宿主下的不激活窗口，给它当 owner 会互相打架，
            // 所以这里不要 owner：无主模态 + Topmost，居中在屏幕上。
            // 和重命名小窗一个套路。
            w.Loaded += (s, e) =>
            {
                w.Topmost = true;
                w.Activate();
            };

            if (w.ShowDialog() != true) return null;

            remember = w.Remember.IsChecked == true;
            return w._picked;
        }

        private void Origin_Click(object sender, RoutedEventArgs e)
        {
            _picked = RestoreMode.Origin;
            DialogResult = true;
        }

        private void Desktop_Click(object sender, RoutedEventArgs e)
        {
            _picked = RestoreMode.Desktop;
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
