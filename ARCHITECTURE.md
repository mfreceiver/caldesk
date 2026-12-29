# ARCHITECTURE.md — CalDesk 架构地图（不变量）

> 本文档只记录**模块职责、依赖方向、核心数据流与边界不变量**。每次修改模块边界、接口或数据流时必须同步更新。

## 1. 模块划分（一句话职责）

| 模块 | 路径 | 职责边界 |
|---|---|---|
| **CalDesk.Core** | `src/CalDesk.Core/` | 领域模型、仓储/客户端契约接口、`EventService`、`CalendarViewService`、日期/时间输入与 `RecurrencePattern`。**零外部 NuGet 依赖、零 IO/UI。** |
| **CalDesk.Storage** | `src/CalDesk.Storage/` | SQLite WAL/FK 数据库初始化、版本迁移与日程、待办等仓储实现 + 事务运行器（`StorageServices`）。 |
| **CalDesk.CalDav** | `src/CalDesk.CalDav/` | HTTP/WebDAV 客户端（`CalDavClient`/`CalDavClientFactory`）、iCalendar 映射（`IcalMapper`）、重复展开与缓存、`SyncEngine` 同步引擎。 |
| **CalDesk.App** | `src/CalDesk.App/` | Avalonia 12 桌面外壳：启动装配、ViewModels、Views、托盘/提醒/日变服务、Win32 适配与窗口几何协调器。 |
| **CalDesk.Tests** | `tests/CalDesk.Tests/` | `Core`/`Storage`/`CalDav` 离线单测（含真 SQLite 与本地回环 HTTP）+ env 触发的真机集成测试。 |
| **CalDesk.App.Tests** | `tests/CalDesk.App.Tests/` | `App` 层测试（xUnit v3 + Avalonia Headless 真实渲染、本地假服务器、几何纯函数、可选 PNG 快照）。 |

## 2. 依赖方向（由 `scripts/check.sh` 自动强制检查）

```text
CalDesk.App ──▶ CalDesk.Core / CalDesk.Storage / CalDesk.CalDav
CalDesk.Storage ──▶ CalDesk.Core
CalDesk.CalDav  ──▶ CalDesk.Core
CalDesk.Core    ──▶ （无任何项目或外部包依赖）
```

硬性规则：
- `Core` 不得引用 `Storage`、`CalDav`、`App` 或任何第三方包；
- `Storage` 与 `CalDav` 之间不得互相引用；
- `App/Views/` 只做界面呈现与交互事件转发，不得直接引用 `Storage` 或 `CalDav`。

## 3. 核心数据流与不变量

1. **本地优先写入**：
   `QuickAddViewModel` → `IcalMapper.Serialize` → `EventService`（单事务内同时写 `events` 与 `sync_operations` outbox 队列并合并操作）→ 界面立即刷新 → 后台 `SyncRunner`/`SyncEngine` 异步推送。
   - **不变量**：推送成功后写回服务器 `ETag`/`href` 时，必须核对期间未发生二次本地编辑（`UpdatedAt`/`SyncStatus` 未变），否则保留新编辑并继续排队。
2. **增量同步与冲突处理**：
   `SyncEngine` 优先使用 WebDAV `sync-collection`（`sync-token` 增量），不支持时回退 `calendar-query`（无法探测删除则靠本地软删除 `deleted_at`）。
   - **不变量**：**严禁静默覆盖（LWW）**。本地与远端同时修改、或删除遇到 `412` 时标记为 `Conflict`，保留本地草稿交由用户在「同步状态与冲突」窗口明确二选一。
   - **不变量**：`QuickAdd` 编辑非预设复杂 `RRULE` 时显示「自定义（保留）」，保存与序列化时原样保留服务端 `RRULE`。
3. **无边框窗口与跨屏几何**：
   周/月窗与快速新增窗均为不透明窗口；物理像素坐标（`Window.Position` / `Screen.Bounds`）与逻辑 DIP（`Width` / `Height`）在 `WindowBoundsGuard` 边界严格换算。
   - **不变量**：桌面模式（`WindowMode.Desktop`）置底且不抢前台输入焦点；托盘在两窗隐藏后保持进程存活并驱动定时提醒。
   - **不变量（前台所有权）**：不抢焦点的表面不得停留为前台窗口。托盘会话在托盘线程存活期间通过只读的进程外全局观察钩子（`SetWinEventHook(EVENT_SYSTEM_FOREGROUND, ..., idProcess=0, idThread=0, dwFlags=0)`）记录最近一个非托盘、非菜单属主的可见前台窗口；右键菜单在托盘线程弹出，菜单开始（递增代数）与命令在 UI 线程执行完后的前台交还经共享锁 `_gate` 串行，交还前同时校验代数与当前前台仍为菜单属主，仅无选定项或「显示／隐藏日历」「立即同步」交还前台，记录目标不可用时经 `Win32.YieldForeground(..., fromTray: true)` 按 Z 序降级移交；桌面模式日历被 Win32 重新激活（如原生消息框或对话框关闭后）时立即重应用窗口模式并让出前台；置顶日历拥有的对话框与原生消息框必须同样置顶。

