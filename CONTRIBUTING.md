# 桌面收纳 Dock 开发指南

[返回首页](README.md) · [使用手册](docs/guide.md) · [问题反馈](https://github.com/torinaViolet/DesktopOrganizer/issues)

## 构建与检查

请在 Windows 10 2004 或更新版本的 x64 系统上安装 .NET 10 SDK。可以用支持 `.slnx` 的 IDE 打开 [DesktopOrganizer.slnx](DesktopOrganizer.slnx)，也可以直接在仓库根目录使用 PowerShell。

```powershell
dotnet build DesktopOrganizer.slnx -c Release -warnaserror
dotnet run --project Tests/DesktopOrganizer.Tests.csproj -c Release --no-build -- --suite desktop
dotnet run --project Tests/DesktopOrganizer.Tests.csproj -c Release --no-build -- --suite launcher
```

以上命令与 [Windows 工作流](.github/workflows/windows.yml) 一致。测试项目有自己的 [Main 入口](Tests/Program.cs)，通过 `dotnet run` 执行。每组末尾显示 `Passed … checks.` 且退出码为 0 表示通过。修改代码后请先重新构建。

自动检查在 `windows-2022` 和 `windows-2025` 上分别运行两组测试。`desktop` 覆盖桌面文件、预览和归档，`launcher` 覆盖配置、缓存、搜索和启动台布局。两组共用一个进程时，托管环境曾在完成 PDF 预览及启动台测试后以 `0xC000000D` 退出，因此工作流把它们放到独立进程中。省略 `--suite` 可在同一进程中运行全部基础检查。

每次测试的配置和模拟桌面保存在测试输出目录下的 `profiles` 中。

## 调试

要保留日常配置，可以另设开发用的数据目录。

```powershell
dotnet run --project DesktopOrganizer.csproj -- --data-dir "$env:LOCALAPPDATA\DesktopOrganizer-Dev"
```

**独立配置仍然能操作真实桌面。** 新建和归档会改动磁盘文件，开机启动和全局快捷键也由 Windows 统一管理。测试文件移动时建议使用仓库自带的模拟桌面检查。已运行的日常版本可能占用默认快捷键。

## 项目结构

| 入口 | 职责 |
| --- | --- |
| [App.xaml.cs](App.xaml.cs) | 启动参数、单实例、系统托盘和退出 |
| [Core/](Core/) | 应用扫描与缓存、搜索、配置迁移、预览、归档和 Windows 集成 |
| [Ui/](Ui/) | 启动台、底栏、对话框与按功能拆分的 `DockController` |
| [Tests/](Tests/) | 基础检查、Windows 交互检查和性能测量 |
| [Installer/](Installer/) | 本地发布脚本与 NSIS 安装、卸载逻辑 |
| [Scripts/](Scripts/) | 可供参考的 PowerShell 启动前脚本 |

PDF 预览通过 [Windows SDK 引用](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/winrt-apis-desktop-apps) 调用 `Windows.Data.Pdf`。新建 Word 和 Excel 文件使用 [WordprocessingML](https://learn.microsoft.com/en-us/office/open-xml/word/structure-of-a-wordprocessingml-document) 和 [SpreadsheetML](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/structure-of-a-spreadsheetml-document) 生成空白文档，无需启动 Office。

## 扩展检查

在有交互式桌面的 Windows 会话中运行。可单独传入各选项。

```powershell
dotnet run --project Tests/DesktopOrganizer.Tests.csproj -c QA -- --windows --dock --catalog
```

| 参数 | 检查范围 |
| --- | --- |
| `--windows` | 用透明 WPF 窗口验证快捷键、切换、预览和归档。卸载和关闭进程流程只对测试程序自己启动的子进程执行。 |
| `--shell-check` | 只读查询 Windows 桌面图标状态。追加 `--recycle-probe` 会创建一个临时文件并实际将它移入系统回收站。 |
| `--check-release <SHA256>` | 发布后，模拟从旧版查询正式版，下载并核对当前版本的安装包和摘要。不会执行安装包。 |
| `--dock` | 使用屏幕外的底栏和透明菜单验证画刷、图标复用和前台焦点。 |
| `--catalog` | 读取本机应用目录、卸载登记和系统图标，验证缓存与刷新。不会启动真实卸载程序。 |

涉及性能的修改可以参考[启动缓存](docs/performance/2.6.2.md)和[窗口切换](docs/performance/2.6.1.md)的复测方法。请同时记录测试环境、样本数量和测量范围。

## 本地打包

免安装版依赖 .NET 10 Desktop Runtime x64。以下命令在 `bin/portable/` 生成 `DesktopOrganizer.exe`。

```powershell
dotnet publish DesktopOrganizer.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o bin/portable
```

构建自带运行库的离线安装包还需 PowerShell 7 和 NSIS 3 Unicode。

```powershell
pwsh -File .\Installer\Build.ps1
```

脚本读取项目版本，将未签名的 x64 安装包和 SHA-256 校验文件写入 `bin/publish/<版本号>/`。安装目录中的 `DesktopOrganizer-NOTICES.txt` 包含项目许可证、源码地址和运行库声明。可用 `-MakeNsis` 指定编译器路径。使用 `-TestPackage` 可生成隔离安装目录、快捷方式和注册表项的测试包。工作流只构建和检查源码，不会发布安装包。

## 发布正式版

1. 确认 `DesktopOrganizer.csproj` 中使用三段版本号。通过 Windows 检查后，从相同提交打包。用 `-TestPackage` 生成的测试包仅用于本地验证。
2. 在对应提交上创建 `v主版本.次版本.修订号` 标签和 GitHub Release 草稿。上传 `DesktopOrganizer-<版本号>-Setup-x64.exe` 和同名 `.exe.sha256`。校验文件每行由 64 位十六进制摘要、两个空格和文件名组成。保留 GitHub 自动生成的源码归档。
3. 核对 GitHub 附件的 SHA-256 和本地构建产物。将正式版标为 Latest 后运行 `dotnet run --project Tests/DesktopOrganizer.Tests.csproj -c Release -- --check-release <SHA256>`，将占位符替换为安装包的实际摘要。

内置更新只检查 `torinaViolet/DesktopOrganizer` 的最新正式版。维护分支或独立发行版时请同步修改 `Core/GitHubUpdates.cs` 的仓库常量、项目元数据和相应测试。

## 提交改动

- 在一个分支中解决一个明确的问题。修复缺陷时，尽量在 `Tests/` 增加能复现问题的检查。
- 在 Pull Request 中说明用户可见的变化、验证命令及结果。调整界面时可附示例截图，修改归档或配置迁移时请说明异常和回滚行为。
- 反馈前请遮盖账户名、个人文件名和完整路径。请勿上传真实的 `dock.json`、快捷方式、应用缓存或启动脚本，它们可能包含私人数据。
