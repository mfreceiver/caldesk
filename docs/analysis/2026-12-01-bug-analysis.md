# CalDesk v0.4.1 真机反馈分析与完善报告

|问题|根因|严重度|最小修复建议|验证方式|
|---|---|---|---|---|
|新增成功，窗口留在原处，再点保存产生副本|本地写入后在忙态同步调用 Close，窗口否决关闭；再次保存生成新 UID|高，副本可上传|成功路径先退出忙态，再同步请求关闭|快速连点后窗口 Closed 一次，本地一条事项、一个待上传操作|
|删除成功，编辑窗仍在|删除与保存共用同一个关窗时序|中，已删除事项仍可操作|与保存一起修，保留确认和忙态守卫|分别确认与取消，核对窗口和删除状态|
|同步状态窗的关闭按钮无效|按钮只声明 Escape 快捷键，没有关闭动作；关于窗也如此|中，标题栏 × 可用|两个窗口各接一个 Click 处理器调用 Close|分别用鼠标和键盘关闭新开的窗口|
|单文件约 34.9 MB|Win32 图形、文字、本地数据库等依赖随应用打包，四个原生 DLL 占约六成|信息项|保持当前运行约定；若关心下载量，可分发 ZIP|核对字节数、解压所得 EXE、首次启动与功能|

核对版本为 `v0.4.1-1-ga4bd021`，相对 tag 只变更了发版文档。Linux / SDK 11.0.100 的 Debug 构建为 0 警告、0 错误，离线测试核心 334 项通过、8 项集成测试跳过，App 186 项通过。以下关窗判断来自源码和现有测试审查；Windows 原生交互留待修复后验收。

## 1. 新增与编辑保存

1. 保存按钮绑定命令（`src/CalDesk.App/Views/QuickAddWindow.axaml:150`）。验证通过后，新增构造新对象及 UID，编辑沿用原 Id、Uid（`src/CalDesk.App/ViewModels/QuickAddViewModel.cs:402`，默认 GUID 见 `src/CalDesk.Core/Models/CalendarEvent.cs:8`）。
2. VM 设置 IsBusy，序列化后等待 CreateAsync 或 UpdateAsync；本地创建及入队在事件服务完成（`src/CalDesk.App/ViewModels/QuickAddViewModel.cs:431`，`src/CalDesk.Core/Services/EventService.cs:23`）。随后 FinishMutationAsync 等待待同步状态刷新、发起后台同步、同步触发 RequestClose（同一 VM 第 489 行）。用户无需等服务器上传。
3. 订阅者直接调用 win.Close（`src/CalDesk.App/App.Dialogs.cs:60`）；Closing 此时读到 IsBusy=true，设置 e.Cancel（`src/CalDesk.App/Views/QuickAddWindow.axaml.cs:34`）。回到 VM 后 finally 才复位（第 448 行），没有第二次关闭请求。对话结束后的日历刷新也仍在等待（`src/CalDesk.App/App.Dialogs.cs:61`）。
4. IsBusy 的变化重新通知命令（VM 第 87–93 行）。命令结束后仍是新增表单，第二次完整点击再次创建不同 UID；编辑保存也会留窗，但再次点击走原 Id 的 UpdateAsync。不能通过按标题或时间去重修复，用户可以合法创建两场同名会议。

**建议改动**：在 FinishMutationAsync 删除 RequestClose，保留原同步顺序。SaveAsync 和 DeleteAsync 的 catch 记录并显示错误后直接 return，finally 一律复位 IsBusy，紧接 try/catch/finally 的下一句调用 RequestClose。这样正常完成才关窗，错误仍可修正；复位与关闭之间不插入 await 或调度，在同一 UI 回合完成。忙时按钮与命令入口的检查仍生效，后续鼠标输入到达时窗口已关闭。无需引入区分用户关闭与程序关闭的第二套状态。若未来增加可能抛异常的提交后工作，应将其错误呈现为同步状态，避免提示重试已提交的写入；当前刷新已有内部异常处理（`src/CalDesk.App/Services/SyncRunner.cs:165`）。

