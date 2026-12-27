# CalDesk

适用于 Windows 11 x64 的桌面 CalDAV 日历和待办。精简窗口看近期安排，展开后用月、周、日和列表视图规划。离线修改会在联网后同步。

[下载 CalDesk.exe](https://github.com/mfreceiver/caldesk/releases) · 需要 [x64 .NET Runtime 11](https://dotnet.microsoft.com/download/dotnet/11.0) · [使用指南](docs/USAGE.md)

## 第一次使用

1. 安装 x64 .NET Runtime 11，从 Releases 下载 `CalDesk.exe` 并运行。
2. 右键托盘图标，打开「设置」，填写 CalDAV 服务器地址、用户名和密码并保存。
3. 自动发现日历并开始同步；同步后在窗口中查看日程。首次连接前窗口为空是正常的。

## 桌面与规划

精简窗口显示当天、近 3 天或近 7 天的安排；点击「展开」进入综合窗口。综合窗口提供月、周、日和列表视图，右栏按清单管理待办。两种形态可自由拖动并分别记住位置和尺寸。

在月、周或日视图拖动非重复日程，松手后可选移动、复制或取消。周、日的定时日程按 15 分钟对齐。快捷键、托盘及操作细节见[使用指南](docs/USAGE.md)。

首次联网同步已有的独立 VTODO 清单后，可离线记录待办；重复任务及其归档只读。日程和待办的离线修改会排队同步；同步冲突保留本地草稿，需由用户选择处理。

## 更新应用

点击设置底部的「检查更新」才会连接 GitHub 查询正式版。保存好设置并关闭其他编辑窗口后，确认下载和重启。Windows 单文件版需要程序目录可写，更新会校验发布附件的 SHA256、产品名和版本。替换时会临时保留旧程序，启动交接失败时尝试恢复。新版成功启动后自动清理同目录的旧版 CalDesk 备份（包括 `CalDesk.exe.previous` 和带唯一后缀的备份）。如需回退，可从 [GitHub Releases](https://github.com/mfreceiver/caldesk/releases) 下载指定版本，退出应用后替换程序。

## 环境要求

运行需要 Windows 11 x64 和 x64 .NET Runtime 11；开发需要 .NET SDK 11.0.100+（见 `global.json`）。[构建指南](docs/BUILD.md)包含源码构建和 Windows 出包步骤。

## 更多

[使用指南](docs/USAGE.md) · [构建与首次配置](docs/BUILD.md) · [版本与发布](docs/RELEASING.md) · [架构](ARCHITECTURE.md) · [许可](LICENSE)
