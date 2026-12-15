# CalDesk 桌面外壳迁移设计

设计基线为 `main@2acfb17`，验证日期为 2026-11-29。交付判据是同一份源码能在 Linux 和 Windows 上构建、运行离线测试、发布一个 Windows GUI EXE，且在 Windows 11 x64 上通过文末的旧版升级与桌面交互验收。

## 1. 目标与约束

保留两扇独立保存位置的周、月日历窗，以及快速新增／编辑、设置、同步状态与冲突、关于四个窗口。替换启动、AXAML、桌面集成和呈现层。沿用程序集名 CalDesk、产品图标、git 版本、数据和设置目录、凭据目标名、HKCU 自启项。打开旧数据库后，待上传操作、冲突草稿、重复规则、账号凭据均应继续可用。

Core、CalDav、Storage 的变更限于三个 csproj 的目标框架，以及 TimeText 针对 .NET 11 时间解析的一处授权修复。核心测试目录的源码和包保持原样，仅其 csproj 的 TargetFramework 直接改为 net11.0；§2 记录的 24:00 运行时差异由该 TimeText 修复解决。Windows 11 x64 是唯一受支持的运行目标（更旧的 Windows 版本不受支持，但只记一行日志、不阻止运行），Linux 是 SDK 和无头测试环境。此迁移不增加 Linux/macOS 桌面支持、安装器、通知服务、数据迁移工具或新产品功能。FR-201 的未来七天、FR-404 的例外编辑、FR-605 的显式选屏器仍按需求 §18 记为未实现。FR-608、609 继续暂缓。尊重现有 NFR，包括冷启动至可见目标 ≤2 秒、低空闲 CPU、后台同步、凭据保护及可查日志。

## 2. 选型与实证

|范围|固定选择|实施理由|
|---|---|---|
|App 与三库|.NET SDK **11.0.100**，最终 TFM **net11.0**；App 为 WinExe|保留 unsafe、manifest、ApplicationIcon、SatelliteResourceLanguages 和三个 ProjectReference。发布时才指定 RID；最终构建无需 WindowsDesktop 引用。|
|UI 直接引用|Avalonia、Avalonia.Desktop、Avalonia.Themes.Fluent **12.2.0**|三个包提供 net8.0／net10.0 资产。net11.0 实际选择 net10.0 引用或实现程序集；Fluent 提供基础模板，CalDesk 保留自己的颜色和布局。|
|其他 App 直接引用|CommunityToolkit.Mvvm **8.4.2**、H.NotifyIcon **2.4.1**、Microsoft.Win32.SystemEvents **11.0.0**|restore 分别选中 net8.0、net10.0、net11.0 资产。H.NotifyIcon 的原生托盘核心无 Avalonia 依赖。系统事件用于 DayChangeWatcher，Registry 随框架提供，SQLite 经 Storage 引入。|
|App 测试直接引用|Microsoft.NET.Test.Sdk **18.12.0**、xunit.runner.visualstudio **4.0.1**、Avalonia.Headless.XUnit **12.2.0**、**xunit.v3 3.2.2**|3.2.2 是实测可运行适配器的最新稳定 3.x。4.0.3 的二进制不兼容见下表。保留 solution 默认 VSTest 入口，核心测试仍用自己的 v2 runner。|
|弹窗|四个业务窗用 Avalonia Window；确认／警告／致命启动错误用 Win32 MessageBoxW|保留三个 VM 的同步确认委托，亦能在 Avalonia 初始化失败时展示错误。|
|分发|win-x64、framework-dependent 单文件、打包原生库、禁用裁剪及 AOT|目标机安装普通 **.NET Runtime 11.0.x x64**，宿主按默认补丁策略选择 Microsoft.NETCore.App；开发／构建机安装 SDK。|

### 版本归一化