## 4. 常见变更的影响范围参考

- **新增日程字段**：`Core/Models/CalendarEvent.cs` → `Storage/CalDeskDatabase.cs`（schema 迁移）& `EventRepository.cs` → `CalDav/Calendar/IcalMapper.cs` → `App/ViewModels/QuickAddViewModel.cs` & `QuickAddWindow.axaml`。
- **调整周/月窗口外观或拖动**：统一修改 `App/Windowing/CalendarGadgetChrome.cs`（两窗共用）与 `WindowBoundsGuard.cs` / `WindowDrag.cs`。
- **调整托盘菜单或前台交接**：涉及 `App/Services/TrayController.cs`（菜单与 `TrayMenuDispatch` 锁串行）、`App/Windowing/Win32.TrayForeground.cs`（`TrayForegroundHistory` 前台观察与 `RestoreTrayForeground`）与 `App/Windowing/Win32.cs`（Z 序降级 `YieldForeground` 与纯函数 `IsYieldCandidate`）；涉及桌面模式重应用或对话框／消息框置顶时还涉及 `App/Windowing/GadgetWindow.cs`、`App/Windowing/CalendarWindowCoordinator.cs` 与 `App/App.Dialogs.cs`（对应单测见 `tests/CalDesk.App.Tests/TrayMenuDispatchTests.cs`、`CalendarWindowCoordinatorTests.cs`、`DialogBoundsTests.cs`）。

## 5. 本地优先待办

- 快速新增和待办窗口通过 App 的 `TodoSession` 使用 Core 的 `ITodoStore` 契约。Storage 的 `TodoStore` 在同一事务内更新 `todo_resources` 和 `todo_outbox`。资源键由账户、清单 URL 和 href 组成。新建时生成一次 UID 和 href，后续重试沿用原值。
- App 通过 `TodoSyncEngine` 发现明确声明仅支持 VTODO 的集合。按清单独立上传，随后用无时间范围的 REPORT 合并完整快照，覆盖无截止日期任务。失败的查询保留缓存。日程的游标、提醒、重复展开和冲突队列继续只处理 VEVENT。
- 创建使用 If-None-Match，编辑使用强 ETag。上传确认只清除对应修订的队列项。推送期间再次编辑的记录保留待上传状态。远端修改或删除与本地草稿冲突时保存两版，暂停该资源的推送。
- CalDav 的 `TodoItem` 更新原始 iCalendar 文本，`TodoChecklist` 解析 DESCRIPTION 中的步骤。重复任务、归档及已取消任务只读。App 将账户缓存投影为周月视图共用的 `TodoCalendarSnapshot`，翻页只查询内存中的日期分组。

### 待办同步边界

`TodoRefreshCoordinator` 分别协调本地快照发布和网络同步。网络请求尚未结束时，本地写入仍可更新界面，连续写入合并触发后续同步。按日查看使用本地日期分组，带时区的截止时间转换到当前时区。步骤和任务使用同一个修订号。

数据库 v5 为清单保存缺失标志，在队列中保留上传中的正文与修订，并通过删除触发器记录已删除资源的最后修订。冲突选择在同一事务中核对用户看过的本地修订、远端内容和 ETag。只有成功枚举的目录才参与缺失判定，只有完整的任务 REPORT 才可据缺席删除干净缓存。

周月入口打开详情前还要核对 UID，防止旧入口指向复用同一 href 的其他任务。同步在处理待确认的上传之前验证整个 REPORT 的资源地址唯一。待办资源读写和清单查询固定在指定目标，发现清单时单独验证目录覆盖范围。

待办同步区分清单发现失败与任务报告失败。发现不完整时向 App 返回发现错误，已有清单和待上传草稿继续保留。REPORT 根节点的异常文本不能代表空清单。仅缺少 ETag 时可以显示完整正文，已有远端任务仍须取得强 ETag 后才能编辑。

## 6. 单主窗口工作区（2026-12-23）