## 2. 编辑删除与影响面

删除按钮见 `src/CalDesk.App/Views/QuickAddWindow.axaml:146`。VM 第 464 行先检查可删除性并同步确认，第 467 行才进入忙态。确认后等待 DeleteAsync，再走同一 FinishMutationAsync；窗口否决关闭，直到第 480 行才清除忙态。未上传且未尝试推送的新事项可以硬删除并撤销队列，否则标记删除并新增或重置 Delete 操作（`src/CalDesk.Core/Services/EventService.cs:88`）。不能用“是否有两条 Delete 队列记录”判断窗口是否正常。

保留现有确认边界。原生 Yes/No 使用编辑窗 HWND，默认 No，只有明确 Yes 才继续（`src/CalDesk.App/App.Dialogs.cs:53`、第 69 行）；确认期间由原生模态限制 owner 输入，取消不进入忙态，确认后直到本地操作完成仍拦 ×。重复系列提示见 `src/CalDesk.App/ViewModels/QuickAddViewModel.cs:485`。周窗右键删除走自己的命令与确认，没有编辑窗需要关闭（`src/CalDesk.App/ViewModels/WeekViewModel.cs:136`）。

设置窗也有 Closing 忙态守卫（`src/CalDesk.App/Views/SettingsWindow.axaml.cs:18`）和 win.Close 订阅（`src/CalDesk.App/App.Dialogs.cs:169`），但保存成功先在 `src/CalDesk.App/ViewModels/SettingsViewModel.cs:275` 清除 IsBusy，下一行才通知，时序正确。快速新增取消命令本身也在非忙态才发通知（同 VM 第 455 行）。

## 3. 同步状态与关于窗口

同步状态窗实例从 `src/CalDesk.App/App.Dialogs.cs:142` 打开。底部按钮（`src/CalDesk.App/Views/SyncStatusWindow.axaml:12`）只有 IsCancel 和主题；后台只初始化组件。Avalonia Button 挂接到可视树时订阅根元素键盘事件，Escape 触发 OnClick；鼠标同样进入 OnClick，那里只触发 Click 和可执行命令等按钮行为，没有默认 Window.Close（本地源码 `.build/avalonia-src/Button.cs:219`、第 352、671、713 行）。标题栏 × 直接走窗口关闭路径。关于窗按钮同时声明 IsDefault 和 IsCancel，同样缺少动作，鼠标、默认 Enter 和 Escape 都不能靠它关窗（`src/CalDesk.App/Views/AboutWindow.axaml:35`）。

建议照设置窗的 `Click="OnClose"` 和单行 `Close()` 处理器实现（`src/CalDesk.App/Views/SettingsWindow.axaml:68`、`src/CalDesk.App/Views/SettingsWindow.axaml.cs:31`），保留快捷键。关闭属于窗口，不必向共享 SyncRunner 添加命令。快速新增的标题 × 有 Click、底部取消有 CancelCommand（`src/CalDesk.App/Views/QuickAddWindow.axaml:41`、第 152 行）；删除、移除日历、全量重同步与信息框走原生 MessageBox（`src/CalDesk.App/App.Dialogs.cs:69`、第 78、167 行），不受这个按钮问题影响。

## 测试缺口与回归方案

