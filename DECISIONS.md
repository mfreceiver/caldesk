# DECISIONS.md — 架构与工程决策日志

> **只追加（Append-only）**：记录重大架构变更、选型理由与放弃的替代方案。

| 日期 | 决策 | 原因 | 放弃了什么 |
|---|---|---|---|
| 2026-07-15 | 本地优先（SQLite）+ outbox 合并队列 | 保证断网可看可写、界面秒开、不因网络失败丢失操作 | 纯在线直接请求模式 |
| 2026-07-15 | 显式冲突选择，禁止静默 LWW | 个人多端（手机/桌面）并发改日程时静默覆盖会丢数据 | 最后写入者获胜（Last-Write-Wins） |
| 2026-07-17 | 不透明无边框窗口（`BorderOnly` + DWM 阴影） | 透明分层窗口在焦点、清晰度与拖拽上稳定性差 | 透明窗口 + 窗口透明度滑块 |
| 2026-07-23 | 主同步机制采用 `sync-collection`（`sync-token`） | Radicale 已支持，增量拉取与删除探测更准确；仅保留 `calendar-query` 兜底 | 仅使用时间范围 `calendar-query` |
| 2026-11-11 | 版本号完全由 Git 派生（`Directory.Version.props`） | 消除手工改版本号导致的遗漏与版本倒退 | 在 `.csproj` 或代码里硬编码版本号 |
| 2026-11-29 | 桌面外壳由 WPF 迁移至 Avalonia 12.2.0 / .NET 11 | 同一份源码可在 Linux 编译、无头 UI 测试并交叉出单文件 Windows EXE | 继续仅在 Windows 上编译与测试 WPF |
| 2026-11-29 | `CalDesk.App.Tests` 锁定 xUnit v3 `3.2.2`，核心 `CalDesk.Tests` 保留 xUnit v2 | `xunit.v3 4.0.3` 与 `Avalonia.Headless.XUnit 12.2.0` 存在二进制签名不兼容 | 强行升级全部测试项目到最新 xUnit v3 |
| 2026-12-06 | 建立统一质量闸门 `./scripts/check.sh` 与 `.editorconfig`，全面移除 `ocmar` 历史工作流目录 | 为非科班用户提供单一可机检门禁（格式/编译/测试/依赖方向/防密钥），减少历史旧计划对 AI 会话的干扰 | 保留多套未集成的零散命令与过时 WPF 计划文档 |
| 2026-12-06 | 确定 M7 五批次收尾决策：`release.sh` 强制接入 `check.sh`；第四批加入「今天起 7 天」滚动周视选项；桌面暂不做单次重复例外编辑（仅展示并保留手机端例外）；正式 tag 前完成物理双屏与真人中文 IME 验收 | 按风险分批收敛基线、Win11 实机行为与数据安全性，避免高风险新范围拖延桌面和同步稳定性验证 | 在基础基线与 VM 全套行为未稳固前直接扩展复杂 RRULE 编辑或显式多屏配置器 |
| 2026-12-09 | 把「前台所有权」定为窗口层不变量：不抢焦点的表面不得停留为前台——托盘菜单关闭后把前台交还给菜单打开前的窗口；桌面模式日历被原生消息框重新激活后立即重应用窗口模式并让出前台；置顶日历拥有的对话框与消息框同样置顶 | Win32 的真实行为：托盘菜单关闭后被隐藏的日历窗口会滞留前台，抢走用户正在输入的程序；原生消息框关闭会重新激活其 owner，并把桌面模式的日历顶回普通 Z 序；置顶日历的模态对话框若不进置顶 Z 带会被自己的窗口盖住。无头测试覆盖不到真实前台与 Z 序，故以实机端到端步骤验收 | 在症状处打补丁（关菜单后对任意窗口 `SetForegroundWindow`）；全局前台钩子；靠启动期抢前台来「校正」 |
| 2026-12-09 | 实机验收工具：预检只相信窗口样式、前台窗口与真实回读，不盲信 UIA 报出的坐标；可自愈的桌面状态（被最小化的托盘溢出浮层、上一次留下的打开浮层）先修复再证明，修不好就拒绝开跑；离线回归测试的输入必须是虚拟机真实回报过的数据，并用手工变异检查证明这些测试在代码出错时会失败 | 2026-12-08/09 三次全套失败（防火墙询问、被最小化的浮层、位置字段大小写）的报错点都离根因好几步，靠人工探针才定位；「未最小化」曾被误当成「浮层打开」，测试全绿并没有让工具更可信 | 只报 `Timed out waiting for UIA element`；靠放宽等待或重试掩盖；在测试里使用凭空构造的回报数据 |
| 2026-12-09 | 「立即同步」的归属以菜单项被激活的时刻为准（激活后 10 秒内到达、且不早于激活的唯一一次同步）；之后到达的同步只报告不计数。点击是否撞上定时器，按进程启动时刻推算的 tick 窗口在服务器的真实时间戳上核对 | 打开托盘菜单的路径本身要 8 秒以上；2026-12-09 的全套验收用点击路径的起点打时间戳，把点击引发的那次同步排除在外，报成「没有同步」 | 把固定窗口加长（例如 30 秒）来兜底——窗口越长越容易把定时器的同步算成点击的；只看「服务器收到了请求」不看是谁触发的 |
| 2026-12-11 | 补充并勘误 2026-12-09 前台所有权条目：`Win32.TrayForegroundHistory` 在托盘会话（`WindowsTraySession.Run`）存活期间于托盘线程安装只读的进程外全局事件观察钩子（`SetWinEventHook(EVENT_SYSTEM_FOREGROUND, ..., idProcess=0, idThread=0, dwFlags=0)`），仅记录最近一个非托盘可见窗口；`RestoreTrayForeground` 在记录目标失效时经 `Win32.YieldForeground(..., fromTray: true)` 按 Z 序降级移交前台（涉及 `TrayController.cs`、`Win32.TrayForeground.cs`、`Win32.cs`、`GadgetWindow.cs`、`CalendarWindowCoordinator.cs`、`App.Dialogs.cs`） | 原条目写「放弃全局前台钩子」易被误读为完全没有全局范围的前台观察，也未说明 Z 序降级路径；实际因任务栏溢出浮层会在右键到达托盘前先抢占前台，需要轻量只读观察保留原工作窗口，并在目标窗口关闭或最小化时提供确定回退 | 用全局钩子直接拦截或改写任意窗口的前台切换；在目标失效时放弃交还让隐藏菜单属主滞留前台 |
| 2026-12-11 | 托盘右键菜单的开始（托盘线程递增代数）与命令在 UI 线程执行完后的前台交还（核对代数与当前前台仍为菜单属主后调用 `RestoreTrayForeground`）经 `TrayMenuDispatch._gate` 锁串行，并把 `history.Capture()` 移入菜单启动回调内（`src/CalDesk.App/Services/TrayController.cs`；由 `tests/CalDesk.App.Tests/TrayMenuDispatchTests.cs` 锁定） | 连续右键时，旧回调若在 UI 线程读完代数后再查前台，托盘线程可在两者之间开启同属主的新菜单，导致旧回调把前台从新菜单抢走；加锁串行后新菜单会等进行中的交还结束，或先递增代数使旧交还失效 | 仅用 `Interlocked.Increment`／`Volatile.Read` 无锁比较代数而将「判代数」与「判属主并交还」拆成两步 |
| 2026-12-11 | 将 CalDAV 同步请求解析与归属抽离为独立模块 `tools/winvm_synclog.py`，由 batch3 第 11 步（托盘「立即同步」）与第 12 步（隐藏窗口提醒）共用同一规则：测试服务器为每条请求记录毫秒级宿主机到达时间 `recvEpoch`（`tools/caldav_test_server.py`），按请求序号 `seq` 与固定每轮条数（`perRound` = 未删除日历数）切分状态 207 的 `REPORT`，再按每轮起点相对点击时刻归类（仅 `attributed` 恰 1 轮、`beforeClick` 为空且 `leftover` 为 0 判通过）；同时第 11 步日志检查改用 `SYNC_FAILED_LOG` 覆盖 `Synchronization failed` 等失败日志（由 `tools/tests/test_winvm_synclog.py` 与 `mutate_winvm_batch3.py` AT–AV 锁定） | 此前第 11／12 步各用一套口径（按请求时间间隔或先按 10 秒切再分批），会导致相隔 <3 秒的两轮被合并、慢轮跨 10 秒被拆开、或整秒加容差把点击前请求误算进点击；日志筛选亦漏掉 `SyncRunner.cs` 记下的 `Synchronization failed` | 在两步里各自维护按时间间隔或整秒截断的分批逻辑；仅用宽松正则筛选部分错误文案 |
| 2026-12-11 | 提醒单次触发采用双重独立证据：屏幕侧 `_ToastOccurrences` 对每个 `(hwnd, title, texts)` 签名从无到有即计 1 次，须连续 ≥2 次空采样（`ABSENCE_SAMPLES = 2`）才视为消失；应用侧 `ReminderService` 在发出通知后记录单行 `Calendar reminder sent: uid=<uid> start=<utc> at=<utc>`（不含日程标题），第 12 步同时要求屏幕计数与该日志行均恰好为 1（`src/CalDesk.App/Services/ReminderService.cs`、`tools/winvm_batch3.py`；由 `tests/CalDesk.App.Tests/ReminderTests.cs`、`tools/tests/test_winvm_batch3.py` `ToastOccurrencesTest`、`test_winvm_synclog.py` 与 `mutate_winvm_batch3.py` AW–BA 锁定） | 原先「曾消失且距上次出现满 4 秒」的规则会让短间隔重现仍计 1 次，且单靠屏幕采样无法区分同一横幅刷新还是应用实际重发；应用自报日志可在不泄露日程标题的前提下独立证明发送次数 | 仅靠 4 秒冷却时间的屏幕 Toast 采样判定是否重复提醒 |
| 2026-12-11 | 实机验收按 `lock_acquired`／`flyout_touched`／`desktop_taken_over` 三段明确运行所有权：未取锁被拒（如本地制品过旧或他轮持锁）只写本地失败报告不改 VM；已取锁但未接管桌面时的失败诊断经 `_agent_maintenance_paused` 开启 `Vm.read_only = True`（`tools/winvm.py`），禁止上传脚本或自动拉起／重启代理；清理只动本轮接触过的状态——锁释放核对本轮 `token`（`tools/winvm_scenarios.py`），溢出浮层仅在 `flyout_touched` 时由 `_close_tray_flyout` 关闭且遇系统提示拒绝点击、点击后须复核已关闭（由 `tools/tests/test_winvm_run_batch3.py` 与 `mutate_winvm_batch3.py` BM–BQ 锁定） | 此前预检失败仍会进入清理并直接点任务栏箭头，甚至在诊断请求里静默更新或重启桌面代理，干扰共用同一 VM 桌面的其他会话；未复核关闭结果会把失败清理伪装成成功 | 预检失败后走无条件清理；在拒绝开跑的诊断路径走会维护代理的普通请求；对浮层关闭失败只记备注不判失败 |
| 2026-12-11 | 最小化桌面上其他程序窗口前先记录身份（`pid`／`process`／`class`，以 base64 传入 PowerShell；标题仅留证不作身份）与完整 `WINDOWPLACEMENT` 并先入跟踪表；最小化与还原均在单次代理调用内先复核身份，前台窗口绝不最小化；还原按 Z 序自底向上仅用不抢前台的 `SW_SHOWNOACTIVATE`（4），回读逐窗核对未最小化、未抢前台且显示状态与正常矩形一致，核验不过即判失败并保留记录供总清理重试（`tools/winvm_batch3.py`；由 `tools/tests/test_winvm_batch3.py` `MinimizedWindowProtocolTest` 锁定） | 此前按句柄直接最小化且还原只看「非最小化」，可能误动用户当前前台窗口、把复用句柄的别家窗口拉起来、或放过位置／状态未还原的窗口；2026-12-11 实测确认 `SW_RESTORE` 与 `SetWindowPlacement` 会抢前台，只有 `SW_SHOWNOACTIVATE` 在不激活的前提下还原普通与最大化窗口 | 直接 `SW_MINIMIZE`／`SW_RESTORE` 而不复核身份与 `WINDOWPLACEMENT`；对用户前台窗口执行最小化；还原失败后丢弃跟踪记录 |
| 2026-12-11 | Explorer 重启步骤改由 `_stop_explorer_if_quiet` 在单次桌面代理调用内先用 `Shell.Application.Windows()` 复查文件夹窗口数为 0，再仅按当次查得的 PID 列表执行 `Stop-Process -Id $ids -Force`，400 ms 后按**这些被结束的 PID**回读存活数 `LEFT=0`（不按进程名：Windows 会立刻重启外壳，按名统计会把新外壳当成存活，全量批次 batch3-213357 即因此失败），并在 `NEW=` 行单独报告重启后的 explorer PID；代理超时或响应丢失时绝不重发终止，改查 `_ps_list(drv, "explorer")` 确认结果（**原 PID 仍在运行**才判失败，只有新 PID 视为已停止并记录 `newPids`）（`tools/winvm_batch3.py`；由 `tools/tests/test_winvm_batch3.py` `ExplorerStopTest`／`ExplorerActivityTest` 与 `mutate_winvm_batch3.py` BB–BF、DH–DM 锁定） | 先检查再另起一次 `Stop-Process -Name explorer -Force` 存在竞态，且走 `_guest_ps` 在桌面代理异常后会经 SSH 重发同一终止命令，可能销毁用户在间隙打开的资源管理器窗口或文件操作 | 按进程名全局强杀 `explorer`；代理超时后走备用路径重发终止命令 |
| 2026-12-11 | 系统主题测试在预检先记录 `HKCU:\...\Themes\Personalize` 键存在性、`AppsUseLightTheme` 值存在性与原值（拒绝无法解析的空回读）；步骤 8 经 `_system_theme_flipped` 把首次翻转纳入 `try/finally` 清理保护，总清理再用 `_restore_system_theme` 回读复核三项状态完全一致；原键已存在时只删 `AppsUseLightTheme` 值、绝不删 `Personalize` 键，仅当该键在预检前原本不存在且由本轮新建时，才在确认无值无子键后删除并核验（`tools/winvm_batch3.py`；由 `tools/tests/test_winvm_batch3.py` `SystemThemeTest`／`SystemThemeFlipTest`、`test_winvm_run_batch3.py` 与 `mutate_winvm_batch3.py` BG–BL、BR 锁定） | 此前首次翻转在 `try` 之外，写入成功但回读丢失会跳过 `finally` 且总清理无兜底，把用户桌面留在翻转后的主题；且原值缺失时直接删键会连带抹掉用户的其他主题设置 | 把首次注册表写入放在保护块之外；依赖单次 `finally` 而不做总清理复核；原值缺失时无条件删除整个 `Personalize` 键 |
| 2026-12-11 | 补充 2026-12-09 两条实机工具决策：① 离线回归测试以虚拟机与测试服务器真实回报数据为基线，同时允许在真实样本结构上显式标注构造边界／故障变体（如 `tools/tests/test_winvm_batch3.py`、`test_winvm_synclog.py` 中的 `constructed`／`reconstructed` 用例）；② `itemClickUtc` 明确为原生右键菜单（`#32768`）已弹出后、发出点击请求**之前**在宿主机 UTC 时钟上打下的时间戳（`tools/winvm_scenarios.py` `click_tray_menu` 的 `on_menu_open` 回调先于点击请求 `click_point_guarded`；由 `test_winvm_batch3.py` `ManualSyncAttributionTest` 与 `test_winvm_synclog.py` `StepWiringTest` 锁定），且第 11／12 步现已共用该 10 秒归属规则 | 真实样本单独覆盖不了全部边界条件，明确允许显式标注的基于真实样本变体可避免测试策略与实际用例脱节；`itemClickUtc` 取在发点击之前且与宿主机测试服务器的 `recvEpoch` 同钟，才能保证本次点击触发的请求绝不会早于该时间戳（哪怕 1 ms），避免点击路径过慢或回环极快导致的误判 | 声称所有测试输入都未经构造而不加区分；在开始打开浮层前或点击请求返回后再打 `itemClickUtc` 时间戳 |
| 2026-12-12 | 第 3 批暂缓关闭，收尾顺序改为「固定候选 → Sol 复审 → 定向短验 + 同一候选全量实机 → Astra 终审 → 两笔提交一起推送」；提交边界与验证边界一致：第一笔只含 App 修复 + C# 回归测试，须独自通过门禁；第二笔含实机工具 + Python 测试 + 验收文档 | Astra 复盘指出：2026-12-09 的 19 步全绿用的是当时的工具版本；审阅修复版里「结束资源管理器前的最后一次复查」与「立即同步跑满一轮」的判定仍可能把失败报成成功或打断别人的操作；把两次运行的通过步骤拼起来会掩盖前一步留在桌面上的状态；托盘改动按 `AGENTS.md` 还要 winbuild 真机验收 | 把「某一版全量通过一次」当作第 3 批完成的判据；先提交推送、后补审阅；用两轮实机的结果拼出一份通过记录；提交范围大于已验证范围 |
| 2026-12-15 | 补充第 3 批实机工具的两条判定：① 步骤 13 结束 `explorer.exe` 只在**同一次调用**里复核（先数文件夹窗口与文件操作窗口 `COUNT`/`BUSY`，为 0 才结束），只结束**已核实的外壳属主**——任务栏窗口（`Shell_TrayWnd`/`Shell_SecondaryTrayWnd`）与桌面窗口（`GetShellWindow()`）的属主，逐个按 pid 现场核实进程名确为 `explorer.exe`；C# 辅助类显式检查 `EnumWindows`/`GetClassName`/`GetWindowText`/`GetWindowThreadProcessId` 的返回值，任一读取失败或任一属主无法核实，整次枚举报 `BUSY=-1`，**读不到就不杀**；丢失回复后只按同一套外壳身份回读（`NEW` 只报新出现的外壳 pid，同名进程不算证据），脚本明确执行失败不得报 `stopped=True`，证据里保留停止调用当场读到的 `COUNT`/`URLS`/`BUSY`。② `sync_rounds` 的期望路径 `expectedPaths` 取自服务器快照里**未删除日历的 `href`**（与 REPORT 请求 path 同样归一化），不再拿日历表的键（slug）当路径；每轮路径必须与未删除日历恰好一一对应，`perRound` = 未删除日历数，托盘菜单步骤（11）与提醒步骤（12）共用 | Sol 复审（第 2 轮）核实：真实服务器 `snapshot_unlocked()` 的日历表是 `{slug: {...}}`、完整路径在每项的 `href`，按键切轮会让真实完整一轮被判 `attributable=False`、`leftover=3`；原生调用失败只返回 0、不会抛异常，若忽略返回值或用枚举前的 pid 集合筛选，属主读不到的窗口会被静默跳过而放行终止；丢失回复后按所有同名进程回读会把正确保留的另一个 explorer 误报为「停止失败」，把明确执行失败误报为成功，事后复查还会覆盖决定时的读数 | 按日历表的键（slug）构造期望路径；忽略原生调用返回值、用枚举前的进程快照筛选属主、以 `IsWindowVisible` 判断外壳标志窗口；按进程名回读幸存者、把执行失败当成功、用事后观测覆盖决定时的读数、接受缺 `PIDS`/`NEW` 的成功回复 |
| 2026-12-15 | 补充第 3 批实机工具第 3 轮的五条判定：① `GetWindowTextLength` 返回 0 既可能是空标题也可能是读取失败——C# 辅助类先 `SetLastError(0)`（kernel32 P/Invoke）再读长度并取 `Marshal.GetLastWin32Error()`，长度 0 且 last-error 非零整次枚举报 `BUSY=-1`；长度大于 0 时再以 `GetWindowText` 复核返回长度（必须等于期望且大于 0）；C# 以 `LangVersion 5` + 警告即错误编译后才进代理脚本。② 停止脚本的回复丢失或明确失败后，回读走**带读取状态的只读脚本**（`SHELL=`／`ERR=1`，与枚举同一个 helper），不再用把失败吞成空列表的 `windows` 命令；代理的错误形状（`{ok:false, error:'COMMAND_FAILED', detail}`）在 `desktop_eval` 里按 `code` 结构化区分 `ScriptFailedError`（脚本已运行并失败）与传输失败（脚本是否运行未知），不再用文本正则猜；原外壳实例以 **pid + 进程启动时间** 记录并核对，pid 复用不算原实例仍在；读不到 → 结论未知（`stopped=False`，FAIL），原实例确实不在才算已结束；明确执行失败一律 FAIL，不记「保持原样」。③ 成功回复要求 `PIDS` 与 `SHELL` 集合相等、`NEW` 与被结束的 `PIDS` 无交集，否则失败。④ `is_sync_report` 要求服务器的 note 以 `sync-collection` 开头（note 缺失 → 不算同步报告，失败行写 `(no note)`），一个日历一次同步恰好一条。⑤ 手册 `docs/WIN11-VM.md` 的同步规则示例路径改为服务器实际 href 形状（`/calendars/caltest/<slug>/`），步骤 13 的终止结论与报告同一口径（`tools/winvm_batch3.py`、`tools/winvm_scenarios.py`、`tools/winvm_synclog.py`；由 `tools/tests/test_winvm_batch3.py` `ExplorerStopTest`／`ExplorerStepVerdictTest`／`DesktopEvalFailureKindTest`／`ShellHelperCompileTest`、`tools/tests/test_winvm_synclog.py` 与 `mutate_winvm_batch3.py` AR、BE–BF、DK–DL、EE、EG、EI、EJ、EM、EO、EQ、EY、FB、FG、FI–GD 锁定） | Sol 复审（第 3 轮）核实：Windows PowerShell 5.1 的 .NET Framework 不会因 `SetLastError=true` 自动清零 last error，读取失败的长度 0 会被当成空标题而漏计文件操作对话框（`BUSY` 仍 0 → 放行终止）；回读用的 `windows` 命令把枚举与进程名读取失败吞成空列表，含 `Add-Type` 的通信错误文本又被正则归为执行失败，三种丢失回复都得到 `stopped=True`；只按 pid 判断原实例会被 pid 复用欺骗；`PIDS` 是 `SHELL` 真子集、`NEW` 含刚结束 pid 的成功回复自相矛盾却被接受；`method=REPORT` 且 `status=207` 不止 sync-collection 一种（两个 sync-collection + 一个 calendar-query 会被判 `attributable=True`）；手册把终止失败列为 FAIL 而代码记 WARN 并声称保持原样 | 把 `GetWindowTextLength()==0` 直接当空标题；回读用吞错的 `windows` 命令、用文本正则判断脚本是否运行过；只按 pid 或进程名回读幸存者；读不到回读就当已结束；接受 `PIDS`⊂`SHELL` 或 `NEW`∩`PIDS`≠∅ 的成功回复；只按 method+status 认同步 REPORT、note 缺失时默认算同步；文档承诺代码证明不了的「保持原样」 |

