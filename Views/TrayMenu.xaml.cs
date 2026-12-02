using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DeskDock.Services;
using Forms = System.Windows.Forms;

namespace DeskDock.Views
{
    /// <summary>
    /// 托盘右键菜单。
    ///
    /// 每次点右键现造一个：菜单里两个勾选项（锁定 / 自启）要反映当下的真实状态，
    /// 而造一个 ContextMenu 只要几毫秒 —— 比维护一个常驻菜单、处处记得同步状态便宜得多。
    /// </summary>
    public partial class TrayMenu : ContextMenu
    {
        private TrayMenu()
        {
            InitializeComponent();
        }

        /// <summary>在鼠标位置弹出菜单。</summary>
        public static void ShowAtCursor()
        {
            var menu = new TrayMenu();
            menu.LockItem.IsChecked = App.AllLocked;
            menu.StartItem.IsChecked = App.AutoStart;

            // ContextMenu 需要一个「挂靠的窗口」：没有宿主时，点菜单外面不会关、
            // 按 Esc 也没反应（弹出层拿不到键盘焦点）。用一个 1×1 的透明窗口
            // 放在鼠标那儿当宿主，菜单挂在它下面，关窗即收菜单。
            var host = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize,
                Width = 1,
                Height = 1,
                // 位置无所谓：菜单自己按鼠标点定位，宿主只是负责焦点和关闭时机
                Left = 0,
                Top = 0,
                Topmost = true
            };

            host.Show();

            menu.PlacementTarget = host;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;

            // 点到别处 → 宿主失活 → 收菜单；菜单自己关掉 → 顺手把宿主销毁
            host.Deactivated += (s, e) => menu.IsOpen = false;
            menu.Closed += (s, e) => host.Close();
        }
        // ---------------- 菜单项 ----------------

        private void NewDock_Click(object sender, RoutedEventArgs e) => App.CreateDock();

        private void Settings_Click(object sender, RoutedEventArgs e) => App.ShowSettings();

        private void OpenStore_Click(object sender, RoutedEventArgs e) => App.OpenStoreFolder();

        private void Recovery_Click(object sender, RoutedEventArgs e) => RecoveryFlow.Generate();

        private void LockAll_Click(object sender, RoutedEventArgs e)
        {
            App.SetAllLocked(LockItem.IsChecked);
        }

        /// <summary>
        /// 托盘里的「开机自动启动」。和设置里那个开关走同一个确认 ——
        /// 以前这里点一下就直接改了，用户根本不知道后果是「下次开机连托盘图标都没有」。
        /// </summary>
        private void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            bool on = StartItem.IsChecked;

            if (!on && !App.ConfirmDisableAutoStart()) return;

            App.AutoStart = on;

            // 写注册表可能被安全软件拦下：菜单里的勾是照着这次点击画的，
            // 不改回来，下次右键会看到一个和事实不符的勾。
            if (App.AutoStart != on)
            {
                StartItem.IsChecked = !on;
                App.ShowAutoStartFailed();
            }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => App.RefreshAllIcons();

        private void Quit_Click(object sender, RoutedEventArgs e) => App.Quit();
    }
}
