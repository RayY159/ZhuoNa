using System.Windows;

namespace DeskDock.Views
{
    /// <summary>
    /// 一个只有「取消 / 继续」的说明窗。
    ///
    /// 给「生成一键找回脚本」这类动作用：它要先讲清楚这个文件是干什么的、
    /// 出了什么事才用它、放在哪儿合适，用户点头之后才继续。
    /// MessageBox 撑不住这种长度的正文（而且按钮只能是「是 / 否」），
    /// 所以单开一个窗，仍然沿用同一套令牌。
    /// </summary>
    public partial class NoticeWindow : Window
    {
        private NoticeWindow()
        {
            InitializeComponent();
        }

        /// <summary>弹出说明，返回 true = 用户点了继续。</summary>
        public static bool Confirm(string title, string body, string okText)
        {
            var w = Create(title, body, okText);
            return w.ShowDialog() == true;
        }

        /// <summary>
        /// 只有「知道了」的纯通知。用在「改失败了」这类只需要说明、没有第二个选项的场合 ——
        /// 不给取消按钮，是因为这时候没有可取消的东西，留一个空按钮反而让人以为能反悔。
        /// </summary>
        public static void Info(string title, string body)
        {
            var w = Create(title, body, "知道了");
            w.CancelButton.Visibility = Visibility.Collapsed;
            w.OkButton.Width = 96;
            w.ShowDialog();
        }

        private static NoticeWindow Create(string title, string body, string okText)
        {
            var w = new NoticeWindow();
            w.TitleLabel.Text = title;
            w.BodyLabel.Text = body;
            if (!string.IsNullOrWhiteSpace(okText)) w.OkButton.Content = okText;

            // 和另外两个小窗一样不挂 owner：主界面可能挂在桌面宿主下，
            // 那种窗口当 owner 会互相抢激活。无主 + Topmost 更稳。
            w.Loaded += (s, e) =>
            {
                w.Topmost = true;
                w.Activate();
            };

            return w;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
