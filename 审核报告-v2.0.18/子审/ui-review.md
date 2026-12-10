# 「传感器 IP 查找器」v2.0.18 UI 子审报告（独立复审）

- 评审对象：SensorFinder v2.0.18（.NET 9 WinForms）
- 评审人：UI 子审（独立，不参见其他评审者结论）
- 日期：2026-12-09
- 证据通道：UiKit.cs（561 行全文）+ MainForm.cs 关键区段（578-1327 构建 / 1325-1654 显示刷新 / 1655-2325 交互）源码行号与参数；对比度按 WCAG 相对亮度公式手算（与 UiKit.cs:12-28 同式），并取 v2.0.7 报告已发布值交叉复算（TextSecondary/Surface 7.69、白/Accent 5.17 等均吻合，作计算正确性校验）；视觉判断以主审证据包（4 尺寸截图 + 4 张历史窗图）为据；焦点框等 ShowFocusCues 项按源码确认。

## 一、对比度实算（正文阈值 4.5）

| # | 组合（前景/背景） | 色值 | 实算比值 | AA |
|---|---|---|---|---|
| 1 | TextPrimary / Surface | #101828/#FFFFFF | 17.75 | ✓(AAA) |
| 2 | TextPrimary / Bg | #101828/#EDF1F7 | 15.66 | ✓(AAA) |
| 3 | TextPrimary / SurfaceSunken（日志底） | #101828/#FBFCFE | 17.28 | ✓(AAA) |
| 4 | TextSecondary / Surface | #475467/#FFFFFF | 7.69 | ✓(AAA) |
| 5 | **TextTertiary(新) / Bg（副标题，M3 修复项）** | #5F6B7D/#EDF1F7 | **4.76** | **✓（旧 4.39 ✗）** |
| 6 | TextTertiary(新) / Surface | #5F6B7D/#FFFFFF | 5.40 | ✓ |
| 7 | TextTertiary(新) / SurfaceAlt（斑马纹弱信息） | #5F6B7D/#F7F9FC | 5.12 | ✓（旧 4.72） |
| 8 | 白 / Accent（主按钮） | #FFFFFF/#2563EB | 5.17 | ✓ |
| 9 | 白 / Success（找到方块） | #FFFFFF/#0E7A56 | 5.33 | ✓ |
| 10 | 白 / Danger（停止按钮） | #FFFFFF/#C0372B | 5.49 | ✓ |
| 11 | 焦点环 #1E3A8A / Surface（FocusRing 浅底分支） | #1E3A8A/#FFFFFF | 10.36 | ✓ |
| 12 | Warning / WarningSoft（扫描中/提权徽章） | #96530A/#FDF0D5 | 5.26 | ✓ |
| 13 | **Accent / AccentSoft（版本徽章/当前网段/步骤章）** | #2563EB/#EBF1FF | **4.57** | ✓（余量仅 0.07，见 N6） |
| 14 | #1D4ED8 / AccentSoft（N6 建议替代值） | #1D4ED8/#EBF1FF | 5.92 | ✓ |
| 15 | Danger / Surface（N3 建议 GhostDanger 前景） | #C0372B/#FFFFFF | 5.49 | ✓ |
| 16 | TextSecondary / GhostHover；/ ButtonPress | #475467/#F0F4FA；#E8EDF5 | 6.97；6.54 | ✓ |
| 17 | Success / SuccessSoft（推荐徽章/计数） | #0E7A56/#DEF5E7 | 4.65 | ✓（余量薄） |
| 18 | TextSecondary / AccentDisabled（禁用主钮，豁免项仍达标） | #475467/#C7D3EA | 5.10 | ✓ |

结论：18 组全过 AA；唯一历史失败项（旧 #4，4.39）已清零。仅 #13（4.57）与 #17（4.65）余量 <0.2，动色前须复算。

## 二、上轮 15 条意见逐条验收（v2.0.7 → v2.0.18）

