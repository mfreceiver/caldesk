# Win11 虚拟机实机调试指南（winvm）

> 移植并适配自 `lv6-remark` 的 `winvm` 工具链：在 Linux 开发机上通过 SSH 驱动局域网内的 Windows 11 虚拟机，对 **CalDesk** 进行单文件部署、桌面交互、截图取证、日志排查与实机烟测。

> 2026-12-23 在 Win11 虚拟机运行含最小化和独立待办栏的单主窗口版 `scenario batch3`，19 项全部通过，零警告。本次额外点击精简窗最小化按钮并从托盘还原，窗口状态和任务栏样式均符合预期。步骤 13 实际重启了 Explorer。5 次冷启动中位数 1147 ms，空闲 310 秒期间 CPU 平均占用 0.64%，未出现崩溃或 WER 报告。复验时请以当次 `batch3-report.json` 为准。场景使用隔离测试服务器，未覆盖与 calwidget 在同一 Radicale 清单上的双向操作。

## 1. 工具组成与工作机制

| 文件 | 作用 |
|---|---|
| [tools/winvm.py](../tools/winvm.py) | 本机 CLI 入口：封装连接、部署 `release/CalDesk.exe`、桌面控制、截图与 `smoke` 烟测 |
| [tools/winvm-agent.ps1](../tools/winvm-agent.ps1) | 虚拟机端纯 ASCII PowerShell 代理：`relay`（SSH Session 0）与 `serve`（桌面交互会话常驻） |
| [tools/winvm_scenarios.py](../tools/winvm_scenarios.py) | 实机验收的共享层：桌面命令封装（`CalDeskVmDriver`）、CalDAV 测试服务控制、`StepResult` / `ScenarioFailure` |
| [tools/winvm_batch3.py](../tools/winvm_batch3.py) | 桌面体验端到端验收（`scenario batch3`，见 [docs/AVALONIA-MIGRATION.md §12](./AVALONIA-MIGRATION.md)）：19 步、每步留证据写 `batch3-report.json`，失败即中止且 teardown 还原虚拟机 |
| [tools/tests/](../tools/tests/) | 实机工具的离线回归测试（`scripts/check.sh` 执行，输入是虚拟机真实回报过的数据）；`mutate_winvm_batch3.py` 是手工变异检查 |

双会话机制：
1. **Host 命令（SSH / Session 0）**：`info`、`shell`、`ps`、`kill`、`events`、`logs`、`config`、`install`、`runtime`、`agent`。
2. **Desktop 命令（交互桌面会话 `WinSta0`）**：`launch`、`shot`、`key`、`type`、`click`、`move`、`drag`、`scroll`、`windows`、`window`、`close`、`wait`、`eval`；验收另用 `zorder`、`fg`、`uia`、`menu`、`children`、`clipboard`、`maximize`、`zref`、`stop`，以及读/写 `WINDOWPLACEMENT` 的 `placement` / `setplacement`（回报键是 C# 成员名，如 `ShowCmd`）。首次调用会自动通过计划任务 `CalDesk-wvm-agent` 拉起桌面代理。
3. 每次调用 `winvm.py` 会按 SHA-256 自动同步 `tools/winvm-agent.ps1` 到虚拟机 `C:\ProgramData\CalDesk\wvm\winvm-agent.ps1`；产物与截图保存在本地 gitignored 的 `.build/winvm/<日期>/`。

## 2. 连接前提与环境变量

虚拟机要求：已启用 OpenSSH Server、桌面上**已登录且未锁屏**（`explorer.exe` 在 `SessionId > 0`），且 **SSH 登录用户与桌面登录用户为同一账户**。

