# UI 独立评审 — 传感器 IP 查找器 v2.0.7（.NET 9 WinForms）

评审人：UI 子审（独立）｜日期：2026-11-23｜用户画像：工业现场工程师，网线直连找 IP。
证据通道：empty_clean.png / demo_clean.png 仅用于文字存在性与截断判断（PrintWindow 有水平回绕伪影，不作几何依据）；main_default_history.png 为更新历史对话框唯一可信视觉证据；几何结论一律取源码参数 + 主审 --layout 事实。空态文字与日志首行经主审像素实测完整存在，不计缺陷。

## 一、WCAG 对比度实算（Theme 色值，sRGB 相对亮度公式，正文阈值 4.5）

| # | 组合（前景/背景） | 色值 | 比值 | AA |
|---|---|---|---|---|
| 1 | TextPrimary / Surface | #101828/#FFFFFF | 17.75 | ✓(AAA) |
| 2 | TextSecondary / Surface | #475467/#FFFFFF | 7.69 | ✓(AAA) |
| 3 | TextTertiary / Surface | #667085/#FFFFFF | 4.97 | ✓ |
| 4 | TextTertiary / Bg（副标题） | #667085/#EDF1F7 | **4.39** | **✗** |
| 5 | 白字 / Accent（主按钮） | #FFFFFF/#2563EB | 5.17 | ✓ |
| 6 | 白字 / Success（找到方块） | #FFFFFF/#0E7A56 | 5.33 | ✓ |
| 7 | 白字 / Danger（停止按钮） | #FFFFFF/#C0372B | 5.49 | ✓ |
| 8 | Warning / WarningSoft（扫描中/提权） | #96530A/#FDF0D5 | 5.26 | ✓ |
| 9 | TextSecondary / AccentDisabled（禁用主钮） | #475467/#C7D3EA | 5.10 | ✓（禁用本可豁免） |
| 10 | Success / SuccessSoft（推荐徽章/计数） | #0E7A56/#DEF5E7 | 4.65 | ✓（余量薄） |
| 11 | Accent / AccentSoft（版本号/当前网段） | #2563EB/#EBF1FF | 4.57 | ✓（余量薄） |
| 12 | TextTertiary / SurfaceAlt（斑马纹弱信息） | #667085/#F7F9FC | 4.72 | ✓ |

结论：12 组关键组合 11 组过 AA，体系整体过硬；唯一失败是 #4（见 M3）；#10/#11 余量 <0.1，改色时须复算。

## 二、评审意见（20 条）

### 必须修（5）

**M1 厂商列长兜底串截断且无提示。** 证据：demo_clean.png 厂商列实见「未识别（可按 M…」「Raspberry P…」省略号；MainForm.cs:953 FillWeight=21/MinWidth=150，全项目无 ToolTip（主审实测）。机理：把操作指引塞进数据单元格，21% 列宽必然装不下，DGV 截断后信息不可达。改法：CellFormatting 中 Vendor 以「未识别」开头时 e.Value 改短词「未识别」并 e.FormattingApplied=true，同时给该单元格 ToolTipText=原完整串（显式 _grid.ShowCellToolTips=true）；「按 MAC 前三位自查」指引改为启动日志一次性输出。

**M2 网卡信息固定 360×28 + AutoEllipsis，无 ToolTip。** 证据：MainForm.cs:652-659；empty_clean.png 实见「Intel(R) Wi-Fi 6 AX101 · 192.168.0.…」，多 IP 时接口号被吞；--layout 证实 360×28。机理：网卡描述+IP 列表长度不可控，截断后用户无法确认扫的是哪块卡——这是本工具第一决策信息。改法：新增共享 ToolTip（InitialDelay=300, AutoPopDelay=15000），UpdateNicInfo（MainForm.cs:1185）同步 SetToolTip 全文；字号 Small→Body（9pt，IP 不该用全界面最小字）；宽度 360→420。

