# CalDesk

一个轻量级、本地优先（local-first）的 **Windows 11 桌面 CalDAV 日历客户端**（基于 Avalonia 12 + .NET 11 + SQLite），以无边框不透明周/月视图常驻桌面，支持多日历同步、冲突显式解决、托盘常驻与日程提醒。

[待办与日历体验提案](docs/TODO-UX.md)（交互与验收方案）

## 特性概览
- **待办与步骤**：首次联网同步已有的独立 VTODO 清单后，可以离线记录任务。周、月窗口按 `Ctrl+Shift+T` 快速新增，点击「待办」查看任务，点标题编辑，点方框完成或重开。步骤与 calwidget 共用勾选列表格式。重复任务及其归档只读。
- **日程本地优先 + SQLite 缓存**：断网可用，增删改入队列，联网自动补传。
- **双向 CalDAV 同步**：优先使用 WebDAV `sync-collection` 增量同步（`calendar-query` 兜底），`If-Match` 乐观并发防覆盖，冲突保留双份交由用户选择。
- **桌面常驻体验**：普通 / 桌面置底 / 置顶三模式、位置锁定、多显示器 DPI 自适应、浅色/深色/跟随系统主题与 S/M/L 三档字号。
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