- 生产入口由 App 创建一个 `WorkspaceWindow`。精简、综合共用窗口句柄和 `WorkspaceView`，通过 `WorkspaceWindowCoordinator` 管理位置、屏幕变化、显示模式、托盘和退出。前文的周月双窗协调器仅描述旧版本及其兼容测试。桌面置底的精简窗不抢焦点，用户主动展开时临时转为普通可激活窗口，收起恢复。
- `WorkspaceNavigation` 分开保存滚动议程和综合规划日期。`WorkspaceReader` 从仓储读取本地区间，复用 `CalendarViewService` 展开日程，通过 `TodoSession` 将相同版本的正文、截止时间、标识和编辑回调组合为任务行。读取不触发网络。同步和写入通知重新读取缓存，导航取消旧请求，未加载的新日期禁止沿旧列表写入。
- `CalendarPane` 呈现月、周、日、季度和年。`AgendaPane` 被精简列表、综合列表、待办和选中日侧栏复用。控件通过 App 提供的回调编辑，保留冲突处理和草稿恢复。月/周/日拖动普通日程支持日期（月/周全天）与 15 分钟吸附的日期+时间（周/日定时），松手后弹出「移动事件 / 复制事件 / 取消」菜单：移动由 Core 的 `EventService.UpdateIfCurrentAsync` 在同一事务内校验旧版本、日历写权限与非重复后直接保存并写入 outbox；复制生成新 ID/UID 并经 `EventService.CreateAsync` 写入本地队列；重复系列、冲突与只读日历仍受保护。待办改期由 CalDav 的 `TodoItem.MoveDue` 保留原时间与时区，仍由原修订号约束写入。

### 工作区待办栏与最小化

综合日历的右栏复用本地快照中的全部可见清单，按截止日列出未完成待办，独立于日历选日和日历标记开关。右栏快速添加创建无日期待办。窗口最小化时临时进入任务栏，恢复后重新使用工具窗口样式，托盘显示命令可还原最小化前的形态。

### 2026-12-24 工作区与应用更新

综合窗口的月、周、日和列表共享同一导航栏。CalendarPane 和综合列表只显示日程，右栏 AgendaPane 按账户和清单地址分组。WorkspaceReader 统一应用设置中的来源显隐，精简模式保留滚动议程与待办入口。手动同步复用 SyncRunner，完成后刷新待办。

SettingsViewModel 仅在用户点击时调用 App 层 ReleaseClient，使用与 CalDAV 凭据和 TLS 设置隔离的 HTTP 客户端。AppUpdate 在用户确认后校验 Windows 单文件包，在同一目录备份和替换。新进程进入 Program.Main 后通知旧进程并等待其退出，再初始化数据库、窗口和托盘。启动交接失败时旧进程尝试恢复备份。

### 2026-12-24 单窗口简化

当前工作区只应用普通窗口模式，两种形态可自由拖动，分别保存位置和尺寸。旧设置中的置顶、桌面置底、位置锁定和最大化不再控制主窗口。精简形态只提供当天、近 3 天、近 7 天的混合议程，完整待办管理由综合窗口右栏承担。只有综合形态提供最小化。托盘就绪后，系统发出的普通窗口关闭请求只会隐藏窗口。托盘未就绪时保留可见窗口。托盘退出、应用更新和系统关机仍可结束进程。

### 2026-12-24 工作区入口

收缩窗口的「＋」和展开窗口的新建按钮共用 QuickAddWindow。新建待办的清单选择、草稿与写入由 QuickAddViewModel 负责。AgendaPane 展示列表，处理逐条勾选、编辑和改期。设置窗口只由托盘菜单打开，工作区标题栏分别提供手动同步和同步状态。

### 2026-12-24 新建待办与清单缓存

QuickAddViewModel 先通过 TodoSession 读取账户的本地清单。缓存为空时等待既有同步协调器完成一次同步，再重读缓存。成功写入本地队列后，App 将清单地址按账户保存在 TodoPreferences 中。已选目标优先于账户默认值和上次写入记录，原目标不可用时必须重新选择。

### 2026-12-24 更新后的临时文件

新进程发出交接信号时仍保留旧程序。App.StartAsync 完成数据库、主窗口和各项启动服务初始化后，Windows 单文件版由 AppUpdate 在后台清理程序目录中的旧版备份。清理失败仅记日志，下次启动重试。

### 2026-12-25 集合管理契约、统一工作流与设计系统