## 2026-12-22 — 首版待办使用独立 VTODO 清单在线读写

- 对齐 calwidget 的独立清单策略。混合日历的兼容开关属于各端本地配置，桌面端暂不推断授权。通过无时间范围的 REPORT 覆盖无截止日期任务。
- 新建用随机 UID 和 If-None-Match，修改要求强 ETag。冲突交给用户刷新确认。完成与重开只更新状态、完成百分比、完成时间和版本字段，保留手机端的提醒、清单内容和扩展属性。
- 手机的重复推进需要协同更新归档和主任务。桌面端将重复任务和 calwidget 归档设为只读。首版只提供在线操作，避免将任务误纳入按时间窗口拉取的日程队列。

## 2026-12-22 — 待办采用独立的本地队列和按清单全量同步

- 在线原型验证协议后，桌面端改为先保存 SQLite 草稿与队列，再向服务器条件写入。每个资源按修订号确认，避免较早的上传清除用户后续编辑。离线创建沿用第一次生成的 UID 和 href。
- 独立清单使用完整的 VTODO REPORT，覆盖无日期任务和远端删除。代价是每次刷新都要传输整个清单。日程的增量游标和时间范围保持独立。
- 隔离 Radicale 验证显示服务器会对属性重新排序。核对写入结果时按组件比较展开的属性，保留值、重复次数和嵌套关系。只凭 UID 无法判断手机是否已改动同一任务。
- 步骤沿用 calwidget 的 DESCRIPTION 格式，仅在所有非空行都是勾选项时自动识别。勾完步骤后仍由用户决定是否完成主任务。待办按截止日期显示在日历中，不生成日程副本。

