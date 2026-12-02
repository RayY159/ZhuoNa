using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskDock.Services
{
    /// <summary>
    /// 用 Shell 自己的 IShellLink + IPersistFile 生成一个 .lnk。
    ///
    /// 为什么不用 WScript.Shell（`New-Object -ComObject WScript.Shell`）：
    /// 那是 Windows Script Host 的组件，企业环境里常被策略禁用，
    /// 而且要从 .NET 走 IDispatch 迟到绑定，慢且拿不到 HRESULT。
    /// IShellLink 是资源管理器自己在用的接口，任何能显示桌面的机器上都在。
    ///
    /// 只在「文件夹」上用它：文件夹不搬家（可能是几个 G 的工程目录），
    /// 收纳区里只放一个指向它的快捷方式，双击行为和在桌面上点那个文件夹一致。
    /// </summary>
    internal static class ShellLink
    {
        /// <summary>在 <paramref name="linkPath"/> 建一个指向 <paramref name="target"/> 的快捷方式。</summary>
        public static bool Create(string linkPath, string target, string description = null,
                                  string iconPath = null, int iconIndex = 0)
        {
            object com = null;
            try
            {
                if (string.IsNullOrWhiteSpace(linkPath) || string.IsNullOrWhiteSpace(target)) return false;

                com = new ShellLinkCoClass();
                var link = (IShellLinkW)com;

                link.SetPath(target);

                // 工作目录设成目标自己的目录：从收纳区打开文件夹 / 程序时，
                // 「另存为」「打开」对话框默认落在它旁边，而不是落到我们的仓库目录。
                string workDir = Path.GetDirectoryName(target.TrimEnd('\\'));
                if (!string.IsNullOrWhiteSpace(workDir)) link.SetWorkingDirectory(workDir);

                link.SetDescription(string.IsNullOrWhiteSpace(description)
                    ? Path.GetFileName(target.TrimEnd('\\'))
                    : description);

                // 指向 exe 的快捷方式必须把图标位置写进 .lnk。
                // 不写的话，资源管理器得先去给目标取图标：单文件 exe 在
                // 「还没被 Shell 解析过」的时候会给一张白纸，桌面上就出现
                // 一个空白图标 —— 直到缓存刷新才自己好，看起来就像我们没做图标。
                if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                    link.SetIconLocation(iconPath, iconIndex);

                ((IPersistFile)com).Save(linkPath, true);
                return File.Exists(linkPath);
            }
            catch (Exception ex)
            {
                Diag.Log("shelllink create failed (" + ex.GetType().Name + ") " + target + " -> " + linkPath);
                return false;
            }
            finally
            {
                if (com != null)
                {
                    try { Marshal.FinalReleaseComObject(com); } catch { }
                }
            }
        }

        /// <summary>读回 .lnk 指向的目标。读不出来返回空串。</summary>
        public static string TargetOf(string linkPath)
        {
            object com = null;
            try
            {
                if (!File.Exists(linkPath)) return "";

                com = new ShellLinkCoClass();
                ((IPersistFile)com).Load(linkPath, 0 /* STGM_READ */);

                var sb = new StringBuilder(600);
                ((IShellLinkW)com).GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                return sb.ToString() ?? "";
            }
            catch (Exception ex)
            {
                Diag.Log("shelllink read target failed (" + ex.GetType().Name + ") " + linkPath);
                return "";
            }
            finally
            {
                if (com != null)
                {
                    try { Marshal.FinalReleaseComObject(com); } catch { }
                }
            }
        }

        /// <summary>读回 .lnk 里写的图标位置。没写图标时返回空串。</summary>
        public static string IconOf(string linkPath)
        {
            object com = null;
            try
            {
                if (!File.Exists(linkPath)) return "";

                com = new ShellLinkCoClass();
                ((IPersistFile)com).Load(linkPath, 0 /* STGM_READ */);

                var sb = new StringBuilder(600);
                int idx;
                ((IShellLinkW)com).GetIconLocation(sb, sb.Capacity, out idx);
                return sb.ToString() ?? "";
            }
            catch (Exception ex)
            {
                Diag.Log("shelllink read icon failed (" + ex.GetType().Name + ") " + linkPath);
                return "";
            }
            finally
            {
                if (com != null)
                {
                    try { Marshal.FinalReleaseComObject(com); } catch { }
                }
            }
        }

        // ---------------- COM 声明 ----------------

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass { }

        /// <summary>
        /// 方法顺序必须和 shell32 里的 vtable 完全一致 —— 少一个就会整体错位，
        /// 症状是调用 SetPath 却执行到了 Resolve，抛莫名其妙的 COM 异常。
        /// 所以这里一个不少地按原顺序声明。
        /// </summary>
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile,
                         int cch, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath,
                                 int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        /// <summary>IPersistFile 继承 IPersist，所以 GetClassID 必须排在最前面。</summary>
        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
                      [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }
    }
}
