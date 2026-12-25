# CalDesk

[![Release](https://img.shields.io/github/v/release/mfreceiver/caldesk?display_name=tag&sort=semver)](https://github.com/mfreceiver/caldesk/releases)

一个轻量级、本地优先（local-first）的 **Windows 11 桌面 CalDAV 日历客户端**（基于 Avalonia 12 + .NET 11 + SQLite），以可展开的单一无边框窗口常驻桌面，支持多日历同步、冲突显式解决、托盘常驻与日程提醒。

[待办与日历体验提案](docs/TODO-UX.md)（交互与验收方案）

## 桌面与规划

- 精简窗口默认列出今天、明天和后天。点「当天」查看所选日期，点「今天」回到今天，也可切到「近3天」或「近7天」。点「展开」进入综合窗口，点「收起」回到原来的列表。
- 综合窗口用月、周、日、列表查看日程。四个视图都可点击年月跳转，月格上滚轮翻月，拖选数日进入区间列表。右栏按清单分组，组内按截止日期排序，无日期排在最后。选日、翻月不会切换右栏内容。右栏新增默认无日期，可切换「未完成」和「已完成」，逐条勾选或改期。收缩窗口默认展开「无日期」。
- 两种形态都是普通窗口，可自由拖动。精简窗口标题栏只有展开按钮，综合窗口可收起或最小化。右键点击托盘图标打开「设置」。最小化后可通过任务栏或托盘恢复。退出请右键点击托盘图标并选择「退出」。
- `Ctrl+1` 到 `Ctrl+4` 切换月、周、日、列表。`Ctrl+G` 选择日期，`Ctrl+Home` 返回今天，`Ctrl+←/→` 翻页，点击标题栏同步时间左侧的刷新图标或按 `F5` 同步日程和待办。
- 月历或周时间轴上将日程拖到另一日后，在编辑器中确认保存。重复系列请从详情处理。
- 在「设置 → 日历与待办清单」管理来源显隐和日历颜色，在「新建默认值」设置默认日历、时长、提醒和待办清单。

## 更新应用

点击设置底部的「检查更新」才会连接 GitHub 查询正式版。保存好设置并关闭其他编辑窗口后，确认下载和重启。Windows 单文件版需要程序目录可写，更新会校验发布附件的 SHA256、产品名和版本。替换时会临时保留旧程序，启动交接失败时尝试恢复。新版成功启动后自动清理同目录的旧版 CalDesk 备份（包括已有的 `CalDesk.exe.previous` 和带唯一后缀的备份）。如需回退，可从 [GitHub Releases](https://github.com/mfreceiver/caldesk/releases) 下载指定版本，退出应用后替换程序。

## 特性概览
- **待办与步骤**：首次联网同步已有的独立 VTODO 清单后，可以离线记录任务。精简模式点击顶部「＋」后选择日程或待办，综合模式点击右栏「新建待办」，也可以按 `Ctrl+Shift+T` 快速新增，展开后在右栏查看全部可见清单的任务，点标题编辑，点方框完成或重开。步骤与 calwidget 共用勾选列表格式。重复任务及其归档只读。
- **日程本地优先 + SQLite 缓存**：断网可用，增删改入队列，联网自动补传。
- **双向 CalDAV 同步**：优先使用 WebDAV `sync-collection` 增量同步（`calendar-query` 兜底），`If-Match` 乐观并发防覆盖，冲突保留双份交由用户选择。
- **桌面常驻体验**：精简和综合窗口独立记忆位置与尺寸、多显示器 DPI 自适应、浅色/深色/跟随系统主题与 S/M/L 三档字号。
- **跨平台开发出包**：可在 Linux 上完成编译、全部离线无头测试及单文件 `CalDesk.exe` 交叉发布；Windows 11 用于真机验收与本机出包。

## 环境要求
- **运行端**：Windows 11 x64 + .NET Desktop/Core Runtime 11.0.x（x64）
- **开发端（Linux / Windows）**：.NET SDK 11.0.100+（见 `global.json`）

## 快速开始

```bash
# 运行完整质量闸门（依赖检查 + 敏感检查 + 零警告编译 + 格式检查 + 全套测试）
./scripts/check.sh

# 发布单文件 Windows EXE（产物输出到 release/CalDesk.exe）
./scripts/publish.sh
```

## 文档导航
- [AGENTS.md](./AGENTS.md) — AI 协作规约与日常命令入口
- [ARCHITECTURE.md](./ARCHITECTURE.md) — 模块职责、依赖方向与核心不变量
- [DECISIONS.md](./DECISIONS.md) — 重大技术决策日志
- [SMOKE_TESTS.md](./SMOKE_TESTS.md) — 核心路径冒烟验收清单
- [docs/REQUIREMENTS.md](./docs/REQUIREMENTS.md) — 产品需求规格
- [docs/BUILD.md](./docs/BUILD.md) — 构建、发布与首次运行说明