## 2026-12-22 — 待办缺失判定和断线恢复

- 清单发现记录成功枚举的目录范围。在这个范围内，最后一个独立清单消失也属于有效结果。回退探测、权限错误和未覆盖的目录不能证明缓存中的清单已消失。缺失清单保留待上传数据，暂停新增和修改。
- 对已删除的任务保留最后一次修订号，防止服务器在同一地址恢复任务后，旧编辑器拿着相同的编号覆盖新内容。数据库迁移兼容两种开发版 v4 的表结构。
- PUT 前记录提交的正文和修订。断网后先用 GET 或完整 REPORT 核对实际保存的版本。若本地已有后续修改，沿用确认得到的强 ETag 继续上传。单条上传失败不阻止其他条目和完整查询。
- 修改有 DURATION 的待办时保留原始时间语义并拒绝另设截止日期。文本更新保留现有属性参数，未改字段保留原文。

## 2026-12-22 — 账户身份与窗口刷新

- 修改服务器或用户名时，测试连接需要显式输入新密码，使用独立的临时身份。已有日历或待办清单时禁止直接替换本地账户。只有空账户可以更换，保存事务内再次检查旧账户 ID 和清单，再分配独立的身份和凭据目标。
- 手动刷新等待共享同步完成。对话框关闭只取消自己的等待。网络同步期间本地变更立即发布，触发合并后的下一轮上传。原写入清单失效时要求用户改选，保留输入中的草稿。

