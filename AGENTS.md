# AGENTS.md — CalDesk 操作指引（AI agent 入口）

CalDesk 是一个 **Avalonia 12 桌面 CalDAV 日历客户端**（无边框不透明周/月视图、本地优先 SQLite、
多日历同步、托盘常驻、提醒），目标运行环境是 **Windows 11 x64**。核心库（Core/CalDav/Storage）跨平台；
外壳（App）用 Avalonia 12.2.0 + .NET 11，**在 Linux 上就能编译、跑无头测试并发布 Windows EXE**，
Windows 机器只用于真机验收和"Windows 自己也能出包"的验证。

> 个人/私有配置（服务器、token、构建机 IP）在 `docs/LOCAL.md`（**gitignored，不进版本库**）。
> 本文件只放通用指引。从 WPF 迁移到 Avalonia 的设计、现状与待办见
> [`docs/AVALONIA-MIGRATION.md`](./docs/AVALONIA-MIGRATION.md)。

## 仓库结构
```
CalDesk.slnx                  解决方案（.slnx，非 .sln）：3 个核心库 + App + 2 个测试项目
global.json                   SDK 11.0.100（rollForward latestFeature）
Directory.Build.props         公共属性（版本在此之下由 git 派生，见下）
Directory.Version.props       git 派生版本（禁止手写 <Version>）
scripts/release.sh            发版打 tag（patch|minor|major）
scripts/publish.sh            发布单文件 EXE（Linux/macOS 亦可）；publish.ps1 是 Windows 等价物
src/CalDesk.Core/             领域模型 + 服务契约 + CalendarViewService（周/月视图逻辑）
src/CalDesk.CalDav/           CalDAV 客户端 + 同步引擎 + iCalendar 映射/展开
src/CalDesk.Storage/          SQLite（WAL/FK/迁移/索引）+ 仓储
src/CalDesk.App/              Avalonia 外壳（net11.0）：Program/App、Views（周/月窗、快速新增、设置、同步状态、关于）、
                              ViewModels、Services（同步、提醒、托盘）、Windowing（Win32 适配、几何、协调器）、Themes
tests/CalDesk.Tests/          核心库单测 + 对真机 CalDAV 的集成测试（env 触发，默认 skip）
tests/CalDesk.App.Tests/      App 层测试（xunit.v3 + Avalonia.Headless 无头界面测试 + 快照），在 slnx 内
docs/                         全部文档（见下方索引）
misc/icon.svg                 应用图标源（已生成 src/CalDesk.App/Assets/app.ico + icon.png）
```

## 构建 & 测试
### Linux（开发机：编译 + 全部离线测试 + 发布，日常门禁）
```bash
export DOTNET_ROOT=$HOME/.dotnet
export PATH="$DOTNET_ROOT:$PATH"
dotnet build CalDesk.slnx -c Debug --no-incremental   # 0 警告 0 错误
dotnet test CalDesk.slnx --no-build                   # 核心库 + App 无头测试；live 集成测试需 CALDAV_TEST_* env（见 .env.example）
./scripts/publish.sh                                  # 单文件 release/CalDesk.exe（无需任何交叉工具链）
CALDESK_SNAPSHOT_DIR=$HOME/.cache/caldesk-snapshots dotnet test tests/CalDesk.App.Tests --no-build --filter FullyQualifiedName~Snapshot
                                                      # 可选：无头渲染周/月窗口与对话框为 PNG，供人工看图
```
> ⚠ **不要**改核心库（Core/CalDav/Storage）除非必要——它们已 离线单测全绿 + 真机同步验证过。改了要重跑测试。
> ⚠ 不要写构建/发布产物到 `/tmp`（它是接近满的内存盘），用仓库内的 `.build`、`release/` 或 `~/.cache`。

