using System;
using System.IO;

namespace DeskDock.Services
{
    /// <summary>
    /// 桌面上那个指向 ZhuoNa.exe 的快捷方式。
    ///
    /// 程序平时藏在托盘里，没有窗口、没有任务栏按钮，用户想再打开它只有两条路：
    /// 去右下角找托盘图标（可能被折叠进「^」里），或者翻到 exe 所在的文件夹。
    /// 放一个快捷方式在桌面，是第三种、也是最不用记的那条。
    ///
    /// 路径用 DesktopDirectory 而不是自己拼 %USERPROFILE%\Desktop：
    /// 桌面被重定向到 OneDrive 的机器上，后者是空的。
    /// </summary>
    internal static class DesktopShortcut
    {
        public static string Path
        {
            get
            {
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "ZhuoNa.lnk");
            }
        }

        /// <summary>
        /// 历史各代建的那个快捷方式（新在前）。改名时要换成新的，别在桌面留好几个。
        /// 改名史：DeskDock.lnk → PaneDesk.lnk → ZhuoNa.lnk。
        /// </summary>
        public static string[] OldPaths
        {
            get
            {
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                return new[]
                {
                    System.IO.Path.Combine(desk, "PaneDesk.lnk"),
                    System.IO.Path.Combine(desk, "DeskDock.lnk")
                };
            }
        }

        public static bool Exists
        {
            get { try { return File.Exists(Path); } catch { return false; } }
        }