|现有覆盖为何通过|应添加的可执行断言|
|---|---|
|`tests/CalDesk.App.Tests/QuickAddLocalTests.cs:41` 测成功保存与本地数据；`QuickAddRecurrenceTests.cs:45` 测更新后的规则。核心事件服务测试只覆盖事务与队列，不实例化窗口。|在成功新增、更新、确认删除三种 VM 用例中订阅 RequestClose，回调当场记录 IsBusy 和次数；命令完成后断言记录恰为一次 false。只在命令结束后读取 IsBusy 会漏报。|
|`tests/CalDesk.App.Tests/DialogTests.cs:85` 触发的是无效时间；第 103 行只验证编辑表单和删除按钮可见。周窗删除测试走另一套命令（`tests/CalDesk.App.Tests/CalendarWindowTests.cs:179`）。|AvaloniaFact 复用 CalendarViewFixture，连接真实 VM 的 RequestClose 到 win.Close，Show 后使用现有鼠标 Click 辅助方法。在清理前断言 Closed 次数、窗口不可见、owner 模态任务已结束。用离线或暂停同步的 fixture 查新增一行一操作、更新保留 UID、已同步事项被标记删除且只有一个 Delete；确认回调返回 false 则数据库与窗口保持原状。|
|现有测试在 finally 主动 Close，跳过业务链；成功写入后的快速第二次输入也未检查。|用可控写入任务暂停保存，断言此时 Save/Delete 不可执行、Cancel 和直接 win.Close 均不能关窗；送第二次点击、释放任务并等待命令结束，断言一次写入一次 Closed。验证输入错误和存储异常都不发关闭请求；异常后忙态复位。|
|`tests/CalDesk.App.Tests/DialogTests.cs:200`、第 219 行验证状态文字与版本，`tests/CalDesk.App.Tests/SnapshotTests.cs:84` 只渲染图像。|同步状态、关于各自打开真实窗口，分别点击底部关闭、发送 Escape；关于再测 Enter。每种输入用新窗口并在清理前断言 Closed。可补充针对这两个 AXAML 的结构断言：关闭按钮须有 Click 或 Command。行为测试能发现处理器存在却未关闭的问题。|

## 4. 体积实测与瘦身取舍

目标为 Release / win-x64 / framework-dependent。项目默认把原生库也嵌入单文件，关闭裁剪和符号（`src/CalDesk.App/CalDesk.App.csproj:47`），脚本按此发布（`scripts/publish.sh:51`）。用户看到的 EXE 为 **34,889,545 B = 34.89 MB = 33.27 MiB**。其中没有整套 .NET 运行时。

实验使用以下公共参数，在仓库内设置 TMPDIR，并将所有中间产物隔离至 .build。现有 release/ 仅用于测量。

```bash
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
mkdir -p .build/temp
export TMPDIR="$PWD/.build/temp"
args=(src/CalDesk.App/CalDesk.App.csproj -c Release -r win-x64 --self-contained false
      --artifacts-path "$PWD/.build/artifacts" -p:DebugType=none -p:DebugSymbols=false)
dotnet publish "${args[@]}" -p:PublishSingleFile=false -o .build/size-report
dotnet publish "${args[@]}" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o .build/size-report-compressed
```

多文件发布成功。压缩单文件实验失败，SDK 在 Microsoft.NET.Publish.targets:247 报 **NETSDK1176**，要求 self-contained；该组合没有可比较的压缩 EXE，也不能将 self-contained 包体视作同口径。下表测的是磁盘逻辑字节数，按文件排序；占比以多文件发布中排除 PDB 的总字节数为分母，用于估算 bundle 构成，单文件宿主、清单与对齐会引入差异。

非符号文件合计 **34,807,510 B**；其中四个原生 DLL 为 **20,847,656 B（59.9%）**。多文件目录含两个上游原生调试符号，连符号总计 139,759,318 B；这两个 PDB 不计入发布 EXE。