**M3 副标题对比度 4.39 不达 AA。** 证据：MainForm.cs:605-610，TextTertiary(#667085) on Bg(#EDF1F7)，Small 8.5pt；表 #4 实算 4.39<4.5。机理：三级灰放在浅灰底而非白底，小字号下现场强光环境不可读。改法：该行 ForeColor 改 Theme.TextSecondary(#475467)，Bg 上实算 6.78；一行改动，不动色板。

**M4 深色按钮上的键盘焦点框与底色同色，完全不可见。** 证据：UiKit.cs:266-271 焦点笔恒为 Theme.Accent，Primary 底色恰为 Accent（UiKit.cs:230），Danger 深红上蓝点线也近不可辨。机理：键盘用户 Tab 到「开始监听/开始扫描」时看不到焦点（WCAG 2.4.7）。改法：`new Pen(_kind is BtnKind.Primary or BtnKind.Danger && Enabled ? Theme.TextInverse : Theme.Accent, 2)`，白框 on Accent 实算 5.17 达标。

**M5 768 高工控屏上结果区被压到不可用，无滚动兜底。** 证据：MainForm.cs:63-72 注释自认「低于 940 结果区会被压到不可用（空状态文字被挤成 1px）」，MinimumSize 钳到工作区高；root（MainForm.cs:514-527）无 AutoScroll。机理：1366×768 现场本工作区约 728 逻辑高 < 940，五段纵排约 861px 必裁。改法：root.AutoScroll=true，且当 wa.Height < 940*s 时把 RowStyles[4] 由 Percent 改 Absolute(420)（结果卡最小可用高，_log.MinimumSize=130 已保底），超高出滚动条而非压缩。

### 建议优化（10）

**S1 两方法卡底边不齐平。** 证据：--layout 事实：左卡 5 行、右卡 6 行+8px 进度条，各自 AutoFitHeight（UiKit.cs:158-173；MainForm.cs:690/713）。机理：并排卡片参差破坏网格节奏。改法：BuildMethods 订阅 methods.Layout，取两卡 AutoFit 需求高度最大值统一赋 Height（以右卡为准），左卡余量留底部。

**S2 监听态停止语义色不一致 + 进度条归属错位。** 证据：MainForm.cs:1538 监听中 _btnListen 仅改文字「停止监听」仍 Primary 蓝；右卡红色 _btnStop 保持禁用；监听的 Marquee 却跑在方法 2 卡内（1540）。机理：同一「停止」动作两种色彩语义，灰停止钮误导。改法：监听中 _btnListen.Kind=BtnKind.Danger，finally 还原 Primary；监听时把 _progress 临时 Reparent 到左卡或隐藏右卡进度。

**S3 「正在扫」与「待扫」仅靠色相区分。** 证据：MainForm.cs:1424-1429，Scanning=黄底/Idle=灰底，文字相同；Found 有 ✓（好）。机理：红绿色盲下黄/灰亮度接近（0.880 vs 0.946），状态不可辨（WCAG 1.4.1）。改法：Scanning 态 chip.Text="▶ "+subnet，图例同步「▶ 正在扫」，与 ✓ 前缀体系对齐。

**S4 更新历史入口零可发现性。** 证据：MainForm.cs:93-106 需 3 秒连点标题 3 次，无任何视觉提示；版本号 Chip 不可点。机理：现场工程师不可能发现彩蛋。改法：_lblVersion.Interactive=true（UiKit 已支持键盘），单击即 ShowHistory；彩蛋保留为别名。

**S5 管理员态提权 Chip 仍可聚焦但点击无动作；提权后果未预告。** 证据：MainForm.cs:618-619 Interactive 恒 true，admin 时 Click 条件不满足；Elevate（1476-1478）重启进程丢结果表，Chip 文案「点此提权」未提示。改法：RefreshNics 里 admin 时 _lblAdmin.Interactive=false；非管理员文案改「⚠ 非管理员 · 点此提权（将重启本工具）」。

**S6 「撤销临时地址」空态可点但无可见反馈；术语不齐。** 证据：MainForm.cs:1713 无临时地址时仅写日志；按钮「看当前地址表」vs 来源列「系统地址表」。机理：点了没反应像坏了。改法：_addedIps 变化时同步 _btnUndo.Enabled=_addedIps.Count>0；按钮文案统一「读系统地址表」。

**S7 结果表不可排序、双击复制不可发现、IP 权重低于 MAC。** 证据：MainForm.cs:1159 SortMode.NotSortable；987 CellDoubleClick→CopyIp 无提示；948-950 IP=20/MAC=22。机理：多设备时无法按来源/响应筛找；主键列反而窄。改法：FillWeight IP 22/MAC 20；HeaderMouseClick 手动重排 BindingList 后 ResetBindings（BindingList 不支持自动排序）；空态文案尾加「双击行可复制 IP」。

**S8 日志无复制/导出入口。** 证据：MainForm.cs:1003-1019 标题行仅两个 Label；TextBox 只读。机理：现场排障要把日志贴进工单，只能手选。改法：logTitle 加 MakeButton("复制日志", BtnKind.Ghost)，Click→Clipboard.SetText(_log.Text)。

**S9 历史对话框：折行无悬挂缩进、列位靠空格、Esc 不能关。** 证据：main_default_history.png 实见「关键认知…」折行段顶回左缘与 • 同列；「严重 MainForm.cs …」各行描述起点参差；无底部关闭按钮；MainForm.cs:179-189 未设 CancelButton。改法：列表段用 SelectionBullet=true（RTB 原生悬挂缩进）或 SelectionIndent=14*s；级别行改固定 SelectionIndent 分两段；底部 Dock=Bottom Panel 高 56 放右对齐「关闭」按钮并设 dlg.CancelButton。

**S10 扫描进度粒度粗、无分子分母。** 证据：MainForm.cs:1652 每 40 地址才更新，254 地址网段约 6 次跳变；SetCurrent 只有网段序号。机理：长网段扫描时进度条长时间静止像卡死。改法：n%40→n%16；同回调里 _lblPlan.Text 追加「已扫 n/total」。

### 风格取舍（5）

**T1 字号 10 档过密。** 证据：UiKit.cs:54-79 共 21 个共享字体，字号 8.5/9/9.5/10/10.5/11/12/13/15/17。9 vs 9.5 vs 10 肉眼难分。可收敛 6 档：8.5/9/10.5/12/15/17（9.5→10、11→10.5、13→12）。最小 8.5pt 在 175% 下物理约 20px 可读、96dpi 约 11px 偏小，现仅用于辅助信息可接受（网卡信息除外，见 M2）。

**T2 间距未完全落 4px 基线。** 证据：MainForm.cs:548 header 下边距 18 vs 卡间 16（627/676/794）；1093 InfoBlock 上边距 10。改 18→16、10→12 即全网格对齐；收益小，随手改。

**T3 原生输入控件与自绘体系质感脱节。** 证据：MainForm.cs:747 _txtCustom FixedSingle 系统深灰边 vs Theme.Border #E3E9F2；CheckBox/ComboBox 系统蓝。取舍：自绘 CheckBox 成本高可保留；TextBox 建议包一层 BackColor=Border、Padding=1 的 Panel，内框 BorderStyle.None，一处改动统一质感。

**T4 空态 45% 高度纯文字略空。** 证据：MainForm.cs:864/994；empty_clean.png 文案完整（非缺陷）。两行双路径文案已合格；若加引导可用淡色自绘图标，Label 体系内加图需换自绘控件，成本/收益一般，可不做。

**T5 圆角与尺寸令牌残留内联。** 证据：UiKit.cs:496 Logo 圆角 13、MainForm.cs:1092 InfoBlock Radius=9 未入 Theme；360/220/40/38/130 等尺寸散落。色值治理已达标（UiKit.cs:41-48），建议补 Theme.RadiusSm=9、RadiusLogo=13 与尺寸常量区，非紧迫。

## 三、做得好（6）

1. **语义色板对比度整体过硬**：白字 on Accent/Success/Danger = 5.17/5.33/5.49，禁用态仍 5.10（UiKit.cs:26-39，表 #5-9 实算），禁用态不豁免也达标，少见。
2. **状态与颜色解耦 + ✓ 前缀**：ChipState 独立于配色（UiKit.cs:305-308），Found 方块「✓ 192.168.1」文字+颜色双通道（MainForm.cs:1403-1408/1430，demo_clean.png 实证），色盲对关键态可达。
3. **日志阅读工程扎实**：上翻不被拉底（EM_LINESCROLL 差值回滚，MainForm.cs:1249-1286）、滚动条滞后阈值防震荡（1289-1307）、9.5pt 等宽+时间戳（1255），截图日志行完整清晰。
4. **微文案面向现场**：「把传感器断电 10 秒再通电」「设备通电时会主动喊出自己的地址」（MainForm.cs:693/1545），错误提示自带正确示例（1377），零术语门槛。
5. **高 DPI 工程正确**：PrimaryDpiScale 物理像素换算+工作区钳制（MainForm.cs:63-72）、EM_SETRECT 按 DeviceDpi 换算留白（130-142）；历史窗口 175% 可信截图标题/副标题无重叠、层级（17/13/10.5/10pt）分明。
6. **资源与键盘细节**：共享字体 HashSet 防误 Dispose、Chip.Bold 防 GDI 泄漏（UiKit.cs:81-88/329-335）；Chip.Interactive 的 IsInputKey+Enter/Space、ShowFocusCues 才画虚框符合 Windows 惯例（UiKit.cs:265-271/379-392）。

## 四、分布与必须修摘要

三级分布：**必须修 5 ／ 建议优化 10 ／ 风格取舍 5**（共 20 条）。

必须修摘要：M1 厂商列截断无 tooltip（改短词+单元格 ToolTipText）；M2 网卡信息 360×28 截断无 tooltip（共享 ToolTip+9pt+420 宽）；M3 副标题 4.39<4.5（改 TextSecondary，6.78）；M4 深色按钮焦点框同色隐形（深底改白框）；M5 768 高屏结果区不可用（AutoScroll+结果行 Absolute 420 兜底）。五项均为小改动，全部在现有 WinForms 自绘体系内可落地，无需重构。