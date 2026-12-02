using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DeskDock.Models;
using DeskDock.Services;
using DeskDock.Views;
using Forms = System.Windows.Forms;

namespace DeskDock
{
    public partial class App : Application
    {
        public static List<DockConfig> Configs = new List<DockConfig>();
        private static readonly Dictionary<string, DockWindow> Docks = new Dictionary<string, DockWindow>();

        /// <summary>
        /// 从进程起来算起的时间轴，只进日志。排查「启动时卡几秒」全靠它。
        ///
        /// 用进程启动时间做基准，而不是自己 new 一个 Stopwatch：静态字段是懒初始化的，
        /// 第一次读到它的那一刻才开始计时，前面那一大段（运行时装载、JIT）会被记成 0ms，
        /// 正好把最想量的一段漏掉。
        /// </summary>
        private static long BootMs
        {
            get
            {
                try
                {
                    return (long)(DateTime.Now -
                        System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                }
                catch { return 0; }
            }
        }

        private Mutex _mutex;
        private Forms.NotifyIcon _tray;
        private Icon _trayIcon;
        private DispatcherTimer _watchdog;
        private DispatcherTimer _saveTimer;
        private DispatcherTimer _trimTimer;
        private SettingsWindow _settings;

        public static App Instance => (App)Current;

        // ---------------- 生命周期 ----------------

        protected override void OnStartup(StartupEventArgs e)
        {
            Diag.Log("[boot] onstartup @" + BootMs + "ms");

            // 一键找回：抢在所有东西前面。
            //
            // 这条命令的用途是「程序自己已经不正常了」—— 所以它不建窗口、不读配置、
            // 不抢单实例互斥量（否则上次崩溃留下的僵尸进程会把这次也叫回去），
            // 只把仓库里的文件搬回桌面，弹一句结果，然后退出。
            if (e.Args.Any(a => a.Equals("--restore-all", StringComparison.OrdinalIgnoreCase)))
            {
                RunRestoreAll();
                Shutdown();
                return;
            }

            // 渲染后端必须赶在第一个窗口创建之前定下来。
            //
            // WPF 默认走 D3D9 硬件渲染，代价是会把整套显卡用户态驱动拉进进程：
            // Intel 核显上实测 igc64 81MB + media_bin 32MB + igd9trinity 26MB +
            // igd9dxva 23MB + D3DCompiler 5MB ≈ 165MB 的文件映射。
            // 收纳区是纯静态画面 —— 没有 3D、没有动画、没有视频，软件渲染出来
            // 像素级一模一样，却能把这一整块连根卸掉。
            // 想看硬件渲染的对比数据，设 DESKDOCK_GPU=1 启动即可。
            if (Environment.GetEnvironmentVariable("ZHUONA_GPU") != "1"
                && Environment.GetEnvironmentVariable("PANEDESK_GPU") != "1"
                && Environment.GetEnvironmentVariable("DESKDOCK_GPU") != "1")
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

            base.OnStartup(e);

            // 先装令牌字典，再建任何窗口：控件模板全部走 DynamicResource 取色
            ThemeService.Apply();
            Diag.Log("[boot] theme ready @" + BootMs + "ms");

            DispatcherUnhandledException += (s, ex) =>
            {
                Diag.Log("UI-EX " + ex.Exception);
                ex.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
                Diag.Log("FATAL " + ex.ExceptionObject);

            _mutex = new Mutex(true, "DeskDock_SingleInstance_2F9A41", out bool created);
            if (!created)
            {
                MessageBox.Show("ZhuoNa 桌纳已经在运行了，请看任务栏右下角的托盘图标。", "ZhuoNa 桌纳");
                Shutdown();
                return;
            }

            // 常驻桌面、但只做“摆放图标”这一件小事：把进程优先级压到 BelowNormal，
            // 前台在跑游戏/渲染/编译时，调度器永远先让它们跑。
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                    System.Diagnostics.ProcessPriorityClass.BelowNormal;
            }
            catch { }

            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _saveTimer.Tick += (s, _) => { _saveTimer.Stop(); SaveNow(); };

            // 托盘图标排在最前面，其余启动工作全部让到后面。
            //
            // 原因是一次实测：开机后头几秒里，读配置 + 搬文件 + 建面板 + 逐个取图标
            // 会把 UI 线程占住四秒多（日志里 [layout] → [loaded] 就是这段空档）。
            // 图标如果在这个空档**之后**才创建，用户这几秒里右键它当然毫无反应；
            // 而这段时间恰好就是「重启完电脑，先去右下角点一下」的那几秒。
            // 所以顺序反过来：先把图标挂上去并让它完成一次注册 + 首帧，再去做重活。
            BuildTray();

            // 剩下的一整段排到队列末尾（Background 比输入消息低，中间有插队的余地），
            // BootRest 内部还会把每个收纳区拆成一拍一个，两次之间留出处理点击的机会。
            Dispatcher.BeginInvoke(new Action(BootRest), DispatcherPriority.Background);
        }

        /// <summary>托盘图标先挂上去之后，真正的启动工作。</summary>
        private void BootRest()
        {
            Diag.Log("[boot] boot-rest start @" + BootMs + "ms");

            // 旧版本把配置和「实物」都放在 %APPDATA%\DeskDock —— 那是清理软件的猎场
            // （360 的「软件垃圾 / 卸载残留」、火绒、CCleaner、Dism++ 都会扫）。
            // DeskDock 是绿色程序，注册表里没有安装记录，很容易被判成「某已卸载软件的
            // 残留目录」整体清掉，而里面躺着的是用户的快捷方式。所以整套搬到「文档」下面。
            AppPaths.MigrateOld();

            // 改名遗留：自启项还叫 PaneDesk / DeskDock 的，换成 ZhuoNa（用户本来开着才搬）。
            AdoptOldAutoStart();

            // 程序被挪过位置的话，把开机自启那条记录改成现在的路径。
            HealAutoStartPath();

            // 改名遗留：桌面上那个 PaneDesk.lnk / DeskDock.lnk 换成 ZhuoNa.lnk（不只改名，要重建指向）。
            DesktopShortcut.Migrate();

            // 桌面快捷方式是旧版本建的、或者 exe 换过位置：把图标位置补上。
            DesktopShortcut.Repair();

            // exe 换过一版：让桌面图标跟着重新抽一次，不然资源管理器一直用缓存里那张。
            DesktopShortcut.SyncIcon();

            Configs = ConfigStore.Load();

            // 文件搬走了，配置里可能还写着旧路径：把前缀改正过来。
            if (DockStore.NormalizePaths(Configs) > 0) SaveNow();

            if (Configs.Count == 0)
            {
                Configs.Add(CreateDefaultDock());

                // 首次运行立刻落盘一次。否则这个「示例收纳区」只活在内存里 ——
                // 新用户第一次打开、看一眼、直接从任务管理器结束进程（或者死机），
                // 下次启动又是全新的，看起来像「这程序存不住东西」。
                // 对外发版时这条尤其重要：第一印象不能靠用户「正常退出」才保住。
                SaveNow();
            }

            // 老配置里的图标当时只是「指向桌面文件的引用」，文件还在桌面上。
            // 启动时一次性把它们搬进各自收纳区的仓库 —— 这就是「整理桌面」本身。
            // 搬不动的（被占用）保持引用，下次启动再试，不会丢东西。
            MigrateToStore();

            // 迁移过来的目录没走 Import，补一份「这些文件是什么、别删」的说明。
            foreach (var cfg in Configs) DockStore.EnsureNoteFor(cfg.Id);

            IconService.PruneDisk();
            Diag.Log("[boot] config ready @" + BootMs + "ms");

            Diag.Log("startup, host=" + DesktopHost.Host + " (" + Native.ClassNameOf(DesktopHost.Host) + ")");
            DesktopHost.GetOrigin(out int ox, out int oy);
            Diag.Log("host origin=" + ox + "," + oy);
            DesktopHost.DumpHierarchy();

            StartWatchdog();
            StartMemoryWatch();

            // 收纳区一拍开一个：中间回到消息循环，所以这段时间里右键托盘、
            // 点桌面图标都不会被完全卡住。
            _pendingDocks = new Queue<DockConfig>(Configs.ToList());
            OpenNextDock();

            // 启动那一下要画全部图标，工作集是峰值；闲着之后把页还给系统。
            // 两秒后再做，避开启动时还在初始化的窗口。
            var once = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            once.Tick += (s, _) => { once.Stop(); MemTrim.Trim(); };
            once.Start();

            if (Environment.GetCommandLineArgs()
                .Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
            {
                ShowSettings();
                return;
            }

            ScheduleRecoveryPrompt();
        }

        /// <summary>启动时待创建的收纳区。一拍开一个，避免一次性占住 UI 线程。</summary>
        private Queue<DockConfig> _pendingDocks;

        private void OpenNextDock()
        {
            if (_pendingDocks == null || _pendingDocks.Count == 0)
            {
                _pendingDocks = null;
                return;
            }

            var cfg = _pendingDocks.Dequeue();
            OpenDock(cfg);
            Diag.Log("[boot] dock \"" + cfg.Name + "\" shown @" + BootMs + "ms");

            Dispatcher.BeginInvoke(new Action(OpenNextDock), DispatcherPriority.Background);
        }

        /// <summary>
        /// 「生成恢复文件」的提醒：第一次打开、以及每次更新 / 重装之后各一次。
        ///
        /// 这个文件的价值全在出事那一刻，但用户不可能到那时候才第一次听说它。
        /// 所以每次换了一份新 exe，给一次机会：一键生成（放桌面），或者这次不用。
        /// 「这次不用」不是「三十天后再问」—— 按天重复说明明是骚扰；说过一次就安静，
        /// 直到下一次更新 / 重装（判据见 AppBuild.Id）。已经有能用的脚本则不问了。
        /// </summary>
        private void ScheduleRecoveryPrompt()
        {
            if (!RecoveryFlow.ShouldAsk) return;

            // 等面板画完、用户看清界面之后再弹，别和启动抢同一帧。
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                try { RecoveryFlow.PromptIfNewBuild(); }
                catch (Exception ex) { Diag.Log("recovery prompt failed: " + ex.Message); }
            };
            timer.Start();
        }

        /// <summary>
        /// --restore-all 的实现：把收纳区的文件全搬回桌面，然后说清楚结果。
        ///
        /// 只搬不删，搬不动的逐个点名 —— 这句话很重要，否则用户看到
        /// 「部分失败」会以为文件已经没了，其实还在仓库里躺着。
        /// </summary>
        private static void RunRestoreAll()
        {
            int moved = Recovery.RestoreAll(out var stuck);

            var sb = new StringBuilder();
            if (moved == 0 && stuck.Count == 0)
            {
                sb.Append("收纳区里没有东西，桌面上本来就是全的。");
            }
            else
            {
                sb.Append("已把 ").Append(moved).Append(" 个快捷方式放回桌面。\n不会删除任何文件。");

                if (stuck.Count > 0)
                {
                    sb.Append("\n\n有 ").Append(stuck.Count).Append(" 个没能搬动（可能正被某个程序占用）：\n· ")
                      .Append(string.Join("\n· ", stuck))
                      .Append("\n\n它们还在收纳区里，一个都没丢：\n")
                      .Append(AppPaths.StoreDir)
                      .Append("\n\n关掉占用它的程序后，把文件从上面这个文件夹里复制回桌面即可。");
                }
            }

            MessageBox.Show(sb.ToString(), "ZhuoNa — 把收纳区的东西放回桌面",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// 把配置里「还留在桌面上的文件」搬进收纳区仓库。
        /// 只搬用户桌面上的真文件；程序目录、文件夹、已经搬过的都不动。
        /// </summary>
        private static void MigrateToStore()
        {
            bool changed = false;

            foreach (var cfg in Configs)
            {
                foreach (var item in cfg.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Path)) continue;
                    if (!DockStore.IsOnDesktop(item.Path)) continue;

                    string stored = DockStore.Import(cfg.Id, item.Path);
                    if (!string.Equals(stored, item.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        // 记下原路，解散时按原处放回去（老配置里没有这个字段，正好这时补上）
                        if (string.IsNullOrEmpty(item.Origin))
                            item.Origin = Path.GetDirectoryName(item.Path);

                        item.Path = stored;
                        changed = true;
                    }
                }
            }

            if (changed) SaveNow();
        }

        /// <summary>定时把空闲时的工作集还给系统（自己正在忙就跳过）。</summary>
        private void StartMemoryWatch()
        {
            // 10 秒看一次，但只在「闲着 + 工作集涨过水位」时才真的回收。
            // 回收之后工作集会随着零星访问慢慢爬回来（一次重绘能爬到 30~40MB），
            // 周期太长的话用户点开任务管理器看到的常常是爬升中的那个数。
            _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _trimTimer.Tick += (s, e) => MemTrim.TrimIfIdle();
            _trimTimer.Start();
        }

        /// <summary>设置窗关掉、界面大改之后叫一下：把刚扔掉的那批位图真正还给系统。</summary>
        public static void TrimMemory() => MemTrim.Trim();

        protected override void OnExit(ExitEventArgs e)
        {
            SaveNow();
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            if (_trayIcon != null)
            {
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            base.OnExit(e);
        }

        private static DockConfig CreateDefaultDock()
        {
            // 第一次运行：放在光标所在那块屏的右上角 —— 多显示器时，用户正在用的
            // 就是他眼睛盯着的那块屏，不能默认丢到主屏去。
            var wa = Native.WorkAreaAtCursor();

            var cfg = new DockConfig
            {
                Name = "AI",
                X = Math.Max(wa.Left, wa.Right - 560),
                Y = wa.Top + 120
            };
            cfg.Ver = DockDefaults.Ver;

            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sysdir = Environment.SystemDirectory;

            void Seed(string path, string name)
            {
                if (File.Exists(path)) cfg.Items.Add(new DockItemConfig(name, path));
            }

            Seed(Path.Combine(windir, "explorer.exe"), "资源管理器");
            Seed(Path.Combine(sysdir, "notepad.exe"), "记事本");
            Seed(Path.Combine(sysdir, "calc.exe"), "计算器");
            Seed(Path.Combine(sysdir, "cmd.exe"), "命令提示符");

            return cfg;
        }

        // ---------------- 收纳区管理 ----------------

        public static DockWindow OpenDock(DockConfig cfg)
        {
            if (Docks.TryGetValue(cfg.Id, out var exist)) return exist;

            var w = new DockWindow(cfg);
            Docks[cfg.Id] = w;
            w.Show();
            return w;
        }

        /// <summary>当前打开的收纳区窗口（对齐参考线要拿它们的矩形当基准）。</summary>
        public static System.Collections.Generic.IEnumerable<DockWindow> OpenDocks => Docks.Values;

        public static DockWindow DockOf(DockConfig cfg)
        {
            if (cfg == null) return null;
            return Docks.TryGetValue(cfg.Id, out var w) ? w : null;
        }

        /// <summary>最近被点过 / 操作过的收纳区。托盘里「新建收纳区」用它当模板。</summary>
        public static DockConfig LastTouched { get; private set; }

        public static void NoteTouched(DockConfig cfg)
        {
            if (cfg != null) LastTouched = cfg;
        }

        public static void CreateDock(DockConfig template = null)
        {
            // 新建在「鼠标所在的那块屏」，不是主屏。
            var wa = Native.WorkAreaAtCursor();

            string name = NextDockName();

            var cfg = new DockConfig
            {
                Name = name,

                // 目录名跟着名字走（网盘-3f8a1c），不再是一串 GUID —— 见 DockStore.NewId。
                // 已有收纳区的 Id 保持原样，所以老目录继续用，不会找不到东西。
                Id = DockStore.NewId(name),

                Ver = DockDefaults.Ver
            };

            // 新建的收纳区接着上一个的样子来：透明度、圆角、图标大小、每行数量、底色、
            // 是否显示名称全部照抄。第一个收纳区是用户一点点调顺眼的，第二个从默认值
            // 重新调一遍纯属浪费 —— 抄过来再单独微调才顺手。
            // 「锁定」不继承：新面板本来就该能拖，锁着开出来会让人以为程序卡住了。
            DockConfig src = template ?? LastTouched;
            if (src != null) InheritLook(src, cfg);

            // 外观抄完之后再定位：面板多大取决于图标大小和间距，
            // 先定位置就会按错误的尺寸居中。
            CenterInWorkArea(cfg, wa);

            Configs.Add(cfg);
            OpenDock(cfg);
            SaveNow();
            Instance._settings?.ReloadList();
            MemTrim.Trim();
        }

        /// <summary>
        /// 把新面板摆到工作区正中。
        ///
        /// 以前是「左上角 + 按数量斜着偏移 40」，连建几个会叠成一串阶梯，
        /// 每次都得先拖到中间。现在直接落在中间；尺寸按它自己将要长成的样子算
        /// （列数 × 格宽 + 两侧内边距），算出来的中心才对得上。
        /// </summary>
        private static void CenterInWorkArea(DockConfig cfg, Native.RECT wa)
        {
            double dpi = Native.SystemDpiScale();

            int cols = Math.Max(1, Math.Min(18, cfg.Columns));
            int rows = Math.Max(1, (cfg.Items.Count + cols - 1) / cols);

            double wDip = cols * DockMetrics.CellWidth(cfg.IconSize) + 2 * DockMetrics.PadX(cfg.IconSize);
            double hDip = rows * DockMetrics.CellHeight(cfg.IconSize) + 2 * DockMetrics.PadY(cfg.IconSize)
                          + (cfg.ShowTitle && !Prefs.HideAllTitles ? DockMetrics.TitleHeight : 0);

            double w = wDip * dpi;
            double h = hDip * dpi;
            double x = wa.Left + (wa.Width - w) / 2.0;
            double y = wa.Top + (wa.Height - h) / 2.0;

            // 面板比工作区还大（极端：18 列 × 128px）时贴左上，别让一半在屏外
            Native.ClampToMonitor(ref x, ref y, w, h);

            cfg.X = Math.Round(x);
            cfg.Y = Math.Round(y);
        }

        /// <summary>把一个收纳区的外观设置复制到另一个上。位置、名称、里面的东西都不动。</summary>
        private static void InheritLook(DockConfig from, DockConfig to)
        {
            to.Columns = from.Columns;
            to.IconSize = from.IconSize;
            to.Opacity = from.Opacity;
            to.ColorHex = from.ColorHex;
            to.Radius = from.Radius;
            to.ShowTitle = from.ShowTitle;
        }

        /// <summary>「新收纳区」、「新收纳区 2」…：重名了自动往后排，别让侧栏出现两个一样的名字。</summary>
        private static string NextDockName()
        {
            const string baseName = "新收纳区";
            var used = new HashSet<string>(Configs.Select(c => c.Name ?? ""), StringComparer.OrdinalIgnoreCase);
            if (!used.Contains(baseName)) return baseName;

            for (int i = 2; i < 100; i++)
            {
                string name = baseName + " " + i;
                if (!used.Contains(name)) return name;
            }
            return baseName + " " + DateTime.Now.ToString("HHmmss");
        }

        /// <summary>
        /// 设置复位：把「布局 / 外观 / 行为」全部恢复成出厂值。
        /// 名称、位置、里面的图标都不动 —— 那些是用户自己的东西，不是设置。
        /// </summary>
        public static void ApplyDefaults(DockConfig cfg)
        {
            if (cfg == null) return;
            cfg.Columns = DockDefaults.Columns;
            cfg.IconSize = DockDefaults.IconSize;
            cfg.Opacity = DockDefaults.Opacity;
            cfg.ColorHex = DockDefaults.ColorHex;
            cfg.Radius = DockDefaults.Radius;
            cfg.ShowTitle = true;
            cfg.Locked = false;
        }

        /// <summary>
        /// 解散收纳区 = 把东西放回桌面，然后把窗口和记录去掉。
        ///
        /// 「放回哪儿」由用户决定（这是本轮的第二个改动）：
        ///   · 放回原处 —— 从「桌面\工具\」收进来的就回「桌面\工具\」，桌面恢复成整理之前的样子；
        ///   · 放到桌面 —— 不管原来在哪，一律摊到桌面根目录，图省事的那种整理法。
        /// 第一次会弹一个二选一，勾了「以后都这样」就不再问（设置 → 行为 → 解散时 可以改回来）。
        ///
        /// 无论是哪种，都不会删除任何文件，也不会改名（撞名自动加 (2)）；
        /// 搬不动的（正被占用）留在仓库目录里并在结尾告诉你确切路径。
        ///
        /// 只是「引用」的图标（程序 exe、文件夹、桌面以外的文件）本来就没被搬动过，
        /// 解散自然也不需要还 —— 它们是「在这里多一个入口」，不是「从别处取走」。
        /// </summary>
        public static void DisbandDock(DockWindow w, bool confirm)
        {
            if (w == null) return;
            var cfg = w.Cfg;
            int n = cfg.Items.Count;

            // 「要还的东西」= 仓库里躺着的所有实物，包括给文件夹现造的那些 .lnk。
            // 早先把 .lnk 排除在外、解散时直接删掉 —— 那是错的：用户已经用惯了那一格，
            // 程序替他删掉，他就会觉得「东西没了」。现在一律搬回桌面，一个都不删。
            int stored = cfg.Items.Count(i => DockStore.IsInStore(i.Path) && File.Exists(i.Path));

            RestoreMode mode = Prefs.DisbandMode;

            if (confirm)
            {
                if (stored == 0)
                {
                    // 没有实物要还 —— 说得再细也没意义，一句确认就够。
                    string msg = n == 0
                        ? $"解散「{cfg.Name}」？\n\n里面没有东西。"
                        : $"解散「{cfg.Name}」？\n\n里面 {n} 个都是程序 / 文件夹的入口，解散后桌面不会有变化。";

                    if (MessageBox.Show(msg, "解散收纳区", MessageBoxButton.OKCancel,
                            MessageBoxImage.Question) != MessageBoxResult.OK)
                        return;
                }
                else if (mode == RestoreMode.Ask && !HasOriginSubfolder(cfg))
                {
                    // 收进来的东西原本就都在桌面根目录（或者老配置没记原处），
                    // 这时候「放回原处」和「放到桌面」结果完全一样 ——
                    // 给一个假选择只会让人以为选错了，不如直接说清楚。
                    string msg = $"解散「{cfg.Name}」？\n\n" +
                                 $"{stored} 个快捷方式放回桌面，文件名不变（撞名加 (2)）。" +
                                 "\n不会删除文件。";

                    if (MessageBox.Show(msg, "解散收纳区", MessageBoxButton.OKCancel,
                            MessageBoxImage.Question) != MessageBoxResult.OK)
                        return;

                    mode = RestoreMode.Origin;
                }
                else if (mode == RestoreMode.Ask)
                {
                    bool remember;
                    var picked = ChoiceWindow.Ask(
                        "解散「" + cfg.Name + "」？",
                        BuildRestoreBody(stored),
                        true, out remember);

                    if (picked == null) return;      // 取消：面板和文件都不动
                    mode = picked.Value;

                    if (remember)
                    {
                        Prefs.DisbandMode = mode;
                        Prefs.Save();
                    }
                }
                else
                {
                    // 上次勾了「以后别再问」，但仍然确认一次 —— 解散是不可撤销的
                    string target = mode == RestoreMode.Origin ? "放回原处" : "放到桌面";

                    string msg = $"解散「{cfg.Name}」？\n\n" +
                                 $"{stored} 个快捷方式会{target}，不会删除文件。";

                    if (MessageBox.Show(msg, "解散收纳区", MessageBoxButton.OKCancel,
                            MessageBoxImage.Question) != MessageBoxResult.OK)
                        return;
                }
            }

            // confirm = false 直接从代码里调用时，没问过就不可能拿到 Ask
            if (mode == RestoreMode.Ask) mode = RestoreMode.Origin;

            int restored = 0;
            var stuck = new List<string>();
            foreach (var item in cfg.Items.ToList())
            {
                if (!DockStore.IsInStore(item.Path)) continue;

                // 文件夹快捷方式没有「原处」（.lnk 是我们现造的），一律落桌面根目录；
                // 两种模式对它结果相同，所以直接用 Desktop。
                string origin = item.Link ? null : item.Origin;
                var landing = item.Link ? RestoreMode.Desktop : mode;

                if (DockStore.RestoreToDesktop(item.Path, origin, landing) != null) restored++;
                else stuck.Add(Path.GetFileName(item.Path));
            }
            DockStore.DropDir(cfg.Id);

            Configs.Remove(cfg);
            Docks.Remove(cfg.Id);
            w.Close();
            SaveNow();
            Instance._settings?.ReloadList();
            MemTrim.Trim();

            if (stuck.Count > 0)
            {
                MessageBox.Show(
                    "有 " + stuck.Count + " 个文件没能放回桌面（可能正被占用）：\n· " +
                    string.Join("\n· ", stuck) +
                    "\n\n它们还在收纳区的仓库目录里，没有丢：\n" +
                    Path.Combine(DockStore.RootDir, cfg.Id) +
                    "\n\n关掉占用它的程序后，把文件从上面这个目录里复制回桌面即可。",
                    "解散收纳区", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (restored > 0)
            {
                Diag.Log("disband " + cfg.Name + ": restored " + restored + " (" + mode + ")");
            }
        }

        /// <summary>
        /// 有没有「从桌面子文件夹收进来」的实物。只有存在这种项时，
        /// 「放回原处」和「放到桌面」才是两条不同的路，才值得问用户。
        /// </summary>
        private static bool HasOriginSubfolder(DockConfig cfg)
        {
            return cfg.Items.Any(i =>
                DockStore.IsInStore(i.Path) &&
                !string.IsNullOrWhiteSpace(i.Origin) &&
                Directory.Exists(i.Origin) &&
                !DockStore.IsDesktopRoot(i.Origin));
        }

        /// <summary>
        /// 二选一弹窗里那段说明。只留三样东西：几个东西、两个选项的差别、后果。
        /// 不再区分「原件」和「文件夹快捷方式」—— 两者解散时都搬回桌面，
        /// 对用户来说就是同一件事：东西都回来了，一个都没少。
        /// </summary>
        private static string BuildRestoreBody(int stored)
        {
            var sb = new StringBuilder();
            sb.Append(stored).Append(" 个快捷方式，放回哪里？");
            sb.Append("\n不会删除任何文件。");
            return sb.ToString();
        }

        public static void ShowSettings()
        {
            if (Instance._settings != null)
            {
                Instance._settings.Activate();
                Instance._settings.Topmost = true;
                Instance._settings.Topmost = false;
                Instance._settings.ReloadList();
                return;
            }

            var win = new SettingsWindow();
            Instance._settings = win;
            win.Closed += (s, e) =>
            {
                Instance._settings = null;
                // 设置窗里那套预览控件、几十个图标位图到这里才算真正没人引用，
                // 关窗后收一次，把这几 MB 立刻还给系统，而不是等下一次 GC。
                TrimMemory();
            };
            win.Show();
        }

        // ---------------- 保存 ----------------

        public static void SaveDebounced()
        {
            var t = Instance._saveTimer;
            if (t == null) return;
            t.Stop();
            t.Start();
        }

        public static void SaveNow()
        {
            ConfigStore.Save(Configs);
        }

        public static void Quit()
        {
            SaveNow();
            Instance.Shutdown();
        }

        // ---------------- 看门狗 ----------------
        // 资源管理器重启会销毁桌面宿主，收纳区窗口一起没了，这里自动重建。

        private void StartWatchdog()
        {
            // 1 秒一拍。这里只做"看一眼、不对就纠"，正常情况下一帧 SetWindowPos 都不发
            // （判据见 DesktopHost.EnsureZOrder）。以前是 2 秒，且每次无条件重排 z 序 ——
            // 多个收纳区会互相顶替，透明窗口每次重排都要重新合成，看起来就是一闪一闪。
            _watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _watchdog.Tick += (s, e) => WatchdogTick();
            _watchdog.Start();
        }

        private void WatchdogTick()
        {
            try
            {
                bool needRebuild = false;

                foreach (var pair in Docks.ToList())
                {
                    var w = pair.Value;
                    var hwnd = w.Handle;
                    if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd))
                    {
                        needRebuild = true;
                        break;
                    }

                    // 窗口还在建（Show 了但布局没走完），这一拍先不理它
                    if (!w.IsLoaded) continue;

                    // 「显示桌面」（Win+D）、锁屏、某些全屏程序退出，都可能把收纳区
                    // 最小化或藏起来。WPF 的透明窗口一旦最小化就什么都不画 ——
                    // 用户看到的就是「有几个收纳区消失了」，而且不会自己回来。
                    // 这里当场救回来：显示 + 重新挂桌面 + 把位置写回去。
                    if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd))
                    {
                        Diag.Log("watchdog restore " + w.Cfg.Name +
                                 " (visible=" + Native.IsWindowVisible(hwnd) +
                                 " iconic=" + Native.IsIconic(hwnd) + ")");
                        w.RestoreDesktopLayer();
                        continue;
                    }

                    // 窗口状态全都正常 —— 可见、没最小化、owner 还挂在桌面上 ——
                    // 但实际画面上被壁纸/图标层盖住了。这种情况只有真的去问
                    // 「这个像素上是谁」才能发现，光看窗口属性永远看不出来。
                    // 「Win+D 之后有几个收纳区不见了」「点一下桌面刷新又冒出来」
                    // 都是这一种：桌面那层的窗口顺序被重排过，面板被压到了壁纸下面。
                    if (DesktopHost.IsCoveredByDesktopLayer(hwnd))
                    {
                        Diag.Log("covered by desktop layer: " + w.Cfg.Name + "（提到桌面层顶边）");
                        DesktopHost.RaiseAboveDesktopLayer(hwnd);
                        continue;
                    }

                    if (!DesktopHost.IsHealthy(hwnd))
                    {
                        Diag.Log("re-attach " + w.Cfg.Name);
                        if (!DesktopHost.Attach(hwnd))
                        {
                            // 连 owner 都挂不上（极端情况）：至少把 z 序压在桌面层，
                            // 否则它会留在 z 序最顶上，也就是「跑到其他软件前面」。
                            Diag.Log("attach returned false, fallback to z-order pin: " + w.Cfg.Name);
                            DesktopHost.EnsureZOrder(hwnd);
                        }
                        w.ApplyPosition();
                    }
                    else
                    {
                        DesktopHost.EnsureZOrder(hwnd);
                    }
                }

                if (needRebuild)
                {
                    Diag.Log("rebuild all docks");
                    foreach (var w in Docks.Values.ToList())
                    {
                        try { w.Close(); } catch { }
                    }
                    Docks.Clear();

                    foreach (var cfg in Configs.ToList()) OpenDock(cfg);
                }

                LogStateSnapshot();
            }
            catch (Exception ex)
            {
                Diag.Log("watchdog " + ex.Message);
            }
        }

        private string _lastSnapshot;

        /// <summary>
        /// 全部收纳区的状态快照，变化时才写一行。
        ///
        /// 必须覆盖**每一个**面板：以前只取 `Docks.Values.First()`，而那恰好是位置
        /// 最靠上、最不容易出问题的那个 —— 于是「另外几个不见了」的时候日志一片安静，
        /// 排查时差点被自己骗过去（会误以为窗口状态根本没变）。
        /// </summary>
        private void LogStateSnapshot()
        {
            if (!Diag.Enabled || Docks.Count == 0) return;

            var sb = new System.Text.StringBuilder();
            foreach (var w in Docks.Values)
            {
                IntPtr h = w.Handle;
                if (h == IntPtr.Zero)
                {
                    sb.Append(w.Cfg.Name).Append("=nowin|");
                    continue;
                }

                Native.GetWindowRect(h, out Native.RECT r);
                sb.Append(w.Cfg.Name).Append('=')
                  .Append(r.Left).Append(',').Append(r.Top)
                  .Append(" v").Append(Native.IsWindowVisible(h) ? '1' : '0')
                  .Append(" m").Append(Native.IsIconic(h) ? '1' : '0')
                  .Append(" c").Append(Native.IsCloaked(h) ? '1' : '0')   // DWM 遮起来了
                  .Append('|');
            }
            sb.Append(" fg=").Append(Native.ClassNameOf(Native.GetForegroundWindow()));

            string snap = sb.ToString();
            if (snap == _lastSnapshot) return;
            _lastSnapshot = snap;
            Diag.Log("state " + snap);
        }

        // ---------------- 托盘 ----------------

        /// <summary>
        /// 托盘图标。菜单不在这里建 —— 见 TrayMenu 的注释。
        /// </summary>
        private void BuildTray()
        {
            _trayIcon = CreateTrayIcon();
            _tray = new Forms.NotifyIcon
            {
                Icon = _trayIcon,
                Text = "ZhuoNa 桌纳",
                Visible = true
            };

            // 右键菜单用 WPF 自己画（TrayMenu），不用 WinForms 的 ContextMenuStrip。
            //
            // 实测：`new ContextMenuStrip()` 在这台机器上要 2.7 秒 —— 它会把整套
            // ToolStrip 的主题、字体、渲染器初始化一遍，还都发生在 UI 线程上。
            // 以前启动流程里就有这一步，于是「开机后头三秒右键图标毫无反应」。
            // WPF 的控件库启动时本来就装好了，菜单出来只要几毫秒。
            _tray.MouseUp += (s, e) =>
            {
                if (e.Button == Forms.MouseButtons.Right)
                    TrayMenu.ShowAtCursor();
            };
            _tray.DoubleClick += (s, e) => ShowSettings();

            Diag.Log("[boot] tray ready @" + BootMs + "ms");
        }

        /// <summary>
        /// 打开收纳区的实物目录。用户问「我的快捷方式到底去哪了」的时候，
        /// 与其解释一堆路径，不如把文件夹直接摆到他面前 —— 顺便也方便他自己备份。
        /// </summary>
        public static void OpenStoreFolder() => OpenFolder(AppPaths.StoreDir);

        /// <summary>托盘菜单用：把所有收纳区一起锁上 / 解锁。</summary>
        public static void SetAllLocked(bool locked)
        {
            foreach (var c in Configs) c.Locked = locked;
            foreach (var w in Docks.Values) w.RefreshAll();
            SaveNow();
        }

        /// <summary>托盘菜单用：把每个收纳区的图标缓存都丢掉重取（程序换了图标才需要）。</summary>
        public static void RefreshAllIcons()
        {
            IconService.ClearMemory();
            foreach (var w in Docks.Values) w.RefreshIcons();
            MemTrim.Trim();
        }

        /// <summary>开机自启的当前状态（读注册表）。</summary>
        public static bool AutoStart
        {
            get { return IsAutoStartEnabled(); }
            set { SetAutoStart(value); }
        }

        /// <summary>
        /// 关掉开机自启前的确认。
        ///
        /// 设置里的开关和托盘右键菜单都调这一个 —— 两条路都是「我以为只是取消一个勾」，
        /// 后果一模一样（下次开机连托盘图标都没有），说的话就不该有两套。
        /// </summary>
        public static bool ConfirmDisableAutoStart()
        {
            return NoticeWindow.Confirm(
                "关闭开机自启",
                "关闭后，下次开机 ZhuoNa 不会自动运行：\n\n" +
                "· 桌面上的收纳区不会出现；\n" +
                "· 托盘图标也不会出现。\n\n" +
                "东西没有被删除。想恢复，双击 ZhuoNa 或桌面上的快捷方式即可。\n" +
                "以后想开回来，再把这个勾打开就行。",
                "仍然关闭");
        }

        /// <summary>写注册表被拦下时统一的口径（两处入口共用）。</summary>
        public static void ShowAutoStartFailed()
        {
            NoticeWindow.Info(
                "没能改成功",
                "系统没有接受这次修改，通常是安全软件拦了注册表。\n\n" +
                "可以到「设置 → 全局设置 → 开机自启」再试一次，或者在安全软件里放行 ZhuoNa。");
        }

        /// <summary>所有收纳区是不是都锁着。没建过收纳区时算「没锁」。</summary>
        public static bool AllLocked
        {
            get { return Configs.Count > 0 && Configs.All(c => c.Locked); }
        }

        /// <summary>在资源管理器里打开一个文件夹。设置窗的「数据目录」也用它。</summary>
        public static void OpenFolder(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + dir + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Diag.Log("open folder failed: " + ex.Message);
            }
        }

