# 工作区与设置的文字和配色规范

月、周、日、列表、右侧待办和收缩议程共用一套阅读层级。用户在设置里更改字号或主题后，已打开的视图也应随之更新。设置页的分区、字段和说明沿用同一规则。

## 字体与层级

Windows 11 的[排版指南](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/typography)以 14 为正文基准、12 为说明文字基准，同级强调使用半粗体。CalDesk 沿用 [AppFont](../src/CalDesk.App/App.axaml) 指定的 Microsoft YaHei UI，中文和数字一起排版。中档正文取 14，辅助文字取 13，便于阅读时间和日期。

| 用途 | 动态资源 | 小 / 中 / 大（DIP） | 示例 |
| --- | --- | --- | --- |
| 标题 | `FontHeader`，半粗体 | 15 / 16 / 18 | 居中日期导航、待办栏标题、设置分区 |
| 正文 | `FontBase`，常规 | 13 / 14 / 16 | 日程与待办标题、日期、视图切换、设置字段 |
| 同级强调 | `FontBase`，半粗体 | 13 / 14 / 16 | 当前选项、分组名称、今天的日期 |
| 辅助信息 | `FontBody`，常规 | 12 / 13 / 15 | 时间刻度、截止日期、数量、同步时间、设置说明 |

字号由 [小](../src/CalDesk.App/Themes/FontSizes.S.axaml)、[中](../src/CalDesk.App/Themes/FontSizes.M.axaml)、[大](../src/CalDesk.App/Themes/FontSizes.L.axaml) 三份字典提供。表中数值用于核对，控件只引用资源。优先在共同父级设置字体和正文字号，显式检查带控件主题的按钮是否覆盖继承值。XAML 使用 `DynamicResource`，代码生成的控件用 `Bind` 和 `GetResourceObservable`。避免在各视图设置局部字号、缩放系数或单独的字体。

## 视图排版

- **月**　日程名称使用正文，日期和「+N」独占表头。按可用高度容纳完整单行，长标题尾部省略，额外日程计入「+N」。放大字号后优先减少可见行数，保留日期和相邻周的空间。
- **周、日**　同一条日程在时间轴与全天区使用相同的正文字号。时间刻度、星期和「全天」作为辅助信息，日期作为正文。短日程保持原始时间位置，标题放不下时提供完整提示。
- **列表和待办**　标题左对齐，时间和状态靠右。日历色标与复选框占相同的前导列。以可见勾选框、标题文字行框和右侧提示的垂直中心检查对齐。折叠箭头使用独立等宽槽，切换方向时分组名称起点保持不变。
- **窗口与设置**　标题栏的底色、分隔线延伸到窗口内边缘，右侧同步图标和状态位于窗口按钮之前，长状态省略并通过悬停显示全文，操作按钮与文字通过内边距留白。设置页允许说明文字换行，长内容可滚动。

## 配色

依照 Windows 的[色彩指南](https://learn.microsoft.com/en-us/windows/apps/design/style/color)，从[浅色](../src/CalDesk.App/Themes/Palette.Light.axaml)和[深色](../src/CalDesk.App/Themes/Palette.Dark.axaml)主题按用途取色。

| 用途 | 资源配对 |
| --- | --- |
| 主体与标题栏 | 内容区用 `SurfaceBrush`，上下栏用 `HeaderBrush`，分隔用 `BorderBrush` |
| 主要和次要文字 | 正文用 `ForegroundBrush`，辅助信息用 `MutedForegroundBrush`，避免叠加透明度 |
| 选择与强调 | 浅强调底 `AccentSoftBrush` 配 `AccentTextBrush`，实色底 `AccentBrush` 配 `OnAccentBrush` |
| 异常与提醒 | 冲突或逾期用 `DangerBrush`，提醒用 `WarningBrush`，保留可读的状态文字 |

日历来源色随数据变化。月、周、日的色块通过 [WorkspaceColor](../src/CalDesk.App/Views/WorkspaceColor.cs) 选取不透明底色和对比度较高的黑字或白字，列表只给色标着色。保留来源名称的查看入口，避免用户单靠颜色区分来源。

## 验收

1. 在同一窗口连续切换小、中、大字号及浅、深主题。检查四种视图、右栏、收缩窗和设置。既有文字与随后创建的文字应使用同一档位。
2. 用长中文标题、跨年日期、密集月格和无日期待办检查窄窗与大字号。确认标题不跨行侵入相邻项，折叠时文字不横跳，复选框与标题居中。
3. 按 [Windows 可访问文本要求](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/accessible-text-requirements)核对可读文字与实际底色的对比度，目标至少 4.5∶1。切换主题后复核选中、悬停、来源色和警告状态，透明层应先与背景合成再计算。