        /// <summary>创建快捷方式，并把它指向 exe 自带的图标。</summary>
        public static bool Create()
        {
            try
            {
                bool ok = ShellLink.Create(Path, AppBuild.ExePath, "ZhuoNa 桌纳",
                                           AppBuild.ExePath, 0);

                // 让资源管理器别拿缓存里的旧图标糊弄过去
                if (ok)
                {
                    Native.NotifyItem(Path);
                    Native.NotifyIconRefresh();
                }
                return ok;
            }
            catch (Exception ex)
            {
                Diag.Log("desktop shortcut create failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 修一个「建出来了但没脸」的快捷方式。
        ///
        /// 1.2.0 建的那批 .lnk 没写图标位置，桌面上是一张白纸。
        /// 这里只补图标位置，**目标路径一个字节都不改** —— 用户可能把 exe 放在
        /// 别处（发布目录、D 盘、移动硬盘），我们凭什么替他改指向。
        /// 目标已经不在了就什么都不做：那是用户该自己决定的事。
        /// </summary>
        public static void Repair()
        {
            try
            {
                if (!Exists) return;

                string target = ShellLink.TargetOf(Path);
                if (string.IsNullOrWhiteSpace(target) || !File.Exists(target)) return;

                if (string.Equals(ShellLink.IconOf(Path), target, StringComparison.OrdinalIgnoreCase))
                    return;

                if (ShellLink.Create(Path, target, "ZhuoNa 桌纳", target, 0))
                {
                    Diag.Log("desktop shortcut icon repaired -> " + target);
                    Native.NotifyItem(Path);
                    Native.NotifyIconRefresh();
                }
            }
            catch (Exception ex)
            {
                Diag.Log("desktop shortcut repair failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 程序换了一版，快捷方式上的图标要跟着换。
        ///
        /// .lnk 里只记着「去哪个 exe 的第几个图标」这条路，本身不含图。exe 被同名覆盖后，
        /// 资源管理器仍然拿缓存里那张老图 —— 用户看到的就是「图标怎么没改」。
        /// 唯一能叫醒它的办法是把这个 .lnk 原样重写一遍：文件时间变了，它才会重新去 exe 里抽图标。
        ///
        /// 只处理「指向当前这个 exe」的快捷方式；用户把 exe 挪走或自己改过指向的，一律不碰。
        /// </summary>
        public static void SyncIcon()
        {
            try
            {
                if (!Exists) return;

                string target = ShellLink.TargetOf(Path);
                if (string.IsNullOrWhiteSpace(target) || !File.Exists(target)) return;

                string me = AppBuild.ExePath;
                if (!string.Equals(System.IO.Path.GetFullPath(target),
                                    System.IO.Path.GetFullPath(me),
                                    StringComparison.OrdinalIgnoreCase))
                    return;

                string stamp = File.GetLastWriteTimeUtc(me).Ticks.ToString();

                try
                {
                    if (File.Exists(AppPaths.ShortcutStateFile) &&
                        File.ReadAllText(AppPaths.ShortcutStateFile).Trim() == stamp)
                        return;
                }
                catch { }

                if (ShellLink.Create(Path, target, "ZhuoNa 桌纳", target, 0))
                {
                    try { File.WriteAllText(AppPaths.ShortcutStateFile, stamp); } catch { }
                    Native.NotifyItem(Path);
                    Native.NotifyIconRefresh();
                    Diag.Log("[shortcut] icon synced to " + stamp);
                }
            }
            catch (Exception ex)
            {
                Diag.Log("[shortcut] icon sync failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 改名遗留：桌面上还叫 DeskDock.lnk / PaneDesk.lnk 的那个，换成 ZhuoNa.lnk。
        ///
        /// 只把文件改个名不够 —— .lnk 内部写死了目标 exe 的路径，改名之后它还指向
        /// 老的 exe，那个文件已经不存在了，双击就是「找不到项目」。
        /// 所以是「按新名字重建一份，成功后再删旧的」；重建失败就把旧的留着，
        /// 用户至少还有个能点的东西，下次启动再试。
        /// </summary>
        public static void Migrate()
        {
            try
            {
                foreach (string old in OldPaths)
                {
                    if (!File.Exists(old)) continue;

                    if (Exists)
                    {
                        // 新的已经有了，旧的纯属重复
                        if (!TryDelete(old))
                            Diag.Log("desktop shortcut old kept (busy): " + old);
                        Native.NotifyIconRefresh();
                        continue;
                    }

                    if (Create())
                    {
                        // 注意：Create() 里发过 SHCNE_ASSOCCHANGED 全局广播，资源管理器
                        // 会立刻重扫桌面、把所有 .lnk 打开一遍重取图标。这时候去删旧文件
                        // 很容易撞上共享冲突 —— 之前那次 catch 一吞，桌面上就留下两个图标。
                        if (!TryDelete(old))
                            Diag.Log("desktop shortcut old kept (busy): " + old);
                        Diag.Log("desktop shortcut migrated -> " + Path);
                    }
                    else
                    {
                        break;                   // 建不出来就一个都别删
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.Log("desktop shortcut migrate failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 删一个文件，撞上占用就等一会儿再试。
        ///
        /// 目标通常是桌面上那个旧 .lnk。资源管理器重建图标缓存时会短暂打开它，
        /// 直接用 File.Delete 有概率失败。三次、每次 120ms 足够等过那一阵，
        /// 而且只有在真的删不掉时才会付出这点延迟。
        /// 实在删不掉也不要紧：这个方法每次启动都会跑，下次再清。
        /// </summary>
        private static bool TryDelete(string path)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    File.Delete(path);
                    if (!File.Exists(path)) return true;
                }
                catch { }
                System.Threading.Thread.Sleep(120);
            }
            return !File.Exists(path);
        }

        public static bool Remove()
        {
            try
            {
                bool ok = true;

                var all = new System.Collections.Generic.List<string> { Path };
                all.AddRange(OldPaths);

                foreach (string p in all)
                {
                    try
                    {
                        if (File.Exists(p)) File.Delete(p);
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        Diag.Log("desktop shortcut remove failed: " + p + " (" + ex.Message + ")");
                    }
                }

                return ok;
            }
            catch (Exception ex)
            {
                Diag.Log("desktop shortcut remove failed: " + ex.Message);
                return false;
            }
        }
    }
}
