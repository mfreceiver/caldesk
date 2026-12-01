# 时间输入设计报告：从 cal-widget 拨盘到 CalDesk `TimeBox`

> 日期：2026-12-01　角色：design/research　状态：待用户拍板（§8）
> 范围：只分析、只出报告。未改任何已跟踪文件；唯一写入是本文。
> 参考：cal-widget `/home/mar/home_projects/calwidget`（v0.6.6/0.6.7，Kotlin/Compose）；CalDesk 现状 `src/CalDesk.App/Views/QuickAddWindow.axaml`、`ViewModels/QuickAddViewModel.cs`；Avalonia 12.2.0 源码（`.build/avalonia-src/`，均取自 `raw.githubusercontent.com/AvaloniaUI/Avalonia/12.2.0/`）。

## 0. 结论先行

1. cal-widget 的"自然"来自三件事：**4 位数字缓冲 + 自动前导零 + 非法位忽略**（用户只敲数字，控件维护冒号/位数）、**定宽掩码** `--:--`→`14:3-`→`14:30`（输入进度所见即所得，宽度不变）、**开始输满即预填结束并跳焦**（起止一次流式录完）。这些都和"手机拨盘"无关，可以原样移植到桌面键盘。
2. CalDesk 现状的两个裸 `TextBox` 之所以"不自然"，根因是**文本框自己不拥有文本**：`Text` 直绑 `StartTime` 字符串，所以 `OnStartTimeChanged` 明确不敢在中途归一化（`QuickAddViewModel.cs:249`），于是用户得自己维护冒号和位数；`TimeText.TryParse` 又接受 `"9"`→09:00 这类半成品（`TimeText.cs:15-17`、`:70-78`），键入 `1430` 的过程中结束时间会在 01:00→02:00→14:00→15:00 之间跳。新控件接管文本后这两个问题一起消失。
3. 建议：新增 **`CalDesk.App/Controls/TimeBox.cs`（派生自 `TextBox`）**，暴露 `TimeOnly? Value`；解析器/状态机 **`CalDesk.Core/TimeInputState`**（纯 C#，不可变，参照 cal-widget 放在 core 便于单测）；`QuickAddViewModel` 的 `StartTime/EndTime` 由 `string` 改为 **`TimeOnly?`**；起止联动沿用现有 `_endUserEdited` / `ApplyDefaultEndFromStart` 骨架，只补"开始不完整 → 自动结束变空"和"输满跳焦"两条。
4. 分三个 PR：① Core 状态机 + 单测（纯新增，零风险）；②a 控件 + 独立无头测试；②b 接线（VM 类型、AXAML、测试、快照）；③ 打磨（占位弱化、点段、"次日"提示、自动化、真机 IME 验收）。**§8 有 19 条与 cal-widget 的差异点需要用户拍板**，其中 D1/D2/D4/D5/D6 影响手感最大。

---

## 1. 现状：CalDesk 的时间填写框

### 1.1 代码事实

