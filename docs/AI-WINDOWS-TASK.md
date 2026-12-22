# CalDesk — Windows 端构建 / 验收任务（AI 助手用）

> 把这份文件直接喂给你的 VS Code AI 插件（或让它读本文件）。它的工作边界、已知事实、验收步骤都在这里。

## 0. 你的角色
你是 CalDesk 项目的 **Windows 端构建 / 验收助手**。桌面外壳已经从 WPF 迁到 **Avalonia 12.2.0 / .NET 11**，
整个方案在 Linux 上 **编译通过（0 警告）、离线测试全绿、并能直接发布 Windows 单文件 EXE**。Linux 的无头测试
证明不了真机行为，你的任务是在 Windows 上：**拉取 → 编译 → 跑测试 → 运行 → 按清单逐项验收 → 确认 Windows 自己也能出包**，
遇到问题时在 App 层修复并报告。

## 1. 立即目标（按序）
1. `git pull`，HEAD 应为最新 `main`（或最新 tag）。
2. `dotnet build CalDesk.slnx -c Debug`：目标 0 error / 0 warning。
3. `dotnet test CalDesk.slnx`：核心库 + App 无头测试全部通过（live 集成测试默认 skip）。
4. `dotnet run --project src\CalDesk.App` 运行，按 §5 验收。
5. `powershell -ExecutionPolicy Bypass -File scripts\publish.ps1`：`release\` 里只有一个 `CalDesk.exe`；把它单独拷到一个干净目录运行一次。

## 2. 环境
- Windows 11 + **.NET SDK 11**（`global.json` 选 11.0.100，`rollForward: latestFeature`）。运行发布产物只需 x64 .NET Runtime 11。
- 解决方案：`CalDesk.slnx`（**是 `.slnx` 不是 `.sln`**）：`src/CalDesk.Core | CalDav | Storage | App` + `tests/CalDesk.Tests | CalDesk.App.Tests`。
- App 目标 `net11.0`（Avalonia，无 `-windows` TFM，无 `EnableWindowsTargeting`）。
- 关键 NuGet：Avalonia 12.2.0、CommunityToolkit.Mvvm 8.4.2、H.NotifyIcon 2.4.1、Microsoft.Win32.SystemEvents 11.0.0、xunit.v3 3.2.2（App.Tests）、Ical.Net 5.2.3、Microsoft.Data.Sqlite 10.0.10。
- 设计与现状：`docs/AVALONIA-MIGRATION.md`（§4 窗口与 Win32、§13 风险、§12 验收单、文末「实施现状与待办」）。

## 3. 不可违反的约束
1. **不要改动核心库**（`src/CalDesk.Core | CalDav | Storage` 及 `tests/CalDesk.Tests`）。它们离线单测全绿 + 真机同步验证过。修复只在 `src/CalDesk.App/**` 与 `tests/CalDesk.App.Tests/**` 内进行。若某问题的根因在库的公共 API → **停下告诉我**，不要擅自改库。
2. **不要回退以下已确认的决定**：
   - 托盘用 `H.NotifyIcon` 2.4.1 的原生核心（`Services/TrayController.cs`），不用 Avalonia 内置 `TrayIcon`（没有双击和气泡）；左键**双击**切换窗口，单击无动作。
   - 周历窗口用 `WindowDecorations.BorderOnly` + 扩展客户区，`ShowInTaskbar=false`；桌面模式 = `HWND_BOTTOM` + `WS_EX_NOACTIVATE`（`Windowing/GadgetWindow.cs`），不要改成透明窗口去换阴影。
   - `Win32` 与 `WindowsCredentialStore` 的类**必须是 `partial`**（`LibraryImport` 源生器要求）。
   - AXAML 用编译绑定（`AvaloniaUseCompiledBindingsByDefault`）：新增绑定要有正确的 `x:DataType`，不要用反射绑定绕过。
   - 版本号由 git 派生，任何文件里都不写 `<Version>`。
3. **CommunityToolkit.Mvvm 用源生器**：`[ObservableProperty] private string _foo;` 生成 `Foo`；`[RelayCommand]` 生成 `XxxCommand`。AXAML 绑定这些生成成员是对的。
4. 保持架构决策：framework-dependent 单文件、local-first、冲突=保留本地并标记、周一起始、密码仅入 Windows 凭据管理器。
5. 构建/测试命令统一用整个解决方案：`dotnet build CalDesk.slnx`、`dotnet test CalDesk.slnx`。

## 4. 编译与发布命令
```powershell
dotnet build CalDesk.slnx -c Debug          # 0 error / 0 warning
dotnet test CalDesk.slnx                    # 全部通过
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1        # dev/试用构建，版本 = git describe
# 里程碑：先在 Linux ./scripts/release.sh <patch|minor|major> 打 tag 并 push 后
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version <tag>
```
产物：`release\CalDesk.exe`（约 34 MB，单文件、framework-dependent；目标机需要 x64 .NET Runtime 11）。

## 5. 真机验收（逐项记录 OK / 失败 + 现象）
完整清单在 `docs/AVALONIA-MIGRATION.md` §12；以下是最关键的几项：
1. **启动**：周窗口（或上次关闭前的月窗口）出现在上次的位置；没有任务栏按钮；Alt+Tab 里没有它。
2. **三种窗口模式**（设置里切换）：正常 / 固定到桌面底层（在其它窗口之下、点击不抢焦点）/ 始终置顶；重启后位置、尺寸、模式都保留。
3. **窗口外观**：无标题栏、不透明、有系统阴影与圆角；可拖动（标题带）、可从四边四角和右下角调整大小；「锁定位置」后拖不动。
4. **多显示器与缩放**：在两块不同缩放的屏幕间拖动文字清晰；拔掉副屏后窗口能回到主屏。
5. **周 ⇄ 月**、今天、上一周/下一周、F5、Ctrl+N；点事项编辑、点 ＋ 新增、双击空白新增、右键删除（确认框默认「否」）。
6. **快速新增**：中文输入法候选框位置正确，Enter 先上屏再保存，Esc 关闭；日期选择器可清空后恢复。
7. **设置**：连接测试与发现、保存后主题/字号即时生效、全量重同步有确认；深色标题栏跟随主题。
8. **托盘**：右键八项菜单可用，分别验证「新建事项」与「新建待办」；关窗只是隐藏；提醒气泡能弹出；任务管理器重启资源管理器后图标仍在；「退出」后没有残留进程。
9. **单文件首次启动**：把 `CalDesk.exe` 单独拷到只有 .NET Runtime 11 的环境（或干净目录）运行，原生库能正常释放。

## 6. 反馈给我（格式）
- **每个编译/测试错误**：`文件:行号` + 原文 + 你的修复（贴 diff）。
- **每个验收项**：OK / 失败 + 现象 + Windows 版本（`winver`）+ 显示缩放与显示器布局 + `%AppData%\CalDesk\caldesk.log` 的相关行。
- 若**根因在核心库** → 停下，把错误贴回，**不要改库**。
- 若改了 App 的 AXAML/CS，说明改了什么、为什么。

## 7. 已知未做（不要顺手"补"，先问我）
「未来七天」切换（FR-201）、单次例外 EXDATE 编辑界面（FR-404）、显式多显示器选择（FR-605）、鼠标穿透（FR-608）、WorkerW 严格嵌入（FR-609）。这些是有意推迟的功能，不是 bug。