### Windows（真机验收 + Windows 自身出包）
**远程构建机**（见 `docs/REMOTE-BUILD.md`；需装 .NET SDK 11）：
```bash
ssh winbuild 'cd C:\Dev_Code\caldesk && git -c credential.helper= pull && dotnet build CalDesk.slnx -c Debug && dotnet test CalDesk.slnx'
```
发布单文件 EXE（产物到 `<repo>\release\CalDesk.exe`，目标机需装 **x64 .NET Runtime 11**）：
```bash
# dev/试用构建（默认，版本自动带 commit 锚点，可追溯、可覆盖升级）——任一平台均可
./scripts/publish.sh                                          # Linux
ssh winbuild 'cd C:\Dev_Code\caldesk && powershell -ExecutionPolicy Bypass -File scripts\publish.ps1'
# 里程碑发版（先 ./scripts/release.sh <patch|minor|major> 打 tag 并 git push 后）：-Version <tag>，tag 必须在 HEAD 上
./scripts/publish.sh -Version 0.2.1
```
> 两个脚本等价：清空 `release/`、单文件、去 pdb、framework-dependent，并断言目录里只有 `CalDesk.exe`。
> 真机验收清单（窗口 Z 序/焦点、DWM 阴影、混合 DPI、IME、托盘、提醒）见 `docs/AVALONIA-MIGRATION.md` §12。

## 版本号（git 派生，禁止手写）
版本**不写在任何文件里**，由 `Directory.Version.props` 在构建期从 git 派生：
`InformationalVersion = git describe --tags --always --dirty`。发版用 `scripts/release.sh`。
→ 细节见 [`docs/VERSIONING.md`](./docs/VERSIONING.md)，发版/推送流程见 [`docs/RELEASING.md`](./docs/RELEASING.md)。

## 推送（三套，别混）
- **私有开发** → `git push origin main`（origin = 私有 Gitea）。
- **里程碑 tag** → `./scripts/release.sh <type>` + `git push origin main <tag>`。
- **公开镜像** → GitHub `mfreceiver/caldesk`，**只走干净单提交镜像**（历史含过密码，禁止推全历史）。见 `docs/RELEASING.md` §3。
- **个人信息**（server/token/密码/构建机 IP）**只进 `docs/LOCAL.md`（gitignored）**，绝不写已跟踪文件。

## 文档索引（完整地址）
| 文档 | 内容 |
|---|---|
| [`docs/REQUIREMENTS.md`](./docs/REQUIREMENTS.md) | 需求规格、架构决策、锁定决策表 |
| [`docs/AVALONIA-MIGRATION.md`](./docs/AVALONIA-MIGRATION.md) | WPF → Avalonia 12 / .NET 11 迁移设计、分阶段实施、Windows 11 验收单、现状与待办 |
| [`docs/ROADMAP.md`](./docs/ROADMAP.md) | 里程碑路线图与验收门槛 |
| [`docs/SCHEDULE.md`](./docs/SCHEDULE.md) | 排期、双轨推进规则、风险登记 |
| [`docs/BUILD.md`](./docs/BUILD.md) | 构建与发布总览（两平台构建步骤、首次配置、数据位置） |
| [`docs/WINDOWS-BUILD.md`](./docs/WINDOWS-BUILD.md) | Windows 端「拉取+编译+验收」运行手册 |
| [`docs/VERSIONING.md`](./docs/VERSIONING.md) | 版本号策略（git 派生，go-around 模式） |
| [`docs/RELEASING.md`](./docs/RELEASING.md) | 发版打 tag + Gitea/GitHub 推送流程（含公开镜像） |
| [`docs/REMOTE-BUILD.md`](./docs/REMOTE-BUILD.md) | 远程 Windows 构建机：SSH/sshd_config 全部坑 + 克隆 + 远程编译 |
| [`docs/AI-WINDOWS-TASK.md`](./docs/AI-WINDOWS-TASK.md) | 喂给 Windows 端 AI 插件的构建/验收任务提示词 |
| `.env.example` | live 集成测试凭据占位（复制为 `.env` 填值，`.env` 已 gitignore） |
| `docs/LOCAL.md` | ⚠ **gitignored**：真实私有值（服务器/token/密码/构建机 IP），不进版本库 |

## 常见动作速查
- 改了库代码 → `dotnet test CalDesk.slnx` 必须绿。
- 改了 App（Avalonia）→ 本地 `dotnet build CalDesk.slnx` 0 警告 + `dotnet test CalDesk.slnx` 全绿（AXAML 编译绑定在编译期报错，无头测试覆盖窗口与对话框）；需要看图时跑快照。涉及窗口 Z 序/焦点/DWM/托盘的改动，再到 winbuild 真机验收。
- 发版 → `./scripts/release.sh patch`（或 minor/major）。
- 同步公开仓库 → 见 `docs/RELEASING.md` §3（先跑 §3.3 自检无私人信息）。
