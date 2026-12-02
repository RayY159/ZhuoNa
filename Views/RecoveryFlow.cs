using System;
using System.IO;
using System.Windows;
using DeskDock.Services;
using Forms = System.Windows.Forms;

namespace DeskDock.Views
{
    /// <summary>
    /// 「生成一键找回脚本」的整条交互：先说清楚 → 让用户挑文件夹 → 写文件 → 问要不要打开。
    ///
    /// 抽成静态类是因为它有两个入口：设置窗里的「生成…」和托盘菜单。
    /// 两条路必须完全一样 —— 一个入口改了文案、另一个没改，是这类小工具最常见的
    /// 「怎么跟我上次看到的不一样」。
    /// </summary>
    internal static class RecoveryFlow
    {
        /// <summary>
        /// 现在该不该弹「生成恢复文件」的提醒。
        ///
        /// 两个条件：还没有能用的脚本、并且这一次安装还没被交代过。
        /// 判「交代过」靠安装指纹（AppBuild.Id），不靠天数 —— 按天重复提醒
        /// 是骚扰，而且这事本来就不会随时间变得更紧急。只有更新或重装之后，
        /// 那个指纹才变，提醒才重新出现一次。
        ///
        /// 注意「脚本被删了」不算需要提醒：用户自己删的东西，不该被反过来追着问。
        /// 真忘了的话，设置里预览下面那张卡一直亮着，随时能看见。
        /// </summary>
        public static bool ShouldAsk
        {
            get
            {
                if (Recovery.AliveCmdPath() != null) return false;
                return !string.Equals(Prefs.RecoveryHandledBuild, AppBuild.Id, StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// 新版本 / 重装后的那次提醒：选文件夹生成，或「这次不用」。
        ///
        /// 提醒窗里已经把「为什么」说完了，所以这里不再弹一遍说明，直接进选目录。
        /// 两个出口都会记下当前安装指纹（取消选目录也算 —— 否则每次开机都来一遍，
        /// 又回到按天提醒那种骚扰），同一个 exe 不会再问第二遍。
        /// </summary>
        public static void PromptIfNewBuild()
        {
            if (!ShouldAsk) return;

            if (FirstRunWindow.Ask() && Generate(explain: false) != null) return;

            Prefs.RecoveryHandledBuild = AppBuild.Id;
            Prefs.Save();
            Diag.Log("recovery prompt passed for build " + AppBuild.Id);
        }

        /// <summary>
        /// 返回生成的文件路径；用户取消或写失败返回 null。
        ///
        /// <paramref name="explain"/> = false 时跳过开头的说明窗 —— 首次提醒已经
        /// 把同一段话讲过了，同一个道理不该连说两遍。
        /// </summary>
        public static string Generate(bool explain = true)
        {
            if (explain)
            {
                bool go = NoticeWindow.Confirm(
                    "生成恢复文件",
                    "会生成：" + Recovery.CmdFileName + "\n\n" +
                    "ZhuoNa 打不开的时候双击它，收纳区里的东西就全回到桌面。只搬不删。\n\n" +
                    "下一步选个文件夹放它，桌面就行。",
                    "选择文件夹…");

                if (!go) return null;
            }

            string dir = PickFolder();
            if (dir == null) return null;

            string path;
            try
            {
                path = Recovery.WriteCmd(dir);
            }
            catch (Exception ex)
            {
                MessageBox.Show("没能在这个文件夹里生成文件：\n" + dir + "\n\n" + ex.Message,
                    "ZhuoNa 桌纳", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }

            if (string.IsNullOrEmpty(path)) return null;

            Prefs.RecoveryCmdDir = dir;
            Prefs.RecoveryHandledBuild = AppBuild.Id;
            Prefs.Save();

            var open = MessageBox.Show(
                "已生成：\n" + path + "\n\n打开所在文件夹？",
                "ZhuoNa 桌纳", MessageBoxButton.YesNo, MessageBoxImage.Information);

            if (open == MessageBoxResult.Yes) App.RevealFile(path);

            return path;
        }

        /// <summary>选一个放脚本的文件夹。上次选过且还在，就从那儿起步。</summary>
        private static string PickFolder()
        {
            using (var dlg = new Forms.FolderBrowserDialog())
            {
                // 文件名本身就是一句话，套进「把「…」放在…」里会变成「把「把收纳区…」」
                dlg.Description = "选择放恢复脚本的文件夹";
                dlg.UseDescriptionForTitle = true;
                dlg.ShowNewFolderButton = true;

                string last = Prefs.RecoveryCmdDir;
                if (!string.IsNullOrWhiteSpace(last) && Directory.Exists(last))
                    dlg.SelectedPath = last;
                else
                {
                    string desk = DockStore.DesktopDir();
                    if (!string.IsNullOrWhiteSpace(desk)) dlg.SelectedPath = desk;
                }

                return dlg.ShowDialog() == Forms.DialogResult.OK ? dlg.SelectedPath : null;
            }
        }
    }
}