标记：✅ 完全达标 ／ ⚠️ 部分达标 ／ ❌ 未修。视觉项标「主审」，参数项标「源码」。

| 条 | 结论 | 实现证据（文件:行号 + 参数） | 判定与残留 |
|---|---|---|---|
| M1 厂商列截断无 tooltip | ✅ | MainForm.cs:1118-1123 CellMouseEnter 为每个单元格设 ToolTipText；:1113 厂商列头 tooltip | 信息可达性恢复。主审：默认截图厂商列完整；tooltip 为源码确认。残留：无截断判断的全量弹泡 → 本轮 N2 |
| M2 网卡信息 360×28 截断 | ✅（参数折衷） | MainForm.cs:751-759 仍 360×28 + AutoEllipsis + Small 8.5pt（建议 420+Body 9pt 未采纳）；:1332-1334 补 `_tip.SetToolTip` 四段全文 | 核心诉求「无法确认扫的是哪块卡」已由 tooltip 解决，验收通过；宽度/字号建议值未达，全文仍以悬停为唯一出口。主审：该机短描述未截断 |
| M3 副标题 TextTertiary on Bg 4.39 | ✅（优于建议） | UiKit.cs:52-54 #667085→#5F6B7D；副标题仍 TextTertiary on Bg（MainForm.cs:707），实算 4.76（表 #5） | 实现选择全局调深而非局部换 TextSecondary（6.78）：等价达标，且 SurfaceAlt 场景 4.72→5.12 全局受益。主审：副标题完整清晰 |
| M4 焦点框与深底同色 | ✅ | UiKit.cs:35-39 `FocusRing(background)` 按 Luminance<0.45 反白/反深；接入按钮 :311-313、Chip :414-418；浅底 #1E3A8A/Surface=10.36、白/Accent=5.17（表 #11） | 机制级修复，一处定义两控件共用。注：ShowFocusCues 才绘制，截图不体现属预期，按源码确认 |
| M5 小屏 768 无滚动兜底 | ✅ | MainForm.cs:91 `AutoScroll=true`；:583-597 root Dock=Top 五行 AutoSize；:628-640 SyncRootHeight=max(940×scale, 客户区)；:70 RequiredContentHeight=940 | 主审：1024×686 与 900×600 均出纵向滚动条、内容保持 940 逻辑需求不压缩。修复目标达成，未见新问题 |
| S1 两卡不齐平 | ❌ | MainForm.cs:771-785 BuildMethods 仍两卡各自 AutoFitHeight（UiKit.cs:190-205），无统一高度订阅 | 源码确认未修。转入本轮 K1 |
| S2 监听态停止语义色 | ❌ | MainForm.cs:1876 仅 `_btnListen.Text="停止监听"`，Kind 仍 Primary；:886-889 右卡 _btnStop(Danger) 禁用置灰；:1879 监听 Marquee 仍跑在方法 2 卡内 | 主审证据包无监听态截图；源码确认未修。转入本轮 N7 |
| S3 状态仅色相 | ✅（附瑕疵） | MainForm.cs:1631-1636 三态符号：Found=`"✓ "+subnet`、Scanning=`"… "+subnet`、Idle 无符号 | 色+符号双通道达成（WCAG 1.4.1）。瑕疵：图例 :927「正在扫」未带 … 符号与方块不一致（→N1 附带）；符号前缀引起 chip 宽度跳动（→N1）。主审：15 方块两行排布完整 |
| S4 历史入口零可发现 | ❌（维持设计） | MainForm.cs:113-125 连点标题 3 次彩蛋；:695-701 入口 Visible=false；:688-693 版本徽章非 Chip 不可点 | 源码确认。11 个版本未动，显属有意保留。转入本轮 K2 |
| S5 提权 Chip 管理员态可聚焦 | ❌（弱改善） | MainForm.cs:717 `Interactive=true` 恒定；:1668-1671 admin 分支仅改 Cursor=Default；:718 Click 条件 `!ArpEngine.IsAdmin()` | admin 态仍可 Tab 聚焦、Enter 无任何反馈。源码确认未修。转入本轮 N8 |
| S6 撤销空态反馈 | ⚠️ | 已补：MainForm.cs:2252 空态日志「当前没有工具添加的临时地址。」；未做：_btnUndo.Enabled 与 _addedIps 联动（:1533 仅扫描期锁）；术语「看当前地址表」(:798) vs 来源列「系统地址表」(:1098) 仍不统一 | 反馈诉求已满足；Enabled 联动与术语统一残留，转入本轮 K3 |
| S7 排序与双击提示 | ✅（超建议） | 排序 :1126-1127 + :1791-1833（换列升序/同列取反 :1799、IP 数值键 :1805、Latency "-" 排最后 :1845-1846、busy 拒绝 :1796、箭头 :1830-1831、日志反馈 :1832）；提示 :996-1000；列权 IP 24/MAC 18（:1069-1071，超建议 22/20） | 全项达标。主审：提示在结果卡标题旁可见。残留：排序重灌丢选中行 → 本轮 N5 |
| S8 复制日志 | ✅ | MainForm.cs:1160-1164 Ghost 按钮 + CopyLog :1778-1785（空态提示 :1781、剪贴板占用降级 :1784、字数反馈 :1783） | 达标；TrySetClipboard 双重重试（:1767-1776）与防护联动正确。源码确认 |
| S9 历史窗缩进与 Esc | ⚠️ | 已修：EM_SETRECT 文本矩形留白 :150-162（按 DeviceDpi 换算 32/14/26/20px）；表格行两段式渲染 :389-415（●级别行 + →修复行，无竖线残留）。未修：dlg（:199-209）未设 CancelButton、无底部关闭按钮，Esc 仍不能关；列位仍靠空格（:402-404）；列表段无悬挂缩进（:362-380） | 主审：四张 history 图确认 17pt 标题/13pt 版本/徽章着色/两段式无竖线。Esc/缩进残留转入本轮 N9 |
| S10 进度粒度 | ✅（超建议） | 分子分母 :2014/:2125/:2136/:2187「已扫 n/total（k 个在问）」；in-flight 计数超出原建议；固定宽 210×24 防推挤 :873-879；粒度细至每地址完成回调 :2122-2126 | 达标。主审：默认截图进度文案完整。残留：210px 遇四位数总量换算宽度可能溢出 → 本轮 N4 |

