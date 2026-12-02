using System.Windows;

namespace DeskDock.Views
{
    public partial class PromptWindow : Window
    {
        private PromptWindow(string title, string label, string value)
        {
            InitializeComponent();
            TitleLabel.Text = title;
            FieldLabel.Text = label;
            Input.Text = value ?? "";
            Loaded += (s, e) =>
            {
                Topmost = true;
                Input.Focus();
                Input.SelectAll();
            };
        }

        /// <summary>弹出输入框，返回 null 表示用户取消。</summary>
        public static string Ask(Window owner, string title, string label, string value)
        {
            var w = new PromptWindow(title, label, value);
            bool ok = w.ShowDialog() == true;
            return ok ? w.Input.Text.Trim() : null;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