两款应用共用上述 SDK、TFM、Avalonia 与 Toolkit；采用无头适配器的 UI 测试项目共用上述四个测试包。CalDesk 的托盘与系统事件是应用专属依赖。.NET 11 于 2026-11-10 发布，与 .NET 10 的支持截止日同为 2028-11-14；.NET 8 已于 2026-11-10 结束支持。依赖包提供的兼容资产不影响应用目标框架。[.NET 发布元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json) · [Headless 依赖](https://api.nuget.org/v3-flatcontainer/avalonia.headless.xunit/12.2.0/avalonia.headless.xunit.nuspec)

两仓根目录采用以下 global.json。latestFeature 允许同一 11.0 主次版本内更新补丁及 feature band；验收时记录实际 SDK，产品版本仍由 git 派生。[SDK 选择规则](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json)

```json
{"sdk":{"version":"11.0.100","rollForward":"latestFeature","allowPrerelease":false}}
```

Micro-Blower 现有 global.json 为 8.0.100／latestFeature。另案将 App、Core、Core.Tests 从 net8.0 调到 net11.0，Avalonia、Desktop、Themes.Fluent、Fonts.Inter 从 11.2.3 调到 12.2.0，Toolkit 从 8.4.0 调到 8.4.2；同步更新运行时说明及构建验收。其现有 Core.Tests 用 xunit 2.9.2、Test.Sdk 17.11.1 和 runner 2.8.2，属于核心测试；若另建 UI 测试，采用上表已验证组合。沿用其 STA Main／BuildAvaloniaApp、UsePlatformDetect、ClassicDesktopLifetime、FluentTheme、StyleInclude、AvaloniaResource 及发布后清理结构。两款应用各自保留需要的字体、服务和分发形式；CalDesk 需要把原生库一起封入 EXE。

### Linux 临时验证记录

位置为 `/tmp/opencode/avalonia-spike/v12/`。SDK 11.0.100、运行时 11.0.0，使用真实三库、VM、仓储、图标和 manifest，验证壳仅实现一个绑定窗口。以下为 2026-11-29 在 Linux 的结果，属设计期的探针记录；正式实施（任务 1 起，原地转换 `src/CalDesk.App`）的实测结果见 §11。

|验证|结果|
|---|---|
|窗口、托盘及主题接口|§4 的装饰、扩展区、圆角、两种回调的注册／移除、拖动、屏幕、HWND、主题事件，以及 §6 的图标、原生菜单、双击、TaskbarCreated、Create／ShowNotification／Dispose 均通过 12.2.0／2.4.1 类型检查。未执行 Win32 交互。|
|xunit.v3 4.0.3|NuGet 接受适配器的 extensibility.core ≥3.2.2 约束。4.0.3 引入 mtp-v2；默认运行遇到 MTP 的 VSTest 模式保护。单独以 `-p:IsTestingPlatformApplication=false` 走 VS runner 后，38 个普通用例通过，绑定烟测在发现阶段报 MissingMethodException，缺少适配器编译时的 TestIntrospectionHelper.GetTestCaseDetails 签名。|
|xunit.v3 3.2.2|同一 SDK、Test.Sdk、VS runner 与 Headless 版本下，普通 `dotnet test tests/CalDesk.App.Tests` 成功。原有 38 例的 11 个 C# 文件直接复制；一个新增 AvaloniaFact 显示 Window 并读取编译绑定的 TextBlock，得到「测试」，合计 **39 过／0 败／0 跳**。沿用了旧 spike 中的 dispatcher 适配与两处 App 修正（VALARM 的 CRLF、采用日历名称时 Trim）。未改变原测试断言。旧服务仍有 CA1416，v3 分析器也提示可传入测试取消令牌。|
|三库与原核心测试|三库仅改 TFM 后编译通过。保持核心测试文件不变，在 net11.0 运行完整套件：探针阶段为 **333 过／1 败／8 个 live 跳过**（当时用推断前覆盖指定 TFM，实施时改为直接编辑 csproj）。单跑 TimeTextTests 为 25 过／1 败：TimeText.TryParse 调用 TimeOnly.TryParseExact，.NET 11 将 `24:00` 接受并返回 00:00，原测试要求拒绝。该阻断由下文的 TimeText 授权修复解除，实施后为 **334 过／0 败／8 跳**。|
|Linux 交叉发布|执行 `dotnet publish src/CalDesk.App -r win-x64 -o publish`。清理前有三库和 libHarfBuzzSharp、libSkiaSharp 共 5 个 PDB；§9 的 target 清理后只有 **34,631,491 字节**的 CalDesk.exe，PE32+ GUI x86-64。PE 资源表含 ICON、GROUP_ICON、VERSION、MANIFEST。|
|单文件清单与运行时|bundle 表含 49 项，其中原生库为 av_libglesv2.dll、libHarfBuzzSharp.dll、libSkiaSharp.dll、e_sqlite3.dll。runtimeconfig 只要求 Microsoft.NETCore.App 11.0.0。最终产品大小、首次释放、图形和输入行为待 Windows 验收。|

复核时在 v12 目录加载 `source ./env`，分别执行 `dotnet test tests/CalDesk.App.Tests`、`dotnet test tests/CalDesk.Tests`（不设置 live 凭据）及上表发布命令。4.0.3 的失败记录在 test4.log，3.2.2 的最终结果在 finaltests.log，核心套件在 core2.log，发布清理明细在 finalpublish.log。

探针揭出的核心阻断关系到快速新增的时间输入契约。该修复已获授权并实施：`TimeText.TryParse` 的冒号格式分支在 `TryParseExact` 之前显式拒绝大于 23 的小时，`TimeTextTests` 的 26 个用例（含 `24:00`）与核心套件 334 过／8 跳均以原断言通过；没有跳过用例，也没有退回 net10.0 运行。[.NET 11 严格日期时间解析](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Private.CoreLib/src/System/Globalization/DateTimeParse.cs#L4820)

## 3. 文件级映射

仓库级文件先按下表调整，随后替换外壳。

|文件|变更|
|---|---|
|global.json|采用 §2 的 SDK 选择策略。|
|src/CalDesk.Core、src/CalDesk.CalDav、src/CalDesk.Storage 下的三个 csproj|仅 TargetFramework 从 net10.0 改为 net11.0。源码、数据库格式、包版本保持现状；可升级包另列附录。Core 另含下述 TimeText 的授权修复。|
|Directory.Build.props；tests/CalDesk.Tests/CalDesk.Tests.csproj|核心测试的源文件、断言和包版本全部保留（仍为 xUnit v2：xunit 2.9.3、runner 3.1.4、Test.Sdk 17.14.1）。其 csproj 原显式声明 net10.0，直接引用 net11.0 三库会报 NU1201，故只把该文件里的 TargetFramework 一行直接改为 net11.0。不新增 CoreTestsTfm.targets，也不在 Directory.Build.props 设置 BeforeTargetFrameworkInferenceTargets；Directory.Build.props 本身不变。|
|src/CalDesk.Core/TimeText.cs|授权修复。.NET 11 的 `TimeOnly.TryParseExact` 以 `HH:mm`／`H:mm` 接受 `24:00` 并返回 00:00，与真正的午夜输入事后无法区分；冒号格式分支因此在 `TryParseExact` 之前显式拒绝大于 23 的小时，紧凑格式分支不变。`tests/CalDesk.Tests/TimeTextTests.cs` 的断言不变。|
|CalDesk.slnx|任务 1 把 `tests/CalDesk.App.Tests/CalDesk.App.Tests.csproj` 加入 `/tests/` 文件夹；没有临时项目或临时路径。|

`src/CalDesk.App` 原地转换，不另建候选项目：不能在 Avalonia 下编译的 WPF 文件已在任务 1 删除，其原件以 `git show HEAD:src/CalDesk.App/<路径>`（基线 2acfb17）读取，供后续任务重写。下表路径相对 `src/CalDesk.App/`。同一行列出的文件分别执行该行动，所有原 `.xaml` 和 `.xaml.cs` 配对重写为 `.axaml` 和 `.axaml.cs`。第 10 节另列项目以外的变更。

|文件|行动与职责|
|---|---|
|CalDesk.App.csproj|改。采用 §2、§9；开启 AvaloniaUseCompiledBindingsByDefault；Assets/** 为 AvaloniaResource；AXAML 用 SDK 默认收集，避免手工重复 Include。|
|app.manifest；Assets/app.ico；Assets/icon.png|原样保留。PerMonitorV2、asInvoker、longPathAware；ICO 同时作 EXE／托盘图标，PNG 作关于窗口标识。|
|Program.cs（新，任务 1）|STA Main，最早初始化日志，注册 AppDomain.UnhandledException 与 TaskScheduler.UnobservedTaskException；检查平台（非 Windows 或非 x64 进程记录日志、提示并返回 -1；低于 build 22000 的 Windows 只记一行日志并继续，任务 2 起不再拒绝）；`BuildAvaloniaApp<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown)`。可复用的 builder 配置即 `Program.BuildAvaloniaApp<TApp>()`，测试以 `BuildAvaloniaApp<TestApp>().UseHeadless(...)` 复用并改选 Headless。建平台失败时 Windows 上以无 owner 的 MessageBoxW 提示并返回非零；该 MessageBoxW 暂在 Program 内声明，阶段 D 集中 Win32 时并入 Windowing/Win32.cs。|
|App.axaml；App.axaml.cs|重写。资源入口、生命周期、构造服务与异常收尾见 §5、§7；托盘从 XAML 移入 TrayController。任务 2 起为完整资源入口：`Application.Resources` 合并字号槽（首个为 S）、以 ThemeDictionaries 引入 Palette.Light／Dark，并定义 AppFont；`Application.Styles` 依次为 FluentTheme 与 AppControls 的 StyleInclude。`App` 上有设置窗口将调用的 `ApplyTheme(mode)`（映射到 RequestedThemeVariant）与 `ApplyFontSize(level)`（原地替换字号槽后触发 FontSizeChanged）；`Start(desktop)` 是生产启动入口，目前按下文 §7 的顺序做到存储、设置、服务、两窗 VM 与周月互切（临时的 TemporaryViewCoordinator），托盘、提醒、日期观察、同步启动与几何在后续阶段补入。|
|PlaceholderWindow.axaml；PlaceholderWindow.axaml.cs（临时）|任务 1 的占位窗，按周窗默认 330×600、最小 320×500 DIP，以一个编译绑定的 TextBlock 证明外壳可启动、可发布。**已于任务 2 删除**，HeadlessShellTests 的绑定文本烟测改为对真实周窗断言。|
|App.Dialogs.cs|重写。可见 owner 的异步业务窗、无 owner 的托盘入口、同步原生确认、实例防重及关闭后刷新。|
|ViewModels/WeekViewModel.cs；ViewModels/MonthViewModel.cs|原样保留。导航版本戳、今日／选中日、后台刷新、删除确认、日历颜色消息、Dispose。|
|ViewModels/QuickAddViewModel.cs；ViewModels/SettingsViewModel.cs|保留现有表单属性、命令、验证与确认签名。Settings 保存自启的 Windows 平台检查在 StartupHelper 边界实现，测试仍可注入模拟凭据和独立目录。|
|Models/AppSettings.cs|改。保留所有旧字段、枚举和值，新增两窗可空整数位置对（见 §4），尺寸继续用 DIP。|
|Models/CalendarColorsChangedMessage.cs；Diagnostics/StartupLog.cs|原样保留。沿用消息传递、日志路径／大小上限、ObserveAsync。|
|Services/CalendarDiscovery.cs|小改 Adopt：采用远端 DisplayName 时 Trim；保留 ID、颜色／选中状态、歧义保护及 sync-token 重置。|
|Services/ReminderService.cs|小改 DisplayAlarmRegex，用单行 verbatim 模式 `@"^BEGIN:VALARM\r?$\n(?:(?!^END:VALARM\r?$).)*?^END:VALARM\r?$"` 配现有选项。计时、只对可见日历、按事件与 occurrence 去重、分钟正负、共享重复缓存均保留。|
|Services/SyncErrorText.cs；Services/SettingsService.cs|原样保留。沿用错误转中文、原子保存、NaN、损坏隔离与显式保存失败传播。|
|Services/SyncRunner.cs|小改为 Avalonia.Threading.Dispatcher?。保留 null 时直接运行；用现有 _lifetime.IsCancellationRequested 代替 WPF HasShutdownStarted，await InvokeAsync(action).GetTask()，回调内再查退出（任务 1 已按此实施）。System.Threading.Timer、互斥门、状态版本、冲突命令、全量重同步与取消保持原逻辑。|
|Services/DayChangeWatcher.cs|小改 Avalonia DispatcherTimer、Post／InvokeAsync。Windows 上订阅并解除 SystemEvents 的恢复、时间变化、解锁及会话重连（任务 1 已实施：无参 `DispatcherTimer`；订阅与解除都包在 `OperatingSystem.IsWindows()` 内，带 Windows 专属参数类型的两个处理器标注 `[SupportedOSPlatform("windows")]`）；清时区缓存、2–30 秒自适应 tick、防重入、刷新成功才记住新日期。|
|Services/SystemThemeWatcher.cs|删除（任务 1 已删除，系统主题职责在任务 2 随 §5 落地）。原 Dispatcher、SystemEvents 与读取 AppsUseLightTheme 的 Registry 逻辑由 Avalonia 系统主题和 ActualThemeVariantChanged 取代，见 §5。|
|Services/StartupHelper.cs；Services/WindowsCredentialStore.cs|保留 Registry Run 项逻辑与 CredReadW／CredWriteW／CredDeleteW 等调用。小改平台边界，Windows 专属实现加注解／操作系统守卫；headless 测试不触发真实系统调用。任务 1 已实施：`StartupHelper.Set／IsEnabled` 在非 Windows 上直接返回（与 Run 键不存在时一致），ViewModel 与调用方无需平台判断；`WindowsCredentialStore` 的四个 advapi32 导入及 `Read／Write` 标注 `[SupportedOSPlatform("windows")]`，四个公共方法在非 Windows 上抛 `PlatformNotSupportedException`。全项目没有全局 CA1416 屏蔽。|
|Services/TrayController.cs|任务 1 先删除（WPF 版依赖 TaskbarIcon），任务 4 按 §6 重建：唯一托盘对象、原生菜单、回调派发和提醒。|
|Windowing/CalendarWindowCoordinator.cs|重写 Avalonia 部分。保留两窗、上次视图、单窗可见、日变逻辑；拖动时合并刷新并最终落盘。|
|Windowing/WindowExtensions.cs；Windowing/Win32.cs|改。集中 HWND 获取、样式回调、Z-order、DWM、MessageBoxW（含从 Program.cs 迁入的致命启动错误提示）和错误返回检查；释放钩子。|
|Windowing/DwmAppearance.cs|改。圆角交给 Win32Properties.SetWindowCornerPreference；保留按需设置非客户区策略，原生标题栏主题走 DWM 20，阴影走系统非客户区。|
|Windowing/BorderlessResize.cs；Windowing/DpiHandling.cs|删除旧 WPF HwndSource 命中代码、清晰度设置及禁用的 DPI rect 钩子。使用下节原生边框／拖动 API、layout rounding 和系统 DPI。|
|Windowing/ResizeSession.cs；Windowing/WindowBoundsGuard.cs|改。用 Avalonia Win32 钩子／计时器、Screens.WorkingArea、像素交集和可纯测矩形计算。|
|Controls/WeekDaysPanel.cs|改成 Avalonia Panel，Children.Measure／Arrange。按自然高度测量，只均分多余高度，内容较多时滚动；无限测量宽度用子项最大有效宽度，返回有限 DesiredSize。任务 2 实测补一条：均分多余高度时最后一张卡取剩余量，使末边落在面板底边（布局取整至多偏 1px）。|
|Converters/BrushResourceProxy.cs|删除 Freezable。色点用底层 DynamicResource AccentBrush 加可空日历色覆盖层，缺色时底色自动跟随主题。|
|Converters/ColorOrAccentConverter.cs|改为 Avalonia IValueConverter，合法色转缓存的不可变笔刷，缺失／错误返回透明，配合上述两层。|
|Converters/DateEqualsConverter.cs；Converters/EqualsConverter.cs|改 Avalonia IMultiValueConverter，保留日期比较、色码 OrdinalIgnoreCase；未设置值返回 false。|
|Converters/EnumToBoolConverter.cs；Converters/MinimumWidthConverter.cs；Converters/RepeatOptionLabelConverter.cs|改 Avalonia 转换器签名；取消选择不回写、宽度阈值、中文重复选项含“自定义（保留）”维持原语义。|
|Themes/Palette.Light.xaml；Themes/Palette.Dark.xaml|改 AXAML 资源字典，语义色键及值逐一迁移，放进相应 ThemeDictionaries。|
|Themes/FontSizes.S.xaml；Themes/FontSizes.M.xaml；Themes/FontSizes.L.xaml|改 AXAML 数值资源，保留九个键及三组原值。|
|Themes/AppControls.xaml|重写为 Styles；按钮、输入、组合框、单选、日期、滚动条、菜单、卡片、Tooltip 的常态与交互状态分别用类／伪类与 ControlTheme 描述。实施（任务 2）：`<Styles>` 的 Resources 承载全部资源，因为 Styles 的直接子项只能是无键样式。① Light／Dark 两个 ThemeDictionaries 用 `<StaticResource x:Key=Fluent键 ResourceKey=CalDesk键>` 把 128 个 Fluent 主题资源键（TextControl*、MenuFlyout*、ComboBox*、ComboBoxItem*、RadioButton*、CalendarDatePicker*／CalendarView*）别名到调色板，Fluent 自带弹层的每个 pointerover／pressed／disabled／selected 状态因此跟随调色板，且不重复任何色值；两套 Palette 文件与 WPF 逐键逐值相同。② 六个转换器与 SyncStatusButton 数据模板在此注册。③ WPF 的带键 Style 改为带键 ControlTheme 的 BasedOn 链：CalendarButton（模板与 `:focus-visible` 才显示的 2px 焦点环，取代 KeyboardFocusRing）→ GhostButton → AddButton／RowButton／ToggleSegment → ToggleSegmentActive；CalendarButton → CardButton → CardPrimaryButton／CardGhostButton。Avalonia 的 BasedOn 连状态样式一并继承，因此 Ghost 系全部有 hover／pressed（WPF 只有 GhostButton 本体有）；ToggleSegmentActive 重新声明为纯色。④ CardTextBox／CardComboBox／CardDatePicker／CardRadioButton／CardCheckBox／CardGroupBox（Avalonia 无 GroupBox，基于 HeaderedContentControl）均 BasedOn Fluent 对应主题，只设字体、内边距、1px 边框与圆角；CardPasswordBox 是 PasswordChar 的 TextBox（无 PasswordBox 控件）；CardComboBoxItem 以 ItemContainerTheme 取代 ItemContainerStyle。⑤ 滚动条保持带键（R3）：SlimScrollBarThumb／SlimScrollBar／SlimScrollViewer，ScrollViewer BasedOn Fluent、AllowAutoHide=false，6px 滑块占独立 8px 列，内容不再被覆盖，故无需 WPF 的右 12 预留。⑥ `{x:Type ToolTip}` 与 `{x:Type ContextMenu}` 两个 BasedOn Fluent 的主题替换默认主题：ToolTip 为 CalendarToolTip 的笔刷、1px 边、8,5 内边距、MaxWidth 560、AppFont 与 FontBody（WPF 弹层不继承字体，实际是系统 12px；S 档同为 12，并随档位变化），去掉淡入以稳定快照；ContextMenu 设 AppFont 与 FontBody。⑦ CalendarDot（TargetType Border）是色点的底层 DynamicResource AccentBrush，视图在其中的覆盖层 Border 用 ColorOrAccent 画日历色。|
|Views/WeekWindow.xaml；Views/WeekWindow.xaml.cs|重写周卡、事项模板、导航、状态栏、命中区及双击新增。默认 330×600、最小 320×500 DIP。任务 2：内容、布局、尺寸、KeyBinding（F5、Ctrl+N、Ctrl+←／→，编译绑定可直接取窗口 DataContext）、逐日 ＋、双击空白新增、右键删除菜单、Tooltip、AutomationProperties.Name、右下角的临时调整抓手（Border＋BeginResizeDrag）均已就位；窗口装饰、拖动与几何留给任务 3。代码后置类有公共无参构造函数（XAML 运行时加载器与预览器需要，否则 AVLN3001）与 `(vm)` 重载，`MonthRequested` 事件不变。周卡与事项行都引用带键 ControlTheme；DataTrigger 一律改为 Classes 绑定加类选择器。|
|Views/MonthWindow.xaml；Views/MonthWindow.xaml.cs|重写月格、选中详情、自适应列和底部尺寸计算。默认 380×640、最小宽 380 DIP。任务 2：月格、星期标题、非本月／今天／选中三种日期样式、预览行与 +N、冲突入口、选中日三态、＋、500 DIP 断点（读 `$parent[Window].Bounds.Width`，以 MinimumWidthConverter 切换 AllEvents 与 LeftEvents／RightEvents）、ComputeBottomLimits 均已就位；切回周窗的事件改名 `WeekRequested`（`BackRequested` 会隐藏 Avalonia 自带的 TopLevel.BackRequested）。ComputeBottomLimits 在 Opened、Month 变化与 App.FontSizeChanged 时重算；MinHeight 不含窗口边框与内边距（26px），六周月份在 S 档为 657，真实平台会把窗口撑到该高度，无头平台不会，测试与快照自行补足。|
|Views/QuickAddWindow.xaml；Views/QuickAddWindow.xaml.cs|重写无标题栏表单，宽 380、按内容定高、禁 resize；日期、焦点、拖动、验证与关闭行为见 §7。|
|Views/SettingsWindow.xaml；Views/SettingsWindow.xaml.cs|重写五组设置、色板、密码框、Busy 状态、保存；高限取所属屏工作区的 90%（换算 DIP），按钮栏固定，内容可滚。|
|Views/SyncStatusWindow.xaml；Views/SyncStatusWindow.xaml.cs|重写状态详情、上传重试、逐项冲突选择及删除草稿的专用文字；DataContext 仍为 SyncRunner。|
|Views/AboutWindow.xaml；Views/AboutWindow.xaml.cs|重写标识、说明、组件与许可证，显示 AssemblyInformationalVersion，更新 Avalonia、H.NotifyIcon 的署名。|

`tests/CalDesk.App.Tests/` 的最终文件映射如下。

|文件|行动|
|---|---|
|CalDesk.App.Tests.csproj|改 net11.0、OutputType=Exe、IsPackable=false、引用最终 App、§2 测试包、全局 Using Xunit；加入 CalDesk.slnx。以 xunit.v3 替换 xunit，移除 WPF 与 Windows targeting。**不设项目级 NoWarn**（任务 2 更正）：xUnit1051 所指的 21 处调用直接传入 `TestContext.Current.CancellationToken`，见 §8。|
|AppSyncHarness.cs；FakeCalDavServer.cs|原样保留。临时 SQLite、假凭据及本地回环服务器，无真实账号。|
|CalendarDiscoveryTests.cs；ReminderTests.cs|保留断言，以它们验收 §2 揭出的两处服务缺陷（VALARM 的 CRLF、采用日历名称时 Trim）；任务 1 实测修复前其中 3 个用例失败、修复后全绿。第三项（24:00）由核心测试的 TimeTextTests 验收。|
|MonthNavigationTests.cs；QuickAddLocalTests.cs；SettingsServiceTests.cs|覆盖导航竞态、本地写入、损坏及原子保存。前两者仅为 xUnit1051 补传取消令牌实参（断言、名称、签名不变），SettingsServiceTests 原样。|
|QuickAddRecurrenceTests.cs；SyncRunnerFullResyncTests.cs|保留重复事项往返和全量同步竞争／取消断言；前者仅更新“Windows-only”等旧注释，后者另为 xUnit1051 补传取消令牌实参（专测取消的用例仍用自己的 CTS）。|
|SyncErrorTextTests.cs；SyncStatusPersistenceTests.cs|保留错误文字、重启后待处理状态断言；后者仅为 xUnit1051 补传取消令牌实参，前者原样。|
|HeadlessShellTests.cs（新，任务 1）；WindowBoundsGuardTests.cs（新，任务 3）|前者：`TestApp : App` 把 `Start` 覆盖为空以跳过生产启动，`TestApp.BuildAvaloniaApp()` 复用 `Program.BuildAvaloniaApp<TestApp>()`，加 `UseSkia()` 并以 `UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })` **真实渲染**（任务 2 起全套无头测试如此）：文本按系统字体测量，与运行时一致，快照才能取到帧。Linux 上另以 `FontManagerOptions.DefaultFamilyName` 指定一个已安装的 CJK 字族（本机为 Noto Sans CJK SC，缺失的 Microsoft YaHei UI 等自动回退到它）：否则 FontManager 取 SystemFonts[0]，本机那是 Skia 读不了表的 Type 1 字体，所有文本排版都会抛错。任务 1 的三个 AvaloniaFact 之一改为对真实周窗断言绑定文本，另两个（DynamicResource 随 RequestedThemeVariant、两套调色板 28 键与 9 个字号键均可解析；`avares://CalDesk` 中的图标）保留；Windows 对照周月样式、键盘和日翻页。任务 2 另有 CalendarWindowTests、AppControlsTests、CalendarViewFixture 与 SnapshotTests，见 §8。后者覆盖单位转换、混合 DPI 与旧坐标兼容。|

## 4. 窗口、Win32 与坐标

|需求|Windows 11 实现与边界|
|---|---|
|FR-601 外观|周／月设 WindowDecorations=WindowDecorations.BorderOnly、ExtendClientAreaToDecorationsHint=true、ExtendClientAreaTitleBarHeightHint=0、CanResize=true；背景填满不透明 Surface，TransparencyLevelHint=[WindowTransparencyLevel.None]。12.2 的 Win32 后端为 BorderOnly 加 WS_BORDER，可缩放时加 WS_THICKFRAME。扩展区只在 Full 下生成托管标题栏，移除旧 ExtendClientAreaChromeHints 设置。在合成启用、已显示、非全屏且有边框时，后端扩展 DWM 并启用非客户区绘制。调用 Win32Properties.SetWindowCornerPreference(window, Win32Properties.WindowCornerPreference.Round)，后端在 Win11 build 22000 起写入 DWM 属性。投影与视觉边缘由 §12 真机检查。快速新增禁用缩放；其余三窗为 Full、关闭客户区扩展。|
|FR-602 三模式|普通解除 topmost、允许激活。置顶由 Window.Topmost=true 控制。桌面先清除 topmost，再 SetWindowPos(HWND_BOTTOM, SWP_NOMOVE｜SWP_NOSIZE｜SWP_NOACTIVATE)。首次显示、从隐藏恢复、周月互切、离开模态窗及模式变更时重施。仅桌面模式禁止协调器调用 Activate()。|
|FR-603 锁定位置|仅从非交互拖区的左键 PointerPressed 调 BeginMoveDrag(e)；锁定时直接返回。排除按钮、事件卡、滚动条和 resize 命中区。保留边角 resize，这与现有“锁定位置”的语义一致。扩展客户区不留可绕过锁定的原生 caption 拖区。|
|FR-604 任务栏与焦点|两个 gadget 设 ShowInTaskbar=false；注册 Win32Properties.AddWindowStylesCallback，以位运算保留框架其他样式、清 WS_EX_APPWINDOW、加 WS_EX_TOOLWINDOW，桌面再加 WS_EX_NOACTIVATE；离开桌面清此位。模式变更立即读改写现存 ex-style，必要时 SWP_FRAMECHANGED 搭配 NOZORDER／NOACTIVATE。首次 Show 前设 ShowActivated=false（桌面），保持回焦业务窗可输入。ShowInTaskbar 单独不足以承诺 Alt+Tab 行为。|
|FR-605 几何、DPI|使用下述逐窗坐标协议、工作区夹取和最终提交。在不同 DPI 屏拖放选定位置即为当前选屏方式，保留旧 ScreenDeviceName 字段；无新增选屏设置项。|
|FR-606 托盘|§6 的唯一图标在两窗均隐藏后仍可操作。|
|FR-607 自启|沿用 HKCU Run 下的 CalDesk 项和加引号的 Environment.ProcessPath，关闭时删除该值；测试含空格的发布路径和标准用户登录。|

**句柄与首次显示。** Win32 平台完成 Window 构造后从 `window.TryGetPlatformHandle()` 获取非零 HWND，并核对 HandleDescriptor；订阅两个 Win32 回调时保留委托引用，Dispose 时对称移除。构造窗、挂事件、装饰／模式／尺寸、取句柄准备原生样式，再 Show。Opened 时复核样式、工作区与 Z-order，避免框架首次 show 覆写。没有 HWND 的 Headless 只运行布局；生产 Win32 若取不到，在 Opened 再取，失败记日志。Win32 操作集中于 App，检查失败的 BOOL／HRESULT，避免每个 SizeChanged 重设样式。

**缩放与同步刷新。** 主路径用 BorderOnly 的原生八方向边框命中，右下抓手的 PointerPressed 调 BeginResizeDrag(SouthEast,e)。此方法和 BeginMoveDrag 都要在原始按下事件中调用。若真机边缘被内容挡住，改在约 6 DIP 的边缘区判定 WindowEdge 并调用同一 API；每次手势只有一个处理者。Win32Properties.AddWndProcHookCallback 旁听 WM_ENTERSIZEMOVE／WM_EXITSIZEMOVE，不吞消息；更新内存，暂停 200 ms 或松手提交，退出前补交一次。任一窗口处在该会话时合并 SyncCompleted，最后一个会话结束仅刷新一次。使用 Avalonia 的 DPI 消息处理，随 RenderScaling 重新布局，保持布局取整，避免自行二次处理 WM_DPICHANGED 的建议矩形。[12.2.0 窗口及拖动接口](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Avalonia.Controls/Window.cs) · [Win32 属性与钩子](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Avalonia.Controls/Platform/Win32Properties.cs) · [Win32 样式、扩展框架与 DWM 实现](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Windows/Avalonia.Win32/WindowImpl.cs)

**持久化协议。** Window.Position、Screen.Bounds／WorkingArea 是物理像素，Window.Width／Height、Bounds.Size、最小尺寸是 DIP。新增可空 WindowLeftPx／WindowTopPx、MonthWindowLeftPx／MonthWindowTopPx。每窗成对读取，两项齐备才优先使用；旧四个 Left／Top 仍以旧定义写回（像素坐标除以该窗当前缩放），宽高直接复用原字段，保持回退到 WPF 可读。避免全局 schema 标志让尚未打开的另一个窗口被提前“转换”。

1. 旧位置为有限 DIP 时，逐屏以该屏 Scaling 还原候选全局像素原点（与旧守卫的换算一致），优先选候选中心在该屏工作区者，否则取有效相交面积最大者，平手优先主屏。混合 DPI 下旧数据缺少逐窗显示器身份，不能唯一恢复时优先可见性。NaN 或坐标只剩一项时用默认启动位置，只对有效正宽高赋值。
2. 在像素空间求与各工作区的最大交集。沿用阈值 **面积 ≥256 平方像素** 即不挪。完全屏外选原中心所在屏、最大正交集屏、主屏、首屏依次兜底，夹至工作区，必要时把超大宽高按目标屏 scaling 缩回。极小工作区无法满足最小布局时优先保住顶部操作区，内容可滚。保留左／上侧副屏负坐标。
3. 首次实际布局后再夹一次；Screens.Changed、从隐藏恢复、屏幕缩放稳定后重新检查。应用几何期间屏蔽回写，用户拖动期间不反复夹取。监听 PositionChanged／实际布局尺寸，隐藏、退出时只提交已布局且有效的最后普通态数据；不把未显示窗口、最小化或临时 DPI 过渡值覆盖到 settings.json。周、月各自记忆，LastViewMode 与最后被隐藏的窗分别用于重启和托盘恢复。

暂缓项留技术落点：FR-608 可由样式适配器切换 WS_EX_TRANSPARENT 并验证 Win32 命中穿过不透明窗，先设计可从托盘解除的入口；FR-609 需定位 Explorer 的 WorkerW、SetParent、重算父坐标，并在 Explorer 重启后重新绑定。两者都不参与这次模式切换。

## 5. 主题、字号与日历呈现

App.axaml 引入 FluentTheme、对应两套 Light／Dark 的 ResourceDictionary.ThemeDictionaries、单独的字号 MergedDictionaries 槽位、AppControls 的 StyleInclude。资源以 `avares://CalDesk/…` 或合法相对 URI 引用，程序集是 **CalDesk**。保留现有浅色、S 为首次默认。设置的 Light／Dark／FollowSystem 分别将 RequestedThemeVariant 设为 ThemeVariant.Light／Dark／Default；监听各窗口 ActualThemeVariantChanged，读取 ActualThemeVariant，用同一结果重绘已开原生窗的标题栏。Win32 平台通过系统颜色与设置变化提供实际变体，恢复／解锁时验证；若真机漏通知，利用现有会话恢复事件重新读取系统首选主题。字号在 UI 线程准备好 S/M/L 后直接替换字典槽，按新字体刷新 Month.ComputeBottomLimits。保持 SettingsViewModel 当前的即时生效与保存时机。[Win32 主题读取](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Windows/Avalonia.Win32/Win32PlatformSettings.cs)

可变画刷与九档用途字号一律 DynamicResource，静态模板、转换器用 StaticResource。WPF BasedOn／ControlTemplate.Triggers／DataTrigger 映射为选择器、Classes 绑定、:pointerover／:pressed／:disabled、ControlTheme；Visibility 折叠映射 IsVisible。保留异常、冲突、当前日、选中日和色板单选的差异。根窗口及每个嵌套 DataTemplate 明确 x:DataType，父窗命令用具名根节点和显式 VM 类型转换。Popup／ContextMenu 不假设能找到 Window 祖先，开菜单时显式提供目标事件 ID 与拥有者命令。动态资源缺键仍可能到运行时才暴露，测试覆盖两主题及三字号。[编译绑定](https://docs.avaloniaui.net/docs/basics/data/data-binding/compiled-bindings)
任务 2 实测补充三条 WPF→Avalonia 的差异。**ContextMenu.PlacementTarget 不会自动赋值**：12.2.0 的 `ContextMenu.Open` 只设置 Popup 的 PlacementTarget，菜单自身的属性保持 null，`{Binding PlacementTarget.Tag, RelativeSource={RelativeSource AncestorType=ContextMenu}}` 因此取不到值。周窗的行按钮在 `ContextRequested` 里把自己赋给菜单的 PlacementTarget（OnEventRowContextRequested），菜单再从 PlacementTarget 读回删除命令（Tag）与事件 ID（DataContext），即“开菜单时显式提供目标与拥有者命令”的落地方式。**共享模板必须按窗口类型各一份**：WPF 的 SyncStatusBar／EventSyncBadge 用反射绑定同时服务两种窗口，编译绑定做不到（ViewModel 不动、无公共接口），故 SyncStatusButton 以 SyncRunner 为 x:DataType 共享，周月各自持有 WeekEventSyncBadge／MonthEventSyncBadge 与自己的刷新按钮，没有一处 ReflectionBinding。**只声明行的 Grid 其隐式列按内容宽度**：Avalonia 与 WPF 的隐式 `*` 列不同，周窗根 Grid、月窗 RootGrid 与月格内 Grid 均显式写 `ColumnDefinitions="*"`，否则预览行不铺满月格、同步标记无法右对齐。色点按 §3 为两层：底层 DynamicResource AccentBrush，覆盖层由 ColorOrAccent 给出日历色或透明。DataTrigger 对应写法是 Classes 绑定加类选择器；枚举状态用 EnumToBoolConverter 配 `{x:Static}` 参数，徽标文字沿用 WPF 规则对 Clean／DeletedLocal／Conflict 隐藏，月格“选中”是绑定 DateEqualsConverter 多值的 Classes.selected。字号切换不遍历 Application.Windows（无头会话没有 lifetime），而是 App.ApplyFontSize 换槽后触发 FontSizeChanged，由 MonthWindow 订阅并重算。各窗口 ActualThemeVariantChanged 到原生标题栏的重绘留给窗口阶段。|

- **周窗**按原导航和筛选展示本周。保留跨日／全天与定时分组、今日标记、空态、色点、详情 Tooltip、点击编辑、右键删除确认、逐日加号、双击空白新增（事件项不冒泡新增）、同步状态入口。自然测量让稀疏七日卡均分额外高度，密集内容可滚动。
- **月窗**保留工作日标题、非本月日期、今天与选中日的不同样式、每天预览和 +N、冲突入口；选中日加载／为空／有事项三态，点详情编辑、加号按选中日新增。宽度 <500 DIP 为单列 AllEvents，≥500 DIP 为 LeftEvents／RightEvents 双列；保留原先按实际周数及字号计算的月格高度、底部至少三行／至多五行双栏和滚动。导航或新请求返回顺序仍由 VM 处理。
- 两窗均保留 F5、Ctrl+N、Ctrl+←／→、今天和周月互切。中文正文沿用 Microsoft YaHei UI，使用系统字形回退；保留全角符号、小字号和高 DPI 可读性。Win32 后端有 IME 实现，编辑控件用标准 TextBox；候选未上屏时不能让全窗 Enter 快捷键抢先保存。实际字符整形、候选位置及快捷键冲突在 Windows 检查。[微软字体说明](https://learn.microsoft.com/en-us/typography/font-list/microsoft-yahei) · [Avalonia Win32 IME](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Windows/Avalonia.Win32/Input/Imm32InputMethod.cs)

## 6. 托盘与提醒

内置 TrayIcon + NativeMenu 能承担右键菜单；12.2.0 Win32 实现在 WM_LBUTTONUP 发 Clicked，公开托盘接口没有双击或通知气泡方法。现有 App 绑定 **左键双击** 切换窗口，且提醒必须在两窗均隐藏时出现。因此选择 H.NotifyIcon 2.4.1 的通用原生核心。该包实际提供 C# API，不依赖 Avalonia；无需猜测 Avalonia 版 XAML 控件名，也无需再创建内置 TrayIcon。[内置托盘文档](https://docs.avaloniaui.net/controls/navigation/trayicon) · [内置 Win32 实现](https://github.com/AvaloniaUI/Avalonia/blob/12.2.0/src/Windows/Avalonia.Win32/TrayIconImpl.cs) · [H.NotifyIcon 官方用例](https://github.com/HavenDV/H.NotifyIcon/blob/v2.4.1/src/apps/H.NotifyIcon.Apps.Console/Program.cs)

TrayController 持有资源流、System.Drawing.Icon 和 `TrayIcon`（**不用**库自带的 `TrayIconWithContextMenu`，原因见下）；从 avares 打开 app.ico，以 Icon.Handle 交给托盘，保持 HICON 所有者活到托盘 Dispose 之后。设置 ToolTip="CalDesk"，在托盘线程上调用 `MessageWindow.Create()`。绑定 MessageWindow.MouseEventReceived，只响应 MouseEvent.IconLeftDoubleClick 一次，单击无操作。右键菜单由应用代码弹出：先记下当前前台窗口，`PopupMenu.Show` 在托盘线程运行模态菜单，选项只登记命令；菜单返回后把命令 `Dispatcher.UIThread.Post` 到 UI 线程，命令执行完（或未选任何项）再把前台交还给菜单打开前的窗口（`Win32.TrayForeground.cs`；只有最后一次菜单可交还）。库自带菜单在弹菜单前激活隐藏的托盘消息窗且从不交还，用户正在打字的窗口因此失去焦点（2026-12-08 实机发现）。用 PopupMenuItem 和 PopupMenuSeparator 排列下列命令。

|菜单组|操作|
|---|---|
|显示／隐藏日历、新建事项|隐藏当前窗，或恢复最后显示的窗并补检查日期；新建以今天初始化。|
|立即同步、同步状态与冲突、设置、关于|分别调用 RunManualAsync、ResolveConflictsCommand、设置防重入口、关于入口。|
|退出|在 UI 线程执行显式退出。|

H.NotifyIcon 的菜单在托盘线程上以自己的模态循环运行，回调用 Dispatcher.UIThread.Post，不在菜单线程触摸 Window、VM 或等待 UI 完成。ReminderService 保留 20 秒首次／30 秒轮询、VALARM 时间计算和去重，经 UI dispatcher 检查释放状态后 ShowNotification(title, message, NotificationIcon.Info)。系统勿扰、禁用通知会影响可见性。Explorer 重启通过 MessageWindow.TaskbarCreated 触发重建一个托盘实例，串行释放旧实例（菜单在每次右键时重新构造，项目不变）。退出先阻止新回调、停提醒，再释放图标及资源。测试 Create 异步注册与立刻退出的竞争。[菜单线程与释放](https://github.com/HavenDV/H.NotifyIcon/blob/v2.4.1/src/libs/H.NotifyIcon/PopupMenus/TrayIconWithContextMenu.cs)

## 7. 应用启动与对话框

1. Main 初始化 StartupLog 及 AppDomain.UnhandledException、TaskScheduler.UnobservedTaskException；捕获建平台失败，Windows 上以无 owner 的 MessageBoxW 展示错误和日志位置，返回非零。Avalonia 初始化后注册 Dispatcher.UIThread.UnhandledException，仅记录，保持原异常传播语义。（任务 1 已实施；同一守卫拒绝非 Windows 与非 x64 进程，低于 build 22000 的 Windows 只记一行日志并继续。）
2. `StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown)`；App.Initialize 加载资源，OnFrameworkInitializationCompleted 安排受观察的异步启动。初始化数据库／StorageServices，读取 SettingsService，先应用配色字号，再构造凭据、CalDavClientFactory（保留 TLS 配置）、EventService、SyncRunner 和共用 RecurringEventCache。意外失败必须停止后续启动并退出。
3. 构造周月 VM 与协调器，接回调、应用已存几何后只显示 LastViewMode；导航到当前周／月，接 SyncCompleted；创建托盘、提醒、日期观察，再启动同步。普通关闭 gadget 取消 Closing 并 Hide；退出设置 exiting 标志，允许关闭。若托盘初始化失败，记日志并保证仍有可退出的可见入口，避免无窗无托盘残留。
   任务 2 已按上述顺序做到：存储、设置（先配色字号）、凭据与客户端工厂、EventService、SyncRunner（只构造、不启动）、共用 RecurringEventCache、两窗 VM 与 WeekWindow／MonthWindow；启动失败记日志、经 `Program.ShowFatalError` 提示并 `Shutdown(-1)`。尚未接入：托盘、提醒、日期观察、同步启动、几何与窗口模式；VM 需要的回调（打开编辑器、确认删除、打开同步状态）是只记日志的临时替身，确认删除恒返回 false；周月互切由临时的 Windowing/TemporaryViewCoordinator 负责，它只显示上次视图、处理互切并记住 LastViewMode，关闭可见窗口即结束进程。二者在任务 3／4 被真正的协调器与窗口替换。|
4. 生命周期 Exit／启动失败走同一幂等清理：切断系统事件、定时器及后台通知，取消同步、保存有效几何、释放 VM 和托盘，注销全局处理器。日志仍为 %AppData% 下 CalDesk 目录的 caldesk.log，不向日志写凭据。

**所有者规则。** 从日历窗打开业务窗，await dialog.ShowDialog(owner)（12.2.0 返回 Task），WindowStartupLocation.CenterOwner；只有可见、已显示、未关闭者可作 owner。来自托盘且双窗隐藏时，以 CenterScreen 的独立 Window.Show() 展示，先订阅 Closed，以 TaskCompletionSource 等到关闭后再刷新／解除防重。记录当前活动业务窗；重复入口激活它，子确认框优先以该业务窗为 owner；期间不因点击托盘菜单创建第二份阻塞操作。保持后台日历隐藏，全程允许进入前台的编辑框接收焦点。Settings、SyncStatus、About 使用系统标题栏，Opened 和主题变更时向它们 HWND 写 DWMWA_USE_IMMERSIVE_DARK_MODE（20）；快速新增保留自绘标题和 ×。

- **快速新增／编辑**先加载日历和待编辑记录，已删记录直接结束。保留可写日历过滤、默认日期／时长／提醒、跨日／全天、提醒负数／零／空、结束跟随与字段错误提示、重复日周月／既有自定义规则原样保留、地点。日期用 CalendarDatePicker（SelectedDate 为 DateTime?），与 VM.DateTime 双向，清空输入时显示无效态／阻止保存或恢复旧值，避免隐式写入默认日期。显示后焦点到标题并全选；保存／取消或删除后等待关闭并刷新两窗。Enter／Esc 尊重 IME、Busy、验证与删除系列确认。
- **设置**先 await InitializeAsync，密码留空沿用已有凭据；失败时显示警告。保留连接测试、发现与直接 URL、只读／缺失／搬移日历、显示与色板、移除确认、TLS、默认值、同步间隔、自启、主题／字号。全量重同步提示清除未上传数据，继续／取消沿用 VM；忙时禁止关闭。关闭设置后 ApplySettings。
- **状态与冲突**单实例，若已开则激活。显示 StatusDetail、按日历／时刻的冲突列表，已删草稿有独立文案，明确选取本地或远端，提供重试。关于窗展示当前构建版本及组件。
- **轻量提示**在 UI 线程调用 MessageBoxW（Unicode），owner 取业务窗或活动日历的 HWND，否则为零。删除／移除／全量重同步使用 YesNo、Warning 并默认“否”，仅 IDYES 继续；初始化失败用 OK、Error。无需给未展示的设置窗制造 HWND 作为 owner。[MessageBoxW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-messageboxw)

## 8. 测试策略

将 App.Tests 纳入 slnx，Linux／Windows 都执行同一条 dotnet test。普通 Fact 继续跑 VM、SQLite、同步门、发现、提醒、设置及错误文字。保留临时目录、回环假服务器和假凭据；SyncRunner 的 dispatcher=null 防止非 UI 测试等待消息循环。核心基线为 334 过／8 个 live 跳过，net11.0 上的差异与处理见 §2；任务 1 实测核心 334 过／8 跳、App.Tests 41 过（38 个旧用例加 3 个烟测），真实 CalDAV 写入只走项目原有显式启用流程。

原有 [Fact]、[Theory]、[InlineData]、Xunit.Assert 及现存异步签名均可原样运行；测试名称、特性和断言均未改，现有用例没有 ITestOutputHelper。**xUnit1051（任务 2 更正）**：不再用项目级 NoWarn 关闭该规则，构建保持 0 警告。分析器报告的 21 处（MonthNavigationTests 5、QuickAddLocalTests 5、SyncRunnerFullResyncTests 2、SyncStatusPersistenceTests 9）直接传入 `TestContext.Current.CancellationToken`；专测取消／并发行为的用例语义不变，它们仍用自己的 CTS。新增的 HeadlessShellTests.cs 声明 `[assembly: AvaloniaTestApplication(typeof(TestApp))]` 和 `[assembly: CollectionBehavior(DisableTestParallelization = true)]`。TestApp 的 public static BuildAvaloniaApp() 配置测试 Application、加载生产资源、以 Skia 真实渲染的 UseHeadless（见 §3）。12.2.0 的 `AvaloniaTestApplicationAttribute` 位于 `Avalonia.Headless` 命名空间；无头会话不设置 `Application.ApplicationLifetime`，每条 AvaloniaFact 各建一个 Application（PerTest）。资源断言要从一个已显示窗口内带 DynamicResource 的控件上读取：`TryFindResource(key, null)` 与 `Application.TryGetResource(key, null)` 取的是 Default 变体，不随 RequestedThemeVariant 变化，调色板键必须带上 ActualThemeVariant 查。布局在 ComputeBottomLimits 改过行最小高度后要到下一次调度才生效，无头平台在派发输入时才跑这一趟，所以测试在读取坐标前先运行队列中的布局；真实平台每月窗会撑到 MinHeight，无头平台不会，测试与快照自行把高度补足。仅窗口／资源测试用 AvaloniaFact，结束后关闭窗口、还原主题与字号。该并行策略作用于 App.Tests 程序集，核心测试照旧。任务 2 新增三组用例：CalendarWindowTests（周月两窗在填充数据下的每日分组、徽标与同步状态、只读与缺失日历、行按钮的命令与参数、右键菜单经真实右键取得命令与事件 ID、Tooltip 文本、F5／Ctrl+N／Ctrl+←／→、按钮与逐日 ＋、行单击只编辑不新增、空白双击新增、月格三态与预览标记、500 DIP 断点的 499／499.5／500／520、六月（5 周）与八月（6 周）的底部尺寸、明暗与 S／M／L 下画刷／字号／月格行限跟随、稀疏周七卡均分视口而密集周滚动）；AppControlsTests（七个按钮主题的 pointerover／pressed、禁用变淡、仅键盘焦点显示焦点环、输入类主题随主题与字号、真实打开的 Tooltip 与 ContextMenu、带键滚动条、WeekDaysPanel 的均分与无限宽、六个转换器）；SnapshotTests（仅评审用，见下）。优先验证以下迁移特有风险：|

- 六窗与实际模板都可实例化，加载填充的周／月、空日、冲突、只读和缺失日历数据，验证嵌套命令参数及 Tooltip／ContextMenu 上下文；避免只测试空模板。
- **快照（任务 2 新增）**：`tests/CalDesk.App.Tests/SnapshotTests.cs` 的两个 AvaloniaFact 在未设置 `CALDESK_SNAPSHOT_DIR` 时立即返回；设置后经 CalendarViewFixture （真实 SQLite、仓储与 SyncRunner，仅服务器为假）种入同一批代表性数据，按设计尺寸（周 330×600、月 380×640、月宽 520，月窗按底部限高补足高度）显示窗口，等布局稳定后用 `HeadlessWindowExtensions.CaptureRenderedFrame` 取帧，存为 `<window>-<theme>-<fontsize>[-wide].png`，共 18 张。12.2.0 在 UseHeadlessDrawing=false 加 UseSkia 时可以取到真实帧，本机以 Noto Sans CJK 回退 Microsoft YaHei UI。它不断言像素，不作为门禁。|
- 同一窗口依次换明暗与 S/M/L；枚举两主题／三个字号的必需键，验证已显示控件画刷、字号和月格行限跟着变。宽度 499／500 DIP、五／六周月份、右栏显隐有断言。
- CalendarDatePicker 双向、全天切换、标题输入、保存／取消、确认拒绝、Busy 不能关闭，菜单／快捷键命令可达。后台弹窗入口测试替换确认委托；忽略真实原生标题栏像素。
- 几何纯函数覆盖负坐标、断屏、不同 Scaling、面积 255／256、超大窗口、旧 JSON、半缺坐标、未打开月窗。模拟 resize＋多次刷新后只刷新一次。日期用可注入时钟跨午夜，用户正在看历史周／月时保留导航。
- 实际 Win32 后端、托盘系统菜单、DWM、IME、系统凭据和自启、Explorer 重启、硬件 DPI／性能与打包运行留给 §12。Headless 不证明这些行为。[Headless xUnit](https://docs.avaloniaui.net/docs/concepts/headless/headless-xunit)

## 9. 构建与发布

保留 Directory.Build.props 与 Directory.Version.props 的 git 派生。App.csproj 保留 AssemblyName=CalDesk，设 AvaloniaUseCompiledBindingsByDefault=true，删除 UseWPF、EnableWindowsTargeting、WPF Resource 项。普通 build／test 不设置 RuntimeIdentifier；把发布默认值放到 App.csproj，保证调用 SDK 本身也得到单文件。以下 target 已在 11.0.100 实测；沿用 Micro-Blower 的发布后清理位置，只清除符号文件，保留所有必需的原生库。

```xml
<PropertyGroup Condition="'$(RuntimeIdentifier)' == 'win-x64'">
  <SelfContained>false</SelfContained>
  <PublishSingleFile>true</PublishSingleFile>
  <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
  <PublishTrimmed>false</PublishTrimmed>
  <DebugType>none</DebugType>
  <DebugSymbols>false</DebugSymbols>
</PropertyGroup>
<Target Name="TrimPublishOutput" AfterTargets="Publish"
        Condition="'$(RuntimeIdentifier)' == 'win-x64' and '$(PublishSingleFile)' == 'true'">
  <ItemGroup>
    <PublishSymbols Include="$(PublishDir)**/*.pdb" />
  </ItemGroup>
  <Delete Files="@(PublishSymbols)" />
</Target>
```

Linux 与 Windows 均从仓库根执行 `dotnet publish src/CalDesk.App -r win-x64` 即可。交付脚本指定固定清洁目录 release/。原生库由 .NET 单文件宿主按需释放到用户可写缓存，Windows 默认为 %TEMP% 下的 .net 子目录；应用的数据库、JSON、日志继续使用 %AppData% 下 CalDesk 目录。把 EXE 单独拷到只有 x64 .NET Runtime 11 的干净机器验收。

**scripts/publish.sh（新增）** 按下列契约实现，设置可执行位。使用 Bash 数组保留参数边界，只接受零参数或 `-Version <tag>`，后者要求 HEAD 上已有对应里程碑 tag（兼容输入 v 前缀或现有纯数字形式，再用真实 tag 传 ReleaseVersion）。不带参数保留 git describe 锚点。ps1 同步校验 tag、发布退出码、唯一产物和运行时文案，移除 Windows targeting 开关。两脚本均从自身位置确定仓库根，仅清理其下 release/。核心发布段如下，props 数组在参数解析后为空或含一个 ReleaseVersion：

```bash
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"
rm -rf -- "$root/release"
mkdir -p -- "$root/release"
dotnet publish src/CalDesk.App/CalDesk.App.csproj -c Release -r win-x64 \
  --self-contained false -o "$root/release" "${props[@]}"
shopt -s nullglob dotglob
files=("$root"/release/*)
[[ ${#files[@]} == 1 && -f "$root/release/CalDesk.exe" ]]
```

**Linux 验证命令**（以下 SDK 路径适用本开发机；一般环境使用已配置的 dotnet 11 SDK）：

```bash
export DOTNET_ROOT=$HOME/.dotnet
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_HOME=/tmp/opencode/dotnet-cli-home DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0
dotnet build CalDesk.slnx -c Debug --no-incremental
dotnet test CalDesk.slnx -c Debug --no-build
dotnet publish src/CalDesk.App/CalDesk.App.csproj -r win-x64
./scripts/publish.sh
file release/CalDesk.exe
```

Windows 源码构建执行同样的 solution build／test，再 `powershell -ExecutionPolicy Bypass -File scripts\publish.ps1`，最后从 release 启动。两机相同提交的 About／FileVersion、RID、数据兼容和包形状应一致，无需要求逐字节相同。scripts/check-wpf.py 自任务 1 起失效（WPF XAML 已全部删除，脚本找不到 App.xaml 即报错），文件保留到任务 5 删除，期间不得作为门禁；最终由 AXAML 编译、编译绑定、资源矩阵烟测代替。对动态键和模板实际取值的检查不能只靠 build。

## 10. 文档与仓库入口清单

|实施时修改|内容|
|---|---|
|AGENTS.md|重写 App／App.Tests 布局、Linux／Windows 命令、net11.0、SDK 11 与支持目标与“改了 App”工作流；Linux 测试和发布为日常门禁，winbuild 做运行验收与另一端发布。SDK 路径按机器配置，不要求安装到用户目录。|
|docs/REQUIREMENTS.md|§0、§1、§3、§4、§5.6、§6 NFR-01、目录图、风险／锁定决策及 §18 实现状态换成 Avalonia 和新运行时。保留原 WPF 作为已发生的历史决定；FR-605 注明实际支持边界。|
|docs/BUILD.md|重写开发机要求、两平台构建、普通 Runtime 11 x64、单 EXE／缓存、首次运行及旧配置复用；去掉 check-wpf 与 Windows 独占编译说法。|
|docs/WINDOWS-BUILD.md；docs/AI-WINDOWS-TASK.md|改为 Win11 验收及 Windows 自身 build/test/publish 手册；用 AXAML、Win32 和原生库排错替换 WPF pack URI／targeting pack；加入从 Linux 制品运行用例。|
|docs/REMOTE-BUILD.md|保留远程构建机运维说明，注明 Windows 构建机需 SDK 11，更新命令、发布目录；Windows 不再是 Linux 出 EXE 的前提。|
|docs/ROADMAP.md；docs/SCHEDULE.md|更新 M5/MVP 验收、双轨分工、系统版本和风险；保留已完成里程碑的历史日期与原验收记录。|
|docs/VERSIONING.md；docs/RELEASING.md；scripts/release.sh|替换仅 Windows 可发布的说法与输出提示；发版测试入口改为整个 slnx，开发／真实 tag 两种脚本调用一致。保留版本派生、tag、私库及干净单提交公开镜像规则。|
|docs/archive/20260824-2238_deep-code-quality.md|历史 WPF 时代深度质量审计归档（已替代为根目录 `ARCHITECTURE.md` / `DECISIONS.md`）；`docs/ocmar` 历史工作流资料已随 2026-12 清理移除。|

## 11. 分阶段实施与委派边界

原地转换 `src/CalDesk.App`，不建候选项目，旧 WPF 项目也不升过渡 TFM。不能在 Avalonia 下编译的文件已在任务 1 删除，其原件以 `git show HEAD:src/CalDesk.App/<路径>`（基线 2acfb17）读取，供后续任务重写。五个任务依次对应设计阶段 A+B、C、D、E、F（F 去掉搬迁）；每行是一项可单独委派、验收的任务，下一行基于上一行可构建且测试全绿的结果。迁移期间不要让新旧外壳同时打开同一个实际用户数据库。

|顺序／依赖|本阶段的边界|交付门槛|
|---|---|---|
|任务 1（= A+B），独立|global.json，记录 dotnet --version（11.0.100）；三库与核心测试 csproj 升 net11.0，TimeText 授权修复。原地改写 App.csproj（net11.0、Avalonia 12.2.0、单文件 target），新建 Program.cs、App.axaml 骨架与占位窗；服务按 §3 小改；删除全部 WPF 专属文件。App.Tests 改 net11.0／xunit.v3 并加入 slnx，建立无头测试入口与 HeadlessShellTests。|dotnet build CalDesk.slnx 零警告；dotnet test CalDesk.slnx --no-build：核心 334 过／8 跳，App.Tests 全绿（任务 1 实测 41 过）；publish -r win-x64 的空发布目录只出现 CalDesk.exe。|
|任务 2（= C），依赖任务 1|落地主题字典、控件、转换器及周月两窗，删除占位窗并把烟测指向真实窗口；覆盖真实数据模板、全部导航、快捷键、宽度／字号断点和两窗切换。|dotnet build CalDesk.slnx；dotnet test tests/CalDesk.App.Tests --filter FullyQualifiedName~HeadlessShellTests；Windows 对照周月样式、键盘和日翻页。|
|任务 3（= D），依赖任务 2|实现 Win32 适配（把 Program 内的 MessageBoxW 并入 Windowing/Win32.cs）、工作区与持久化、模式、拖动／调整尺寸／刷新协调；优先拿到首次显示不抢焦点和系统投影的真机证据。|dotnet build CalDesk.slnx；dotnet test tests/CalDesk.App.Tests；Windows 完成 §12 窗口与混合 DPI 项，记录条件与结果。|
|任务 4（= E），依赖任务 3|按 §7 补齐启动接线（存储、设置、同步、提醒、日期与主题事件），接入四个业务窗、确认、托盘提醒与显式退出，贯通首次配置、离线编辑及冲突处理。|dotnet build CalDesk.slnx；dotnet test CalDesk.slnx --no-build；dotnet publish src/CalDesk.App/CalDesk.App.csproj -r win-x64；Windows 测试有／无 owner、通知与退出。|
|任务 5（= F 去掉搬迁），依赖任务 4|更新两发布脚本、版本门禁与全部文档；删除 scripts/check-wpf.py 等失效的 WPF 残留；最终验证。|Linux 执行 §9 的 build／test、直接 publish 和脚本发布；Windows 从源码执行对应命令，运行两份发布产物，完整执行 §12。git diff 基线确认三库与核心测试仅授权的差异（四个 TFM 行、TimeText 修复），没有遗留候选目录或 WPF 依赖。|

任务 1 的实测（2026-11-29，Linux，SDK 11.0.100）：solution build 0 警告 0 错误；CalDesk.Tests 334 过／8 跳，CalDesk.App.Tests 41 过／0 败——38 个旧用例先在修复前复现了 §2 的两处服务缺陷（VALARM 的 CRLF、采用日历名称时 Trim），修复后全绿；`dotnet publish … -r win-x64` 只产出 34,627,437 字节的 CalDesk.exe（PE32+ GUI x86-64），runtimeconfig 仅要求 Microsoft.NETCore.App 11.0.0。
任务 2 的实测（2026-11-29，Linux，SDK 11.0.100）：solution build 0 警告 0 错误（未设任何 NoWarn）；CalDesk.Tests 334 过／8 跳；CalDesk.App.Tests **79 过／0 败**（任务 1 的 41 例加任务 2 的 38 例）；`dotnet publish … -r win-x64` 到 `~/.cache/caldesk-publish-check` 只产出 34,766,701 字节的 CalDesk.exe；快照 18 张（周 6、月 6、月宽 6）经人工查看：周卡、全天药丸、色点与日历色、待上传／冲突徽标、月格三态、预览标记与 +2、两栏详情、明暗与 S／M／L 均正确。发布检查输出一律放 `~/.cache/caldesk-publish-check`，不写 /tmp。真机项（Windows 对照周月样式、键盘、日翻页、IME）仍待任务 3–5 的 Windows 验收。|

如果 Windows 验证需要排期，任务 1–4 的 Linux 工作可先完成，记录任务 2–4 的真机项为待验；任务 5 的发布验收以真实结果为准。

## 12. Windows 11 x64 验收单

在测试用户或旧用户数据副本上执行；全量重同步、删除与真实服务器写入使用一次性测试日历。记录 OS、显示缩放、提交版本、制品来源和失败步骤，保留脱敏日志。

**自动部分**（2026-12 起）：`python3 tools/winvm.py scenario batch3` 在 Win11 虚拟机上无人值守地跑这份清单里能机器判定的内容，每步留截图与数值证据（`batch3-report.json`），失败即停并还原虚拟机；用法与开跑前的四道闸门见 [`docs/WIN11-VM.md`](./WIN11-VM.md)。与下面条目的对应：第 1 条的含空格路径启动、关于窗口版本与冷启动／空闲资源采样；第 3 条的窗口模式、Z 序、焦点与重启后保持；第 4 条的拖拽区、锁定位置与周月各自独立的尺寸／位置；第 6、7 条里主题与字号切换的像素亮度、月视图布局度量；第 10 条的托盘、提醒、Explorer 重启与干净退出；第 11 条的开机启动 Run 键与时区切换后的「今天」。机器判定不了的（混合 DPI／副屏、IME 候选位置、真实服务器的同步失败路径、内容逐项目视等）仍按清单人工验收。

**自动部分的运行记录**：2026-12-09 03:13 起的一轮用带托盘前台修复的构建（`0.5.1-6-g26a2a57-dirty`）跑完 19 步，PASS 19 / WARN 0；更早的 5 次通过（12-08 01:42–04:22）用的是修复之前的构建。这一轮里与「前台所有权」（见 [`ARCHITECTURE.md`](../ARCHITECTURE.md)）直接相关的证据：桌面模式下 10 个操作（含托盘隐藏／恢复、桌面模式重启、对话框开关）逐个采样前台窗口，键盘始终在记事本；托盘菜单选「显示／隐藏日历」时，菜单打开期间前台是托盘的消息窗口，菜单关闭后的两次采样都回到记事本。**尚未被实机覆盖**、目前只有无头测试的两处：桌面模式日历被原生消息框（`MessageBoxW`）重新激活后的模式重应用，以及置顶日历拥有的对话框／消息框进入置顶 Z 序——工具里还没有会弹出原生消息框的步骤，列入下方剩余工作第 10 项。

- [ ] 干净机器仅装 .NET Runtime 11 x64，把 Linux 产物单独复制到含空格路径，首次／再次均能启动，SQLite、图标和中文可用；关于、文件属性与 git 版本相符。另在安装 SDK 11 的 Windows 构建机上从源码 build／test／publish，并运行该机产物。记录首次解包、后续冷启动至可见时间（目标 ≤2 秒）、空闲 CPU／内存，对比 WPF 基线。
- [ ] 使用旧 settings.json（含 NaN／独立周月尺寸）、数据库和已有凭据启动；默认浅色／S，全新与旧用户各测一次。默认日历、颜色、隐藏日历、未上传和冲突状态仍在；无需重输旧密码。
- [ ] 两个 gadget 均无标题栏、不透明，有系统阴影及圆角；分别测试普通／桌面／置顶、从置顶切回桌面以及重启。Alt+Tab／任务栏无 gadget。桌面模式首次显示、点击、托盘恢复、返回周窗均不抢正在输入的前台程序焦点；显式新增／设置能获得输入焦点。
- [ ] 拖动标题区、按钮、滚动条、四边四角；锁定后拖区不能移窗，必要的 resize 和内容操作仍可用。拖动时触发同步，松手只补一次刷新，最后尺寸可靠落盘。
- [ ] 在主屏与左侧负坐标副屏、100%／150%（或 200%）混合 DPI 间拖动；文字和边界清晰，缩放一次。分别保存周月位置，隐藏、切换、重启；拔掉副屏或更改工作区后能找回窗口，未打开的另一个窗不丢位置。
- [ ] 对照同一数据的周／月、全天与定时、跨月、今日／选中、空态、颜色与 Tooltip；检查 500 DIP 断点、稀疏／繁忙周、五／六周月份、溢出条数、详情滚动、字号 S/M/L。测试单击编辑、按日加号、空白双击、右键删除取消、键盘导航与 F5。
- [ ] 切浅／深／跟随系统，窗口和已打开的日期弹层、菜单、错误态可读；设置、关于、同步状态标题栏随主题变化。切字号后月详情高度立即重算。切换系统主题、锁屏解锁后再次核对。
- [ ] 快速新增／编辑分别从日历及双窗隐藏的托盘打开。核对居中、焦点、模态返回、中文 IME 候选位置，Enter 先上屏再保存，Esc 与 × 正常。检查跨日／全天、提醒留空／零／负数、重复系列删除提示和保留已有复杂规则。
- [ ] 设置中测试连接发现，保存后显示／默认值／颜色更新；空密码沿用凭据、只读与缺失日历提示正确。取消后不移除日历；全量重同步取消、完成、失败路径可理解且可恢复，忙时不可关闭。核对离线新增、重连上传、冲突两种明确选择与重试。
- [ ] 托盘一个图标：左单击无操作，左双击仅切换一次，右键菜单七项全可用。关闭日历窗后持续提醒，验证单次与重复事项不重复弹、系统通知开关、Explorer 重启后恢复，退出和快速启动后立即退出均无残留进程／图标。
- [ ] 开关开机启动后检查用户 Run 项带引号并实际重新登录。跨午夜、睡眠恢复、手动改时区、会话重连后“今天”更新；历史周／月保持浏览位置。制造可控启动失败，看到日志路径与非零退出；同步错误能从状态窗和日志查明。

## 13. 风险与回退

|风险／识别信号|处理|
|---|---|
|BorderOnly 在特定合成后端出现顶边、无阴影、鼠标命中偏移|先在默认 Windows 合成环境检查 WS_BORDER／WS_THICKFRAME、扩展区和 DWM 设置；按 §4 补边角命中。若需替代边框策略，验证 Full + 扩展客户区、隐藏托管标题控件、保留原生非客户区，重跑八方向、焦点及双 DPI 项。不要以透明窗换取假阴影。|
|框架重设扩展样式或显示时临时上浮|以窗口样式回调维持位掩码，Opened／返回 owner 后检查真实 HWND；桌面点击若仍激活，限定桌面 gadget 用 WM_MOUSEACTIVATE 返回 MA_NOACTIVATE（保留鼠标事件）。|
|旧位置在混合 DPI 下不唯一；切屏过程中回写错误|按每屏候选和可见面积恢复，单窗独立升级；以合成几何数据测试，在真机断屏、热插拔后验收。|
|托盘线程与退出竞争；Explorer 重启丢图标；系统压制提醒|以 disposed／ready 状态串行注册及销毁，启动完成前的退出请求排队。重建前退订旧事件。若 H.NotifyIcon 在特定机器无法稳定创建，保留同一 TrayController 接口，换单一原生 Shell_NotifyIconW 图标、原生弹出菜单、NIF_INFO 和双击回调，沿用整套验收。|
|单文件旁有原生 PDB，或 DLL 释放被阻止|AfterTargets="Publish" 清理符号、脚本精确断言目录内容；干净用户验证首次启动和临时目录可写，检查日志／宿主报错。|
|12.2.0 的窗口行为在真实硬件上阻断交付|先用 §4 最小窗口复现，记录 OS、合成设置、DPI 和受影响模式，与 WPF 对照。需撤退时整组恢复 **net10.0 + Avalonia 11.3.23 + xUnit v2**（SDK 10.0.404、Headless.XUnit 11.3.23、xunit 2.9.3 与原兼容 runner），恢复对应装饰／圆角实现、核心测试 TFM、Runtime 10 发布前置，再跑两套测试及 §12。保留与另一应用的版本偏差记录。|
|.NET 11 时间解析或测试适配器 ABI 改变|以 §2 的原断言和显示窗口的 AvaloniaFact 分别验收。核心输入契约已由 TimeText 修复守住（任务 1 实测 TimeTextTests 26 过）；App.Tests 锁定 xunit.v3 3.2.2，后续只有适配器与新版实跑成功才共同升级。|
|CJK 字形、IME、日期输入、控件模板或默认焦点变化|保留系统字体、标准输入控件与 CalendarDatePicker；在简体中文 IME、非中文系统 UI、150% DPI 验证组合输入；用含数据的窗口验收补足 headless 的限制。|

## 14. 实施审阅要点

- [ ] diff 覆盖 §3 全部文件；自任务 1 起只有原地转换的 `src/CalDesk.App` 一个 App 项目，没有候选目录或过渡 TFM；三库、凭据 target、数据库和版本派生保持兼容。
- [ ] 仓根 SDK 为 11.0.100／latestFeature；所有最终项目的有效 TFM 均为 net11.0（核心测试 csproj 直接声明），核心测试目录保留 v2；核对 §2 的精确包版本（含 App.Tests 的 xunit.v3 3.2.2）、编译绑定和平台注解／守卫正确；无全局屏蔽 CA1416、无 WindowsDesktop 依赖、无测试访问真实用户配置。
- [ ] 核心套件 334 过／8 跳且 24:00 原断言通过；已有 38 个 App 用例在 Linux 实际执行；三项已知失败（TimeText 的 24:00、VALARM 的 CRLF、采用日历名称时 Trim）已修复，现有断言保留。新增烟测检验真实资源、模板、命令、几何升级及竞态。
- [ ] 周月独立几何、DIP／像素界面、最后一次提交、退出标志、钩子／托盘事件退订及 dispatcher 线程可追踪。释放后没有回调操作窗口。
- [ ] 所有确认均有明确 owner 和取消路径；无 owner 的托盘入口可用；异步启动、设置初始化与刷新错误可见，隐藏时仍可退出。
- [ ] 普通 RID 发布和两套脚本实际只输出 CalDesk.exe，runtimeconfig 仅依赖 Microsoft.NETCore.App 11.0.0，干净机器装普通 .NET Runtime 11.0.x x64 运行 Linux 产物，Windows 本机构建亦通过。文档标清哪些结论来自真机，附 §12 执行结果再交付。

## 实施现状与待办（2026-12-09）

| 阶段（§11） | 状态 | 内容 |
|---|---|---|
| 1 基础（设计 A+B） | ✅ 完成，Linux 验证 | SDK 11.0.100 / `global.json`、net11.0、Avalonia 12.2.0 项目转换、服务层适配、xUnit v3 测试入 slnx、两处旧测试暴露的缺陷修复 |
| 2 视图（设计 C） | ✅ 完成，Linux 验证 | 主题与字号资源、23 个控件主题、转换器、`WeekDaysPanel`、周/月窗口、最小启动流程、无头快照 |
| 3 窗口（设计 D） | ✅ 完成，Linux 验证 | `Win32.cs`、`DwmAppearance.cs`、`GadgetWindow`（样式回调、WndProc 钩子、Z 序、圆角）、平台接缝 `IGadgetWindowPlatform`、纯几何 `WindowBoundsGuard`/`ScreenInfo`、`ResizeSession`、`CalendarWindowCoordinator`（像素 + 旧 DIP 持久化、三种模式、拖动期间合并刷新）；24 个新测试（几何 14、协调器 10） |
| 4 对话框与托盘（设计 E） | ✅ 完成，Linux 验证 | `QuickAddWindow`/`SettingsWindow`/`SyncStatusWindow`/`AboutWindow`（AXAML 重写）、`App.Dialogs.cs`（owner 规则、无 owner 的托盘入口、`MessageBoxW` 确认）、`DialogChrome`（原生标题栏随主题）、`TrayController`（H.NotifyIcon 2.4.1：菜单、左键双击、提醒气泡、Explorer 重启重建）、完整启动与退出（提醒、日变、同步启动、关窗隐藏）；7 个对话框与关窗测试，6 张对话框快照 |
| 5 收尾（设计 F） | ✅ 完成，Linux 验证 | `scripts/publish.sh`（新增）与 `publish.ps1` 等价（清空 `release/`、单文件、断言唯一产物、`-Version` 要求 tag 在 HEAD）；`release.sh` 门禁改为整个 slnx；删除 `scripts/check-wpf.py`；重写 `AGENTS.md`、`BUILD.md`、`WINDOWS-BUILD.md`、`AI-WINDOWS-TASK.md`，更新 `REQUIREMENTS.md` §3/§6/§17/§18、`REMOTE-BUILD.md`、`VERSIONING.md`、`RELEASING.md`、`ROADMAP.md`、`SCHEDULE.md`。Windows 验收见 §12，尚未执行 |
| 6 界面修复（v0.3.0 真机反馈） | ✅ 完成，Linux 验证 | 去掉周／月／快速新增／设置／关于窗客户区的自绘描边与圆角，只留 DWM 边框；周／月窗按 DWM 可见边框（`DWMWA_EXTENDED_FRAME_BOUNDS`）的客户区内缩抵消留白（`WindowFrameInsets`），12.2 的 `BorderOnly`+扩展客户区会把缩放边框留在客户区外（左右下厚、顶部薄）。所有对话框显示前按 owner 所在屏（平台 `ScreenFromWindow`）限高限宽、`Opened` 后把含标题栏的完整外框拉回工作区并收窄过宽外框（`DialogBounds`）；快速新增改为标题／正文滚动／错误／按钮四段。周／月窗顶部新增贯穿整宽的拖动标题条，锁定时给 ToolTip（`WindowDrag`）。周／月窗通过 `ICalendarWindow.DragAreas` 提供布局后的真实可拖矩形（`WindowDrag.ScreenRects`：标题条与灰带按窗口实际缩放换算成屏幕像素，Windows 上从 `Win32.ClientOrigin` 起算，无 HWND 时从 `Window.Position` 起算；**先扣除其中可见的按钮**——`WindowDrag.FreeSpace` 做矩形减法，与 `LandedOnAButton` 同一规则（`IsVisible`，禁用的 周／月 段同样扣除），点按钮从不拖动，所以按钮上的露出不算可抓取）。`WindowBoundsGuard.Clamp` 以此判断：高于所在屏工作区的窗口，若在任一工作区上可拖矩形露出的部分拼起来都盖不满一个 16×16 方块（`DragAreaOnScreen`：单片 ≥16×16 直接算可抓；否则把各片与该工作区求交，枚举候选方块——左上角为（某片左边缘，某片下边缘 − 16）：被盖住的方块向左滑到片左边缘受阻、向下滑到片下边缘受阻，停下的就是这样的候选——与各片交叠面积之和等于 256 即可抓——切片互不重叠，面积可直接相加；例如只露出灰带外侧的侧边留白，或灰带只露出不到 16 列，或标题条未露出而露出的 16 列整块落在「今天」按钮上），先把顶边对齐到该工作区顶部并按平移后的矩形复查，仍不可拖时再横向拉回；可拖的不动（上下堆叠、左右错位副屏；150% 下标题条出屏、灰带左侧露出 16 列时，15 px 留白与按钮旁 1 px 拼成方块，窗口原位保留；顶边下来后标题条 15 px 与灰带首行拼成方块的，保持顶边对齐、不再横向拉回）。没有布局信息的调用方仍用顶部 48 DIP 整宽的近似带。窗口以**完整外框**判屏、比高与夹紧（`WindowBoundsGuard.FrameRect`：`Window.Position` + `FrameSize`，平台未报告外框尺寸时用 `ClientSize`；客户区高等于工作区高时加上原生边框仍算高窗，横向拉回按整宽算），尺寸一律从平台实时读取（`WindowMetrics.Snapshot`：`Window.PlatformImpl` 的 `FrameSize`／`ClientSize`／`RenderScaling` 同一次读数；Avalonia 12.2 的 `WindowBase.HandleResized` 只随平台的 resize 通知更新外框与客户区副本，跨 DPI 移动中缩放已变而二者仍是旧 DIP，窗口自己的副本不可依赖；包的引用程序集把这三个属性标成 internal，故经反射按 `PlatformImpl` 的类型解析一次，读不到时回退窗口属性）。需缩小时保留夹紧算出的目标外框像素尺寸，位置写入之后再读一次（跨 DPI 拉回时 Win32 在 `SetWindowPos` 内同步触发 `WM_DPICHANGED`；移动前的外框减移动后的客户区会算错边框，使完整外框仍超出目标工作区），经 `FrameExtra`／`ClientSizeFor` 换回客户区 DIP 再赋 `Width`／`Height`，不低于 `MinWidth`／`MinHeight`。首轮改动过窗口才安排一次复查（Loaded 优先级）：离屏恢复（`WindowBoundsGuard.RecoveryArea`）携带首轮选中的工作区，复查按实测外框对该工作区 `PlaceInside` 并在超出时缩小（此时露出部分已多于一个把手，普通 `Clamp` 会放过超出工作区的尺寸；该工作区已不在当前任何屏幕上时——两轮之间拔掉或重配了显示器——改按实测外框所在屏的当前工作区落位，不按已消失的旧工作区移动或缩小），首轮只对齐顶边的高窗仍走普通 `Clamp`、不改尺寸；复查结束后不再连环。`DialogBounds` 的外框与边框增量同样取自一次 `Snapshot`。缩放回退统一为 `WindowBoundsGuard.ScalingOf`（非有限或非正 → 1），拖区、外框、`ApplyGeometry`、`RecordPosition`、旧 DIP 坐标恢复（`RestoreLegacyOrigin` 的候选与最终换算）、近似带、`WindowFrameInsets`、`DialogBounds` 都走它。夹紧在布局稳定后执行：`ApplyEvenPadding` 改完留白与标题条后调用公开的 `Layoutable.UpdateLayout()`（月窗先算行高下限再改留白，一次布局），协调器在 `Opened`／`ScalingChanged` 里只投递 `ClampLater`（Loaded 优先级），窗口自己的处理器先订阅、先投递，同优先级 FIFO，夹紧读到的始终是新布局。状态栏空闲文字改柔和色。新增 73 个测试，并修复月预览、月选中态两个既有测试的日期依赖（fixture 固定一次时钟快照；进行中的事项按 Id 取，日期格点击按点击前的选中态选目标）；周视图指针用例不再点「今天」（导航断言拆为独立用例），固定点击已播种的周一与「晨会」，不依赖实时日期；「今天」按钮用例只检查本次点击产生的模型与控件，不做第二次导航兜底：点击前后各采集一次完整日期，周起点／选中日必须属于二者之一；周用例两次日期相同、月用例两次采样都落在已加载网格的实际格内时（含次月溢出日；同周／同月内跨午夜亦然）要求已加载的模型把该日标为今天、且恰有对应卡片（周卡／月格）带 today 类，只有实际跨周／跨月才允许本次加载的旧周／旧月没有今日标记（`TodayDay` 为 null 不再是通过对条件）；今日边框用例同样只依赖一次加载，每张卡片按已加载模型的今日标记核对（只读当前已加载周里的今日标记，不导航）：两次采样都在已加载周内时必须有且仅有该日的一张今日卡，只有实际跨周才允许旧周无今日标记。真机确认见下方第 7 项 |
| 7 关窗修复（v0.4.1 真机反馈） | ✅ 完成，Linux 验证 | 快速新增保存／删除成功后窗口不关、再点保存创建副本：`FinishMutationAsync` 在忙态内发 `RequestClose`，被 `QuickAddWindow` 的 `Closing` 忙态守卫否决，`finally` 复位后无人再请求。改为 `SaveAsync`／`DeleteAsync` 失败即 `return`、`finally` 复位忙态、随后在同一回调里请求关闭（设置窗本就是此顺序）。同步状态窗与关于窗的「关闭」只声明了 `IsCancel`（关于窗另有 `IsDefault`），而 Avalonia 12 的 `IsCancel`／`IsDefault` 只在根元素上监听 Escape／Enter 并触发 `OnClick`，点击与按键都不会关窗：两窗补 `Click="OnClose"`。新增 8 个测试（VM 层在回调里当场记录 `IsBusy`：成功保存／确认删除各请求一次且非忙态，被拒绝的保存／删除不请求；窗口层按 App 的接线 `RequestClose → Close` 走忙态守卫，鼠标点「删除」拒绝留窗、确认后关窗且只排队一个 DELETE；同步状态窗点关闭、关于窗点击／Enter／Escape 三种输入各自关窗），旧代码上 7 个复现用例全部失败。分析与设计报告见 `docs/analysis/`。真机确认见下方第 8 项 |
| 8 时间输入（PR2a+PR2b） | ✅ 完成，Linux 验证 | `Core/TimeInputState`（不可变五字符掩码状态机：分段键入、退格/Delete、Tab/Shift+Tab、↑↓ 步进、失焦/Enter 补零）+ `Controls/TimeBox`（派生 TextBox：只收 0–9/全角０–９、IME 组合期间不接收、粘贴走 `TimeText.TryParse`、鼠标点段、滚轮仅焦点态、`Completed` 输满跳焦、`:empty`/`:incomplete` 伪类）+ `CardTimeBox` 主题；快速新增 `StartTime/EndTime` 改 `TimeOnly?`（下一半点预填、默认时长、D4 开始清空联动、D14 End<Start 顺延次日／End==Start 拒绝、空值保存预检），开始输满自动跳结束。新增 25 个 App 测试（TimeBox 16、QuickAdd 时间联动 9）与 1 个主题用例，重出 2 张并新增 2 张对话框快照；真机确认见剩余工作第 9 项 |
| 9 实机端到端验收（Batch 3） | 🟡 工具已定稿、全量重跑待虚拟机空闲（2026-12-09 的 19 步全绿用的是当时的工具版本；审阅指出的阻断修复完成后，2026-12-15 用最终版重跑时第 4 步被共用桌面上的另一项目打断，用户决定跳过实机验收先行发版，重跑与 winbuild 托盘验收留在 [`docs/TODO.md`](./TODO.md)） | `tools/winvm.py`（一次性虚拟机上的启动、截图、UIA、输入与证据落盘）与 `tools/winvm_batch3.py`（§12 的 19 步无人值守验收：隔离环境预检、含空格路径启动与关于窗口、CalDAV 账户配置、三种窗口模式的 Z 序与不抢焦点、拖拽区、锁定位置、尺寸／位置持久化、主题、字号、托盘单击／双击、右键菜单七项、隐藏窗口下的提醒、Explorer 重启后的托盘恢复、干净退出、开机启动 Run 键、时区切换与「今天」、5 次冷启动、5 分钟空闲资源、崩溃与 WER 计数）。同批修复了应用层的「前台所有权」：托盘右键菜单关闭后把前台交还给菜单打开前的窗口（此前被隐藏的日历窗口会滞留前台），桌面模式日历被原生消息框重新激活后重应用窗口模式，置顶日历拥有的对话框与消息框同样置顶；不变量记在 [`ARCHITECTURE.md`](../ARCHITECTURE.md)。统一门禁 `scripts/check.sh` 加入工具静态检查（`scripts/py_check.py`）与工具回归测试（输入取自虚拟机真实回报的数据，`tools/tests/mutate_winvm_batch3.py` 用手工变异证明这些测试在代码出错时会失败）。用法见 [`docs/WIN11-VM.md`](./WIN11-VM.md) |

当前可验证状态：`./scripts/check.sh` 全绿（依赖方向、敏感文件、工具静态检查与工具回归测试、`dotnet build -warnaserror`、格式检查、全部离线测试）：`dotnet build CalDesk.slnx` 0 警告 0 错误；核心库 439 通过 / 8 跳过；`CalDesk.App.Tests` 285/285（v0.5.0 时为 219/219，v0.5.1 增补窗口恢复测试后为 259/259，Batch 3 增补前台所有权的测试后为 283/283，审阅修复补上「托盘菜单串行」与「提醒已发送」日志的回归用例后为 285/285；此前已在 `TZ=UTC`、`TZ=Pacific/Kiritimati`、`TZ=Etc/GMT-14`、`TZ=America/Phoenix`、`TZ=Pacific/Pago_Pago`、`TZ=Asia/Shanghai` 下各跑一遍，结果相同；其中 5 个是快照用例，仅在设置 `CALDESK_SNAPSHOT_DIR` 时渲染，共 26 张 PNG：周/月 18 张、对话框 8 张）；实机工具的离线回归测试 215 个（分 `test_winvm_batch3.py`、`test_winvm_preflight.py`、`test_winvm_run_batch3.py`、`test_winvm_synclog.py` 四个文件），配套的手工变异 188 个全部被杀；`./scripts/publish.sh` 产出单个 `release/CalDesk.exe`（约 34 MB，framework-dependent，目标机需装 x64 .NET Runtime 11）。Win11 虚拟机上的 19 步实机验收最近一次全绿是 2026-12-09 03:13（见 §12），用的是当时的工具版本（`26a2a57`）；Sol 收尾评审第 1 轮之后的修复版还没有全量跑通：2026-12-15 用最终版工具重跑时，前三步通过，第 4 步因共用虚拟机的桌面被另一项目占用（`surgery_screen.exe` 抢走前台）中止；用户决定跳过实机验收先行发版，重跑待虚拟机空闲（见 [`docs/TODO.md`](./TODO.md)）。五个阶段的代码、脚本与文档齐全，v0.3.0 已打 tag 推送；第 6 行的修复随 v0.4.0 发布，第 7、8 行随 v0.5.0（2026-12-01）发布，窗口恢复补充随 v0.5.1 发布，第 9 行尚未发版。

**剩余工作（全部需要 Windows 11 真机）**：

1. 按 §12 逐项验收窗口行为：三种模式的 Z 序与焦点、桌面模式下点击不抢焦点、重启后保持，已由 `tools/winvm.py scenario batch3` 在虚拟机上自动验证（§12 自动部分）；仍需人工的：DWM 阴影与圆角、混合 DPI 与副屏、拖动与缩放的手感、从桌面模式切回正常。
2. 托盘与提醒：单击无操作、双击只切换一次、右键菜单七项、隐藏窗口下的提醒只弹一次、Explorer 重启后的恢复、退出后无残留进程／图标，已由 batch3 自动验证；系统「通知」开关关闭时的表现仍需人工验证。首次运行请留意 `TrayController` 的日志（`%AppData%\CalDesk\caldesk.log`）。
3. 输入法与文字：快速新增里中文 IME 的候选位置、Enter 先上屏再保存；微软雅黑下的实际排版（无头快照用的是 Noto CJK 回退字体）。
4. 单文件首次解包启动、冷启动时间（目标 ≤ 2 秒）、空闲 CPU/内存，与 WPF 基线对比。
5. Windows 自身的 `build / test / publish`（`scripts\publish.ps1`，含 `-Version` 校验）。
6. winbuild 需先装 .NET SDK 11；运行机装 x64 .NET Runtime 11。
7. v0.4.0 界面修复的真机确认：周／月／快速新增窗只剩一圈 DWM 边框、四边留白一致（100%／125%／150%，明暗主题）；从顶部标题条与灰带都能拖动，按钮、滚动区、右下抓手不受影响，锁定位置后拖区出现提示；矮屏（或 L 字号多日历）下打开设置／快速新增时标题栏在屏内可拖、保存／关闭按钮可达、正文可滚；混合 DPI 双屏跨屏拖动对话框不跳动；月窗高于屏幕且顶边被拖出屏幕后，重新显示时顶边回到工作区顶部；可拖空白拼起来能盖满一个 16×16 方块时保持原位（如 150% 下灰带左侧 15 px 留白与按钮旁 1 px），标题条未露出而露出的部分整块落在「今天」等按钮上时无可抓取、顶边先回到工作区顶部，顶边下来后标题条与灰带首行拼成方块的保持顶边对齐，只露出灰带外侧的侧边留白（如屏幕右缘 10 px）时整体横向拉回工作区；首次显示与跨屏 DPI 变化后窗口不被误移（留白按原生边框更新后再夹紧；无头平台内缩为零，这一顺序只有真机能验证）；客户区高等于工作区高时仍按高窗处理；窗口从已拔掉的显示器被拉回另一 DPI 的显示器且需缩小时，完整外框落在目标工作区内、不低于最小尺寸（`SetWindowPos` 内同步触发 `WM_DPICHANGED` 的时序无头平台只能模拟：缩放在位置变化内改变、平台的客户区随之改写而窗口自己的副本到下一次布局才更新；`PlatformImpl` 实时读数经反射解析、以及复查按实测外框 `PlaceInside` 的结果，都只有真机能验证）。
8. v0.4.1 关窗修复的真机确认：新增事项保存后窗口立即关闭、周／月视图刷新出该事项，快速连点「保存」不会产生第二份；编辑已有事项保存后关闭；点「删除」确认后关闭、取消则留窗且事项未动；写入失败时窗口保留并显示错误；忙态期间 × 与 Esc 仍不能打断写入。同步状态窗底部「关闭」、Esc、标题栏 × 均可关闭；关于窗「关闭」、Enter、Esc 均可关闭。
9. 时间输入（TimeBox）真机确认：Tab／Shift+Tab 在开始时间框内先走「小时→分钟→跳结束日期」，在结束框对称返回；Enter 在时间框内只补零、不吞事件，能经窗口默认按钮保存；微软拼音／搜狗／日文 IME 在时间框聚焦时不进入组合、不弹候选窗，键入全角０–９只落入时间框且不残留预编辑串；100%／125%／150% 与混合 DPI 下光标、选中高亮、点击分段定位不偏移，`--:--` 与 `23:59` 均完整可见且不横向滚动（64 px 固定宽度、已隐藏 Fluent 清除按钮）；从托盘／快捷键打开快速新增时开始时间预填下一个半点、结束时间按默认时长；全天勾选／取消往返后时间值保留，取消全天且结束为空时按默认时长补回；鼠标点击分钟段再键入、滚轮微调（仅焦点态）与 Ctrl+V 粘贴符合预期。
10. 「前台所有权」修复中尚未被实机覆盖的部分（batch3 已自动验证：桌面模式下托盘菜单选「显示／隐藏日历」后前台回到记事本并保持；桌面模式下 10 个操作不抢键盘）：在记事本里打字时右键托盘菜单按 Esc 或点菜单外部关闭，前台应回到记事本；托盘菜单选「立即同步」后同理；桌面模式下右键删除事项，原生确认框选「是」或「否」之后键盘仍在记事本、日历仍在桌面底层（置底 Z 序）；置顶模式下同一个确认框、以及打开的快速新增／设置窗口，都显示在置顶日历上方而不是被它盖住。

接手须知：Linux 日常门禁见 `AGENTS.md`；涉及窗口样式的改动优先看 `src/CalDesk.App/Windowing/`（`GadgetWindow`、`Win32`、`DwmAppearance`、`CalendarWindowCoordinator`），风险与对策见 §13。两处已知偏差：`PlaceInside` 会把比屏幕还大的窗口缩到工作区（WPF 原实现不会）；托盘创建失败时关闭窗口即退出（设计 §7 第 3 条）。

## 附录　核心库包版本备忘

2026-11-29 核对 NuGet 稳定版索引。Core 无直接包引用。下列升级及核心测试迁往 xunit.v3 均可单独立项；此迁移只调整三库 TFM。

|项目／直接依赖|现有锁定|可另行评估的稳定版|
|---|---|---|
|CalDav／Ical.Net|5.2.3|[5.2.4](https://www.nuget.org/packages/Ical.Net/5.2.4)|
|Storage／Microsoft.Data.Sqlite|10.0.10|[11.0.0](https://www.nuget.org/packages/Microsoft.Data.Sqlite/11.0.0)|
|Storage／SQLitePCLRaw.bundle_e_sqlite3|2.1.14（显式安全修订固定）|[3.0.5](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/3.0.5)，须与托管 provider、原生库打包及旧数据库一起复验。|
