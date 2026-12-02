# ZhuoNa 桌纳

<p align="left"><img src="Assets/ZhuoNa.png" width="88" alt="ZhuoNa 桌纳"></p>

把桌面上的图标收进几个半透明面板里，桌面只留壁纸。

Windows 的桌面整理工具大多要么把图标全塞进一个窗口，要么要求装一堆运行时。
ZhuoNa 走的是另一条路：**面板就是桌面自己的一层**——它挂在桌面窗口下面（owner = Progman），
右键桌面、按 Win+D、切换壁纸时都待在那儿，不遮别的程序、不占任务栏、不开机驻留一堆进程。

<p align="left"><img src="Assets/screenshot.jpg" width="340" alt="ZhuoNa 桌纳 在桌面上的样子"></p>

（点图看大图。面板是贴在桌面上的，不是悬浮窗：右键桌面、按 Win+D、切换壁纸时都在原位。）

## 特性

- **拖进来就收纳**：从桌面把快捷方式拖进面板，文件搬进收纳区，桌面立刻变干净；移出/解散时原样放回。
- **贴住桌面**：面板是桌面层的附属窗口，不会在切窗口时跑到别的程序前面，也不会被 Win+D 弄丢。
- **一套统一格子**：所有面板共用同一套格宽/内边距，面板之间的图标列能对齐（拖动时自动吸附）。
- **全局可调**：图标大小、底色、不透明度、圆角、图标间距、每行数量都是全局参数，可一键同步到所有面板。
- **不联网**：没有任何网络请求，不上传任何东西。

## 系统要求

- Windows 10 / 11，**64 位**
- **不需要装 .NET**：单文件发布，运行时已经打进 exe（约 66MB）

## 使用

1. 到 [Releases](https://github.com/RayY159/ZhuoNa/releases/latest) 下载最新的 `ZhuoNa-<版本>-win-x64.zip`，解压到任意目录（不用安装）。
2. 双击 `ZhuoNa.exe`。托盘出现图标，桌面右上角出现一个收纳区。
3. 从桌面把快捷方式拖进面板。

首次运行会提示「Windows 已保护你的电脑 / 未知发布者」——这是**未做代码签名**的正常现象，
点「更多信息 → 仍要运行」即可。exe 未签名，所以也没有证书费用可摊。

完整的操作说明见 [使用说明.md](使用说明.md)。

## 从源码构建

需要 .NET 8 SDK。

```
dotnet publish -c Release -o publish
```

产物是单个 `publish/ZhuoNa.exe`，拷到没装 .NET 的机器上也能直接跑。

发布参数（自带运行时、单文件、不裁剪）都写在 `ZhuoNa.csproj` 里，不需要额外命令行开关。

## 目录结构

```
App.xaml(.cs)          启动流程、单实例、托盘、看门狗
Models/                配置模型（DockConfig / DockItemConfig）
Services/
  DesktopHost.cs       挂到桌面宿主、z 序维持、遮罩判定
  DockStore.cs         收纳区的实物仓库（文件的搬入/放回）
  AppPaths.cs          数据放哪、旧位置迁移
  DockMetrics.cs       格子尺寸公式（面板与预览共用一份）
  IconService.cs       图标提取 + PNG 缓存
  Recovery.cs          「一键找回」脚本
Views/                 面板、设置窗、各类提示窗、托盘菜单
Themes/                明暗两套设计令牌
docs/RECOVERY.md       数据异常时的手工恢复步骤
```

## 数据与卸载

- 配置和收纳区里的文件在 `%USERPROFILE%\ZhuoNa`，图标缓存和日志在 `%LOCALAPPDATA%\ZhuoNa`。
- 开机自启是可选项，只写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`。
- **卸载**：托盘图标右键退出 → 设置里关掉开机自启 → 删掉上面两个目录。没有服务、没有后台进程、没有注册表残留。

## 许可证

[MIT](LICENSE) © 2026 Ray.Yin

可以自由使用、修改、分发、商用，保留版权声明即可。程序不带任何担保。

程序把 .NET 8 运行时一起打包了（所以新机器不用装 .NET），那部分同样是 MIT，
版权归 .NET Foundation 及贡献者所有，见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
