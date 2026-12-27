# CalDesk — 构建与发布

> 桌面外壳是 **Avalonia 12.2.0 / .NET 11**（见 `AVALONIA-MIGRATION.md`）。目标机装 x64 .NET Runtime 11 →
> 采用 **framework-dependent 单文件** 发布（不打包运行时）。**Linux 是日常门禁机**：编译、全部离线测试、
> 出 Windows EXE 都在 Linux 完成，不需要任何交叉工具链；Windows 机器用于真机验收和验证"Windows 自己也能出包"。

## 一、构建机要求
- **Linux（日常）**：.NET SDK 11（`global.json` 选 11.0.100，`rollForward: latestFeature`）；`export DOTNET_ROOT=$HOME/.dotnet`。
- **Windows（验收 / 出包）**：Windows 11 + .NET SDK 11；Git（克隆 `https://github.com/mfreceiver/caldesk.git`）。

> ℹ 2026-12 起 `origin` 已统一迁移至 GitHub `mfreceiver/caldesk`（公开单线，提交/tag 须用 GitHub noreply 邮箱）；私人账号与构建机地址仍只放在 gitignored 的 `docs/LOCAL.md`。

### 一.1 Linux 验证流程（每次改动的门禁）

统一质量门禁使用 `./scripts/check.sh`；以下命令可用于单独构建、测试和出包。
```bash
export DOTNET_ROOT=$HOME/.dotnet; export PATH="$DOTNET_ROOT:$PATH"
dotnet build CalDesk.slnx -c Debug --no-incremental   # Core/CalDav/Storage/App/两个测试项目，0 警告 0 错误
dotnet test CalDesk.slnx --no-build                   # 核心库单测 + App 无头界面测试
./scripts/publish.sh                                  # 单文件 release/CalDesk.exe
# 实时集成测试（会往目标日历写入！只用一次性测试日历）：
CALDAV_TEST_URL=http://127.0.0.1:5233/user/work/ CALDAV_TEST_USER=user CALDAV_TEST_PASS=pass \
  dotnet test tests/CalDesk.Tests --no-build
# 可选：把周/月窗口与各对话框渲染成 PNG 供人工看图
CALDESK_SNAPSHOT_DIR=$HOME/.cache/caldesk-snapshots dotnet test tests/CalDesk.App.Tests --no-build --filter FullyQualifiedName~Snapshot
```
- App 层测试在 `tests/CalDesk.App.Tests`（xunit.v3 + Avalonia.Headless，已加入 `CalDesk.slnx`），无头平台跑真实的 AXAML、绑定与窗口逻辑。
- **无头测试证明不了的**（必须真机）：窗口 Z 序与焦点、DWM 阴影与圆角、混合 DPI、中文 IME、托盘菜单与气泡、单文件首次解包启动。清单见 `AVALONIA-MIGRATION.md` §12。
- 本地测试服务器用 Radicale 的 cheroot 模式（`pip install "radicale[cheroot]"`，配置 `[server] type = cheroot`）；内置 wsgiref 在突发下会丢连接。
- 不要把构建/发布产物写到 `/tmp`（接近满的内存盘）；用仓库内 `release/`、`bin/obj` 或 `~/.cache`。

## 二、目标机要求（运行）
- **x64 .NET Runtime 11**（普通运行时即可，不再需要 Desktop Runtime）
- Windows 11 x64（支持并验收的环境；更老的 Windows 版本能启动但未验证）

## 三、发布
两个等价脚本：`scripts/publish.sh`（Linux/macOS/Windows）与 `scripts\publish.ps1`（Windows）。清空 `release/`、单文件、去 pdb、framework-dependent，并断言目录里只有 `CalDesk.exe`。
```bash
# ① dev/试用构建（默认）：不带 -Version → 版本号自动 = git describe（带 commit 锚点，可追溯、可覆盖升级）
./scripts/publish.sh
# ② 里程碑发版：先 ./scripts/release.sh <patch|minor|major> 打 tag 并 push，再用 -Version <tag> 出干净版本号
./scripts/publish.sh -Version 0.2.1
```
```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version <tag>
```
产物 `release/CalDesk.exe`（约 34 MB；`release/` 已 gitignore）。`-Version` 给出的 tag 必须存在于 HEAD，否则脚本拒绝。

### 三.1 版本号机制（git 派生，单一权威）
- 版本号**不写在任何文件里**，构建期由 `Directory.Version.props` 从 git 派生：`InformationalVersion = git describe --tags --always --dirty`（「关于」窗口显示），`FileVersion = <major>.<minor>.<patch>.<提交数>`。
- **里程碑发版**：`./scripts/release.sh <patch|minor|major>` → `dotnet test CalDesk.slnx` 门禁 → 生成 changelog → 打 annotated tag → `git push origin main <tag>` → `publish.sh -Version <tag>`。
- **同族小修 / 试用构建**：直接 `git commit` → `publish.sh`（不带 `-Version`）。
- 细节见 [`VERSIONING.md`](./VERSIONING.md)；发版/推送流程见 [`RELEASING.md`](./RELEASING.md)。

## 四、首次运行配置
1. 启动 `CalDesk.exe`（首次窗口为空属正常，尚未连接账户）。
2. 托盘图标右键 → **设置**。
3. 填入服务器地址、用户名、密码（密码仅存入 Windows 凭据管理器，不落盘）。
4. 点 **保存** → 自动发现日历并开始同步；之后按设置的间隔（默认 5 分钟）自动同步，托盘「立即同步」可手动触发。

## 五、数据与凭据位置
- 本地缓存（SQLite）：`%AppData%\CalDesk\caldesk.db`；设置：`%AppData%\CalDesk\settings.json`（迁移前 WPF 版本写下的设置与数据库直接沿用）
- 密码：Windows 凭据管理器（目标名 `CalDesk:account:<id>`），**绝不写入 DB / 配置 / 注册表明文**
- 日志：`%AppData%\CalDesk\caldesk.log`
- 单文件 EXE 的原生库（Skia、HarfBuzz、SQLite）首次启动时释放到 `%TEMP%\.net\` 下的缓存目录

## 六、MVP 范围与已知限制
- ✅ 多日历、周视图、月份视图、增删改、全天、基础重复显示、定时同步（退避重试与冲突处理）、托盘（显示／隐藏、新建、同步、同步状态与冲突、设置、关于、退出）、开机启动、无边框不透明窗口（普通/桌面/置顶）、位置锁定、每事项提醒。
- ⏸/❌ 暂缓/放弃：复杂重复编辑器、本次及以后、多账户合并、WinUI Widgets、自然语言解析、WorkerW 严格嵌入、鼠标穿透。
- 同步冲突：本地与远端同时改动 → 标记「冲突」并保留本地草稿，由用户选择「采用服务器版本」或「用本地版本覆盖」，冲突未处理前不可再编辑，**绝不静默覆盖**。
- 🟡 仍待完善：「未来七天」切换（`FR-201`）、单次例外 `EXDATE` 编辑界面（`FR-404`）、多显示器选择（`FR-605`）。