## 2026-12-22 — 待办同步与入口的一致性

- 同一服务器可以托管多个独立清单。待办资源请求不向另一目标转发，只有包含当前目录自身有效响应的枚举才可用于判断清单失联。重复资源地址使整份报告失效，不能用其中任一条确认上传。
- 从日历打开待办时同时核对资源地址和 UID。快速新增在异步刷新完成后、替换选项前读取最新选择，避免覆盖用户在等待期间改选的清单。备注预览独立于编辑草稿，确认时再次核对输入。

## 2026-12-22 — 区分空清单与不完整的同步响应

- 服务器返回 207 仍需检查 DAV 结构。根节点夹带非空文本时拒绝整份任务报告，保留缓存。合法的空报告可以移除本地未修改的缓存。
- 发现清单时，不能从错误命名空间、属性访问被拒绝或失败后的空回退推断清单已删除。同步状态应反映发现错误。任务正文完整、仅 ETag 属性返回 404 时允许只读展示。
- 定位用户和日历主目录时也校验 DAV 与 CalDAV 属性的命名空间。发现入口缺失后可以尝试根目录。读取主目录失败后，配置路径返回空目录不能证明原清单已删除。单清单回退没有找到任务时，仍需报告上游发现错误。

## 2026-12-23 · 单主窗口与滚动议程

