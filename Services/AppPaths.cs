using System;
using System.IO;

namespace DeskDock.Services
{
    /// <summary>
    /// 程序自己的文件放在哪里。三类东西刻意分开：
    ///
    ///   · 用户数据（docks.json / prefs.json / 收纳区里的实物）→ 用户目录\ZhuoNa\
    ///   · 图标缓存（PNG，删了能按需重建）                      → %LOCALAPPDATA%\ZhuoNa\icons\
    ///   · 日志                                                  → 缓存目录下
    ///
    /// 为什么不放在 %APPDATA%：那里是清理软件的默认猎场。360 安全卫士的「电脑清理」
    /// 和「软件残留清理」、火绒的垃圾清理、CCleaner / Dism++ / IObit / Glary 的
    /// 「软件垃圾」规则都会扫 AppData；而 ZhuoNa 是绿色程序 —— 注册表里没有安装
    /// 记录，很容易被判成「某个已卸载软件的残留目录」整体清掉。
    /// 缓存被清无所谓，但那几个快捷方式是**真文件**，清掉就真没了。
    ///
    /// 为什么也不再放「文档」：很多人开着 OneDrive 备份文档，那里其实是
    /// %USERPROFILE%\OneDrive\文档。收纳区里的几百个快捷方式会被云端同步一遍 ——
    /// 占空间、拖慢同步、而且完全没必要（这些本来就是桌面上的东西）。
    /// 现在放在用户目录根下（用户目录\ZhuoNa，例如 C:\Users\你\ZhuoNa），
    /// 不在云端、也不在 AppData。
    /// 写不进去（策略锁死、家目录在只读盘）才逐级退到 .zhuona 和 AppData。
    /// </summary>
    internal static class AppPaths
    {
        /// <summary>当前数据目录名。</summary>
        private const string DirName = "ZhuoNa";

        /// <summary>
        /// 改名史：**DeskDock（≤1.4.x）→ PaneDesk（1.5.x）→ ZhuoNa（1.6.0 起）**。
        ///
        /// 按「新在前」排，迁移时取第一个真正存在的。只迁一个就够 ——
        /// 上一轮改名已经保证同一时刻至多存在一个旧目录；两个都在说明上一轮
        /// 改名中途失败过，那就优先认较新的那个（它里面的数据更完整）。
        /// </summary>
        private static readonly string[] LegacyDirNames = { "PaneDesk", "DeskDock" };

        private static string _dataDir;

        /// <summary>改名前那个实物仓的绝对路径。整棵目录改名之后，配置里的路径要按它改写。</summary>
        private static string _adoptedStoreRoot;

        /// <summary>
        /// 曾经属于我们的实物仓根（历史各代名字），配置里的绝对路径要按这些前缀改写。
        ///
        /// 第一条是这一轮「整目录改名」的旧位置；后面的固定写法是兜底 ——
        /// 万一改名那次只挪了目录、配置没来得及改（崩在中间），下次启动靠它们自愈。
        /// 调用方要跳过「与当前根相同」的项，否则会把路径改成一个空尾巴。
        /// </summary>
        public static string[] OldStoreRoots()
        {
            var list = new System.Collections.Generic.List<string>(3);

            if (!string.IsNullOrWhiteSpace(_adoptedStoreRoot)) list.Add(_adoptedStoreRoot);

            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    foreach (string old in LegacyDirNames)
                        list.Add(Path.Combine(home, old, "收纳区"));
                }
            }
            catch { }