| 位置 | 现状 |
|---|---|
| `src/CalDesk.App/Views/QuickAddWindow.axaml:63-65`、`:74-76` | 开始/结束时间各是一个 `TextBox`，`Width="64"`，`Text="{Binding StartTime}"`（`TextBox.Text` 默认即 TwoWay，`.build/avalonia-src/Avalonia.Controls_TextBox.cs:160-164`），`ToolTip.Tip="时间：0930 或 09:30"`，`Classes.invalid` / `Classes.rangeinvalid` 变红 |
| `QuickAddWindow.axaml:12-26` | `Window.Styles`：`TextBox.invalid` / `TextBox.rangeinvalid` → `BorderBrush=DangerBrush`、`BorderThickness=1.5` |
| `src/CalDesk.App/ViewModels/QuickAddViewModel.cs:68`、`:70` | `string _startTime = "09:00"`、`string _endTime = "10:00"` |
| `:142-152` | 新建时开始时间预填"下一个半点"（`hour/minute` 取整），`ApplyDefaultEndFromStart()` 派生结束 |
| `:241-254` | `OnStartTimeChanged`：**不在键入中归一化**（注释：绑定按 PropertyChanged 推送，中途改写字符串会抢输入），`!_endUserEdited` 时每次变化都重算结束 |
| `:267-279` | `OnEndTimeChanged`：`_endUserEdited = true`（受 `_suppressEndUserTracking` 保护） |
| `:281-298` | `OnIsAllDayChanged(true)`：`EndDate = StartDate`、`_endUserEdited = false`；切回定时不做任何事 |
| `:310-325` | `ApplyDefaultEndFromStart()`：`TimeText.TryParse(StartTime)` 成功才执行；`DefaultDurationMinutes`（`AppSettings.cs:61`，默认 60，钳 5..1440） |
| `:357-371` | 保存时才把字符串归一化成 `HH:mm` |
| `:373-389`、`:391-397` | `EventTimeRange.TryCompute` 决定校验与"同日结束≤开始 → 顺延到次日"（`AdjustedEndDate`） |
| `src/CalDesk.Core/TimeText.cs:20-87` | 接受 `HH:mm`/`H:mm`/3–4 位紧凑/**裸小时**（`"9"`→09:00、`"09"`→09:00）；拒绝 `"9:5"`、秒、AM/PM、`>23` |
| `src/CalDesk.Core/EventTimeRange.cs:62-71`、`:85-90`、`:104-111` | 解析失败 → `TimeParseFailed`（文案"无法解析时间，请使用 0930 或 09:30"）；同日 `end≤start` → 次日（**相等也顺延 = 24 小时事件**）；UTC 层 `end≤start` 再拒一次 |
| `src/CalDesk.App/Themes/AppControls.axaml:458-480` | `CardTextBox`：Fluent 模板 + 卡片配色、1px 边框（焦点仍 1px）、`CornerRadius=5`、`Padding=6,4`、`FontBody`；`TextControl*` 资源别名在 `:20-33` |
| 测试 | `tests/CalDesk.App.Tests/DialogTests.cs:60-100`（`ByAutomationName<TextBox>("开始时间")`、`vm.StartTime = "25:99"` 保存后 `invalid` 类）、`SnapshotTests.cs:55-72`（`quickadd-Light-M*.png`）、核心 `tests/CalDesk.Tests/TimeTextTests.cs`、`EventTimeRangeTests.cs` |

### 1.2 用户体感问题（逐条对应）

1. **手工维护位数与冒号**：`"9:3"` 被拒（`TimeText.cs:30` 注释：分钟必须两位），`"930"` 又可以，规则只有 ToolTip 一句话。
2. **宽度/对齐**：裸 `TextBox` 里 `9:3`、`0930`、`09:30` 宽度都不同；焦点/选中时 64px 框内文字跳动。
3. **结束时间中途乱跳**：键入 `1`→`01:00`→结束 02:00，`14`→结束 15:00，`143` 不解析，`1430`→15:30。根因是 `TryParse` 接受裸小时 + 每键都 `ApplyDefaultEndFromStart`。
4. **能敲出非法值**：`25:99`、`abc`、粘贴任意文本、光标停在中间插入数字，都要到保存时才报错。
5. **可访问性**：读屏只能读到一个没有名字的文本框内容（有 `AutomationProperties.Name`，但值是原始字符串）。

---

## 2. cal-widget 方案要点

### 2.1 解析器 `QuickTimeInputParser`（`core/.../QuickTimeInputParser.kt`）

不可变 `data class`，字段只有 `prefilled: LocalTime`、`digits: String`（≤4）、`editing: Boolean`（`:16-20`）。

| 规则 | 源码 | 说明 |
|---|---|---|
| 缓冲 ≤4 位；编辑态首键清掉预填 | `:47-49`（`cur = if (editing) digits else ""`） | 非编辑态第一下数字 = 重录 |
| 首键 3..9 → 自动补前导零 | `:51-54` | `9 3 0` → `0930`，保证缓冲永远合法 |
| 第 1 位 ≤2；第 1 位为 2 时第 2 位 ≤3；第 3 位 ≤5；第 4 位任意；**无效按键忽略（返回自身）** | `:55-61` | 永远不会出现 `29:xx`、`xx:6x` |
| 输满后多余按键忽略 | `:50` | |
| 退格逐位回退；非编辑态退格不动 | `:68-72` | 完整编辑器的拨盘靠这条保留原值 |
| 「清空」回到初始态（恢复预填） | `:75` | 快捷创建不提供此键 |
| `displayText`：非编辑 `HH:mm`；空缓冲 `--:--`；≥3 位自动插冒号（`093`→`09:3`） | `:31-37` | |
| **`maskText`：缓冲右补 `-` 到 4 位再插冒号（`1-:--`、`12:--`、`12:4-`、`12:45`）** | `:43-44` | 定宽，逐位替换不撑开 |
| `confirm()`：满 4 位 → `Ok(time)`；非编辑 → `Ok(prefilled)`；否则 `Incomplete("请输入 4 位时间，如 0930")`，**不隐式补零** | `:14`、`:83-91` | 手机端有显式"确定"按钮 |
| `parseFour` | `:92-97` | `h≤23 && m≤59` |

测试：`core/src/test/.../QuickCreateInputsTest.kt:12-101`（`QuickTimeInputParserTest`，11 例：预填显示、首键清空、`0930`、2 后不许 4、分钟十位 ≤5、退格/清空、清空后确定被拒、1–3 位一律拒绝、一位数小时补零、无效键忽略且预填保持、满位多余键忽略）。

### 2.2 起止联动 `QuickCreateUiState`（`app/.../QuickCreateViewModel.kt`）

- 两个解析器 `timeParser` / `endParser`，`editingEnd` 指出拨盘当前编辑哪个（`:45-49`），`activeParser`（`:73`）。`defaultDuration` 来自设置（`:62`；`QuickDurationOption` 30/45/60/90/120 分钟，`QuickCreateDefaults.kt:11-21`）。
- **`withKeypadInput(next)`**（`:96-122`）：
  - 被解析器忽略的键（`next == activeParser`）不改任何状态（`:97`）。
  - 编辑结束：只更新 `endParser`，错误只在"仍不完整"时保留（`:98-103`）。
  - 编辑开始：`time` 只在解析成功时更新（`:104-109`）。`keepEnd = endParser.editing && endParser.buffer.isNotEmpty()`（`:113`，**"亲手输过"= 结束缓冲非空**）；开始确认且 `!keepEnd` → `endParser = 开始 + defaultDuration`、`editingEnd = true`（焦点跳到结束，`:115-118`）；开始不确认且 `!keepEnd` → 结束置为空编辑态（显示 `--:--`，`confirm()` 判待补全，`:119`）。
- **`withKeypadBackspace()`**（`:128-137`）：在开始上 → 删开始；在结束上且结束缓冲非空 → 删结束；结束已空 → **直接清空开始与结束并回到开始**（快捷创建唯一的清空方式）。
- 跨午夜：`endDateTime` = 结束不晚于开始 → 次日（`:71`）；`validationError()`：任一不完整 → `INCOMPLETE_MESSAGE`；`endTime == time` → `"结束时间须晚于开始时间"`（`:76-82`、`:37`）。
- 新建且入口无时间 → `blank()`：开始、结束都是空编辑态 `--:--`（`:167-174`；VM `:213-214` 注释"预填的时间几乎总是要改"）。
- 全天切换只换提醒默认值，不动时间缓冲（`:247-252`）；保存被拒且原因是未补全时 `keypadActive = true`（回到拨盘，`:343-349`）。
- 草稿往返保存 `digits/editing/endDigits/endEditing/editingEnd`（`:278-289`）。

测试：`QuickCreateEndTimeTest.kt:22-108`（输满跳焦并预填；结束上退格清空开始；**被忽略的数字不清空时间**；手输结束先逐位删再清空开始；点回开始删成不完整 → 结束待补全 → 补全后重预填；跨午夜按次日、相等拒绝）；`QuickCreateStateTest.kt:22-77`、`:136-157`、`:172-183`（定宽掩码 `1-:--`/`12:--`/`12:4-`/`12:45` 长度恒 5）。

### 2.3 控件与键盘

- `TimeField`（`QuickCreateSheet.kt:583-613`）：文字取 `maskText`；**有占位时把 `-` 连同冒号一起弱化**（`placeholderColor` 透明度 0.45/0.40，`:592-600`，注释：冒号保持深色在 `- - : - -` 里突兀）；正在编辑的字段主色 + 12% 主色底（`:608`）；`clickable(role = Button, onClickLabel = "输入$label")`（`:609`）；**`contentDescription = "$label $description"`，`--:--` 时 description 为"待补全"**（`:602`、`:611`）。跨午夜时结束字段显示 `"次日 $endText"` 并缩小字号（`:555-579`）。
- `EmbeddedTimeKeypad`（`TimeKeypad.kt:46-112`）：1–9 三行，末行两格宽的 `0` + 退格；快捷创建 `showClear=false`；触觉反馈（`:67`）；**退格经 `onBackspace` 单独通知**（`:49`、`:69`），原因见 `:49`："调用方需要区分「退格按在空缓冲上」与「非法数字被忽略」，两者都表现为解析器状态不变"。
- 等宽数字：`timeField` 28sp / `timeFieldSmall` 18sp，全部启用 `tnum`（`docs/DESIGN.md:263`）。

### 2.4 完整编辑页的不同（`FullEditorScreen.kt`）

完整编辑器不用内嵌拨盘：时间显示为 `FilledTonalButton`（`:675-690`，`contentDescription = "${label}时间 $time"`），点击弹出 `TimeKeypadSheet`（`:117-144`），**一次只编辑一个时间**，底部抽屉里大号等宽 `displayText` + 常驻提示行（错误色）+ 带「清空」键的拨盘 + 取消/确定（`TimeKeypad.kt:116-159`）。即"单字段 + 显式确认 + 清空恢复原值"，和快捷创建的"起止连管 + 无清空 + 退格即重来"是两套刻意区分的规则（`docs/DESIGN.md:284`、`:286`）。CalDesk 没有独立完整编辑器（QuickAdd 兼任），本报告只移植快捷创建这套。

### 2.5 设计理由与迭代史（`CHANGELOG.md`、`docs/DESIGN.md` §11–13、`docs/REQUIREMENTS.md`）

| 版本 | 变更 | 理由（原文归纳） |
|---|---|---|
| 首版 M5（`CHANGELOG.md:230`、`:263`） | 嵌入式 0–9 拨盘，有效数字即时刷新起始与结束预览；二级"确定"按钮被移除 | Calvetica 风格：单手、热区、无模态 |
| 0.4.x（`:151`） | 定时输入未补全时留在拨盘并持续提示，补全后按实际输入算结束 | 不做隐式补全，避免误判 |
| **0.6.0**（`:79`；`DESIGN.md:407`） | **起止同管**：输满 4 位按默认时长预填结束并跳焦；退格可退回开始；开始不完整 → 结束"待补全"；时长控件改为提醒 | 定时时长由结束时间决定，不再单独选；"预填以「开始合法」为前提，保留旧值会显示一个与当前开始不对应的结束时间"；"亲手输过"以缓冲非空判定 |
| 0.6.2（`:59`；`DESIGN.md:408`） | **定宽掩码替代"待补全"文字**；字阶集中、统一 `tnum` | 输入过程中宽度与行高都不变 |
| **0.6.3**（`:50`；`DESIGN.md:409`） | 新建不预填开始（`--:--`）；拨盘去掉「清空」，结束上退格到空即清空开始；**按键类型必须显式传递** | "预填的时间几乎总是要改，空掩码把「需要输入」表达得更直接"；"用户在结束时间上按退格的意图就是「重来」"；若靠"状态未变"推断退格，输入 `29` 这样的非法小时会把刚录好的起止清掉（`QuickCreateEndTimeTest.kt:47-59` 回归） |

需求原文（`REQUIREMENTS.md:119`）："时间控件是**定宽掩码**：未输入的数位显示为弱化的「-」（`--:--`、`12:4-`），输入时逐位替换、宽度与行高都不变；完全未输入时读屏描述仍为「待补全」。"

### 2.6 它为什么"自然"（归纳，作为移植的验收标准）

1. **零格式负担**：只敲数字；冒号、位数、前导零由控件维护（`maskText`、首键 3–9 补零）。
2. **进度可见且不可出错**：`14:3-` 精确告诉你还差哪一位；非法数字直接忽略，缓冲永远合法，中途没有"错误态"。
3. **流程连贯**：开始 4 键 → 结束自动预填 → 焦点已在结束 → 4 键或直接 Tab/保存。
4. **重来成本低**：退格逐位回退；结束上退格到空即整体重来。
5. **"自动"与"亲手"有明确语义**：`keepEnd` 用缓冲是否非空区分，预填值可被随时覆盖而不污染。
6. **视觉稳定**：`tnum` + 5 字符定宽，占位与其冒号同色弱化。
7. **无障碍**：读作"开始时间 待补全"或"开始时间 14:30"，点击动作"输入开始时间"。

---

## 3. 移植到 Avalonia 桌面：交互规格

### 3.1 总原则

- **控件拥有文本**：`Text` 永远等于掩码（`HH:mm`，空槽 `-`），用户不能把光标插到冒号上、不能选中一部分、不能产生非法串；VM 只看到 `TimeOnly?`。
- 桌面比拨盘多了 **焦点、Tab、方向键、滚轮、剪贴板、失焦** 五类输入，下面逐条定义；与拨盘相同的部分直接沿用 §2.1 规则。
- 保留 cal-widget "不可能出错"的性质：所有键入要么改变状态要么被忽略，**不会抛错、不会清掉别的东西**（`QuickCreateViewModel.kt:97` 那条回归测试的原则）。

### 3.2 状态模型（4 槽 + 光标）

```
槽位:   [0]小时十位 [1]小时个位 : [2]分钟十位 [3]分钟个位      '\0' = 空
光标:   0..4，表示"下一个要写入/正在编辑的槽"；4 = 末尾（分钟个位之后）
段:     光标 0,1 → 小时段；2,3,4 → 分钟段
掩码:   空槽显示 '-'，冒号固定在索引 2 → 恒 5 个字符："--:--" "1-:--" "14:--" "14:3-" "14:30"
值:     4 槽全满且 h≤23、m≤59 → TimeOnly?；否则 null
```

这是 cal-widget `digits` 缓冲的推广：拨盘只会"追加"，所以它的缓冲等价于"槽 0..n-1 已填、光标 = n"。桌面允许光标左右移动，于是能在**不改坏任何拨盘规则**的前提下支持改单段、↑↓ 作用到当前段、Tab 换段。

### 3.3 按键 / 鼠标规格

| 输入 | 行为 | 对应 cal-widget |
|---|---|---|
| 数字 0–9（含小键盘；全角 `０-９` 归一化；其余字符吞掉） | 写入光标所在槽，按下列规则推进光标；**不会清空其它已填的段** | 同 |
| 光标在槽 0（小时十位） | `d≤2` → 写 `d`，清空槽 1，光标→1（覆盖旧小时的个位）；`d≥3` → 写 `0d`，光标→2（自动前导零并跳段） | 同（`:51-58`） |
| 光标在槽 1 | 槽 0 为 `2` 且 `d>3` → 忽略；否则写入，光标→2 | 同（`:57`） |
| 光标在槽 2（分钟十位） | `d>5` → 忽略；否则写入，光标→3 | 同（`:58`；Windows 会写成 `0d`，见 D7） |
| 光标在槽 3 | 写入，光标→4 | 同 |
| 光标在 4 且已有完整值 | **忽略** | 同（`:50`） |
| Backspace | 删光标前一个非空槽，光标随之左移；光标 0 → 忽略。对非编辑态的完整值也生效（`14:30`⌫→`14:3-`） | 逐位回退同；非编辑态不同（D15） |
| Ctrl+Backspace / Ctrl+Delete | 清空整框 → `--:--`，光标 0 | （拨盘无此键；对应完整编辑器的"清空"） |
| Delete | 清空光标所在段（`14:30` 光标 0 → `--:30`） | 新增（Windows 习惯） |
| ← / → | 在两个段之间移动（光标 0,1 ↔ 2,3,4）；已在边缘则停留并吞掉事件（不交给方向导航） | 新增 |
| Home / End | 光标 → 0 / 4 | 新增 |
| Tab | 光标在小时段 → 先把该段补成两位（`1-`→`01`），光标→2，**吞掉 Tab**；光标在分钟段 → 不处理，焦点离开控件（走 Avalonia 默认 Tab 序：StartTime→**EndPicker**→EndTime，见 §7 R6） | 新增（任务书"Tab 从小时跳分钟"） |
| Shift+Tab | 光标在分钟段 → 补该段、光标→0、吞掉；在小时段 → 不处理 | 新增 |
| ↑ / ↓ | 作用于光标所在段：小时 ±`HourStep`(1)，分钟 ±`MinuteStep`(5)；Shift 把步长 ×`ShiftMultiplier`(2)（2 小时 / 10 分钟）。值不完整先按 §3.5 补全，全空从 00:00 起。**默认环绕**（23↑→00、59↑→00，Windows 习惯），`WrapOnStep=false` 则钳制。不改变光标 | 新增 |
| 鼠标滚轮 | **仅当控件有焦点**时等同于 ↑/↓（`Delta.Y>0` 为增，每格一次）；无焦点时交给 ScrollViewer（QuickAdd 正文可滚，悬停改值会误触） | 新增（D10） |
| 鼠标单击 | 获得焦点；光标落在小时段（P1）或按点击 x 命中段（P3）；清除 base 产生的选区 | 新增 |
| Ctrl+V / 粘贴 | `TimeText.TryParse` 归一化：`"930"`/`"09:30"`/`"9:30"`/`"9"`→09:00 可；`"9:3"`、带秒、`"abc"` 拒绝且状态不变（见 §3.6） | 新增 |
| Ctrl+C | 复制 `Value` 的 `HH:mm`（无值复制掩码）；Ctrl+X 同复制、不清空 | 新增 |
| Enter | 先按 §3.5 补全并提交，然后**不吞事件**，交给窗口的 `IsDefault` 保存（`QuickAddWindow.axaml:150`） | 拨盘的"确定" |
| Esc | 不处理（窗口 IsCancel） | — |
| 获得焦点 | 光标→0（小时段），不选中任何文字 | 拨盘"点时间字段"（`QuickCreateViewModel.kt:255-257`） |
| 失去焦点 | 按 §3.5 补全并提交 | `confirm()` 的桌面等价 |

### 3.4 开始 / 结束联动（与现有 VM 兼容）

现有骨架已经和 cal-widget 同构，只需补两条：

| 事件 | CalDesk 规则 | 现状 |
|---|---|---|
| 开始 `Value` 变为非 null（用户**键入**第 4 位） | `!_endUserEdited` → `EndTime = 开始 + DefaultDurationMinutes`（跨日则 `EndDate` 同步）；窗口把焦点移到 `EndTimeBox` | 预填已有（`:310-325`）；**跳焦新增** |
| 开始 `Value` 变为 null（删成不完整） | `!_endUserEdited` → **`EndTime = null`**（显示 `--:--`，"待补全"） | 现状保留旧结束（`ApplyDefaultEndFromStart` 直接 return）；改为 cal-widget 规则（D4） |
| 用户在结束框做任何编辑（含变为不完整） | `_endUserEdited = true`（此后改开始不动结束） | 同（`:275-278`） |
| 开始日期变化 | `!_endUserEdited` → 重新预填 | 同（`:227-239`） |
| 全天 → 定时 | 若 `EndTime is null` 则按开始预填；其余保留 | 现状切回不做任何事；补一条兜底 |
| 编辑既有事项 | `_endUserEdited = true`，改开始不动结束 | 同（`:176`） |
| 结束 ≤ 开始（同日） | `EventTimeRange` 现状：顺延次日并在保存后回写 `EndDate`；P3 在结束框旁显示"次日"提示 | 同（`EventTimeRange.cs:85-90`）；**相等**建议 VM 预检拒绝（D14） |
| 保存时任一为 null | VM 预检："请输入开始时间 / 结束时间" + 对应框 `invalid`，不改 Core 文案 | 替代现状的"无法解析时间" |

跳焦由控件的路由事件 `Completed`（仅"键入使 Value 从 null 变非 null"时触发，↑↓/粘贴不触发）驱动，窗口 code-behind 一行订阅，VM 不接触焦点。

### 3.5 补全（失焦 / Enter / ↑↓ 前）

- 空框（`--:--`）保持空 → `Value = null`，保存时报"请输入…"。
- 其余：**小时段只有一位 → 该位是个位、前补 0**（`1-:--`→`01:00`，与"首键 3–9 视为一位数小时"同一语义）；**分钟段只有一位 → 该位是十位、后补 0**（`14:3-`→`14:30`，掩码自左向右填充，中断的是录入而不是顺序）；其余空段/空槽补 0（`14:--`→`14:00`、`--3-`→`00:30`）。
- 这是与 cal-widget **唯一实质不同**的规则（它在 `confirm()` 拒绝不完整，`QuickTimeInputParser.kt:14`）。理由：桌面没有"确定"按钮来承载"请补全"提示，用户 Tab 走开后看到 `14:3-` 停在那里会以为已完成；Windows 时间控件也补零。保留严格模式的代价只是多一次保存被拒（D5 可选关：`PadOnLostFocus=false` → 保持不完整、红框、保存拒绝）。

### 3.6 粘贴归一化

| 粘贴文本 | 结果 | 依据 |
|---|---|---|
| `930` / `0930` / `09:30` / `9:30` | 09:30（整体替换，非编辑态） | `TimeText.cs:15` |
| `9` / `09` / `23` | 09:00 / 09:00 / 23:00 | `TimeText.cs:16`、`:70-77` |
| `9:3` / `09:5` / `09:30:00` / `9:30 AM` / `24:00` / `abc` / 空 | **拒绝，状态不变** | `TimeTextTests.cs:30-48` |
| ` 14:30 `（带空白） | 14:30 | `TimeText.cs:28` |

备选（D11）：只抽取数字位逐位走 §3.3 规则——`930` 同样得 09:30，但 `9` 会变成 `09:--` 不完整、`09:30` 得先去掉冒号；不如直接复用已测的 `TimeText`。

### 3.7 全天切换

保持现状 **隐藏**（`IsVisible="{Binding HasTime}"`，`QuickAddWindow.axaml:64`）：标签变为"开始日期/结束日期"，`Value` 保留在 VM，切回定时原样显示（cal-widget："切回定时保留此前的拨盘缓冲和起止时间"，`REQUIREMENTS.md:122`）。隐藏会自动丢焦点。备选"禁用置灰"（D13）会占着一行并要求新样式，收益只是"看得到时间"。

### 3.8 IME / 中文输入法

风险：`TextBox` 获焦即为输入法提供 `TextInputMethodClient`（`.build/avalonia-src/Avalonia.Controls_TextBox.cs:409-415`），中文/日文输入法可能：① 在框内启动组合串（preedit）；② 把数字变成全角 `９`（日文 IME 平假名模式、搜狗全角）；③ 组合中按数字被当作选候选。

对策（按优先级）：
1. **只收数字**：`OnTextInput` 中非 `0-9`/`０-９` 一律吞掉；全角归一化。组合提交出来的汉字自然被过滤。
2. **组合期间不收**：`_presenter.PreeditText` 非空时忽略（与 `TextBox.OnKeyDown` 自己的防护一致，`TextBox.cs:1415-1418`）。
3. P3 真机验证后可选：在控件构造函数里 `AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = null)`，让输入法在本控件上不启用组合（实例处理器晚于 `TextBox` 静态构造注册的类处理器执行；`TextInputMethodClientRequestedEventArgs.Client` 可写，`.build/avalonia-src/TICREA.cs:6-12`）。效果需在 winbuild 用微软拼音/搜狗/日文 IME 验收（`docs/AVALONIA-MIGRATION.md` §12 清单已有 IME 项）。

数字键**只走 `TextInput`**，不在 `KeyDown` 里处理 `Key.D0..D9`：Avalonia 的 `KeyDown` 不吞 `TextInput`，两处都处理会重复录入。

### 3.9 可访问性

- `AutomationProperties.Name="开始时间"`（沿用）；P1 读屏会读出掩码文本（`TextBoxAutomationPeer` 的 `Value = Text`）。
- P3：`OnCreateAutomationPeer` 返回 `TextBoxAutomationPeer` 子类，`GetNameCore()` = `名称 + " " + (Value?.ToString("HH:mm") ?? "待补全")`，并实现 `IValueProvider.SetValue` 走 `PasteText`（等价 cal-widget 的 `contentDescription = "$label $description"`，`QuickCreateSheet.kt:602-611`）。
- 段高亮：P1 不做；P3 用伪类 `:field-hour/:field-minute` 给当前段一个浅底（等价拨盘里 `active` 字段的主色底，`QuickCreateSheet.kt:608`）。

### 3.10 与 cal-widget 的规则映射总表

| # | cal-widget | CalDesk 桌面 | 关系 / 决策 |
|---|---|---|---|
| R1 | 非编辑态首键清掉预填重录 | 获焦光标在小时段，键入覆盖当前段；caret=4 再按键忽略 | 调整（D1、D8） |
| R2 | 首键 3–9 自动补 0 并跳分钟 | 同 | 相同 |
| R3 | 2 后 ≤3；分钟十位 ≤5；无效忽略 | 同 | 相同（D7 备选 Windows 式 `0d`） |
| R4 | 满位多余键忽略 | 同 | 相同 |
| R5 | 退格逐位回退；非编辑态不动 | 删光标前一位；非编辑态完整值也删 | 调整（D15） |
| R6 | 无清空键；结束上退格到空 → 清空开始 | 不移植。两框独立；Ctrl+⌫/Ctrl+Del 清本框 | 删除（桌面有 Tab/焦点，"退格即重来"的动机不成立） |
| R7 | 开始输满 → 预填结束 + 跳焦 | 同（VM 现有预填 + 新增 `Completed` 跳焦） | 相同（D2） |
| R8 | "亲手输过" = 结束缓冲非空 | `_endUserEdited`：结束框内任何编辑即 true | 同义 |
| R9 | 开始不完整 → 自动结束变 `--:--` | `OnStartTimeChanged(null)` 且 `!_endUserEdited` → `EndTime=null` | 新增（D4） |
| R10 | 确认时不足 4 位拒绝，不补零 | 失焦/Enter/↑↓ 前补零；保存只在 null 时报"请输入…" | 调整（D5） |
| R11 | 结束 ≤ 开始 → 次日；相等拒绝 | `EventTimeRange` 现状（≤ 顺延）；建议相等由 VM 预检拒绝；P3 "次日"提示 | 部分（D14） |
| R12 | 全天隐藏时间字段、保留缓冲 | 全天隐藏框、保留值 | 相同（D13） |
| R13 | 新建不预填开始（`--:--`） | **保持** CalDesk 预填"下一个半点"（`REQUIREMENTS.md:102`） | 差异（D6） |
| R14 | 定宽掩码；占位连同冒号弱化 | P1 均色（`:empty` 时整体用弱色）；P3 模板叠加层弱化 | 分阶段 |
| R15 | `tnum` 等宽数字 | `TextElement.FontFeatures="tnum"`（YaHei UI 需快照确认 `11:11` 与 `00:00` 等宽） | 相同 |
| R16 | `contentDescription "开始时间 待补全/14:30"`，`onClickLabel "输入开始时间"` | Name 固定；P3 Name 追加值 | P3 |
| R17 | 触觉反馈 | 无 | 不适用 |
| R18 | 完整编辑器单字段拨盘 + 确定 + 清空 | CalDesk 无此页 | 不适用 |
| R19 | 常驻提示"请输入 4 位时间，如 0930"，保存被拒回到拨盘 | `ErrorText`（现有）："请输入开始时间/结束时间"；P3 焦点回首个空框 | 调整 |
| R20 | — | Tab/←→/Home/End、↑↓、滚轮、粘贴/复制、Ctrl+⌫、IME 防护、失焦补全 | 新增 |

---

## 4. 控件设计

### 4.1 基类：派生自 `TextBox`（推荐）还是 `TemplatedControl`

| | **A. `TimeBox : TextBox`**（推荐） | B. `TimeBox : TemplatedControl` |
|---|---|---|
| 光标/闪烁/焦点/选择/滚动/`DataValidationErrors` | 免费（`PART_TextPresenter`，`TextBox.cs:32`） | 自己画光标并按 `TextLayout.GetTextLocation`/`TextLine.GetDistanceFromCharacterHit` 定位，随字号/DPI 变化 |
| 现有 `CardTextBox` 主题与 `TextBox.invalid` 窗口样式 | 直接复用/`BasedOn`（`TimeBox` 是 `TextBox`，选择器仍匹配） | 要复制视觉并新增选择器 |
| 自动化对等 | 继承 `TextBoxAutomationPeer`（已实现 `IValueProvider`） | 从 `ControlAutomationPeer` 起步 |
| IME | 有客户端，需 §3.8 过滤 | 无客户端 = 天然无组合，但失去输入法"关闭"的平台语义确认 |
| 需要压制的 base 行为 | 鼠标定位光标、Tab 全选（`TextBox.cs:1146-1151`）、上下/左右键、上下文菜单粘贴绕过 `OnTextInput`（`TextBox.cs:1375-1406` 直接 `HandleTextInput`）、撤销 | 无 |
| 占位弱化 | 需要模板叠加层（P3） | 天然（`TextBlock.Inlines`） |
| 代码量/风险 | ~250 行，主要是 `OnKeyDown`/`OnTextInput` 两个重写 | ~450 行 + 自绘光标 |

选 A：风险集中在几个可被无头测试覆盖的重写点上，视觉与现有对话框零差异；弱化占位这种纯视觉项可以延后且不改架构。

### 4.2 公共 API 草图（`CalDesk.App/Controls/TimeBox.cs`）

```csharp
public enum TimeField { Hour, Minute }           // 若放 Core 则由 Core 导出，App 引用

public sealed class TimeBox : TextBox
{
    // 值与编辑状态
    public static readonly StyledProperty<TimeOnly?> ValueProperty;          // TwoWay；null = 不完整/空
    public static readonly DirectProperty<TimeBox, TimeField> CurrentFieldProperty;   // 光标所在段（只读）
    public static readonly DirectProperty<TimeBox, bool> IsIncompleteProperty;         // 有数字但不成值
    // 步长与开关（都有默认值，不必在 AXAML 里写）
    public static readonly StyledProperty<int> HourStepProperty;             // 1
    public static readonly StyledProperty<int> MinuteStepProperty;           // 5
    public static readonly StyledProperty<int> ShiftMultiplierProperty;      // 2
    public static readonly StyledProperty<bool> WrapOnStepProperty;          // true
    public static readonly StyledProperty<bool> PadOnLostFocusProperty;      // true（D5）
    // 事件：用户键入使 Value 由 null 变为非 null（用于开始→结束跳焦）
    public static readonly RoutedEvent<RoutedEventArgs> CompletedEvent;
    // 供 Ctrl+V 与测试
    public bool PasteText(string? text);            // true = 已接受
    public Task PasteFromClipboardAsync();          // Ctrl+V 调用
    public void Clear();                            // → "--:--"
}
```

伪类：`:empty`（全空）、`:incomplete`（有数字但 `Value == null`）；P3 加 `:field-hour` / `:field-minute`。

### 4.3 与 `QuickAddViewModel` 的绑定：`string` 还是 `TimeOnly?`

| | **B. `TimeOnly? StartTime / EndTime`**（推荐） | A. 保留 `string` |
|---|---|---|
| AXAML | `Value="{Binding StartTime, Mode=TwoWay}"`，编译绑定直接对类型 | 需 `ValueText` 字符串属性或转换器；控件内部还得把 `""`/`"09:3-"` 之类中间态映射出去 |
| VM 代码 | `ApplyDefaultEndFromStart(TimeOnly s)` 去掉 `TryParse`；删除保存时的字符串归一化块（`:357-371`）；预检 `StartTime is null` | 几乎不改，但 `TimeText` 的"裸小时也算"会让结束在键入中途继续跳 |
| `EventTimeRange`（Core） | VM 调用处 `StartTime is { } s ? TimeText.Format(s) : null`，**Core 零改动**；以后可加 `TimeOnly?` 重载 | 不变 |
| 既有测试 | `DialogTests.cs:84` 的 `vm.StartTime = "25:99"` 改为 `= null`（新控件下用户已敲不出 `25:99`，这条测试改成"空值保存被拒"更有意义） | 不变 |
| 其它消费者 | `grep` 显示 `StartTime/EndTime` 只在 `QuickAddViewModel` 与 App 测试中使用 | — |

选 B。

### 4.4 AXAML 主题草图（`Themes/AppControls.axaml`，新增）

P1（不改模板，视觉与 `CardTextBox` 完全一致）：

```xml
<ControlTheme x:Key="CardTimeBox" TargetType="controls:TimeBox" BasedOn="{StaticResource CardTextBox}">
  <Setter Property="MinWidth" Value="64" />
  <Setter Property="IsUndoEnabled" Value="False" />
  <Setter Property="ContextFlyout" Value="{x:Null}" />   <!-- Fluent 的剪切/粘贴菜单会绕过 OnTextInput 直写 Text -->
  <Style Selector="^:empty">
    <Setter Property="Foreground" Value="{DynamicResource MutedForegroundBrush}" />
  </Style>
</ControlTheme>
```

P3（弱化占位：以 Fluent 12.2.0 `TextBox` 模板为底本 `.build/avalonia-src/Avalonia.Themes.Fluent_Controls_TextBox.xaml:96-189`，`PART_TextPresenter` 文字透明只留光标，叠加一个同字体同字号同边距的 `TextBlock` 用 `Inlines` 着色；两者共用同一 `TextLayout` 引擎，坐标重合）：

```xml
<ControlTheme x:Key="CardTimeBox" TargetType="controls:TimeBox" BasedOn="{StaticResource CardTextBox}">
  <Setter Property="TextElement.FontFeatures" Value="tnum" />   <!-- 等宽数字；写法以 FontFeatureCollection 的 XAML 转换为准 -->
  <Setter Property="PlaceholderForeground" Value="{DynamicResource MutedForegroundBrush}" />
  <Setter Property="IsUndoEnabled" Value="False" />
  <Setter Property="ContextFlyout" Value="{x:Null}" />
  <Setter Property="Template">
    <ControlTemplate>
      <DataValidationErrors>
        <Panel>
          <Border Name="PART_BorderElement" Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="{TemplateBinding CornerRadius}" />
          <Border Margin="{TemplateBinding BorderThickness}">
            <Panel Margin="{TemplateBinding Padding}">
              <ScrollViewer Name="PART_ScrollViewer" HorizontalScrollBarVisibility="Hidden" VerticalScrollBarVisibility="Disabled">
                <TextPresenter Name="PART_TextPresenter"
                               Text="{TemplateBinding Text, Mode=TwoWay}" CaretIndex="{TemplateBinding CaretIndex}"
                               SelectionStart="{TemplateBinding SelectionStart}" SelectionEnd="{TemplateBinding SelectionEnd}"
                               FontFamily="{TemplateBinding FontFamily}" FontSize="{TemplateBinding FontSize}"
                               TextAlignment="{TemplateBinding TextAlignment}"
                               Foreground="Transparent" CaretBrush="{TemplateBinding CaretBrush}" />
              </ScrollViewer>
              <!-- 叠加层：数字 Foreground，'-' 与其冒号 PlaceholderForeground（cal-widget TimeField 的 AnnotatedString 等价物） -->
              <TextBlock Name="PART_MaskText" IsHitTestVisible="False"
                         FontFamily="{TemplateBinding FontFamily}" FontSize="{TemplateBinding FontSize}"
                         TextAlignment="{TemplateBinding TextAlignment}" Foreground="{TemplateBinding Foreground}" />
            </Panel>
          </Border>
        </Panel>
      </DataValidationErrors>
    </ControlTemplate>
  </Setter>
  <Style Selector="^:focus /template/ Border#PART_BorderElement">
    <Setter Property="BorderBrush" Value="{DynamicResource AccentBrush}" />
  </Style>
</ControlTheme>
```

`PART_MaskText.Inlines` 由控件在 `Render()` 里重建（`Run` 的 `Foreground` 取 `PlaceholderForeground`，`Avalonia.Controls.Documents` 12.2.0 有 `Run`/`TextElement.Foreground`/`InlineCollection.Add`）。

### 4.5 `QuickAddWindow.axaml` 改动点

```xml
<Window ... xmlns:controls="using:CalDesk.App.Controls">
...
<controls:TimeBox Name="StartTimeBox" Grid.Column="2" AutomationProperties.Name="开始时间"
                  Value="{Binding StartTime, Mode=TwoWay}" Theme="{StaticResource CardTimeBox}"
                  ToolTip.Tip="输入数字即可，如 1430；↑↓ 微调" IsVisible="{Binding HasTime}"
                  Classes.invalid="{Binding StartTimeInvalid}" />
<controls:TimeBox Name="EndTimeBox"   Grid.Column="2" AutomationProperties.Name="结束时间"
                  Value="{Binding EndTime, Mode=TwoWay}"   Theme="{StaticResource CardTimeBox}"
                  ToolTip.Tip="输入数字即可，如 1630；↑↓ 微调" IsVisible="{Binding HasTime}"
                  Classes.invalid="{Binding EndTimeInvalid}" Classes.rangeinvalid="{Binding RangeInvalid}" />
```

`Window.Styles` 里的 `TextBox.invalid` / `TextBox.rangeinvalid`（`:14-21`）不用改，派生类型照常匹配。`Width="64"` 可去掉，`MinWidth=64` 由主题给。code-behind（`QuickAddWindow.axaml.cs`）：

```csharp
StartTimeBox.Completed += (_, _) => { if (EndTimeBox.IsVisible) EndTimeBox.Focus(); };
```

### 4.6 核心状态机草图（`CalDesk.Core/TimeInputState.cs`，不可变，纯单测）

```csharp
namespace CalDesk.Core;

public enum TimeField { Hour, Minute }

/// 时间输入的 4 槽状态。移植 cal-widget QuickTimeInputParser 的"4 位缓冲 + 自动前导零 + 非法位忽略"，
/// 并为桌面加入光标/分段：逐位覆盖、Tab/←→ 换段、↑↓ 步进、失焦补零、粘贴。槽 0,1 = 小时十/个位，2,3 = 分钟十/个位。
public readonly record struct TimeInputState(string Slots, int Caret)
{
    public const char Empty = '\0';
    public static TimeInputState Blank { get; } = new(new string(Empty, 4), 0);
    public static TimeInputState FromValue(TimeOnly t) => new($"{t.Hour:D2}{t.Minute:D2}", 4);
    /// 粘贴：复用 TimeText（"930"/"09:30"/"9" 可，"9:3"/带秒拒绝）。失败返回 null。
    public static TimeInputState? FromText(string? text) => TimeText.TryParse(text, out var t) ? FromValue(t) : null;

    public bool IsEmpty => Slots.All(c => c == Empty);
    public TimeOnly? Value
    {
        get
        {
            if (Slots.Contains(Empty)) return null;
            var h = (Slots[0] - '0') * 10 + (Slots[1] - '0');
            var m = (Slots[2] - '0') * 10 + (Slots[3] - '0');
            return h <= 23 && m <= 59 ? new TimeOnly(h, m) : null;
        }
    }
    /// 定宽掩码：空槽 '-'，冒号恒在索引 2（cal-widget maskText）。
    public string MaskText => string.Concat(Ch(0), Ch(1), ':', Ch(2), Ch(3));
    private char Ch(int i) => Slots[i] == Empty ? '-' : Slots[i];
    /// 掩码文本里的插入点：槽 0/1 → 0/1，槽 2/3 → 3/4，末尾 → 5。
    public int MaskCaretIndex => Caret <= 1 ? Caret : Caret == 4 ? 5 : Caret + 1;
    public TimeField Field => Caret <= 1 ? TimeField.Hour : TimeField.Minute;
    public TimeInputState WithCaret(int caret) => this with { Caret = Math.Clamp(caret, 0, 4) };

    public TimeInputState TypeDigit(int d)
    {
        if (d is < 0 or > 9 || Caret == 4) return this;                 // 已满：多余按键忽略
        var s = Slots.ToCharArray();
        switch (Caret)
        {
            case 0:                                                       // 小时十位
                if (d <= 2) { s[0] = (char)('0' + d); s[1] = Empty; return New(s, 1); }   // 覆盖时清个位
                s[0] = '0'; s[1] = (char)('0' + d); return New(s, 2);                     // 3..9 → 0d，自动跳段
            case 1:
                if (s[0] == '2' && d > 3) return this;                    // 24..29 忽略
                s[1] = (char)('0' + d); return New(s, 2);
            case 2:
                if (d > 5) return this;                                   // 分钟十位 6..9 忽略（D7）
                s[2] = (char)('0' + d); return New(s, 3);
            default:
                s[3] = (char)('0' + d); return New(s, 4);
        }
    }

    public TimeInputState Backspace()                                    // 删光标前一个非空槽
    {
        if (Caret == 0) return this;
        var s = Slots.ToCharArray();
        var i = Caret - 1;
        if (s[i] == Empty && i > 0 && s[i - 1] != Empty) i--;
        s[i] = Empty;
        return New(s, i);
    }

    public TimeInputState Delete()                                       // 清空光标所在段
    {
        var s = Slots.ToCharArray();
        if (Caret <= 1) { s[0] = s[1] = Empty; return New(s, 0); }
        s[2] = s[3] = Empty; return New(s, 2);
    }

    /// ↑/↓：作用于光标所在段；不完整先补全；默认环绕（23→00、59→00）。
    public TimeInputState Step(int direction, int hourStep, int minuteStep, bool wrap = true)
    {
        var v = (IsEmpty ? FromValue(TimeOnly.MinValue) : Pad()).Value!.Value;
        var h = v.Hour; var m = v.Minute;
        if (Field == TimeField.Hour) h = Adjust(h, direction * Math.Max(1, hourStep), 24, wrap);
        else m = Adjust(m, direction * Math.Max(1, minuteStep), 60, wrap);
        return new TimeInputState($"{h:D2}{m:D2}", Caret);
    }

    /// 失焦/Enter 补全：段内只有一位 → 视为个位前补 0；其余空槽补 0；全空保持全空。
    public TimeInputState Pad()
    {
        if (IsEmpty) return this;
        var s = Slots.ToCharArray();
        for (var i = 0; i < 4; i += 2)
        {
            if (s[i] != Empty && s[i + 1] == Empty) { s[i + 1] = s[i]; s[i] = '0'; }
            else if (s[i] == Empty && s[i + 1] != Empty) s[i] = '0';
        }
        for (var i = 0; i < 4; i++) s[i] = s[i] == Empty ? '0' : s[i];
        return new TimeInputState(new string(s), 4);
    }

    /// 只补当前段（Tab/Shift+Tab 换段前）。
    public TimeInputState PadField()
    {
        var s = Slots.ToCharArray();
        var i = Field == TimeField.Hour ? 0 : 2;
        if (s[i] != Empty && s[i + 1] == Empty) { s[i + 1] = s[i]; s[i] = '0'; }
        return New(s, Caret);
    }

    /// Tab/Shift+Tab：返回 (新状态, 是否留在控件内)。
    public (TimeInputState State, bool StayInControl) Tab(bool forward)
    {
        var padded = FieldHasDigits ? PadField() : this;
        if (forward && Caret <= 1) return (padded with { Caret = 2 }, true);
        if (!forward && Caret >= 2) return (padded with { Caret = 0 }, true);
        return (padded, false);
    }

    /// ←/→：在两段之间移动；已在边缘返回 null（控件吞掉事件但不动）。
    public TimeInputState? MoveCaret(int delta) =>
        delta < 0 ? (Caret >= 2 ? WithCaret(0) : null)
                  : (Caret <= 1 ? WithCaret(2) : null);

    private static int Adjust(int v, int delta, int modulus, bool wrap)
    {
        var n = v + delta;
        return wrap ? ((n % modulus) + modulus) % modulus : Math.Clamp(n, 0, modulus - 1);
    }
    private static TimeInputState New(char[] s, int caret) => new(new string(s), caret);
}
```

> 说明：`Value` 对 `Slots.Contains(Empty)` 用的是 `string.Contains(char)`（.NET 支持）。`Pad()` 对 `--3-` 产出 `0030`、对 `1-3-` 产出 `0130`，与 §3.5 一致。

### 4.7 控件控制器草图（`TimeBox` 关键重写）

```csharp
private TimeInputState _state = TimeInputState.Blank;
private bool _syncing;                       // 控件自己写 Text/Value 时不回灌

static TimeBox()
{
    IsUndoEnabledProperty.OverrideDefaultValue<TimeBox>(false);
    AcceptsReturnProperty.OverrideDefaultValue<TimeBox>(false);
    MaxLengthProperty.OverrideDefaultValue<TimeBox>(5);
}

protected override void OnGotFocus(FocusChangedEventArgs e)
{
    base.OnGotFocus(e);                      // base 在 Tab 进入时会 SelectAll（TextBox.cs:1146-1151）
    _state = _state.WithCaret(0);            // 光标落到小时段
    Render();                                // 顺便清掉 base 的选区
}

protected override void OnLostFocus(FocusChangedEventArgs e)
{
    if (PadOnLostFocus) Commit(_state.Pad());
    base.OnLostFocus(e);
}

protected override void OnTextInput(TextInputEventArgs e)
{
    // 输入法组合期间不收；全角数字归一化；其余一律吞掉（TextBox 默认会把任何字符插进 Text）
    if (string.IsNullOrEmpty(_presenter?.PreeditText) && TryNormalizeDigit(e.Text, out var d))
        Commit(_state.TypeDigit(d), typedDigit: true);
    e.Handled = true;
}

protected override void OnKeyDown(KeyEventArgs e)
{
    if (!string.IsNullOrEmpty(_presenter?.PreeditText)) { base.OnKeyDown(e); return; }
    var handled = true;
    var shift = e.KeyModifiers.HasAllFlags(KeyModifiers.Shift);
    switch (e.Key)
    {
        case Key.Back:   Commit(e.KeyModifiers.HasAllFlags(KeyModifiers.Control) ? TimeInputState.Blank : _state.Backspace()); break;
        case Key.Delete: Commit(e.KeyModifiers.HasAllFlags(KeyModifiers.Control) ? TimeInputState.Blank : _state.Delete()); break;
        case Key.Left:   if (_state.MoveCaret(-1) is { } l) Commit(l); break;
        case Key.Right:  if (_state.MoveCaret(+1) is { } r) Commit(r); break;
        case Key.Home:   Commit(_state.WithCaret(0)); break;
        case Key.End:    Commit(_state.WithCaret(4)); break;
        case Key.Up or Key.Down:
            Commit(_state.Step(e.Key == Key.Up ? +1 : -1,
                               HourStep * (shift ? ShiftMultiplier : 1),
                               MinuteStep * (shift ? ShiftMultiplier : 1), WrapOnStep));
            break;
        case Key.Tab:
            var (next, stay) = _state.Tab(!shift);
            Commit(next);
            handled = stay;                  // 分钟段按 Tab → 不吞，交给焦点导航
            break;
        case Key.Enter:
            Commit(_state.Pad());            // 先补全，再交给窗口 IsDefault 的保存
            handled = false;
            break;
        case Key.V when e.KeyModifiers == KeyModifiers.Control: _ = PasteFromClipboardAsync(); break;
        case Key.C when e.KeyModifiers == KeyModifiers.Control: CopyValue(); break;
        default: handled = false; break;
    }
    if (handled) e.Handled = true; else base.OnKeyDown(e);
}

protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
{
    if (!IsFocused) { base.OnPointerWheelChanged(e); return; }     // 悬停不改值，让正文滚动
    Commit(_state.Step(e.Delta.Y > 0 ? +1 : -1, HourStep, MinuteStep, WrapOnStep));
    e.Handled = true;
}

protected override void OnPointerPressed(PointerPressedEventArgs e)
{
    base.OnPointerPressed(e);                // 拿到焦点与 base 的光标定位
    _state = _state.WithCaret(HitField(e));  // P1 恒为 0（小时）；P3 按点击 x 命中段
    Render();
}

protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
{
    base.OnPropertyChanged(change);
    if (change.Property == ValueProperty && !_syncing)
    {   // 外部（VM）赋值 → 整体替换（null → 空掩码）
        _state = change.GetNewValue<TimeOnly?>() is { } t ? TimeInputState.FromValue(t) : TimeInputState.Blank;
        Render();
    }
    else if (change.Property == TextProperty && !_syncing && (string?)change.GetNewValue != _state.MaskText)
    {
        Render();                            // 自愈：任何绕过 OnTextInput 的写入（上下文菜单粘贴等）都被掩码覆盖
    }
}

private void Commit(TimeInputState next, bool typedDigit = false)
{
    var before = _state.Value;
    _state = next;
    _syncing = true;
    SetCurrentValue(ValueProperty, _state.Value);   // TwoWay 推给 VM；SetCurrentValue 不破坏绑定
    _syncing = false;
    Render();
    if (typedDigit && before is null && _state.Value is not null)
        RaiseEvent(new RoutedEventArgs(CompletedEvent));
}

private void Render()
{
    _syncing = true;
    SetCurrentValue(TextProperty, _state.MaskText);
    SetCurrentValue(CaretIndexProperty, _state.MaskCaretIndex);
    SetCurrentValue(SelectionStartProperty, _state.MaskCaretIndex);
    SetCurrentValue(SelectionEndProperty, _state.MaskCaretIndex);
    _syncing = false;
    PseudoClasses.Set(":empty", _state.IsEmpty);
    PseudoClasses.Set(":incomplete", !_state.IsEmpty && _state.Value is null);
    // P3：重建 PART_MaskText.Inlines（数字 Foreground，'-' 与冒号 PlaceholderForeground）
}

private static bool TryNormalizeDigit(string? text, out int digit)
{
    digit = -1;
    if (text is not [var c]) return false;
    if (c is >= '0' and <= '9') digit = c - '0';
    else if (c is >= '０' and <= '９') digit = c - '０';   // U+FF10..U+FF19 全角
    return digit >= 0;
}

public bool PasteText(string? text)
{
    if (TimeInputState.FromText(text) is not { } s) return false;
    Commit(s);                                // FromValue → 光标 4
    return true;
}
```

### 4.8 Avalonia 12.2.0 行为核对（实现时依赖的事实）

| 事实 | 出处 |
|---|---|
| `TextInputEventArgs` 只有 `string? Text`，`Handled` 来自 `RoutedEventArgs` | `.build/avalonia-src/Avalonia.Base_Input_TextInputEventArgs.cs:4-9` |
| `TextBox.OnTextInput` 未处理时把文本插到光标处并置 `Handled` | `Avalonia.Controls_TextBox.cs:1191-1198`、`:1200-1250` |
| `OnKeyDown` 在 `PreeditText` 非空时直接返回；Tab 只在 `AcceptsTab` 时由 `TextBox` 处理，否则冒泡 | `:1415-1418`、`:1724-1725` |
| `Text` 是 `TextBlock.TextProperty.AddOwner`，默认绑定模式 TwoWay、`CoerceText`、启用数据验证 | `:158-164` |
| Tab/方向键的焦点导航是 `TopLevel` 上的实例处理器，`AddHandler` 默认 `handledEventsToo=false` → 控件置 `Handled` 即可阻止 | `KeyboardNavigationHandler.cs:36`、`:126-146`；`Interactive.cs:30-34` |
| 上下文菜单/`Paste()` 走 `PasteCoreAsync → HandleTextInput`，**不经过 `OnTextInput`** | `Avalonia.Controls_TextBox.cs:1375-1406` |
| `TextInputMethodClientRequestedEvent` 的 `Client` 可写；`TextBox` 在静态构造里用类处理器挂 `_imClient` | `:409-415`；`TICREA.cs:6-12` |
| 无头测试 API：`KeyPress`/`KeyRelease` 只发键事件，**`KeyTextInput(string)` 才是文本输入**，`MouseWheel(point, delta)` | `HeadlessWindowExtensions.cs:49-51`、`:72-79`、`:111-113` |
| `Run`/`TextElement.Foreground`/`InlineCollection.Add`、`IValueProvider`、`ControlAutomationPeer` 存在 | `~/.nuget/packages/avalonia/12.2.0/lib/net10.0/Avalonia.Controls.xml` |

---

## 5. 测试矩阵

### 5.1 解析器单测（`tests/CalDesk.Tests/TimeInputStateTests.cs`，xUnit `[Theory]` 表驱动）

记号：起始 `∅` = `Blank`；`V(hh:mm)` = `FromValue`；"键入 1430" = 依次 `TypeDigit`。光标列省略时为常规推进。

| # | 起始 | 操作 | 掩码 | 光标 | 值 | 备注 |
|---|---|---|---|---|---|---|
| 1 | ∅ | 1 | `1-:--` | 1 | null | |
| 2 | ∅ | 1,4 | `14:--` | 2 | null | |
| 3 | ∅ | 1,4,3 | `14:3-` | 3 | null | |
| 4 | ∅ | 1,4,3,0 | `14:30` | 4 | 14:30 | |
| 5 | ∅ | 9 | `09:--` | 2 | null | 首键 3–9 自动补 0 跳段 |
| 6 | ∅ | 9,3,0 | `09:30` | 4 | 09:30 | "930" 三键流 |
| 7 | ∅ | 2,4 | `2-:--` | 1 | null | 2 后不许 4 |
| 8 | ∅ | 2,3,5,9 | `23:59` | 4 | 23:59 | |
| 9 | ∅ | 0,0,0,0 | `00:00` | 4 | 00:00 | |
| 10 | ∅ | 1,4,6 | `14:--` | 2 | null | 分钟十位 6–9 忽略（D7） |
| 11 | ∅ | 1,2,3,4,5 | `12:34` | 4 | 12:34 | 满位多余键忽略 |
| 12 | ∅ | 1,2,3,⌫,⌫,⌫ | `1-:--` | 1 | null | 逐位回退 |
| 13 | ∅ | 1,2,3,4,⌫×4 | `--:--` | 0 | null | 删空；再 ⌫ 不变 |
| 14 | V(14:30) | ⌫ | `14:3-` | 3 | null | 非编辑态也删（D15） |
| 15 | V(14:30) 光标 0 | 1 | `1-:30` | 1 | null | 覆盖小时，个位清空 |
| 16 | V(14:30) 光标 0 | 1,5 | `15:30` | 2 | 15:30 | 只改小时 |
| 17 | V(15:30) 光标 2 | 4,5 | `15:45` | 4 | 15:45 | 只改分钟 |
| 18 | V(14:30) 光标 4 | 5 | `14:30` | 4 | 14:30 | 满位忽略（D8） |
| 19 | V(14:30) 光标 4 | ↑ | `14:35` | 4 | 14:35 | 分钟步 5 |
| 20 | V(14:30) 光标 4 | Shift+↑ | `14:40` | 4 | 14:40 | ×2 = 10 |
| 21 | V(14:30) 光标 0 | ↑ | `15:30` | 0 | 15:30 | 小时步 1 |
| 22 | V(23:30) 光标 0 | ↑ | `00:30` | 0 | 00:30 | 环绕（D9） |
| 23 | V(14:57) 光标 4 | ↑ | `14:02` | 4 | 14:02 | 分钟环绕不进位 |
| 24 | `14:--` 光标 2 | ↑ | `14:05` | 2 | 14:05 | 先补全再步进 |
| 25 | ∅ 光标 0 | ↑ | `01:00` | 0 | 01:00 | 全空从 00:00 起 |
| 26 | `1-:--` 光标 1 | Tab | `01:--` | 2 | null | 换段前补段，留在控件 |
| 27 | V(14:30) 光标 2 | Tab | `14:30` | 2 | 14:30 | 返回 `StayInControl=false` |
| 28 | V(14:30) 光标 2 | Shift+Tab | `14:30` | 0 | 14:30 | 留在控件 |
| 29 | `14:3-` | Pad | `14:30` | 4 | 14:30 | 失焦补全 |
| 30 | `1-:--` | Pad | `01:00` | 4 | 01:00 | 一位数 = 个位 |
| 31 | `--:--` | Pad | `--:--` | 0 | null | 全空保持 |
| 32 | `--3-` | Pad | `00:30` | 4 | 00:30 | |
| 33 | V(14:30) 光标 0 | Delete | `--:30` | 0 | null | 清当前段 |
| 34 | V(14:30) 光标 4 | ← | `14:30` | 0 | 14:30 | 换段；再 ← 返回 null（不动） |
| 35 | — | `FromText("930")` | `09:30` | 4 | 09:30 | |
| 36 | — | `FromText("09:30")`/`("9:30")`/`(" 9 ")` | `09:00`/`09:30` | 4 | | 复用 `TimeText` |
| 37 | — | `FromText("9:3")`/`("09:30:00")`/`("abc")`/`("")`/`(null)` | null | | | 拒绝 |
| 38 | — | `MaskText.Length == 5` 对任意状态 | | | | 性质测试（对应 `QuickCreateStateTest.kt:172-183`） |
| 39 | ∅ | `Step(-1, …)` 光标 4 | `23:55` | 4 | 23:55 | 全空 ↓ 环绕到 23:55 |

### 5.2 VM 联动测试（移植 `QuickCreateEndTimeTest.kt`，放 `tests/CalDesk.App.Tests/QuickAddTimeLinkTests.cs`，纯 VM 不需要窗口）

| 场景 | 断言 |
|---|---|
| 新建 → 键入开始到完整（`StartTime = 14:30`） | `EndTime == 15:30`（默认 60）、`EndDate == StartDate` |
| 开始键入中途（`StartTime = null`）且结束未手编 | `EndTime == null`（待补全）；再变完整 → 重新预填 |
| 用户改结束（哪怕先置 null）后再改开始 | 结束不随开始变（`_endUserEdited`） |
| 开始 + 默认时长跨日（`23:30` + 60） | `EndDate == StartDate + 1`、`EndTime == 00:30` |
| 全天 → 定时 且 `EndTime == null` | 结束按开始预填 |
| 编辑既有事项：改开始 | 结束不变 |
| 保存：`StartTime == null` | `Error` 含"开始"、`StartTimeInvalid`、未写入存储；`EndTime == null` 同理 |
| 保存：同日 `End <= Start` | 走现有 `EventTimeRange`（顺延次日）；相等 → 按 D14 决定 |
| `25:99` 场景 | 不再可表达；原 `DialogTests.cs:82-88` 改为 `null` 保存被拒 |

### 5.3 无头 UI 测试（`tests/CalDesk.App.Tests/TimeBoxTests.cs`，独立 `Window`；接线后再加 `DialogTests` 用例）

| 测试 | 步骤（Headless API） | 断言 |
|---|---|---|
| 键入 1430 | `box.Focus()`；`window.KeyTextInput("1")…("0")` | `box.Text == "14:30"`、`box.Value == 14:30`、`CaretIndex == 5`、`Completed` 触发一次 |
| 退格 | `window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null)` ×2 | `Text == "14:--"`、`Value == null` |
| Tab 段内 | 键入 `1`，`KeyPress(Key.Tab…)` | `box.IsFocused` 仍为 true、`CaretIndex == 3`、`Text == "01:--"`；再 Tab → `box.IsFocused == false` |
| ↑↓ | `KeyPress(Key.Up…)` / `Shift` | `+5 / +10`；小时段 `+1` |
| 滚轮 | 有焦点 `window.MouseWheel(center, new Vector(0, -1))` | `+5`；移焦后同样操作值不变 |
| 粘贴 | `box.PasteText("930")` / `("abc")` | `09:30` / 不变 |
| 失焦补全 | 键入 `1`,`4`，`other.Focus()` | `Text == "14:00"`、`Value == 14:00` |
| 全角/汉字 | `KeyTextInput("９")`、`KeyTextInput("中")` | `09:--` / 不变 |
| Enter 补全 | 键入 `1`,`4`,`3`，`KeyPress(Key.Enter…)`（接到带 `IsDefault` 按钮的窗口） | 按钮命令收到时 `Value == 14:30` |
| 外部赋值 | `box.Value = new TimeOnly(9, 5)` / `= null` | `Text == "09:05"` / `"--:--"` |
| 自愈 | 直接 `box.Text = "garbage"` | 回到掩码 |
| 主题 | `AppControlsTests` 的输入类主题用例加 `CardTimeBox`（明暗 × S/M/L 的 Background/BorderBrush/FontSize 与 `CardTextBox` 一致） | |
| 接线后（`DialogTests`） | 开始键入 1430 → `vm.EndTime == 15:30` 且 `EndTimeBox.IsFocused`；全天切换隐藏并保留；`invalid`/`rangeinvalid` 类 | 替换/扩展现有 `:60-100` 用例 |

### 5.4 快照

- 重出 `quickadd-Light-M.png`、`quickadd-Light-M-advanced.png`（`SnapshotTests.cs:70-72`），对比：两框宽度不变、文本变 `HH:mm`、无 ToolTip 残留。
- 新增 `quickadd-Light-M-time-editing.png`：开始 `--:--`、结束 `--:--`（清空后）；`quickadd-Dark-L.png`（看 L 字号下 `--:--` 是否仍放得进 64px）。命令：`CALDESK_SNAPSHOT_DIR=$HOME/.cache/caldesk-snapshots dotnet test tests/CalDesk.App.Tests --no-build --filter FullyQualifiedName~Snapshot`（`AGENTS.md`）。
- 快照不断言像素，只做人工看图。

---

## 6. 实施步骤（按 PR）

| PR | 内容 | 改动面 | 门禁 |
|---|---|---|---|
| **PR1 Core 状态机** | `src/CalDesk.Core/TimeInputState.cs`（~170 行）+ `tests/CalDesk.Tests/TimeInputStateTests.cs`（§5.1，~45 例） | 纯新增，不触碰 `TimeText`/`EventTimeRange` | `dotnet test CalDesk.slnx` 全绿；现有核心用例数不变 |
| **PR2a 控件** | `src/CalDesk.App/Controls/TimeBox.cs`（~250 行）；`AppControls.axaml` 增 `CardTimeBox`（P1 版 ~12 行）；`tests/CalDesk.App.Tests/TimeBoxTests.cs`（§5.3 前 11 行）+ `AppControlsTests` 加一例 | 不动 `QuickAdd*`；对话框行为与快照不变 | build 0 警告；`dotnet test` 全绿 |
| **PR2b 接线** | `QuickAddViewModel.cs`（`string`→`TimeOnly?`，~60 行净改动：`:68/:70`、`:142-152`、`:188-202`、`:241-279`、`:281-298`、`:310-325`、`:357-389`）；`QuickAddWindow.axaml`（2 个元素 + xmlns）；`.axaml.cs`（跳焦 1 行）；`DialogTests.cs:72-88` 改用 `TimeBox`/`null`；`QuickAddTimeLinkTests.cs`（§5.2）；`SnapshotTests.cs` 增两张 | 行为变更点：D1–D8、D15 | 全绿 + 快照人工看图 + **winbuild 真机**：Tab 序、Enter 保存、IME（§3.8）、托盘打开预填、混合 DPI 下光标位置 |
| **PR3 打磨** | 弱化占位模板（§4.4 P3，~60 行 XAML）；鼠标点段；右键菜单 复制/粘贴/清空；"次日"提示（VM 属性 + 结束行小字）；自动化 Name/IValueProvider；可选关闭 IME 客户端；可选把 `MinuteStep` 暴露到设置 | 视觉与可访问性 | 全绿 + 快照 + 真机（读屏讲述人、日文 IME） |

PR1/2a 可以并行；2b 依赖两者。若要更快见效，P1 的 `CardTimeBox` 不改模板即可上线，弱化占位完全不影响交互与测试。

---

## 7. 风险与对策

| # | 风险 | 对策 |
|---|---|---|
| 1 | **Tab 处理与焦点导航冲突**：控件吞了 Tab 但焦点仍移动 | `KeyboardNavigationHandler` 是 `TopLevel` 上 `handledEventsToo=false` 的处理器（§4.8），控件置 `Handled` 即可；PR2a 第一条无头测试就验证它 |
| 2 | **IME**：中文/日文输入法在框内起组合、全角数字 | §3.8 三层防护；PR2b 真机验收必测微软拼音 + 搜狗 + 日文；必要时 P3 关闭 IME 客户端 |
| 3 | **绕过 `OnTextInput` 的写入**（上下文菜单粘贴、`TextBox.Paste()`） | 主题置 `ContextFlyout={x:Null}` + `OnPropertyChanged(Text)` 自愈（§4.7） |
| 4 | **VM 类型改动的涟漪** | `grep` 确认 `StartTime/EndTime` 仅 `QuickAddViewModel` 与 App 测试使用；Core 不改；`EventTimeRange` 字符串重载保留 |
| 5 | **Enter 在不完整框内触发保存** | Enter 先 `Pad()` 再冒泡；全空仍为 null → "请输入开始时间" |
| 6 | **跳焦打断用 ↑↓ 调整的用户** | `Completed` 只在"键入第 4 位"触发，↑↓/粘贴不触发；D2 可整体关闭 |
| 7 | **滚轮误改值**（QuickAdd 正文可滚） | 仅焦点态响应 |
| 8 | **P3 叠加层与光标错位**（字号档/DPI） | 两者同 `FontFamily/FontSize/FontFeatures/Padding`；快照覆盖 S/M/L；真机 125%/150% 验收 |
| 9 | **YaHei UI 数字不等宽**导致 `11:11`/`00:00` 宽度微差 | `tnum`；快照量宽度；必要时 `MinWidth` 兜底 |
| 10 | **Core 变更纪律**（`AGENTS.md`：非必要不改核心库） | PR1 纯新增、无行为变化；文案改动放在 VM 预检 |
| 11 | **自动结束清空（D4）与现有体验差异**：用户删开始一位会看到结束变 `--:--` | 与 cal-widget 一致且补全后立即恢复；若不接受可保留旧值（`ApplyDefaultEndFromStart` 现状），只失去"结束与开始对应"的保证 |
| 12 | 快照变化引起误判 | 快照不断言像素；只人工看图 |

---

## 8. 需用户拍板的差异点

| # | 问题 | 推荐 | 备选 |
|---|---|---|---|
| D1 | 获焦后键入：**覆盖当前段**（Windows，`15:30` 里敲 `1`,`6` → `16:30`）还是**清空重录**（cal-widget，必须 4 键） | 覆盖当前段 | 清空重录（实现更简单：获焦光标置 4，首键走 R1） |
| D2 | 开始**输满自动跳到结束** | 是（cal-widget 0.6.0 核心） | 否，只预填不跳焦 |
| D3 | 结束预填时长来源 | 沿用 `DefaultDurationMinutes`（60，设置可配） | 改成 cal-widget 的 5 档枚举 |
| D4 | 开始删成不完整时，**自动预填的结束** | 清空为 `--:--`（cal-widget） | 保留旧值（现状） |
| D5 | **失焦/Enter 补零**（`14:3-`→14:30，`1-`→01） | 补（Windows） | 不补：保持不完整、红框、保存拒绝（cal-widget） |
| D6 | 新建时开始时间 | 保持 CalDesk 预填"下一个半点"（`REQUIREMENTS.md:102`） | 空掩码 `--:--`（cal-widget 0.6.3） |
| D7 | 分钟十位键入 6–9 | 忽略（cal-widget） | 自动 `0d` 并跳段（Windows） |
| D8 | 值已满后再按数字 | 忽略（cal-widget） | 重开分钟段（Windows：`1430`+`5` → 14:05） |
| D9 | ↑↓ 步长与环绕 | 小时 1 / 分钟 5，Shift ×2（2h/10min）；环绕 | 钳制；或步长 1/15 |
| D10 | 滚轮 | 仅焦点态 | 悬停即改 |
| D11 | 粘贴规则 | `TimeText.TryParse`（`930`/`09:30`/`9` 可，`9:3` 拒） | 只取数字位逐位走规则 |
| D12 | **直接键入冒号** | 忽略（冒号由控件维护） | 当作 Tab（跳到分钟段） |
| D13 | 全天时时间框 | 隐藏（现状） | 禁用置灰 |
| D14 | 结束 ≤ 开始（同日） | `<` 顺延次日（现状）+ "次日"提示；**`==` 拒绝**（cal-widget） | 相等也顺延（现状，24h 事件） |
| D15 | 非编辑态完整值上按退格 | 删最后一位并进入编辑（桌面直觉） | 忽略（cal-widget 完整编辑器） |
| D16 | 控件基类 | `TextBox` 派生 | `TemplatedControl` |
| D17 | VM 属性类型 | `TimeOnly?` | 保留 `string` |
| D18 | ToolTip 文案 | "输入数字即可，如 1430；↑↓ 微调" | 去掉 |
| D19 | 获焦光标落点 | 小时段（可覆盖小时） | 末尾 |

另：**是否需要默认时长预填**本身（D3 的前提）——cal-widget 与 CalDesk 现状都预填，本报告建议保留；若用户更想"结束必手输"，去掉 R7 即可，其余规则不受影响。

---

## 附录 A：参考资料索引

- cal-widget：`core/src/main/kotlin/cn/vectory/calwidget/core/domain/QuickTimeInputParser.kt`、`QuickCreateDefaults.kt`；`app/src/main/kotlin/cn/vectory/calwidget/ui/quickcreate/{QuickCreateViewModel,QuickCreateSheet,TimeKeypad}.kt`；`ui/editor/FullEditorScreen.kt`；测试 `QuickCreateInputsTest.kt`、`QuickCreateEndTimeTest.kt`、`QuickCreateStateTest.kt`；`docs/DESIGN.md` §7.2（L279-298）、§11-13（L407-409）；`docs/REQUIREMENTS.md` L28、L70、L117-124；`CHANGELOG.md` L50、L59、L79、L95、L151、L230、L263。git：`a31c791`（首版）→ `1a44698`（Material 3 + 拨盘）→ `0aa744c`（起止同管）→ `da1f1fa`（定宽掩码）→ `754b38f`（空起始 + 去清空键）。
- CalDesk：`AGENTS.md`；`docs/REQUIREMENTS.md` §4.2；`docs/AVALONIA-MIGRATION.md` §7/§12；`src/CalDesk.Core/{TimeText,EventTimeRange}.cs`；`src/CalDesk.App/ViewModels/QuickAddViewModel.cs`；`src/CalDesk.App/Views/QuickAddWindow.axaml(.cs)`；`src/CalDesk.App/Themes/AppControls.axaml`；`tests/CalDesk.App.Tests/{DialogTests,SnapshotTests,AppControlsTests}.cs`；`tests/CalDesk.Tests/{TimeTextTests,EventTimeRangeTests}.cs`。
- Avalonia 12.2.0（本地副本 `.build/avalonia-src/`，上游路径）：`src/Avalonia.Controls/TextBox.cs`、`src/Avalonia.Controls/Presenters/TextPresenter.cs`、`src/Avalonia.Themes.Fluent/Controls/TextBox.xaml`、`src/Avalonia.Base/Input/TextInputEventArgs.cs`、`src/Avalonia.Base/Input/TextInput/TextInputMethodClientRequestedEventArgs.cs`、`src/Avalonia.Base/Input/KeyboardNavigationHandler.cs`、`src/Avalonia.Base/Interactivity/{RoutedEvent,Interactive}.cs`、`src/Headless/Avalonia.Headless/HeadlessWindowExtensions.cs`。