- 按用户选择，日历和待办共享一个常驻窗口，精简默认展示本地今天起三天，综合形态提供日历、列表及待办。窗口几何按形态保存。原有临时编辑、设置、冲突确认仍为有属主的对话框。
- 近期范围随本地日期变化，手动翻到的历史范围留在原处。七天筛选与自然周时间轴分开。月历按周一开始显示六周，单击选日，连续拖选转列表。
- 两种形态使用同一读取服务和写入保护。拖动单个普通日程需经编辑器确认，重复系列保持保护；任务快捷改期保留时间参数。未增加数据库表和外部依赖。

## 2026-12-23 工作区最小化与独立待办栏

- 保留常驻时隐藏任务栏按钮的行为。最小化期间提供任务栏和托盘两个恢复入口，关闭按钮沿用原有隐藏或退出行为。
- 翻页和选日只改变日历内容。右栏按截止日显示未完成任务，无日期排在最后，沿用搜索、类型和清单筛选。右栏快速新增不采用当前日历选日，指定日期仍可使用左侧新建待办。

## 2026-12-24 综合视图与手动更新

- 综合模式仅保留月、周、日、列表。日历和待办清单可见性由设置持久化，避免左栏临时过滤与设置冲突。精简模式保留独立待办入口。
- 更新仅由设置触发。下载位置限定为本仓库正式版的 CalDesk.exe，校验 GitHub API 提供的 SHA256 摘要。摘要和附件共享 GitHub 信任来源，未引入独立代码签名。保持单 EXE 分发，无后台轮询、安装服务或提权。保留旧文件用于恢复，进程交接只证明新程序已进入入口，不保证其后所有初始化均成功。