|文件|字节|非符号载荷占比|
|---|---:|---:|
|libSkiaSharp.pdb|84,033,536|符号，排除|
|libHarfBuzzSharp.pdb|20,918,272|符号，排除|
|libSkiaSharp.dll|11,628,896|33.41%|
|av_libglesv2.dll|5,394,096|15.50%|
|Avalonia.Base.dll|2,607,104|7.49%|
|e_sqlite3.dll|2,008,576|5.77%|
|libHarfBuzzSharp.dll|1,816,088|5.22%|
|Avalonia.Controls.dll|1,398,272|4.02%|
|System.Private.Windows.Core.dll|1,226,504|3.52%|
|Avalonia.Win32.dll|980,992|2.82%|
|Avalonia.Themes.Fluent.dll|681,984|1.96%|
|Avalonia.FreeDesktop.AtSpi.dll|564,736|1.62%|
|NodaTime.dll|526,016|1.51%|
|CalDesk.dll|509,440|1.46%|
|SkiaSharp.dll|489,824|1.41%|
|System.Drawing.Common.dll|422,672|1.21%|
|Avalonia.X11.dll|420,864|1.21%|
|H.NotifyIcon.dll|398,848|1.15%|
|Avalonia.Native.dll|353,792|1.02%|
|Avalonia.FreeDesktop.dll|256,512|0.74%|
|Avalonia.Dialogs.dll|242,176|0.70%|
|Ical.Net.dll|235,008|0.68%|
|Tmds.DBus.Protocol.dll|232,960|0.67%|
|Avalonia.DesignerSupport.dll|215,040|0.62%|
|Avalonia.Vulkan.dll|197,632|0.57%|
|Microsoft.Data.Sqlite.dll|177,464|0.51%|
|System.Private.Windows.GdiPlus.dll|169,232|0.49%|
|CalDesk.CalDav.dll|156,672|0.45%|
|Avalonia.OpenGL.dll|155,648|0.45%|
|CommunityToolkit.Mvvm.dll|146,760|0.42%|
|CalDesk.Storage.dll|136,192|0.39%|
|Avalonia.Skia.dll|133,120|0.38%|
|Avalonia.Win32.Automation.dll|125,440|0.36%|
|HarfBuzzSharp.dll|122,400|0.35%|
|CalDesk.exe|98,304|0.28%|
|Microsoft.Win32.SystemEvents.dll|82,216|0.24%|
|Avalonia.Markup.Xaml.dll|78,336|0.23%|
|Avalonia.Remote.Protocol.dll|75,776|0.22%|
|CalDesk.Core.dll|71,680|0.21%|
|SQLitePCLRaw.core.dll|51,200|0.15%|
|Avalonia.Markup.dll|45,568|0.13%|
|SQLitePCLRaw.provider.e_sqlite3.dll|36,864|0.11%|
|CalDesk.deps.json|25,106|0.07%|
|Avalonia.HarfBuzz.dll|24,576|0.07%|
|H.GeneratedIcons.System.Drawing.dll|15,872|0.05%|
|Avalonia.MicroCom.dll|15,360|0.04%|
|MicroCom.Runtime.dll|15,360|0.04%|
|Avalonia.Desktop.dll|15,360|0.04%|
|Avalonia.Metal.dll|15,360|0.04%|
|SQLitePCLRaw.batteries_v2.dll|5,120|0.01%|
|Avalonia.dll|4,096|0.01%|
|CalDesk.runtimeconfig.json|396|0.00%|

### 哪些依赖可以动

- **图形、文字和数据库**。Skia 原生库约 11.63 MB，Win32 默认图形路径携带 ANGLE 的 GLES 库约 5.39 MB，HarfBuzz 文本整形约 1.82 MB，SQLite 约 2.01 MB。Skia 和 ANGLE 可同属一条渲染路径。保留现行渲染、中文显示和 SQLite 时应按依赖图发布；改后端需要单独评估 GPU、远程桌面及软件回退。
- **主题及后端**。应用使用 FluentTheme 和 UsePlatformDetect（`src/CalDesk.App/App.axaml:22`、`src/CalDesk.App/Program.cs:40`）。实测 Fluent 只依赖 Avalonia；产物没有独立 DataGrid、ColorPicker、SharpDX 或 Avalonia.Direct2D1 DLL，删除这些包的预期收益为零。Desktop 拉入 Win32、Skia、HarfBuzz 和其他平台实现；X11 又拉入 FreeDesktop、AtSpi 和 D-Bus（`.build/size-report/CalDesk.deps.json:104`、第 186、216 行）。
- **托盘和系统事件**。H.NotifyIcon → H.GeneratedIcons.System.Drawing → System.Drawing.Common → Microsoft.Win32.SystemEvents；System.Drawing.Common 还携带 Windows.Core、GdiPlus。应用直接引用 SystemEvents（`src/CalDesk.App/CalDesk.App.csproj:38`），订阅恢复、改时与会话切换（`src/CalDesk.App/Services/DayChangeWatcher.cs:39`）。只移除这条直接引用通常仍会传递引入。依赖链见 `.build/size-report/CalDesk.deps.json:242`、第 412 行。