| CLI 参数 | 环境变量 | 说明 |
|---|---|---|
| `--target USER@HOST` | `WVM_TARGET` | 必填，如 `<user>@<vm-ip>`（本机 VM 目标与凭据见 `pass show win11-vm`） |
| `--password-file PATH` | `WVM_PASSWORD_FILE` | 密码文件（经 `sshpass -f` 传参；不传则走 SSH 密钥）。本机 VM 凭据已存入 `pass`（`win11-vm`） |
| `--identity PATH` / `-i` | `WVM_SSH_KEY` | 指定 SSH 私钥路径 |
| `--dest PATH` | `WVM_DEST` | 虚拟机安装目录，默认 `C:\CalDesk` |
| `--artifacts PATH` | `WVM_ARTIFACTS` | 本机截图与报告目录，默认 `.build/winvm/<YYYY-MM-DD>` |

## 3. 常用命令速查

```bash
# 1) 环境、桌面会话与 .NET 11 运行时检查
python3 tools/winvm.py info
python3 tools/winvm.py runtime check
python3 tools/winvm.py runtime install          # 缺少 .NET 11 运行时时安装

# 2) 部署 release/CalDesk.exe 并启动截图
python3 tools/winvm.py install                  # 找不到 release/CalDesk.exe 时自动调用 ./scripts/publish.sh
python3 tools/winvm.py launch --wait --shot --window-shot

# 3) 窗口、交互、日志与崩溃排查
python3 tools/winvm.py windows --all
python3 tools/winvm.py key f5
python3 tools/winvm.py logs --lines 100         # 读取 %AppData%\CalDesk\caldesk.log
python3 tools/winvm.py events --hours 2         # 读取应用事件日志与 WER 报告

# 4) 一键基础烟测
python3 tools/winvm.py smoke --install

# 5) 桌面体验端到端验收（约 30 分钟；会先备份并临时清空虚拟机上的 CalDesk 数据，结束后还原）
./scripts/publish.sh && python3 tools/winvm.py install   # 先出包再装机：scenario 自己不构建、不安装
python3 tools/winvm.py scenario batch3
```

> **开跑前的四道闸门**（任一不过立即退出，虚拟机不被改动）：
> ① `release/CalDesk.exe` 不得早于最新源码（`src/` 下的源码与构建 props）；
> ② 虚拟机上已安装的 `C:\CalDesk\CalDesk.exe` 必须与它逐字节相同（大小 + SHA-256）——版本号相同不代表代码相同；
> ③ 桌面上不能有系统安全提示（如 Windows 防火墙询问）：它会让托盘溢出浮层打不开，且通常意味着**另一个会话正在驱动这台虚拟机**（这台机器的桌面可能与别的项目共用）。这类提示不是顶层窗口（窗口枚举里只列得到一个标题为空的代理占位，答完题后占位仍在），所以工具靠**前台窗口**的类名 `Shell_SystemDialog` 识别它。
> ④ 托盘溢出浮层必须真的能开能关：浮层窗口（Explorer 的 `TopLevelWindowForOverflowXamlIsland`，关着时也一直存在）若处在**最小化**状态，点任务栏箭头什么都不会画出来，而 UIA 照样列出托盘图标和坐标——照坐标右键就点在壁纸上，留下一个一直站着的桌面右键菜单。浮层是否在屏幕上只看窗口样式（`WS_VISIBLE` 且未最小化；关着的浮层只是隐藏、并非最小化，所以“未最小化”不等于“打开”）。工具先对最小化的浮层只做 `SW_RESTORE` 并按 Esc 关闭，再点一次箭头证明它能开、点一次证明它能关；修不好就报错并建议重启 `explorer.exe`。（2026-12-09 实测：谁把浮层最小化的没有查明；对显示中的浮层发 `SW_MINIMIZE` 可精确复现，`SW_HIDE` 无效。）
>
> 遇到别的程序留下的防火墙询问：**两个按钮都不要替别人点**——「允许」是给来路不明的程序开放防火墙，「取消」会为它写入一条阻止规则，两者都该由那个程序的主人决定。如果弹出它的程序早已退出（询问成了孤儿；2026-12-08 有一条站了 16 个小时，当天的运行全因此失败），可以只结束承载这条询问的进程：`PickerHost.exe -Embedding`（命令行含 `FirewallNotificationDialogServer`；先按 pid 核对身份再结束）。实测询问消失、防火墙规则一条不变，之后系统需要时会重新拉起它。
> 报告 `batch3-report.json` 的 `build` 字段记录被测构建的哈希；失败时另附 `failure_context`（可见窗口与系统提示）和 `caldesk.log.tail.txt`。

