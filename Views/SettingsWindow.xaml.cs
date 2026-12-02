using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskDock.Models;
using DeskDock.Services;

namespace DeskDock.Views
{
    /// <summary>
    /// 设置窗。两页：
    ///
    ///   · 收纳区页 —— 左栏选中的那个收纳区的长相（布局 / 外观 / 行为）；
    ///   · 全局页   —— 对整台电脑生效的（恢复文件 / 桌面图标 / 开机自启 / 解散方式）。
    ///
    /// 保存语义：所有参数即时生效 + 700ms 防抖落盘，没有「应用 / 取消」两步。
    /// 唯一的例外是名称 —— 它是会被反复改的文本，所以给「回车 / 保存」落盘、「Esc」放弃。
    /// </summary>
    public partial class SettingsWindow : Window
    {
        /// <summary>名称长度上限。面板标题和左栏都要放得下。</summary>
        private const int NameMax = 24;

        private bool _loading;
        private bool _navSync;
        private DockConfig _nameTarget;
        private System.Windows.Threading.DispatcherTimer _previewTimer;

        private enum Page { Dock, Global }

        /// <summary>恢复文件的四种状态。Checking 是真实存在的中间态：脚本可能在网络盘上。</summary>
        private enum RecState { Checking, Missing, Stale, Ready }

        private Page _page = Page.Dock;

        /// <summary>进全局页时左栏会清空选中，回来时按这个 id 还原。</summary>
        private string _lastDockId;

        private RecState _rec = RecState.Checking;
        private string _recPath;

        public SettingsWindow()
        {
            InitializeComponent();
            ClampToWorkArea();
            ReloadList();
            RefreshRecoveryHint();
        }

        private DockConfig Current => DockList.SelectedItem as DockConfig;