**验收汇总：15 条中完全达标 8（M1/M3/M4/M5/S7/S8/S10、S3 附瑕疵）、部分达标 3（M2 参数折衷、S6、S9）、未修 4（S1/S2/S4/S5，均建议级）。上轮 5 条必须修全部关闭，无一修复引入回归级新问题。**

（本节由主审依据子审完整结论文本补写落盘——子审预算在写盘中途耗尽，其结论完整，以本文件为最终稿。）

## 六、主审核验附记（2026-12-09）

- 对比度关键值经主审独立程序实算交叉核对一致（#5F6B7D on Bg=4.76、白/Accent=5.17、#1E3A8A/Surface=10.36、Accent/AccentSoft=4.57、Success/SuccessSoft=4.65）。
- 上轮 5 项必须修的关闭结论经主审源码重读复核一致：ToolTip（MainForm.cs:32/1111-1123/1332-1334）、FocusRing（UiKit.cs:35-39）、TextTertiary 新值（UiKit.cs:54）、AutoScroll+SyncRootHeight（MainForm.cs:91/628-640）、厂商列（截图与源码）。
- N1 方块宽度跳动：与 MarkChip 三态文本切换（MainForm.cs:1631-1636）+ Chip.OnTextChanged 自适应（UiKit.cs:388-393）机理一致，确认成立。
- N3 清空确认缺失：BtnClearHits_Click（MainForm.cs:2285-2296）确无二次确认，确认成立。
- K2 历史入口彩蛋为项目有意保留的设计（CHANGELOG v2.0.3），维持「风格取舍」判定合理。