            return list.ToArray();
        }

        /// <summary>最老那一代用的位置（%APPDATA%\DeskDock）。只为了搬东西和兼容旧路径。</summary>
        public static string LegacyDataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskDock");

        /// <summary>用户数据根目录。候选位置按「越安全越靠前」排，取第一个真的能写的。</summary>
        public static string DataDir
        {
            get
            {
                if (_dataDir != null) return _dataDir;

                TryRenameHomeDir();      // 先把旧名字的目录整棵改名，全有或全无

                foreach (string candidate in Candidates())
                {
                    if (!Usable(candidate)) continue;
                    _dataDir = candidate;
                    return candidate;
                }

                // 全都写不进去（极罕见）。仍然回到 AppData —— 程序至少能用，
                // 只是这部分文件有被清理软件盯上的风险。
                _dataDir = LegacyDataDir;
                try { Directory.CreateDirectory(_dataDir); } catch { }
                return _dataDir;
            }
        }

        /// <summary>
        /// 改名（DeskDock → PaneDesk → ZhuoNa）时数据目录也要跟着改 ——
        /// 否则用户目录里躺着一个跟自己装的东西对不上号的文件夹。
        ///
        /// 用 `Directory.Move` 整棵改名，**不用逐文件搬**：
        ///   · 同卷改名是 O(1)，几百个快捷方式也瞬间完成；
        ///   · 要么整棵过去、要么原样不动，不存在「搬了一半失败」；
        ///   · 失败（有文件被占用）就什么都不做，下面 Candidates 会把旧目录当备用，
        ///     程序照旧跑在旧路径上，下次启动再试。
        /// 逐文件搬最怕的正是那种一半一半：配置里的绝对路径会指向已经搬走的文件，
        /// 图标全变成白纸，比不改名糟得多。
        /// </summary>
        private static void TryRenameHomeDir()
        {
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(home)) return;

                string newDir = Path.Combine(home, DirName);
                if (Directory.Exists(newDir)) return;     // 已经迁过，或者本来就是新装的

                foreach (string legacy in LegacyDirNames)
                {
                    string oldDir = Path.Combine(home, legacy);

                    if (!Directory.Exists(oldDir)) continue;
                    if (!LooksLikeOurs(oldDir)) continue;  // 同名但不是我们的目录，一个字节都不碰

                    Directory.Move(oldDir, newDir);

                    // 记的是**改名前**那个路径 —— 配置里存的绝对路径前缀还是它，
                    // 拿新路径去比对一个都对不上（第一次改名就踩了这个坑：58 条图标路径全悬空）。
                    _adoptedStoreRoot = Path.Combine(oldDir, "收纳区");
                    Diag.Log("home dir renamed: " + oldDir + " -> " + newDir);
                    return;                                // 迁完一个就够，别再看更老的那代
                }
            }
            catch (Exception ex)
            {
                Diag.Log("home dir rename skipped (" + ex.GetType().Name + "): " + ex.Message);
            }
        }

        /// <summary>目录里有没有我们的东西。没有就说明只是同名文件夹，不能动。</summary>
        private static bool LooksLikeOurs(string dir)
        {
            try
            {
                return File.Exists(Path.Combine(dir, "docks.json"))
                    || File.Exists(Path.Combine(dir, "prefs.json"))
                    || Directory.Exists(Path.Combine(dir, "收纳区"))
                    || Directory.Exists(Path.Combine(dir, "store"));
            }
            catch { return false; }
        }

        private static string[] Candidates()
        {
            var list = new System.Collections.Generic.List<string>(7);
            string home = null;
            try { home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
            catch { }

            // 1) 用户目录\ZhuoNa —— 看得见、找得到，又不在 OneDrive 和 AppData 里。
            //    家目录不会被重定向到 OneDrive（被重定向的是文档 / 桌面 / 图片）。
            if (!string.IsNullOrWhiteSpace(home)) list.Add(Path.Combine(home, DirName));

            // 2) 改名失败时继续用旧目录（里面有我们的东西才认），别丢下用户的收纳区
            if (!string.IsNullOrWhiteSpace(home))
            {
                foreach (string legacy in LegacyDirNames)
                {
                    string oldDir = Path.Combine(home, legacy);
                    if (LooksLikeOurs(oldDir)) list.Add(oldDir);
                }
            }

            // 3) 隐藏点目录（家目录写不进去时的备选）
            if (!string.IsNullOrWhiteSpace(home))
            {
                list.Add(Path.Combine(home, ".zhuona"));
                list.Add(Path.Combine(home, ".panedesk"));
                list.Add(Path.Combine(home, ".deskdock"));
            }

            // 4) 老位置，最后的兜底
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrWhiteSpace(appData)) list.Add(Path.Combine(appData, "PaneDesk"));
            }
            catch { }
            list.Add(LegacyDataDir);

            return list.ToArray();
        }

        /// <summary>能不能在这儿落脚：建得出来，并且真的写得进去（只建目录验证不了写权限）。</summary>
        private static bool Usable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);

                string probe = Path.Combine(dir, ".writable");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        /// <summary>收纳区里的实物（快捷方式 / 拖进来的文件）住这儿。</summary>
        public static string StoreDir => Path.Combine(DataDir, "收纳区");

        /// <summary>图标缓存。可丢弃 —— 清掉之后下次用到会自动重新提取。</summary>
        public static string IconDir
        {
            get
            {
                string dir = Path.Combine(CacheDir, "icons");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        public static string ConfigFile => Path.Combine(DataDir, "docks.json");
        public static string PrefsFile => Path.Combine(DataDir, "prefs.json");

        /// <summary>
        /// 日志跟着缓存走（%LOCALAPPDATA%），不放文档 —— 那是给用户看数据的地方，
        /// 塞一份随时在长的 log.txt 只会让人困惑。
        /// </summary>
        public static string LogFile => Path.Combine(CacheDir, "log.txt");

        /// <summary>记「桌面快捷方式的图标是从哪一版 exe 抽的」，只在缓存里，丢了就重刷一次。</summary>
        public static string ShortcutStateFile => Path.Combine(CacheDir, "shortcut.state");

        /// <summary>%LOCALAPPDATA%\ZhuoNa。放缓存和日志：随时可以整个删掉，删了也能重建。</summary>
        private static string CacheDir
        {
            get
            {
                string dir = null;
                try
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        dir = Path.Combine(local, DirName);

                        // 改名前那份缓存（图标 PNG / log.txt / shortcut.state）整体挪过来。
                        // 丢了也没关系 —— 全是能重建的东西，所以失败就静默放着。
                        // 两代旧名都试，取第一个存在的。
                        if (!Directory.Exists(dir))
                        {
                            foreach (string legacy in LegacyDirNames)
                            {
                                string oldCache = Path.Combine(local, legacy);
                                if (!Directory.Exists(oldCache)) continue;

                                try { Directory.Move(oldCache, dir); }
                                catch { }
                                break;
                            }
                        }
                    }
                }
                catch { }

                if (dir == null) dir = DataDir;

                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        /// <summary>以前用过的数据目录。启动时逐个往新位置搬。</summary>
        public static string[] OldDataDirs()
        {
            var list = new System.Collections.Generic.List<string>(6);

            // 文档 与 %APPDATA% 下，两代旧名都算
            string docs = null, appData = null;
            try { docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); } catch { }
            try { appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } catch { }

            foreach (string legacy in LegacyDirNames)
            {
                // 1.2.x 及之前：文档\DeskDock / 文档\PaneDesk（开着 OneDrive 时实际落在 OneDrive 里）
                if (!string.IsNullOrWhiteSpace(docs)) list.Add(Path.Combine(docs, legacy));

                // 1.1.x 及之前：%APPDATA%\DeskDock / %APPDATA%\PaneDesk
                if (!string.IsNullOrWhiteSpace(appData)) list.Add(Path.Combine(appData, legacy));
            }

            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    list.Add(Path.Combine(home, ".panedesk"));
                    list.Add(Path.Combine(home, ".deskdock"));
                }
            }
            catch { }

            return list.ToArray();
        }

        /// <summary>这一轮真的搬过的旧实物根（配置里的路径要按这些前缀改写）。</summary>
        public static string[] MigratedStoreRoots { get; private set; } = new string[0];

        /// <summary>
        /// 把旧位置的数据整棵搬到当前 DataDir，返回搬过的旧实物根。
        ///
        /// 三条原则：
        ///   · 新位置已有同名文件就跳过 —— 绝不拿旧的覆盖用户现在在用的；
        ///   · 单个文件搬不动不影响别的，搬不动的留在原地（下次启动再试）；
        ///   · 只删空目录，删不掉就留着。
        ///
        /// 这一步是「1.2.x 把数据放在文档（= OneDrive）里」的收尾：搬到
        /// 用户目录之后，云端那边会跟着少掉一个目录。
        /// </summary>
        public static string[] MigrateOld()
        {
            var roots = new System.Collections.Generic.List<string>(2);
            string target = DataDir;

            foreach (string old in OldDataDirs())
            {
                if (Same(old, target)) continue;
                if (!Directory.Exists(old)) continue;

                // 只认「确实是我们的目录」：没有配置、也没有实物仓，就只是同名文件夹
                bool ours = File.Exists(Path.Combine(old, "docks.json"))
                            || File.Exists(Path.Combine(old, "prefs.json"))
                            || Directory.Exists(Path.Combine(old, "收纳区"))
                            || Directory.Exists(Path.Combine(old, "store"));
                if (!ours) continue;

                MoveFileIfMissing(Path.Combine(old, "docks.json"), ConfigFile);
                MoveFileIfMissing(Path.Combine(old, "prefs.json"), PrefsFile);

                foreach (string name in new[] { "收纳区", "store" })
                {
                    string src = Path.Combine(old, name);
                    if (!Directory.Exists(src)) continue;

                    MoveTree(src, StoreDir);
                    roots.Add(src);
                }

                // 旧目录：只收空的（里面还有搬不动的东西就留着）
                try
                {
                    if (Directory.Exists(old) && Directory.GetFileSystemEntries(old).Length == 0)
                        Directory.Delete(old);
                }
                catch { }

                Diag.Log("data migrated from " + old);
            }

            // 整目录改名过来的那个旧实物根也要算进来：目录树整体换了位置，
            // 配置里的绝对路径前缀同样得改（见 DockStore.NormalizePaths）。
            if (!string.IsNullOrWhiteSpace(_adoptedStoreRoot)) roots.Insert(0, _adoptedStoreRoot);

            MigratedStoreRoots = roots.ToArray();
            return MigratedStoreRoots;
        }

        private static void MoveFileIfMissing(string from, string to)
        {
            try
            {
                if (!File.Exists(from) || File.Exists(to)) return;
                File.Move(from, to);
            }
            catch (Exception ex)
            {
                Diag.Log("migrate file failed: " + from + " (" + ex.Message + ")");
            }
        }

        private static bool Same(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\'),
                    Path.GetFullPath(b).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>把一整棵目录树搬过去（同卷是改名，跨卷退化成拷贝 + 删除）。</summary>
        private static void MoveTree(string from, string to)
        {
            Directory.CreateDirectory(to);

            foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            {
                string rel = dir.Substring(from.Length).TrimStart('\\');
                try { Directory.CreateDirectory(Path.Combine(to, rel)); } catch { }
            }

            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                string rel = file.Substring(from.Length).TrimStart('\\');
                string dest = Path.Combine(to, rel);
                try
                {
                    if (File.Exists(dest)) continue;
                    File.Move(file, dest);
                }
                catch (Exception ex)
                {
                    Diag.Log("migrate file failed (" + ex.GetType().Name + ") " + file);
                }
            }

            // 旧目录：只收空的，有东西就留着
            try
            {
                foreach (string d in Directory.GetDirectories(from))
                    if (Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d);

                if (Directory.GetFileSystemEntries(from).Length == 0) Directory.Delete(from);
            }
            catch { }

            try
            {
                if (Directory.Exists(LegacyDataDir) && Directory.GetFileSystemEntries(LegacyDataDir).Length == 0)
                    Directory.Delete(LegacyDataDir);
            }
            catch { }

            CleanLegacyCache();
        }

        /// <summary>
        /// 旧位置只剩图标缓存和日志了。这两样是我们自己生成的、删了能重建，
        /// 一并收掉 —— 让 %APPDATA%\DeskDock 整个消失，省得被「软件残留清理」
        /// 当成某个已卸载程序的空壳翻出来。
        ///
        /// 只删本程序生成的 *.png 和 log.txt，不递归删目录：
        /// 万一用户往里放了自己的东西，宁可留一个目录，也不能连根拔。
        /// </summary>
        private static void CleanLegacyCache()
        {
            try
            {
                string icons = Path.Combine(LegacyDataDir, "icons");
                if (Directory.Exists(icons))
                {
                    foreach (string f in Directory.GetFiles(icons, "*.png"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                    if (Directory.GetFileSystemEntries(icons).Length == 0) Directory.Delete(icons);
                }

                string log = Path.Combine(LegacyDataDir, "log.txt");
                if (File.Exists(log)) File.Delete(log);

                if (Directory.Exists(LegacyDataDir) && Directory.GetFileSystemEntries(LegacyDataDir).Length == 0)
                    Directory.Delete(LegacyDataDir);
            }
            catch { }
        }
    }
}