        /// <summary>
        /// 窗口比屏幕还大时缩到工作区里。
        /// 这是个无边框窗口，一旦有一截落到屏幕外就拖不回来；
        /// 高度收缩后靠内容区的滚动条兜住，功能一个不少。
        /// </summary>
        private void ClampToWorkArea()
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                Width = Math.Min(Width, Math.Max(640, wa.Width - 24));
                Height = Math.Min(Height, Math.Max(520, wa.Height - 24));

                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
                Top = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
            }
            catch { }
        }

        /// <summary>窗口圆角靠裁剪实现：Border 自身不会裁掉子元素的直角背景。</summary>
        private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            Root.Clip = new RectangleGeometry(
                new Rect(0, 0, Root.ActualWidth, Root.ActualHeight), 14, 14);
        }

        // ---------------- 载入 ----------------

        public void ReloadList()
        {
            string keepId = Current?.Id ?? _lastDockId;

            _loading = true;
            DockList.ItemsSource = null;
            DockList.ItemsSource = App.Configs;

            var keep = keepId != null ? App.Configs.FirstOrDefault(c => c.Id == keepId) : null;
            if (keep == null && App.Configs.Count > 0) keep = App.Configs[0];

            // 全局页上左栏不该有高亮项（那里改的不是某一个收纳区）
            DockList.SelectedItem = _page == Page.Global ? null : keep;
            _loading = false;

            RailEmpty.Visibility = App.Configs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 最后一个收纳区被解散之后，停在一个「什么都没有」的页面上最难懂
            if (App.Configs.Count == 0) _page = Page.Dock;

            if (_page == Page.Global) LoadGlobal();
            else LoadControls();

            Sync();
        }

        private void LoadControls()
        {
            var c = Current;
            _loading = true;

            if (c != null)
            {
                NameBox.Text = c.Name ?? "";
                NameHint.Visibility = string.IsNullOrEmpty(NameBox.Text)
                    ? Visibility.Visible : Visibility.Collapsed;
                SetColumns(c.Columns);
                IconSlider.Value = Clamp(IconSlider, c.IconSize);
                OpacitySlider.Value = Clamp(OpacitySlider, Math.Round(c.Opacity * 100));
                RadiusSlider.Value = Clamp(RadiusSlider, c.Radius);
                LockSwitch.IsChecked = c.Locked;
                TitleSwitch.IsChecked = c.ShowTitle;
                LockTag.Visibility = c.Locked ? Visibility.Visible : Visibility.Collapsed;
                SetColorControls(c.ColorHex);
                UpdateLabels();
            }

            _nameTarget = c;
            SetNameDirty(false);
            UpdateNameMsg();

            _loading = false;
            RefreshPreview();
        }

        private void LoadGlobal()
        {
            _loading = true;

            AutoStartSwitch.IsChecked = App.AutoStart;   // 读注册表真实状态
            HideTitlesSwitch.IsChecked = Prefs.HideAllTitles;

            // 间距滑块：没手工调过（Prefs 里是 0）就先显示「按当前图标大小算出来」的值，
            // 拖一下才固化。这样打开设置窗看到的就是桌面上的真实间距。
            double icon = App.Configs.Count > 0 ? App.Configs[0].IconSize : DockDefaults.IconSize;
            GapXSlider.Value = Prefs.GapX > 0 ? Prefs.GapX : Math.Round(DockMetrics.GapX(icon));
            GapYSlider.Value = Prefs.GapY > 0 ? Prefs.GapY : Math.Round(DockMetrics.GapY(icon));
            GapXValue.Text = GapXSlider.Value.ToString("0") + " px";
            GapYValue.Text = GapYSlider.Value.ToString("0") + " px";

            SetRestoreSeg();
            VersionText.Text = string.IsNullOrEmpty(AppBuild.Version) ? "—" : AppBuild.Version;

            // 版权 + 许可证，一行注脚。取不到版权字段就整行不显示，
            // 不留一个空行在卡片里。
            // 许可证这里写死 MIT：它和仓库里的 LICENSE 是同一件事，
            // 界面上写成「保留所有权利」就和 MIT 直接打架了。
            string cr = AppBuild.Copyright;
            CopyrightText.Text = string.IsNullOrEmpty(cr)
                ? ""
                : cr + " · MIT License";
            CopyrightText.Visibility = string.IsNullOrEmpty(cr) ? Visibility.Collapsed : Visibility.Visible;

            ExePathText.Text = AppBuild.ExePath;
            ExePathText.ToolTip = AppBuild.ExePath;

            _loading = false;

            RefreshShortcutRow();
            RefreshRecoveryHint();
        }

        /// <summary>
        /// 全局隐藏名字。只改 Prefs 里的开关 + 让每块面板重排一次标题行，
        /// 不动每个收纳区自己的 ShowTitle —— 关掉全局开关时各自原来的选择还在。
        /// </summary>
        private void HideTitlesSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            bool on = HideTitlesSwitch.IsChecked == true;
            if (Prefs.HideAllTitles == on) return;

            Prefs.HideAllTitles = on;
            Prefs.Save();

            foreach (var w in App.OpenDocks)
                w?.ScheduleRefresh();
        }

        /// <summary>
        /// 全局图标间距。动的是「所有收纳区共用的那一个间隙」：
        /// 面板宽 = 列数 × 格宽 + 间隙、格宽 = 图标 + 间隙，所以拖一下，
        /// 九块面板会一起变宽变窄、变高变矮，行数和内容都不动。
        ///
        /// 只写 Prefs + 让每块面板重排，**不碰位置** —— 位置是用户摆的，
        /// 不能因为调个间距就整体跑掉。
        /// </summary>
        private void GapSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // 窗口还没加载完之前不能处理：XAML 里 Minimum 一设，Value 会被从 0 纠正到 2，
            // 那一刻 ValueChanged 就来了，而旁边的控件（另一个滑块、数值文本）还没创建，
            // 访问它们就是空引用 —— 表现为设置窗干脆打不开。
            if (_loading || !IsLoaded) return;
            if (GapXSlider == null || GapYSlider == null || GapXValue == null || GapYValue == null) return;

            Prefs.GapX = Math.Round(GapXSlider.Value);
            Prefs.GapY = Math.Round(GapYSlider.Value);

            GapXValue.Text = Prefs.GapX.ToString("0") + " px";
            GapYValue.Text = Prefs.GapY.ToString("0") + " px";

            SavePrefsSoon();

            foreach (var w in App.OpenDocks)
                w?.ScheduleRefresh();
        }

        private System.Windows.Threading.DispatcherTimer _prefsSave;

        /// <summary>拖滑块时每帧都写一次文件太浪费，静默 350ms 再落盘。</summary>
        private void SavePrefsSoon()
        {
            if (_prefsSave == null)
            {
                _prefsSave = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(350)
                };
                _prefsSave.Tick += (s, ev) => { _prefsSave.Stop(); Prefs.Save(); };
            }
            _prefsSave.Stop();
            _prefsSave.Start();
        }

        /// <summary>两页共用一套容器，只是内容与页脚按钮不同。</summary>
        private void Sync()
        {
            bool has = App.Configs.Count > 0;
            bool global = _page == Page.Global;
            bool dock = !global && has;

            EmptyPane.Visibility = (!global && !has) ? Visibility.Visible : Visibility.Collapsed;

            DockTitle.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            DockScroll.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            GlobalTitle.Visibility = global ? Visibility.Visible : Visibility.Collapsed;
            GlobalScroll.Visibility = global ? Visibility.Visible : Visibility.Collapsed;

            DockActions.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            ResetBtn.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;

            RecoveryNudge.Visibility = dock && (_rec == RecState.Missing || _rec == RecState.Stale)
                ? Visibility.Visible : Visibility.Collapsed;

            if (GlobalNav.IsChecked != global)
            {
                _navSync = true;
                GlobalNav.IsChecked = global;
                _navSync = false;
            }
        }

        /// <summary>翻页时 120ms 淡入：两页内容高度差得多，硬切会像闪了一下。</summary>
        private static void FadeIn(UIElement target)
        {
            if (target == null || target.Visibility != Visibility.Visible) return;

            var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            target.BeginAnimation(OpacityProperty, anim);
        }

        private static double Clamp(Slider s, double v) =>
            Math.Max(s.Minimum, Math.Min(s.Maximum, v));

        private void SetColumns(int cols)
        {
            if (ColSlider == null) return;
            ColSlider.Value = Clamp(ColSlider, cols);
        }

        private void UpdateLabels()
        {
            ColValue.Text = (int)ColSlider.Value + " 个";
            IconValue.Text = (int)IconSlider.Value + " px";
            OpacityValue.Text = (int)OpacitySlider.Value + " %";
            RadiusValue.Text = (int)RadiusSlider.Value + " px";
        }

        private void RefreshPreview() => PreviewPanel.Render(Current);

        /// <summary>拖滑块时 40ms 合并一次重绘，肉眼完全看不出差别。</summary>
        private void SchedulePreview()
        {
            if (_previewTimer == null)
            {
                _previewTimer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(40)
                };
                _previewTimer.Tick += (s, e) => { _previewTimer.Stop(); RefreshPreview(); };
            }
            if (!_previewTimer.IsEnabled) _previewTimer.Start();
        }

        // ---------------- 反馈 ----------------
        //
        // 全窗只有一处反馈位（页脚右端一行字），三种语义：
        // 成功（强调色）、说明（灰）、失败（危险色）。

        private enum HintKind { Ok, Info, Error }

        private void FlashHint(string text, HintKind kind = HintKind.Ok)
        {
            if (FlashText == null) return;

            FlashText.Text = text;
            FlashText.Foreground = (Brush)FindResource(
                kind == HintKind.Error ? "DangerBrush"
                : kind == HintKind.Info ? "Ink3Brush"
                : "AccentBrush");

            var anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1500))));
            FlashText.BeginAnimation(OpacityProperty, anim);
        }

        /// <summary>
        /// 改一个参数。不弹「已保存」——参数一改预览就变了，
        /// 再飘一行绿字只会挡视线；这里只在真需要提示时（新建、失败）才说话。
        /// </summary>
        private void Touch(Action<DockWindow> apply = null)
        {
            var c = Current;
            if (c == null) return;
            if (apply != null)
            {
                var dock = App.DockOf(c);
                if (dock != null) apply(dock);
            }
            App.SaveDebounced();
            SchedulePreview();
        }

        // ---------------- 导航 ----------------

        private void DockList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;

            App.NoteTouched(Current);

            bool wasGlobal = _page == Page.Global;
            _page = Page.Dock;

            if (Current != null) _lastDockId = Current.Id;

            LoadControls();
            Sync();
            if (wasGlobal) FadeIn(DockScroll);
        }

        private void DockList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_page == Page.Dock) return;

            CommitName(false);
            _page = Page.Dock;

            // 点的是「已经在全局页时的那一下」：主动回到上次选中的收纳区
            if (Current == null && App.Configs.Count > 0)
            {
                var back = App.Configs.FirstOrDefault(c => c.Id == _lastDockId) ?? App.Configs[0];
                _loading = true;
                DockList.SelectedItem = back;
                _loading = false;
            }

            LoadControls();
            Sync();
            FadeIn(DockScroll);
        }

        private void GlobalNav_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading || _navSync) return;

            CommitName(false);
            if (_page == Page.Global) return;

            _lastDockId = Current?.Id ?? _lastDockId;
            _loading = true;
            DockList.SelectedItem = null;
            _loading = false;

            _page = Page.Global;
            LoadGlobal();
            Sync();
            FadeIn(GlobalScroll);
        }

        /// <summary>标题栏那个小提示：一点就跳到全局页那张卡。</summary>
        private void RecoveryNudge_Click(object sender, RoutedEventArgs e)
        {
            GlobalNav.IsChecked = true;
        }

        // ---------------- 名称 ----------------
        //
        // 回车 / 「保存」落盘，Esc 放弃并离开输入框，点到别处（失焦）也落盘。
        // 校验只提醒不拦人：名称可以留空（面板上不显示标题），也可以重名。

        private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            NameHint.Visibility = string.IsNullOrEmpty(NameBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;
            if (_loading) return;

            var c = Current;
            if (c == null) return;

            _nameTarget = c;
            SetNameDirty(!string.Equals((NameBox.Text ?? "").Trim(), c.Name ?? "", StringComparison.Ordinal));
            UpdateNameMsg();
        }

        /// <summary>有待保存的改动 → 「保存」出现；没有 → 收起来。</summary>
        private void SetNameDirty(bool dirty)
        {
            if (NameCommit == null) return;
            NameCommit.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>名称下面那一行只在「重名」时出现，其余时候不占地方。</summary>
        private void UpdateNameMsg()
        {
            if (NameMsg == null) return;

            var c = _nameTarget ?? Current;
            string text = (NameBox.Text ?? "").Trim();

            bool dup = c != null && text.Length > 0 &&
                       App.Configs.Any(x => !ReferenceEquals(x, c) &&
                           string.Equals((x.Name ?? "").Trim(), text, StringComparison.OrdinalIgnoreCase));

            NameMsg.Text = dup ? "已有同名收纳区" : "";
            NameMsg.Visibility = dup ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NameCommit_Click(object sender, RoutedEventArgs e) => CommitName();

        private void NameBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitName();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                // 只退字不挪焦点，用户看不到任何变化，只会觉得这个键没用
                RevertName();
                LeaveNameBox();
                e.Handled = true;   // 别让 Esc 冒泡到窗口，否则整个设置窗会被关掉
            }
        }

        /// <summary>清空焦点最干净：指到列表会多出一圈焦点环，指到隐藏的「保存」又会弹回输入框。</summary>
        private void LeaveNameBox() => Keyboard.ClearFocus();

        /// <summary>失焦也算确认 —— 用户点左栏、点别处，打过的字不会白打。</summary>
        private void NameBox_LostFocus(object sender, RoutedEventArgs e) => CommitName(false);

        private void CommitName(bool announce = true)
        {
            var c = _nameTarget ?? Current;
            if (c == null) return;

            string text = (NameBox.Text ?? "").Trim();

            // 前后空格顺手去掉：名字是给人看的
            if (!string.Equals(text, NameBox.Text, StringComparison.Ordinal))
            {
                bool prev = _loading;
                _loading = true;
                NameBox.Text = text;
                _loading = prev;
                NameHint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (string.Equals(text, c.Name ?? "", StringComparison.Ordinal))
            {
                SetNameDirty(false);
                UpdateNameMsg();
                return;
            }

            c.Name = text;
            App.DockOf(c)?.SetName(text);
            App.SaveDebounced();
            SetNameDirty(false);
            UpdateNameMsg();
            SchedulePreview();
            if (announce) FlashHint("已改名");
        }

        private void RevertName()
        {
            // 用 _nameTarget 而不是 Current：用户可能打完字又点了左栏另一项
            var c = _nameTarget ?? Current;
            if (c == null) return;

            _loading = true;
            NameBox.Text = c.Name ?? "";
            _loading = false;

            NameHint.Visibility = string.IsNullOrEmpty(NameBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;
            SetNameDirty(false);
            UpdateNameMsg();
        }

        // ---------------- 左栏：重命名 / 右键 ----------------

        private DockConfig ItemUnder(object source)
        {
            var dep = source as DependencyObject;
            while (dep != null && !(dep is ListBoxItem))
                dep = VisualTreeHelper.GetParent(dep) ?? LogicalTreeHelper.GetParent(dep);
            return (dep as ListBoxItem)?.DataContext as DockConfig;
        }

        private static MenuItem Smi(string header, Action click)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => click();
            return mi;
        }

        private void RenameDock(DockConfig c)
        {
            if (c == null) return;

            string name = PromptWindow.Ask(this, "重命名收纳区", "名称", c.Name);
            if (name == null) return;

            c.Name = (name ?? "").Trim();
            App.DockOf(c)?.SetName(c.Name);
            App.SaveDebounced();

            if (ReferenceEquals(c, Current))
            {
                bool prev = _loading;
                _loading = true;
                NameBox.Text = c.Name;
                _loading = prev;
                UpdateNameMsg();
            }
            FlashHint("已重命名");
        }

        private void DockList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var c = ItemUnder(e.OriginalSource);
            if (c == null) return;

            DockList.SelectedItem = c;
            NameBox.Focus();
            NameBox.SelectAll();
        }

        private void DockList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var c = ItemUnder(e.OriginalSource);
            if (c == null) return;

            DockList.SelectedItem = c;
            _page = Page.Dock;
            LoadControls();
            Sync();

            var cm = new ContextMenu();
            cm.Items.Add(Smi("重命名…", () => RenameDock(c)));
            cm.Items.Add(Smi("新建（沿用外观）", () => NewDock(c)));
            cm.Items.Add(new Separator());
            cm.Items.Add(Smi("解散…", () =>
            {
                App.DisbandDock(App.DockOf(c), true);
                ReloadList();
            }));

            cm.PlacementTarget = DockList;
            cm.Placement = PlacementMode.MousePoint;
            cm.IsOpen = true;
            e.Handled = true;
        }

        // ---------------- 布局 ----------------

        private void ColSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            int n = (int)e.NewValue;
            if (n == c.Columns) return;

            c.Columns = n;
            UpdateLabels();
            Touch(d => d.ScheduleRefresh());
        }

        private void IconSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            c.IconSize = (int)e.NewValue;
            UpdateLabels();
            Touch(d => d.ScheduleRefresh());
        }

        // ---------------- 外观 ----------------

        private void Tint_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;
            if (!(sender is RadioButton rb) || !(rb.Tag is string hex)) return;

            c.ColorHex = hex;
            SetRgbSliders(hex);
            ColorValue.Text = hex;
            Touch(d => d.RefreshAppearance());
        }

        private void RgbToggle_Click(object sender, RoutedEventArgs e)
        {
            bool open = RgbPanel.Visibility != Visibility.Visible;
            RgbPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            RgbToggle.Content = open ? "收起 ⌃" : "自定义 ⌄";
        }

        private void RgbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            var col = Color.FromRgb((byte)RSlider.Value, (byte)GSlider.Value, (byte)BSlider.Value);
            c.ColorHex = $"#{col.R:X2}{col.G:X2}{col.B:X2}";
            RValue.Text = col.R.ToString();
            GValue.Text = col.G.ToString();
            BValue.Text = col.B.ToString();
            ColorValue.Text = c.ColorHex;
            MatchTint(c.ColorHex);
            Touch(d => d.ScheduleRefresh());
        }

        private void SetColorControls(string hex)
        {
            var col = PanelVisuals.Parse(hex, Colors.White);
            SetRgbSliders(hex);
            ColorValue.Text = $"#{col.R:X2}{col.G:X2}{col.B:X2}";
            MatchTint(hex);
        }

        private void SetRgbSliders(string hex)
        {
            var col = PanelVisuals.Parse(hex, Colors.White);
            bool prev = _loading;
            _loading = true;
            RSlider.Value = col.R;
            GSlider.Value = col.G;
            BSlider.Value = col.B;
            _loading = prev;
            RValue.Text = col.R.ToString();
            GValue.Text = col.G.ToString();
            BValue.Text = col.B.ToString();
        }

        /// <summary>当前底色命中预设就点亮那一格，自定义色则全部熄灭。</summary>
        private void MatchTint(string hex)
        {
            if (TintPanel == null) return;
            bool prev = _loading;
            _loading = true;
            foreach (var rb in TintPanel.Children.OfType<RadioButton>())
            {
                if (rb.Tag is string h)
                    rb.IsChecked = string.Equals(h, hex, StringComparison.OrdinalIgnoreCase);
            }
            _loading = prev;
        }

        private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            c.Opacity = e.NewValue / 100.0;
            UpdateLabels();
            Touch(d => d.ScheduleRefresh());
        }

        private void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            c.Radius = e.NewValue;
            UpdateLabels();
            Touch(d => d.ScheduleRefresh());
        }

        /// <summary>
        /// 「同步到所有」：把当前这块面板的某一项外观套用到其余全部。
        ///
        /// 按**对象引用**逐个比对，不按名字找 —— 收纳区允许重名，
        /// 用 `FirstOrDefault(d => d.Name == ...)` 那种写法会把重名的面板一起改掉，
        /// 而且改的还可能是用户没在看的另一块。
        ///
        /// 只写属性 + 让对应窗口重画，不碰位置、尺寸换算和桌面挂载那一套：
        /// 那些是之前几轮问题的发源地，这里一行都不动。
        /// </summary>
        private void SyncToAll_Click(object sender, RoutedEventArgs e)
        {
            var src = Current;
            if (src == null) return;
            if (!(sender is Button btn) || !(btn.Tag is string what)) return;

            int n = 0;
            foreach (var c in DockList.Items.OfType<DockConfig>())
            {
                if (ReferenceEquals(c, src)) continue;

                switch (what)
                {
                    case "icon": c.IconSize = src.IconSize; break;
                    case "color": c.ColorHex = src.ColorHex; break;
                    case "opacity": c.Opacity = src.Opacity; break;
                    case "radius": c.Radius = src.Radius; break;
                    default: return;
                }
                n++;

                var dock = App.DockOf(c);
                if (dock == null) continue;

                // 底色只换配色层；其余三项会改尺寸/圆角，整块重画一次最省事
                if (what == "color") dock.RefreshAppearance();
                else dock.ScheduleRefresh();
            }

            if (n > 0) App.SaveDebounced();
            SchedulePreview();
            FlashSync(btn, n);
        }

        /// <summary>按钮上给一句「已同步」，1.1 秒后恢复 —— 不然点完没有任何反馈。</summary>
        private void FlashSync(Button btn, int n)
        {
            if (btn == null) return;

            string label = n > 0 ? $"已同步 {n} 个" : "已是统一";
            btn.Content = label;
            btn.IsEnabled = false;

            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1100)
            };
            timer.Tick += (s, ev) =>
            {
                timer.Stop();
                btn.Content = "同步到所有";
                btn.IsEnabled = true;
            };
            timer.Start();
        }

        // ---------------- 行为 ----------------

        private void LockSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            c.Locked = LockSwitch.IsChecked == true;
            LockTag.Visibility = c.Locked ? Visibility.Visible : Visibility.Collapsed;
            Touch(d => d.RefreshCursor());
        }

        private void TitleSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            var c = Current;
            if (c == null) return;

            c.ShowTitle = TitleSwitch.IsChecked == true;
            Touch(d => d.RefreshAll());
        }

        // ---------------- 全局：开机自启 ----------------

        /// <summary>
        /// 开关的唯一出口：先问清楚，再动注册表，最后回读确认。
        ///
        /// 鼠标点击走 PreviewMouseLeftButtonDown —— 在这一下里把事件吃掉，
        /// 开关就不会先自己翻过去再被拨回来（以前点「取消」会看到它动了一下，
        /// 甚至停在新位置）。键盘空格走 Checked/Unchecked，那时已经翻过去了，
        /// 取消时由 <see cref="SetSwitch"/> 拨回来。
        /// </summary>
        private void ApplyAutoStart(bool on)
        {
            if (!on && !App.ConfirmDisableAutoStart())
            {
                SetSwitch(true);        // 反悔：开关回原位，注册表一个字节都没动
                return;
            }

            SetSwitch(on);
            App.AutoStart = on;

            // 写注册表可能被安全软件拦下，不能只凭开关的样子报「已开启」
            if (App.AutoStart != on)
            {
                SetSwitch(!on);
                FlashHint("设置失败，可能被安全软件拦住了", HintKind.Error);
                return;
            }

            FlashHint(on ? "开机自启已开启" : "开机自启已关闭");
        }

        /// <summary>只改开关的样子，不触发 AutoStartSwitch_Changed。</summary>
        private void SetSwitch(bool on)
        {
            if (AutoStartSwitch.IsChecked == on) return;

            bool prev = _loading;
            _loading = true;
            AutoStartSwitch.IsChecked = on;
            _loading = prev;
        }

        private void AutoStartSwitch_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // 只有「开 → 关」需要先问；点亮不需要拦。
            if (AutoStartSwitch.IsChecked != true) return;

            e.Handled = true;           // 这一下不给开关自己处理，它就不会先翻过去
            ApplyAutoStart(false);
        }

        private void AutoStartSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            ApplyAutoStart(AutoStartSwitch.IsChecked == true);
        }

        /// <summary>「解散时」怎么还回桌面。这是全局偏好，走 Prefs。</summary>
        private void RestoreSeg_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            if (!(sender is RadioButton rb)) return;
            if (!int.TryParse(rb.Tag as string, out int v)) return;

            Prefs.DisbandMode = (RestoreMode)v;
            Prefs.Save();
            FlashHint("解散时：" + rb.Content, HintKind.Info);
        }

        private void SetRestoreSeg()
        {
            if (RestoreSeg == null) return;

            int v = (int)Prefs.DisbandMode;
            foreach (var rb in RestoreSeg.Children.OfType<RadioButton>())
                rb.IsChecked = int.Parse((string)rb.Tag) == v;
        }

        // ---------------- 桌面图标 ----------------

        private void RefreshShortcutRow()
        {
            bool has = DesktopShortcut.Exists;

            ShortcutState.Text = has ? "已放到桌面" : "未创建";
            ShortcutState.ToolTip = has ? DesktopShortcut.Path : null;
            ShortcutBtn.Content = has ? "移除" : "创建";
        }

        private void Shortcut_Click(object sender, RoutedEventArgs e)
        {
            if (DesktopShortcut.Exists)
            {
                if (!DesktopShortcut.Remove())
                {
                    FlashHint("删除失败，请在桌面上手动删除", HintKind.Error);
                    return;
                }
                FlashHint("已从桌面移除");
            }
            else
            {
                if (!DesktopShortcut.Create())
                {
                    FlashHint("创建失败，请检查桌面是否可写", HintKind.Error);
                    return;
                }
                FlashHint("已放到桌面");
            }

            RefreshShortcutRow();
        }

        // ---------------- 收纳区增删 ----------------

        private void DeleteDock_Click(object sender, RoutedEventArgs e)
        {
            var c = Current;
            var dock = App.DockOf(c);
            if (c == null || dock == null) return;

            App.DisbandDock(dock, true);
            ReloadList();
        }

        /// <summary>
        /// 恢复默认：把外观参数一次性写回出厂值，名称、位置、里面的图标保持不变。
        /// 这是唯一一个「覆盖掉调了半天的东西、且没有撤销」的动作，先问一句。
        /// </summary>
        private void ResetDefaults_Click(object sender, RoutedEventArgs e)
        {
            var c = Current;
            if (c == null) return;

            bool go = NoticeWindow.Confirm(
                "恢复默认外观",
                "每行数量、图标大小、底色、不透明度、圆角、锁定、显示名称会回到出厂值。\n" +
                "名称、位置和里面的程序都不会动。\n\n" +
                "这一步不能撤销。",
                "恢复默认");

            if (!go) return;

            App.ApplyDefaults(c);
            App.DockOf(c)?.RefreshAll();
            App.SaveNow();

            LoadControls();
            FlashHint("已恢复默认");
        }

        private void NewDock_Click(object sender, RoutedEventArgs e) => NewDock(Current);

        /// <summary>
        /// 新建一个收纳区并选中它。<paramref name="template"/> 是「照谁的样子建」——
        /// 外观参数抄它，建完之后两边互不影响。
        /// </summary>
        private void NewDock(DockConfig template)
        {
            _page = Page.Dock;
            App.CreateDock(template);

            ReloadList();

            if (App.Configs.Count > 0)
                DockList.SelectedItem = App.Configs[App.Configs.Count - 1];

            FlashHint("已新建收纳区");

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_page != Page.Dock) return;
                NameBox.Focus();
                NameBox.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        // ---------------- 窗口 ----------------

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                // 兜底：名称框里的 Esc 自己会处理掉，但中文输入法可能先吃掉再冒出来
                if (NameBox.IsKeyboardFocusWithin)
                {
                    RevertName();
                    LeaveNameBox();
                    e.Handled = true;
                    return;
                }

                Close_Click(null, null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                Close_Click(null, null);
                e.Handled = true;
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            // 关窗前先把名称框里没按保存的字收下来 —— 关窗不能变成「丢弃」
            CommitName(false);
            App.SaveNow();
            Close();
        }

        // ---------------- 数据与恢复 ----------------
        //
        // 「一键找回」脚本不放在 exe 旁边：exe 可能在 Program Files（没写权限），
        // 被挪一下脚本就孤零零留在原地，而且没人会去翻程序目录。
        // 让用户自己挑一个记得住的地方 —— 桌面、文档、备份盘都行。

        private void MakeRecoveryCmd_Click(object sender, RoutedEventArgs e)
        {
            if (RecoveryFlow.Generate() == null) return;

            RefreshRecoveryHint();
        }

        private void RevealCmd_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_recPath)) return;
            App.RevealFile(_recPath);
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => App.OpenFolder(AppPaths.DataDir);

        private void OpenExeFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(AppBuild.ExePath);
                if (!string.IsNullOrEmpty(dir)) App.OpenFolder(dir);
            }
            catch { }
        }

        /// <summary>
        /// 恢复文件的状态：只看磁盘上有没有这个文件。
        /// 「文件在、但里面记的 exe 路径已经不对」是最阴险的一种 ——
        /// 出事那天双击才发现它什么也干不了，所以那种也按「没弄好」处理。
        ///
        /// 检查放到线程池：目录可能在网络盘、移动硬盘上，冷启动要等几百毫秒。
        /// </summary>
        private void RefreshRecoveryHint()
        {
            SetRecoveryState(RecState.Checking, null);

            Task.Run(() =>
            {
                string alive = Recovery.AliveCmdPath();
                bool stale = alive != null && Recovery.CmdIsStale();
                return new { alive, stale };
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        SetRecoveryState(RecState.Missing, null);
                        return;
                    }

                    var r = t.Result;
                    SetRecoveryState(
                        r.alive == null ? RecState.Missing : (r.stale ? RecState.Stale : RecState.Ready),
                        r.alive);
                }));
            });
        }

        private void SetRecoveryState(RecState state, string path)
        {
            _rec = state;
            _recPath = path;

            bool highlight = state == RecState.Missing || state == RecState.Stale;

            RecoveryBtn.Style = (Style)FindResource(highlight ? "BtnRecoveryOn" : "BtnSmGhost");
            RecoveryBtn.Content = state == RecState.Ready ? "重新生成" : "生成";
            RecoveryBtn.IsEnabled = state != RecState.Checking;
            RecoveryView.Visibility = state == RecState.Ready ? Visibility.Visible : Visibility.Collapsed;

            RecoveryNote.Text = state == RecState.Checking ? "检查中…"
                              : state == RecState.Ready ? "已生成"
                              : state == RecState.Stale ? "程序移动过，需要重新生成"
                              : "未生成";
            RecoveryNote.ToolTip = state == RecState.Stale
                ? "脚本还在：" + path + "\n但它找不到现在的 ZhuoNa 了"
                : state == RecState.Missing ? "程序崩溃等异常情况，双击它就能把图标放回桌面"
                : path;

            RecoveryNote.Foreground = (Brush)FindResource(
                state == RecState.Stale ? "DangerBrush"
                : state == RecState.Ready ? "Ink2Brush"
                : "Ink3Brush");

            DataDirText.Text = AppPaths.DataDir;
            DataDirText.ToolTip = AppPaths.DataDir;

            if (RecoveryNudge != null)
                RecoveryNudge.Content = state == RecState.Stale ? "恢复文件已失效" : "恢复文件未生成";

            Sync();
        }
    }
}
