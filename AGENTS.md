# AGENTS.md — CalDesk 操作指引（AI agent 入口）

CalDesk 是一个 **Avalonia 12 桌面 CalDAV 日历客户端**（无边框不透明周/月视图、本地优先 SQLite、
多日历同步、托盘常驻、提醒），目标运行环境是 **Windows 11 x64**。核心库（Core/CalDav/Storage）跨平台；
外壳（App）用 Avalonia 12.2.0 + .NET 11，**在 Linux 上就能编译、跑无头测试并发布 Windows EXE**，
Windows 机器只用于真机验收和"Windows 自己也能出包"的验证。

> 个人/私有配置（服务器、token、构建机 IP）在 `docs/LOCAL.md`（**gitignored，不进版本库**）。
> 架构职责与依赖方向见 [`ARCHITECTURE.md`](./ARCHITECTURE.md)；重大决策见 [`DECISIONS.md`](./DECISIONS.md)；Avalonia 迁移与真机待办见 [`docs/AVALONIA-MIGRATION.md`](./docs/AVALONIA-MIGRATION.md)。

## AI 协作与质量护栏
- **任务前声明**：改动超过单个小函数前，先阅读 [`ARCHITECTURE.md`](./ARCHITECTURE.md)，明确：① 属于哪个模块；② 是否跨越模块边界；③ 预期改动哪些文件。
- **修复 bug 流程**：① 先写能稳定复现问题的测试（无法复现时先加日志收集证据，禁止盲改）；② 区分根因与症状，优先修根源；③ 保留新增测试并跑通全部检查。
- **两轮失败熔断**：同一问题连续两轮修复失败，**立即停止继续打补丁**，汇总现象、失败原因与前提假设，重新审视设计或请求独立复审。
- **文档同步**：涉及模块职责、依赖方向、核心数据流或重大工程选型的变更，必须同步更新 [`ARCHITECTURE.md`](./ARCHITECTURE.md) 与 [`DECISIONS.md`](./DECISIONS.md)（只追加）。
- **完成定义**：所有改动以 `./scripts/check.sh` 全绿为完成标准（禁止通过关闭规则、删/跳测试或放宽阈值换取通过）。
- **未完成任务清单**：[`docs/TODO.md`](./docs/TODO.md) **只包含尚未完成的任务**。任务开始前先读它；一项任务按上面的完成定义验证通过后，立即从中移除（不要改成「已完成」保留，完成记录靠提交说明与各文档）；新发现的待办先登记再动手。

## 仓库结构
```
CalDesk.slnx                  解决方案（.slnx，非 .sln）：3 个核心库 + App + 2 个测试项目
global.json                   SDK 11.0.100（rollForward latestFeature）
Directory.Build.props         公共属性（版本在此之下由 git 派生，见下）
Directory.Version.props       git 派生版本（禁止手写 <Version>）
.editorconfig                 代码缩进、换行与编码约定
scripts/check.sh              统一质量门禁（依赖检查 + 敏感检查 + Python 工具静态检查 + 实机工具回归测试 + 零警告编译 + 格式检查 + 全套测试）
scripts/py_check.py           Python 工具的语法 + 未定义名检查（纯标准库；--self-test 用 scripts/pycheck-cases/ 自检）
tools/tests/                  实机工具（tools/winvm*.py）的离线回归测试；输入是 guest 真实回报过的数据，新增 guest 契约用例时同步
tools/winvm*.py / winvm-agent.ps1  Win11 虚拟机实机工具：部署、桌面交互、截图取证、端到端验收 `scenario batch3`（用法见 docs/WIN11-VM.md）
scripts/release.sh            发版打 tag（patch|minor|major）
scripts/publish.sh            发布单文件 EXE（Linux/macOS 亦可）；publish.ps1 是 Windows 等价物
src/CalDesk.Core/             领域模型 + 服务契约 + CalendarViewService（周/月视图逻辑）
src/CalDesk.CalDav/           CalDAV 客户端 + 同步引擎 + iCalendar 映射/展开
src/CalDesk.Storage/          SQLite（WAL/FK/迁移/索引）+ 仓储
src/CalDesk.App/              Avalonia 外壳（net11.0）：Program/App、Views（周/月窗、快速新增、设置、同步状态、关于）、
                              ViewModels、Services（同步、提醒、托盘）、Windowing（Win32 适配、几何、协调器）、Themes
tests/CalDesk.Tests/          核心库单测 + 对真机 CalDAV 的集成测试（env 触发，默认 skip）
tests/CalDesk.App.Tests/      App 层测试（xunit.v3 + Avalonia.Headless 无头界面测试 + 快照），在 slnx 内
docs/                         详细设计与运行手册（见下方索引）
misc/icon.svg                 应用图标源（已生成 src/CalDesk.App/Assets/app.ico + icon.png）
```