> **「立即同步」的判定口径**（2026-12-11 起；`tools/winvm_synclog.py`，托盘菜单步骤和提醒步骤共用同一条规则）：打开托盘菜单的路径（找图标、开浮层、等菜单弹出）本身要 8 秒以上，所以工具在**菜单项被激活的那一刻**打时间戳（证据里的 `itemClickUtc`，宿主机时钟）。测试服务器跑在宿主机上，用自己收到请求的时刻给每条请求记账（`recvEpoch`，毫秒精度），所以早于激活时刻开始的那一轮不可能是点击造成的——哪怕只早 1 毫秒。服务器日志里激活之后、状态 207 **且服务器 note 以 `sync-collection` 开头**的 REPORT（`sync-collection(empty)`／`sync-collection(delta)`，一个日历一次同步恰好一条）按**条数**切成同步轮次（`perRound` = 服务器上未删除的日历数），且每轮报告的路径必须与**未删除日历的 `href`**（测试服务器的实际形状是 `/calendars/caltest/work/`、`/calendars/caltest/personal/`、`/calendars/caltest/holidays/`——`HOME_PATH` + 日历 slug，见 `tools/caldav_test_server.py`；与 REPORT 请求的 path 同样归一化；证据里的 `expectedPaths`）**恰好一一对应**——只有条数凑够、路径也对得上的才算一轮，切分与时间间隔无关：慢的一轮不会被拆开，紧接着的两轮不会被合并；以激活后到达的第一条 REPORT 为锚向前切，跨过读数时刻的那一轮不会错位。每轮按**开始时刻**归类：`beforeClick`（激活前开始：定时器的那一轮，无论菜单做了什么）、`attributed`（激活时刻起 10 秒内开始）、`later`（更晚：长观察期间的定时 tick，只报告、不计数）；凑不满一轮的同步 REPORT 记为 `leftover`；其它请求（非 REPORT、非 207、以及 207 但 note 不是 `sync-collection` 的 REPORT——calendar-query 重新拉取、全量重同步、calendar-multiget 回来同样是 207，状态码分不出种类）记入 `otherRequests`（条数）与 `otherReports`（明细，带服务器的 note）；**note 缺失的 207 REPORT 不算同步报告**（旧日志或别的服务器没有记录种类时），失败行里写成 `(no note)` 并附一句说明，而不是默认它是同步——这样的一轮判 `attributable=False`。**恰好一轮是点击的、没有更早的轮次、也没有剩余**（`attributable`）才算通过。点击窗口会不会撞上定时器，另按**进程启动时刻**推算的 tick 窗口（启动后 3–18 秒，之后每 5 分钟一段）在服务器的真实时间戳上核对（`timerTickWindowsInRound`，为空才算证明）。失败信息一行给出全部事实，例如 `menu item activated at 18:51:27.000Z: rounds before it = []; rounds within 10s after it = [18:51:28.500Z–18:51:28.500Z, 3 requests]; later rounds = [18:52:49.500Z–18:52:49.500Z, 3 requests]; sync reports completing no round = 0; other requests = 0`。离线回归测试里保存着 2026-12-09 那次失败运行（batch3-022840）的完整服务器请求日志（`tools/tests/test_winvm_synclog.py`）。

> ⚠ 隐私约定：真实 VM IP、密码文件路径与 CalDAV 账号只保存在 `docs/LOCAL.md` 或临时会话环境变量中，绝不写入已跟踪文件。

## 4. 验收清单（§12）子项与证据对照

验收清单在 [`docs/AVALONIA-MIGRATION.md` §12](./AVALONIA-MIGRATION.md)。下表把每个子项对应到**一种**主证据：改了步骤名或报告字段时同步改这张表。