- `Core/Services/ICollectionManagement.cs` 定义纯契约：`ICalDavCollectionClient`（`DiscoverHomeSetAsync`、`CreateCollectionAsync`、`UpdateCollectionAsync`、`DeleteCollectionAsync`）、`ICalendarCollectionManager` 与 `ITodoListManager`（本地安全摘要、元数据更新、缺失集合事务清理），不破坏既有 `ICalDavClient` 与 `ITodoStore` 签名。
- `CalDav/CalDavClient.Collections.cs` 实现 `MKCALENDAR`（`VEVENT`/`VTODO`）、`PROPPATCH`（逐属性校验 `207 Multi-Status`）与 `DELETE`（解析 `207`，拒绝越界/跨源/删除 home-set）；`Storage/CalendarRepository.cs` 与 `Storage/TodoStore.cs` 实现本地安全统计与缺失集合原子移除（未改数据库 schema v5）。
- `App/Services/CollectionManagementHooks.cs` 在 `App.Dialogs.cs` 将上述后端接入 `SettingsViewModel.ICollectionManagementHooks`，统一中文错误文案并拦截未上传/冲突/只读集合的远端删除。`CalendarDiscovery.ApplyPushedMetadata` 专门用于创建/推送成功后的权威回写（与发现阶段本地颜色优先区分）。
- `App/Views/WorkspaceMotion.cs` 提供轻量可取消的 `Opacity` + `TranslateTransform` 过渡；`WorkspaceView` 增加 120ms 延迟无闪烁加载提示并保留未加载日期禁用写入不变量；`CalendarPane` / `AgendaPane` 增加快照跳过重复渲染、待办统计/筛选/分组折叠记忆与惰性右键菜单。
- `QuickAddWindow` / `TodoEditorWindow` / `TodoConflictWindow` / `TodoSaveRecoveryWindow` 统一表单语言、色点标识、快捷日期/时长/提醒 chips、窗内错误横幅及非破坏性「待办 → 日程」桥接；`Themes/` 扩展不透明层级与语义色令牌、控件级轻量 `Transitions` 与可复用视觉原语（保持 R7 不透明原则）。

### 2026-12-28 单实例启动

- App 的 `Program.Main` 在更新交接和平台检查后、初始化 Avalonia 前检查单实例。每个用户在同一 Windows 会话内只运行一个桌面实例，隐藏到托盘时仍持有命名互斥体句柄。重复启动记录日志后正常退出，不进入数据库、同步、提醒或 UI 初始化。
- 重复进程退出前触发同一用户、同一会话内的命名事件 `CalDesk.Restore`。主实例通过线程池等待该事件，转交 UI 线程调用 `WorkspaceWindowCoordinator.RestoreIfHidden`，只恢复隐藏或最小化的主窗口，退出时注销等待。

### 2026-12-28 工作区日期呈现与选日语义