## 2026-12-24 收缩与展开只使用普通窗口

- 主窗口不再提供锁定、置顶、桌面置底、最大化和关闭按钮。收缩时只保留展开，展开时增加最小化。设置移至底栏。保留旧配置字段，以免影响兼容读取和两种形态的位置记忆。
- 「当天」查看所选日期，「今天」跳回系统当前日期。收缩模式保留议程内的待办，去掉单独的待办页。
- 用户通过托盘菜单退出应用。系统关闭窗口时仅在托盘已可用的情况下隐藏，避免托盘恢复期间丢失主窗口。

### 2026-12-24 合并新建入口

删除列表底部常驻的待办输入框，释放收缩窗口和右栏的列表空间。新建窗口将日程和待办选项放在标题上方。展开时，四个视图共用日历区域居中的日期导航，清单和视图切换不影响日期标题位置。

### 2026-12-24 工作区排版和待办操作

工作区与设置共用[文字和配色规范](docs/WORKSPACE-STYLE.md)。月格按字号确定统一行高，剩余空间只容纳完整行。紧凑待办使用独立的勾选模板，避免默认 32 DIP 图形容器在短行中偏移。移除批量选择和批量写入，保留单项菜单。右栏将历史入口改称「已完成」，已取消和重复归档的只读记录保留各自的状态说明。账户与同步默认折叠，状态提示留在滚动区域之外。
