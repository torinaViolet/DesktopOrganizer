# 桌面收纳 Dock

[![Windows 构建与检查](https://github.com/torinaViolet/DesktopOrganizer/actions/workflows/windows.yml/badge.svg)](https://github.com/torinaViolet/DesktopOrganizer/actions/workflows/windows.yml)
[![GPL-3.0-only](https://img.shields.io/badge/license-GPL--3.0--only-blue)](LICENSE)

按下 **Alt + Space**，用拼音首字母找应用，按空格预览桌面文件，把常用项目拖到底栏。桌面收纳 Dock 是一款用 C# 和 WPF 编写的 Windows 启动台。

[从源码运行](#从源码运行) · [使用手册](docs/guide.md) · [构建与测试](CONTRIBUTING.md) · [反馈问题](https://github.com/torinaViolet/DesktopOrganizer/issues)

![桌面收纳 Dock 2.6.0 示例界面，桌面文件、虚拟分组与底栏](docs/images/desktop.png)

*图为 2.6.0 的示例桌面。当前源码版本为 2.6.2。*

## 从源码运行

仓库目前只提供源码。支持 64 位 Windows 10（版本 2004 起）和 Windows 11。安装 [.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 后，在 PowerShell 中执行以下命令。首次构建需要联网还原依赖。

```powershell
git clone https://github.com/torinaViolet/DesktopOrganizer.git
Set-Location DesktopOrganizer
dotnet run --project DesktopOrganizer.csproj -c Release
```

如果没有安装 Git，也可以[下载源码 ZIP](https://github.com/torinaViolet/DesktopOrganizer/archive/refs/heads/main.zip)，解压后在含有 `DesktopOrganizer.csproj` 的目录中执行最后一行。

首次扫描期间就能查看桌面。若快捷键被占用，可单击底栏中央的蓝色图标或系统托盘图标，进入设置更换快捷键。退出时右键单击托盘图标，选择「退出桌面收纳」。

## 试试这几个操作

| 你想做什么 | 如何操作 |
| --- | --- |
| 找应用或系统位置 | 直接输入名称、别名或拼音首字母。例如输入 `hsz`，按 Enter 打开回收站。 |
| 整理图标 | 把一个图标拖到另一个图标中央即可分组。虚拟文件夹保留原文件路径，`Ctrl+Z` 可撤销布局调整。 |
| 查看文件 | 单击选中，按空格预览图片、文本、PDF 或 Office 内容摘录，双击打开原件。 |
| 收拾桌面文件 | 在「待整理」按类型筛选，点「多选归档」，核对目标路径。确认「移动并收藏」会**移动原文件**，退出前可用「撤销归档」移回。 |
| 切换工作环境 | 在左上角创建工作空间，为不同任务分别保存底栏、标签、分组和使用记录。 |

配置和脚本默认保存在 `%LocalAppData%\DesktopOrganizer`。已有布局需要保留时，可用[独立配置目录](CONTRIBUTING.md#调试)试运行。只运行你信任的 PowerShell 启动脚本。

## 了解项目

- [使用手册](docs/guide.md) 涵盖文件归档、快捷键、工作空间、启动前脚本和数据迁移。
- [开发指南](CONTRIBUTING.md) 介绍目录结构、自动检查和本地打包方法。
- [2.6.2 启动缓存测试](docs/performance/2.6.2.md) 和 [2.6.1 窗口切换测试](docs/performance/2.6.1.md) 记录了实测数据、测量范围和复测步骤。

## 许可证

Copyright © 2026 torinaViolet。项目采用 [GNU GPL 第 3 版](LICENSE)（`GPL-3.0-only`）发布。软件按原样提供，不附带担保。