## 构建 & 测试
### Linux（开发机：统一门禁 + 发布）
```bash
export DOTNET_ROOT=$HOME/.dotnet
export PATH="$DOTNET_ROOT:$PATH"
./scripts/check.sh                                    # 统一门禁：架构/敏感检查 + Python 静态检查 + 实机工具回归测试 + 0警告编译 + 格式 + 全部离线测试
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

## 推送
- **主仓开发** → `git push origin main`（`origin` = GitHub `mfreceiver/caldesk`，已于 2026-12 切为单提交无历史；提交与 tag 须使用 GitHub noreply 邮箱 `16054496+mfreceiver@users.noreply.github.com`）。
- **里程碑 tag** → `./scripts/release.sh <type>` + `git push origin main <tag>`。
- **历史脱敏红线** → 早期私有历史曾含私人凭据，禁止将任何旧历史备份推到公开仓库。详见 `docs/RELEASING.md`。
- **个人信息**（server/token/密码/构建机 IP）**只进 `docs/LOCAL.md`（gitignored）**，绝不写已跟踪文件。

## 文档索引（完整地址）
| 文档 | 内容 |
|---|---|
| [`README.md`](./README.md) | 项目概览与快速开始 |
| [`ARCHITECTURE.md`](./ARCHITECTURE.md) | 模块职责、依赖方向、核心数据流与不变量 |
| [`DECISIONS.md`](./DECISIONS.md) | 架构与工程决策日志（只追加） |
| [`SMOKE_TESTS.md`](./SMOKE_TESTS.md) | 核心使用路径冒烟验收清单 |
| [`docs/TODO.md`](./docs/TODO.md) | 未完成任务清单：**只放尚未完成的任务**，完成并验证后即从中移除（规则见「AI 协作与质量护栏」） |
| [`docs/REQUIREMENTS.md`](./docs/REQUIREMENTS.md) | 需求规格、架构决策、锁定决策表 |
| [`docs/AVALONIA-MIGRATION.md`](./docs/AVALONIA-MIGRATION.md) | WPF → Avalonia 12 / .NET 11 迁移设计、分阶段实施、Windows 11 验收单、现状与待办 |
| [`docs/ROADMAP.md`](./docs/ROADMAP.md) | 里程碑路线图与验收门槛 |
| [`docs/SCHEDULE.md`](./docs/SCHEDULE.md) | 排期、双轨推进规则、风险登记 |
| [`docs/BUILD.md`](./docs/BUILD.md) | 构建与发布总览（两平台构建步骤、首次配置、数据位置） |
| [`docs/WINDOWS-BUILD.md`](./docs/WINDOWS-BUILD.md) | Windows 端「拉取+编译+验收」运行手册 |
| [`docs/VERSIONING.md`](./docs/VERSIONING.md) | 版本号策略（git 派生，go-around 模式） |
| [`docs/RELEASING.md`](./docs/RELEASING.md) | 发版打 tag + GitHub 推送与脱敏自检流程 |
| [`docs/REMOTE-BUILD.md`](./docs/REMOTE-BUILD.md) | 远程 Windows 构建机：SSH/sshd_config 全部坑 + 克隆 + 远程编译 |
| [`docs/WIN11-VM.md`](./docs/WIN11-VM.md) | Win11 虚拟机实机调试指南（`tools/winvm.py` + `winvm-agent.ps1`） |
| [`docs/AI-WINDOWS-TASK.md`](./docs/AI-WINDOWS-TASK.md) | 喂给 Windows 端 AI 插件的构建/验收任务提示词 |
| `.env.example` | live 集成测试凭据占位（复制为 `.env` 填值，`.env` 已 gitignore） |
| `docs/LOCAL.md` | ⚠ **gitignored**：真实私有值（服务器/token/密码/构建机 IP），不进版本库 |

## 常见动作速查
- 改了库代码 → `dotnet test CalDesk.slnx` 必须绿。
- 改了 App（Avalonia）→ `./scripts/check.sh` 全绿；需要看图时跑快照（`CALDESK_SNAPSHOT_DIR`）。涉及窗口 Z 序/焦点/DWM/托盘的改动，再到 winbuild 真机验收，并在 Win11 VM 跑一遍 `python3 tools/winvm.py scenario batch3`（§12 清单的自动部分，约 30 分钟）。
- 改了实机工具（`tools/winvm*.py`、`winvm-agent.ps1`）→ `./scripts/check.sh` 全绿，再手跑 `python3 tools/tests/mutate_winvm_batch3.py`（须全部杀死），最后在 VM 上跑 `scenario batch3`。
- 发版 → `./scripts/release.sh patch`（或 minor/major）。
- 同步公开仓库 → 见 `docs/RELEASING.md` §3（先跑 §3.3 自检无私人信息）。

## 提交信息

提交信息规范属于发版流程，见 [docs/RELEASING.md](docs/RELEASING.md)。