- **自动**：报告 `batch3-report.json` 里对应字段必须通过该步骤的断言，否则全套直接失败。
- **需目检**：机器只负责留下截图或数值，结论要人看图判断。
- **需人工／物理机**：虚拟机里做不了（多屏、输入法、真实登录等），或不在本工具范围。

| 清单子项 | 主证据 | 状态 |
|---|---|---|
| §12-1 含空格路径启动、关于窗口为中文 | 步骤 2 → `spaceExe`、`runningPath`、`descriptionGlyphPixels` | 自动 |
| §12-1 SQLite 可写可读 | 步骤 3 → `weekShowsEvent`（同步下来的事件已入库并显示） | 自动 |
| §12-1 关于窗口版本与构建一致 | 步骤 2 → `shownVersion` 等于 `productVersion` | 自动 |
| §12-1 中文字形与图标外观 | 步骤 2 截图 → `needsVisualCheck` | 需目检 |
| §12-1 冷启动到可见（目标 ≤ 2 秒） | 步骤 17 → 5 次冷启动，判 `medianMs` ≤ `targetMs`（2000 ms；超标仅记 **WARN** 而非 FAIL）；单次超时（40 s）、提前退出、窗口标题或进程不符、缺少计时字段判 FAIL；`runsMs`、`hostRunsMs`、`minMs`、`maxMs` 只记录不判定 | 自动（超标 WARN） |
| §12-1 空闲 CPU／内存（增长低于阈值） | 步骤 18 → 稳定 10 s 后连续 300 s（10×30 s）采样，判增长／变化低于阈值（`cpuPercentAvg` < 5%、`privateMBDelta` ≤ 48 MB、`workingSetMBDelta` ≤ 96 MB、`privateSlopeMBPerMin` < 1.0 MB/min、`abs(handlesDelta)` ≤ 500、`abs(threadsDelta)` ≤ 20、`allResponding` 为真且期间崩溃／WER 为 0），任一超标判 FAIL；原始 `samples`、`cpuPercentPerInterval`、`cpuPercentMaxInterval`、`windowSeconds` 只记录 | 自动 |
| §12-1 Windows 构建机源码构建、测试、出包 | 不在本工具范围（见 [`docs/WINDOWS-BUILD.md`](./WINDOWS-BUILD.md)） | 需人工 |
| §12-2 旧配置（含独立周月尺寸）、数据库和已存凭据启动 | 无（本场景用的是清空后的隔离配置） | 需人工 |
| §12-3 自绘标题栏、不透明、系统阴影与圆角 | 步骤 4 截图 | 需目检 |
| §12-3 不进任务栏和 Alt+Tab | 步骤 4 → `toolWindow` | 自动 |
| §12-3 普通／置顶／桌面三种模式与切换 | 步骤 4 → `ranks`（含未激活的参照窗，验「沉底」） | 自动 |
| §12-3 重启后保持模式 | 步骤 4 → `restarted` | 自动 |
| §12-3 精简桌面模式不抢前台；展开可激活、收起恢复桌面模式 | 步骤 4 → `focusVerdicts`（`failed` 为空）、`expandedForeground`、`afterCompact` | 自动 |
| §12-3 显式打开的对话框能获得输入焦点 | 步骤 4 → `dialogFocus` | 自动 |
| §12-4 标题拖动区两点均可移动窗口，按钮上拖动不动 | 步骤 5 → `titleStrip`、`headerBand`（标题区第二点）、`todayButton` | 自动 |
| §12-4 锁定后拖不动、缩放与导航仍可用、有提示 | 步骤 6 → `dragWhileLocked`、`headerBandDragWhileLocked`、`resizeWhileLocked`、`tooltipHits` | 自动 |
| §12-4 精简与综合形态共用窗口句柄，各自的位置与尺寸跨切换、跨重启保持 | 步骤 7 → `afterWeekMonth`、`afterRestart`、`monthAfterRestart`、`weekAfterMonth` | 自动 |
| §12-4 拖动时同步、松手只补一次刷新；滚动条与四边四角 | 无（步骤 7 的 `monthResize` 只证明原生缩放可用一次） | 需人工 |
| §12-5 混合 DPI／副屏／负坐标 | 无 | 需物理机 |
| §12-6 周月内容逐项目视 | 步骤截图 | 需目检 |
| §12-6 字号 S／M／L | 步骤 9 → `small`、`medium`、`large`、`smallAgain`，比较同一日程文字高度及可见文字高度总和 | 自动（仅度量） |
| §12-7 浅色／深色／跟随系统，含运行中翻转系统主题 | 步骤 8 → `explicitOppositeOfSystem`、`systemFlipped`、`systemRestored` | 自动 |
| §12-8 快速新增能从托盘打开与关闭 | 步骤 11 → `新建事项`（`opened`、`closed`） | 自动 |
| §12-8 输入法候选位置、Enter／Esc、提醒与重复规则 | 无（逻辑由无头测试覆盖，输入法行为只能人工看） | 需人工 |
| §12-9 测试连接并发现日历 | 步骤 3 → `syncStatus`、`calendars`、`serverRequestsAfterSave` | 自动 |
| §12-9 只读与缺失日历、全量重同步、离线与冲突 | 无（同步引擎由 live 集成测试覆盖） | 需人工 |
| §12-10 托盘恰好一个图标；单击无动作、双击切换一次 | 步骤 10 → `icons`、`singleClickFlips`、`doubleClickFlips` | 自动 |
| §12-10 右键菜单八项逐项可用（含新建待办） | 步骤 11 → `items` 及各项子证据 | 自动 |
| §12-10 隐藏窗口后提醒照常出现且不重复 | 步骤 12 → `hidden`、`toastDetectedAfterS`、`occurrences` | 自动 |
| §12-10 Explorer 重启后托盘图标恢复 | 步骤 13 → 仅在确认资源管理器文件夹窗口数为 0 且无文件操作窗口时执行（有活动窗口或计数不可读均跳过重启并记 **WARN**）；结束前的**最后一次复查与结束在同一次调用里**：同一次调用读 `COUNT`（文件夹窗口数）与 `BUSY`（文件操作窗口数），都为 0 才结束，否则不杀；**只结束已核实的外壳属主**——任务栏窗口（`Shell_TrayWnd`／`Shell_SecondaryTrayWnd`）与桌面窗口（`GetShellWindow()`）的属主，逐个按 pid 现场核实进程名确为 `explorer.exe`，同名的其它进程（如在独立进程里打开的文件夹窗口）不动。`BUSY=-1` 表示这次枚举自己读失败（任一原生调用返回失败——含先 `SetLastError(0)` 再读 `GetWindowTextLength` 得到长度 0 且 last-error 非零的读取失败——或任一窗口的属主无法核实），按「读不到就不杀」处理并跳过记 WARN；`NOSHELL` 表示读不到任何外壳属主，同样不杀；发终止之前还要把外壳属主读成**进程实例**（pid + 进程启动时间 `StartTime`），读不到同样不终止、记 WARN。执行后 15 s 内未自动拉起（`autoRestart=false`）时改由脚本手动拉起（`manualLaunch=true`，再等 30 s）仍可 PASS；判 Explorer 恢复就绪、45 s 内日志出现 `Tray: Created (TaskbarCreated`、`icons`=1、`menuItems` 匹配 8 项且 Esc 可关菜单，否则 FAIL。**终止本身的结论**报告与手册同一口径：① 停止调用当场发现桌面在用（`COUNT`/`BUSY` 任一非 0）、`BUSY=-1`、`NOSHELL`、发终止前读不到外壳属主的实例——不终止，跳过记 **WARN**；② 终止脚本**明确执行失败**（代理回报 `COMMAND_FAILED`／`SCRIPT_FAILED` 等错误码，与 ssh 超时、通信失败这类「脚本根本没跑」分开）→ **FAIL**，报告写 `终止脚本执行失败（<code>：<error>）；回读：…。终止未确认完成，按失败处理`——回读只说明原实例是否还在，证明不了「explorer.exe 保持原样」，所以即使回读显示原实例已不在也记 FAIL 而不记「保持原样」（仅当回读显示原实例仍在时加「不按“保持原样”记」）；③ **回复丢失**（超时、通信失败）不重复终止，只按同一套外壳身份（pid + 启动时间）用只读调用回读，pid 被新进程复用不算原实例仍在：原实例仍在 → FAIL（`stillRunning`）；回读本身失败（`ERR=1`）、无应答或缺 `SHELL=` → FAIL（`outcomeUnknown` 或 ScenarioFailure，结论「未知」，不得报成功）；原实例全部不在 → 视为已结束（`confirmedAfterLostResponse`），继续后面的拉起检查；④ 成功回复自相矛盾（结束的进程集合 ≠ 外壳属主集合、`LEFT`≠0、`NEW` 含刚结束的实例（同一 pid 且同一启动时间；同 pid 不同启动时间是 Windows 拉起的新外壳，不算）、`BUSY=-1` 或 `COUNT`≠0 却带非空 `PIDS=`）→ FAIL；`autoRestart`、`manualLaunch`、`menuClose`、`trayLogLines`、`userActivityBeforeRestart`、`explorerStop`（保留停止调用当场读到的 `COUNT`／`URLS`／`BUSY`）只记录 | 自动（桌面忙时跳过记 WARN） |
| §12-10 退出与启动后快速退出都无残留 | 步骤 14 → 常规托盘「退出」与启动（20 s 内）后首次查到可操作图标（30 s 内，否则 FAIL）即点的快速退出，各判 15 s 内窗口关闭、进程清零（`afterTrayExit`／`afterFastExit`=0）且 1 s 后 UIA 查询无未离屏 CalDesk 图标（`trayIconsAfterExit`／`trayIconsAfterFastExit`=0），否则 FAIL；`secondsFromLaunchToExitClick` 记在调用 `click_tray_menu("退出")` 之前（开菜单并点击前）且无时间上限，与 `fastQuitPid` 仅作记录；空图标查询（`_tray_icons_now`）不验证溢出浮层窗口实际可见（无箭头按钮时亦直接返回空） | 自动 |
| §12-10 系统通知开关关闭时的行为 | 无 | 需人工 |
| §12-11 开机启动的启动项带引号 | 步骤 15 → `value`、`valueAfterDisable` | 自动 |
| §12-11 重新登录后真的自动启动 | 无 | 需人工 |
| §12-11 时区与日期变化后「今天」自动跟上 | 步骤 16 → `browsedKeptDuringDateChange`、`dayChangeAutoAfterS`、`restoreViaF5` | 自动 |
| §12-11 真实跨午夜、睡眠恢复、会话重连 | 无（跨午夜用换时区模拟，见步骤 16） | 需人工 |
| §12-11 可控的启动失败、同步错误对用户可见 | 无 | 需人工 |
| 零崩溃与 WER 报告 | 步骤 19 → `newEvents`、`newWer` | 自动 |
| 虚拟机还原（预开的记事本原样保留） | 顶层 `teardown`（仅接管桌面后执行，未接管则跳过）→ `_preexisting_notepad_check` 断言预检记录的所有记事本 PID 仍在运行、可见且有标题窗口的 HWND 仍在、且各窗口 `WINDOWPLACEMENT`（`showCmd` 相同，正常矩形 `left`/`top`/宽/高各误差 ≤ 2 px）未变，任一不符经 `KillNotepadFailed` 判 FAIL（不校验标题、标签页内容、Z 序与焦点）；通过时记录 `label="NotepadCheck"` 的 `preexisting`、`preexistingUntouched`、`preexistingWindows` | 自动 |

> 用途：每轮全套通过后，对着这张表看一眼「自动」行是否都有本轮证据；「需人工」各行是人工验收还要做的部分，不能因为全套通过就当作已验证。