### 按当前交付目标的收益与风险排序

1. **只优化下载量时，外层 ZIP 成本最低**。用 ZIP Deflate 9 在内存中压缩现有 EXE，实测 **13,955,986 B**，下载少约 60%；解压后仍是同一个 34.89 MB EXE，目标机运行约定相同。若侧重免解压单 EXE 体验，可维持现行发布。
2. **若明确要求缩小 EXE，再试 Windows 专用启动配置**。隔离试验用显式 Win32、Skia、文字整形注册替换 Desktop 自动探测，并检查测试共用的初始化路径。X11、FreeDesktop、AtSpi、D-Bus、Avalonia.Native 五项合计约 1.83 MB，仅为候选上限。以新依赖清单及 Windows 启动结果计实际收益，避免发布后手工删除 DLL。
3. **内置压缩和裁剪均须重新评估部署模型**。当前 SDK 已拒绝 FDD 内置压缩；改自包含后需把运行时也计入基线，并测启动解压成本。标准 PublishTrimmed 面向自包含发布；Avalonia 12 支持编译绑定及面向裁剪的部署，但无法据此保证整个应用的序列化、iCalendar、托盘、动态资源与反射路径安全。应独立试包，检查 IL 警告，验收真实发布件；原生图形库占用不会因托管 IL 裁剪而消失。[.NET 单文件部署](https://learn.microsoft.com/en-US/dotnet/core/deploying/single-file) · [Avalonia 部署限制](https://docs.avaloniaui.net/docs/deployment/native-aot)
4. **InvariantGlobalization 与 ReadyToRun 不适合作为本次瘦身改动**。当前共享运行时的全球化数据不在 EXE，开启 invariant 对包体缺乏收益，且可能破坏文化相关日期、格式化及命名文化创建。ReadyToRun 加入预编译机器码，通常会增大体积；只有存在冷启动指标问题时才值得做独立性能实验。

## 修复顺序与 Windows 验收

1. 优先补能在旧代码上失败的保存、删除关窗测试，然后同时调整两条成功路径。再修同步状态和关于窗，运行完整离线门禁。包体优化独立决策，避免与数据写入修复混发。
2. 在一次性日历测离线新增、双击保存、编辑已有 UID、取消和确认删除普通事项与整个重复系列；关窗后周/月可见状态正确，重连后服务器只有一次预期变化。验证存储失败可留窗，忙时 × 与 Esc 不能打断写入。
3. 从周窗及双窗隐藏时的托盘分别进入快速新增；验证中文 IME 的 Enter、键盘焦点、模态返回与原窗口层级。周窗底部打开同步状态，逐次用关闭、Esc、标题栏 × 退出；关于再测 Enter。设置保存成功仍关闭，长操作仍能拦截关闭。对应 `docs/AVALONIA-MIGRATION.md:285` 至第 292 行。
4. 若更改包体，在仅装 x64 .NET Runtime 11 的干净 Windows 11 上，用含空格路径验证首次与再次启动，测冷启动至可见（目标 ≤2 秒），验 SQLite、中文、主题、混合 DPI、托盘与恢复。另在 Windows SDK 机独立构建并运行产物；记录提交、制品来源、字节数、机器和缩放（`docs/AVALONIA-MIGRATION.md:279`）。本轮未执行 Windows 验收。