        /// <summary>在资源管理器里选中一个文件（生成脚本后「打开所在文件夹」用）。</summary>
        public static void RevealFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select,\"" + path + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Diag.Log("reveal file failed: " + ex.Message);
            }
        }

        private static Icon CreateTrayIcon()
        {
            // 直接用 exe 里那份 Assets\ZhuoNa.ico，别在这儿另画一遍 ——
            // 以前托盘是手画的「四个点」，和桌面/任务栏/设置窗里的那张脸完全不同，
            // 用户看到的就是「右下角那个图标不统一」。
            //
            // 按系统托盘的实际像素取帧：100% 取 16，150% 取 24，200% 取 32，
            // 每档都在 ico 里，所以不会出现缩放后的糊边。
            try
            {
                var info = GetResourceStream(new Uri("pack://application:,,,/Assets/ZhuoNa.ico"));
                if (info?.Stream != null)
                {
                    using (info.Stream)
                        return new Icon(info.Stream, Forms.SystemInformation.SmallIconSize);
                }
            }
            catch (Exception ex)
            {
                Diag.Log("tray icon: " + ex.Message);
            }

            // 兜底：退回到 exe 自己的图标，至少还是同一张脸
            try
            {
                var exe = Icon.ExtractAssociatedIcon(AppBuild.ExePath);
                if (exe != null) return exe;
            }
            catch { }

            return (Icon)SystemIcons.Application.Clone();
        }

        // ---------------- 开机自启 ----------------

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "ZhuoNa";

        /// <summary>
        /// 历史各代的自启项名（新在前）。改名史：DeskDock → PaneDesk → ZhuoNa。
        /// 启动时把用户「开着自启」这个选择搬过来。
        /// </summary>
        private static readonly string[] OldRunNames = { "PaneDesk", "DeskDock" };

        private static string ExePath => AppBuild.ExePath;

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        private static void SetAutoStart(bool on)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) key.SetValue(RunName, "\"" + ExePath + "\"");
                else key.DeleteValue(RunName, false);
            }
            catch { }
        }

        /// <summary>
        /// 自启项里记的是 exe 的绝对路径 —— 用户把程序挪到别处（很常见：先解压到下载
        /// 文件夹，用顺手了再拖到桌面）之后，那条记录就指向一个不存在的文件，
        /// 开机时 Windows 静静跳过，用户只会觉得「怎么突然不自启了」。
        ///
        /// 这里在启动时顺手改正：只在**本来就开着自启**的前提下改，不替用户打开；
        /// 写失败也不吭声 —— 大不了下次开机不启动，用户手动打开一次就又改好了。
        /// </summary>
        /// <summary>
        /// 改名遗留：开机自启那条记录还叫 DeskDock / PaneDesk 的，换成 ZhuoNa。
        ///
        /// 只在用户**本来开着自启**时搬（旧值存在 = 开着）。没开过就什么都不做 ——
        /// 改名不该变成「帮你把自启打开了」。搬的顺序是先写新的、再删旧的：
        /// 万一删不掉，最多是两条记录指向同一个 exe，开机照样只启动一次。
        /// </summary>
        private static void AdoptOldAutoStart()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (key == null) return;

                foreach (string old in OldRunNames)
                {
                    string val = key.GetValue(old) as string;
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (!string.IsNullOrWhiteSpace(key.GetValue(RunName) as string))
                    {
                        key.DeleteValue(old, false);     // 新的已经有了，旧的纯属重复
                        continue;
                    }

                    key.SetValue(RunName, "\"" + ExePath + "\"");
                    key.DeleteValue(old, false);
                    Diag.Log("autostart adopted: " + old + " -> " + RunName);
                }
            }
            catch (Exception ex)
            {
                Diag.Log("autostart adopt failed: " + ex.Message);
            }
        }

        private static void HealAutoStartPath()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (key == null) return;

                string saved = key.GetValue(RunName) as string;
                if (string.IsNullOrWhiteSpace(saved)) return;    // 本来就没开，别自作主张

                string now = "\"" + ExePath + "\"";
                if (string.Equals(saved.Trim(), now, StringComparison.OrdinalIgnoreCase)) return;

                key.SetValue(RunName, now);
                Diag.Log("autostart path healed: " + saved + " -> " + now);
            }
            catch (Exception ex)
            {
                Diag.Log("autostart heal failed: " + ex.Message);
            }
        }
    }
}