- `WorkspaceState.Anchor` 是非空的导航锚点，决定月／周／日／列表的显示范围；`WorkspaceState.Selected`（可空）只表示选中的日期。选日只由三处设置：启动与 `Tick`（收缩列表跟着今天时把今天作为选日）、`Select`（用户点格子、「回到今天」、弹层选具体日期）以及日／列表视图的 `Move`（显示日即选日）。`Show`（切换视图／范围）只保留仍然可见的选日、绝不凭空产生——月视图的「可见」指**属于显示月份**（溢出格不算），日视图的显示日即选日；`ShowMonth`（弹层月份按钮）在 `Show` 之上再清空选日（日视图除外）。`Move`（←／→、Ctrl+方向键、滚轮）在月／周视图清空 `Selected`。**所有状态写入都经过 `WorkspaceNavigation.Commit` 这一个阻塞点**，它拒绝任何锚点、起、止不全在 2–9998 年内的周期；各调用方只决定被拒时的策略：启动（含越界的荒谬时钟）回退到最近能放下的月份／天数，`Tick` 保留上一合法范围并继续跟随今天，`Show`／`Move` 原样不动。月格的「非当月」判断依据 `Anchor` 的年月。`WorkspaceNavigation.DefaultDate` 给「新建日程」提供默认日期（选中日 → 可见的今天 → 当月 1 号／范围起点）；工具栏按钮与窗口 Ctrl+N 都走 `WorkspaceView.AddEvent` 这一个入口（App 装配）。收缩态「当天」打开 `Selected ?? Anchor`；弹层的具体日期选择器只预填真实选日、不预填锚点（如实反映工作区的选中状态；同值点击本身就能确认，见下一条），`DisplayDate` 在 `SelectedDate` 之后设为锚点；该控件挂载后会把预填值回放成一次「变更」，CalDesk 不订阅该事件（见下一条），因此打开弹层不会自行关闭或移动日历。
- 农历由 `App/Views/LunarDate.cs` 基于 BCL `ChineseLunisolarCalendar` 纯函数生成（无 IO、无外部依赖；范围取自 `MinSupportedDateTime`/`MaxSupportedDateTime`，即 1901-02-19 … 2101-01-28），`CalendarPane` 在月格与周／日表头的日期右侧呈现；超范围不显示。月格里今天的农历落在实心 accent 日期行上，用 `OnAccentBrush`；周／日表头的农历在 accent 徽章**之外**，今天用 `AccentTextBrush`、其余用弱色，两种主题下对表面均 ≥ 4.5:1。
- 调色板新增不透明 `OutsideMonthBrush`，仅用于月格中属于相邻月份的日期；周末不再使用 `WeekendOverlayBrush`（该键保留给旧版周／月窗口）。相邻月份日期的文字不再叠加透明度（原先 0.55／0.75，叠在底色上浅色主题只有 2.3∶1／3.3∶1），单靠底色区分，弱色文字对底色两种主题均 ≥ 4.5:1。
- 日期弹层的**提交语义**：原生 `CalendarDatePicker` 自行维护候选日期（`SelectedDate`），CalDesk **不订阅 `SelectedDateChanged`**——按下日格、方向键／Home／End、Shift+PageUp／PageDown、滚轮、文本框失焦解析、打开内层前的解析、挂载后回放预填值、程序赋值，都只改变候选，**一律不提交**。CalDesk 只响应三种明确确认，全部经 `WireDayConfirmation`（`WorkspaceView.Pick` 内唯一的事件接线）排队到 `QueueCommit`，在控件对本次输入反应完毕（关闭内层、翻到相邻月份、Escape 回滚）后再复核一次：仍是当前 picker 的会话、内层已关、候选仍等于确认日，最后经唯一的 `CommitDay`（要求 `flyout.IsOpen` 且 picker 仍在面板里）提交一次。① **日格点击**：在 picker 上监听**冒泡的 `Button.ClickEvent`**（`handledEventsToo`），`e.Source` 须为内层打开状态下的 `CalendarDayButton`，其 `DataContext` 日期须等于当前候选——按下时控件已把该格设为候选，所以「A 按下、A 释放」成立，「A 按下、B 释放」「仅按下」「按住期间候选被键盘移走再释放」「右键」都不成立；日期在 Click 当下读取，因为控件随后会因跨月导航重填并复用日格按钮。② **月面板 Enter／Space**：Tunnel 阶段记录按键开始时的内层打开状态、面板（须为 Month）、候选与键盘焦点日（带 `:dayfocused` 伪类的 `CalendarDayButton`，只在确认键按下时从 `PART_Calendar` 的视觉后代查询，找不到唯一的就不猜），Bubble 阶段要求候选非空、与焦点日一致、按键结束后内层已关闭——PageDown 后焦点在新月 1 日而候选仍是旧日，此时 Enter 只关闭内层，不得提交过期候选；年／十年面板的 Enter 在同一次 KeyDown 内切为 Month，只切面板不提交。③ **文本框回车**：只接受当前 `PART_TextBox` 的 Return，本次按键内无 `DateValidationError` 且解析后候选非空——未编辑的预填日、另一格式的同一天、另一日期都提交；解析失败（控件恢复旧值）、空文本、Tab／失焦／Ctrl+Down／Alt+Down 打开内层前的解析都不提交；失焦解析出 A 后点 B 以点击为准。取消语义：仅关闭内层、右键、Escape、解析失败、内层翻月／切面板都**不提交**，仅关闭内层时外层继续显示，Escape 由控件按原生行为关闭内外层（`FlyoutPresenter`）；验收对象是工作区状态（Anchor／Selected／Start／End 不变、读取次数不增），而不是已销毁 picker 的属性值。外层切到年份面板重建内容后，旧 picker 的迟到事件因不再是当前 picker 而失效；排队后候选改变、外层关闭或内层重开都会让未执行的确认失效。`WorkspaceView.Show` 为 internal，供测试以固定日期构造跨月等状态（public API 不变）。

### 2026-12-29 Windows 发布与压缩更新

- App 在 Windows 平台检查后依次注册 HarfBuzz、Win32、Skia。无头测试继续自行选择平台。
- 发布保留独立的 CalDesk.exe，同时提供只含该文件的 CalDesk.zip。ReleaseClient 优先校验 ZIP 的 GitHub SHA-256，再将唯一的根目录 CalDesk.exe 写入指定暂存文件，并核对独立 EXE 的 SHA-256。两层各限 128 MiB。缺少 ZIP 时直接下载 EXE，校验失败则停止。AppUpdate 继续校验产品与版本并负责替换和回滚。
