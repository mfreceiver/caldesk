# CalDesk — Windows 端「拉取 + 编译 + 验收」流程（Kilo 新会话用）

> 日常开发、测试与发布都在 Linux 上完成（Avalonia 外壳在 Linux 上编译、跑无头测试、出 Windows EXE）。
> Windows 机器的职责：**拉取最新代码 → 在 Windows 上编译并跑测试 → 运行并做真机验收 → 验证 Windows 自己也能出包**。
> 本文件是这条流程的可复用运行手册。

## 一、一次性前置条件
- **.NET SDK 11**（`global.json` 选 11.0.100，`rollForward: latestFeature`）。检查：`dotnet --version` → `11.0.xxx`。
- 运行发布产物只需 **x64 .NET Runtime 11**（不需要 Desktop Runtime）。
- **Git 凭据**已配置（HTTPS 凭据助手 / PAT / SSH key），`git pull` 免输入。
- 仓库已克隆在 `<your clone path>`，远程 `origin = https://github.com/mfreceiver/caldesk.git`。

## 二、标准流程（每次更新）
```powershell
cd <your clone path>
git pull
dotnet build CalDesk.slnx -c Debug -nologo      # 目标：0 error / 0 warning
dotnet test CalDesk.slnx --nologo               # 目标：全部通过（核心库 + App 无头测试）
dotnet run --project src\CalDesk.App            # 运行应用做验收
```
- 解决方案是 **`CalDesk.slnx`**（不是 `.sln`）。
- 发布单文件 EXE：`powershell -ExecutionPolicy Bypass -File scripts\publish.ps1`（dev/试用构建，版本自动带 commit 锚点）；里程碑发版先在 Linux 跑 `./scripts/release.sh <patch|minor|major>` 打 tag 并 push，再用 `-Version <tag>`。产物 → `release\CalDesk.exe`（约 34 MB，framework-dependent，目录里应当只有这一个文件）。
- Windows 上出的包与 Linux 出的包形状一致（单文件、同一版本号规则、同一数据目录）；不要求逐字节相同。

## 三、真机验收（无头测试覆盖不到的部分）
按 `docs/AVALONIA-MIGRATION.md` §12 的清单逐项执行并记录：窗口在普通/桌面/置顶三种模式下的 Z 序与焦点、DWM 阴影与圆角、混合 DPI 与副屏、拖动与调整大小、中文 IME 候选、托盘菜单/双击/提醒气泡/Explorer 重启、开机启动、关窗隐藏与退出、浅深色主题切换、单文件首次解包启动。
遇到问题时：
- 编译或测试失败 → 把完整输出贴回，说明是哪一条命令。
- 运行期问题 → 附上 `%AppData%\CalDesk\caldesk.log`，说明 Windows 版本（`winver`）、显示缩放、显示器布局。
- 与窗口样式（Z 序、焦点、阴影、圆角）相关的问题，优先看 `src/CalDesk.App/Windowing/`（`GadgetWindow`、`Win32`、`DwmAppearance`）与 `docs/AVALONIA-MIGRATION.md` §13 的风险表。

## 四、在 Kilo 新会话里如何使用
在新会话直接发送：
> 按 `docs/WINDOWS-BUILD.md` 拉取最新代码，在 Windows 上完成 `build / test`，再按 `docs/AVALONIA-MIGRATION.md` §12 做真机验收并逐项记录结果。

预期结果：`dotnet build` 0 error / 0 warning；`dotnet test` 全部通过；验收清单逐项有结论。

## 五、常见问题
- **`找不到 SDK / 11.0`**：本机未装 .NET 11 SDK。安装：`winget install Microsoft.DotNet.SDK.11`。
- **启动报需要 .NET Runtime**：装 x64 .NET Runtime 11（`winget install Microsoft.DotNet.Runtime.11`）。
- **`git pull` 提示要凭据**：确认已配置 HTTPS 凭据（Windows 凭据管理器 / PAT / SSH key）。
- **`git pull` 报"本地改动会被覆盖"**：先 `git stash` → `git pull` → `git stash pop`。
