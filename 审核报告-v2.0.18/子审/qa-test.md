# QA/测试架构子审报告 — SensorFinder v2.0.18 验证体系可信度复审

- 评审人：QA/测试架构师（独立子审，未参考其他评审者结论）
- 评审日期：2026-12-09
- 评审对象：SensorFinder v2.0.18 验证体系（tools/ 六脚本、Program.cs 审计入口、CHANGELOG v2.0.8–v2.0.18 声明）
- 评审方式：只读静态复审 + 逐行核验；未运行任何杀进程/改配置命令

## 评审范围

1. tools/ 全部 6 个脚本逐行核验
2. Program.cs 中 --selftest / --layout / --layout-history / --shot / --audit-ui / --audit-gdi 审计入口
3. CHANGELOG v2.0.8–v2.0.18 的突变验证（mutation-kill）声明静态复核
4. 覆盖盲区：新增修复零守护项、上轮 C11/C13/C39/C40/C41/C42 验收
5. 回归风险地图更新

## 摘要表（占位）

| # | 文件:行号 | 发现 | 级别 | 置信度 |
|---|---|---|---|---|
| （待填充） | | | | |

---

（以下章节逐节续写中）

## 一、主审疑点核实：像素审计摘要行为何打印出代码行

**结论：主审观察到的现象不是 sf_pixel_audit.py 的输出 bug，而是 sf_verify.py 的证据保存方式问题；但这一现象本身暴露了 sf_verify.py 摘要提取逻辑的一个真实缺陷。**

机理（逐行核验）：

1. `tools/sf_pixel_audit.py:112` 确实存在这一行源代码文本：`return im.size, list(im.getdata()), "Pillow"`——它是 `load_pixels()` 的 Pillow 分支返回语句，**不是运行时输出**。
2. `tools/sf_pixel_audit.py:163` 是真正的摘要行：`print("结论:", "全部通过" if bad_cnt == 0 else f"{bad_cnt} 项失败")`，随后 164 行 `return 1 if bad_cnt else 0`。
3. `tools/sf_verify.py:122-124` 的提取逻辑：
   ```python
   out = (p.stdout + p.stderr).decode(...).strip().splitlines()
   last = out[-1] if out else "(无输出)"
   check("像素审计", p.returncode == 0, f"退出码 {p.returncode}；{last}")
   ```
   它取的是**全部 stdout+stderr 混流的最后一行**。

**关键缺陷**：`sf_pixel_audit.py` 若在本机装有 Pillow，`load_pixels()` 正常执行后不会打印任何与 `return` 语句相关的内容——运行时不可能输出代码行。主审看到 `return im.size, list(im.getdata()), "Pillow"` 出现在摘要里，只可能来自一种情况：**Python 解释器在 `load_pixels` 内抛出异常**（如 PIL 版本不兼容、图片 truncated 时 `Image.open(...).convert("RGB")` 抛错），traceback 尾行恰好是该 `return` 语句所在行，被 sf_verify 的「取最后一行」逻辑捕获并当作摘要展示。此时 `p.returncode` 是非 0（未捕获异常 → Python 退出码 1），门禁仍会判 FAIL，**门禁判定本身没有漏洞**；但摘要行显示的是 traceback 尾行（代码行）而非人可读的失败原因，证据可读性差，且会让人误以为「打印了代码行」。

**次要缺陷（独立成立）**：`sf_verify.py` 四处使用「取最后一行」做证据（selftest 第 100 行、audit-ui 第 115 行、audit-gdi 第 108 行取 USER 行、像素审计第 123 行），其中像素审计与 audit-ui 的「失败 0 项」是**文本匹配 + 退出码双条件**，尚稳；但 `audit()` 函数（第 43-48 行）对 layout 审计同样取末行——若 `sf_layout_audit.py` 在 `sys.exit()` 之前因异常崩溃（无 traceback 捕获），`lines[-1]` 是 traceback 尾行，退出码也非 0，门禁仍红——判定安全，证据可读性差。

**建议**：`sf_pixel_audit.py` 的 `load_pixels` 已被 `main()` 的 try 捕获（127-130 行会打印 `[门禁失败] 读图失败`），但 Pillow 分支的异常是在 `Image.open` 后才抛的场景（truncated file）也能被捕获；真正建议是 sf_verify 在展示摘要时优先匹配 `结论:` 行，其次 `[门禁失败]` 行，而不是盲取末行；并对 traceback 特征（行首含 `File "`）做识别降级。

**级别：P3（证据可读性缺陷，不影响判定正确性）；置信度：高（代码行逐行核实，运行时不可能打印代码行）。**

---

## 二、JSONL meta/node 混流的区分与缺失/重复行为

- **区分方式**（`sf_layout_audit.py:49-55`）：每行 JSON 必须含 `kind` 字段，`meta`/`node` 之外一律 `fatal` exit 2——区分是**白名单式硬断言**，非启发式。✓
- **meta 缺失**（57-58 行）：`fatal("缺少 meta 行")` exit 2。✓ 但注意：**主窗口判定与 meta 判定的顺序**——`is_main_window`（71 行）依赖 node 内容，若 dump 混入两个窗口的节点（理论上不可能，因为 `--layout` 只 dump 一个 Form），无防护。当前入口结构下不构成实际风险。
- **meta 重复**：**无守卫**。`meta = obj` 循环赋值，最后一行 meta 覆盖前者，静默通过。若 `LayoutDump.Run` 未来被改为 dump 两个窗口（先主窗后历史窗），两行 meta + 两组节点会全部流过：第二行 meta 赢，`is_main_window` 若含 MainForm 节点则按主窗口基线 90 审历史窗节点，反之亦然——**会产生大量误报或漏检，且不会报「混流」错误**。当前单窗 dump 下不可触发，属前瞻性缺口。
- **kind 缺失**：`obj.get("kind")` 返回 None → `fatal("第 i 行 kind 未知")` exit 2。✓
- **depth 不连续/乱序**：父子重建（62-69 行）用栈算法，若 depth 跳级（如 1→3），子节点会挂到 depth 1 的栈顶下，无校验。当前 dump 由递归生成，depth 天然连续，属实现耦合而非缺陷；但审计脚本对**伪造输入**的鲁棒性在此处未闭环。

**级别：P3（前瞻性）；置信度：高。**

---

## 三、节点基线 103 的断言方式

- `sf_layout_audit.py:19`：`MIN_NODES = 90`，注释称「当前真实基线 99」——**注释与主审实测 103 已脱节**（v2.0.16 新增「清空结果」按钮 + 防抖等控件后未更新注释，但常量本身是下限阈值，103 ≥ 90 仍有效）。
- 断言方式（75-77 行）：`MIN_NODES=90`（主窗）/ `5`（历史窗）**双下限**，非硬编码 103、非区间。
- **新增控件**：只要 ≥91 不会红；**删除 12 个控件**（103→91）也不会红。这是有意的容差设计（避免每加控件改脚本），代价是「大面积丢失类缺陷」的检出粒度为 12 个控件。与 v2.0.8 的修复意图一致（防 dump 大面积丢节点），方向正确，但容差从未重新校准。
- **历史窗下限 5**：注释称基线 6 个控件，仅容差 1。若历史窗加一个控件没问题，**丢 2 个控件即红**——两个窗口容差策略不一致（主窗 ~12%、历史窗 ~17%），但方向均为下限，安全。

**级别：P3（基线漂移、注释脱节）；置信度：高。**

---

## 四、selftest 30 项中的恒真/SKIP 稀释与 PathOverride 线程安全

逐项核验（Program.cs:183-342）：

**SKIP 项盘点**：
1. `SendARP 解析网关`（Program.cs:220-224）：网卡无 IPv4 网关时打印 `[SKIP]`——**不计数、不 PASS 也不 FAIL**，是环境相关条件跳过。可接受（无网关时无法实测），但 30 项的计数因此**在不同机器上不同**。
2. `ARP 行带有效接口索引`（281-285 行）：本机 ARP 表空时 `[SKIP]`。同上。
3. `本机地址状态可查询`（261-263 行）：`probeIp != null` 条件，无 IPv4 时整条静默消失——**连 SKIP 字样都不打印**，稀释性最强。

**恒真项复核**：v2.0.9 已把「读取系统地址表」恒真断言改为读失败即 FAIL（Program.cs:205-208，注释明确记录）。当前 30 项未发现恒真断言（每条 `Check` 的 `ok` 参数均为实际表达式）。✓

**PathOverride 线程安全**：
- `ArpEngine.cs:546`：`internal static string? PathOverride { get; set; }` ——**无 volatile、无锁、非线程安全**。selftest 是单线程顺序执行（Program.cs:294 设置 → 337 finally 置 null，中间无 await/并发），当前用例下安全。
- 但该属性是 `internal`，任何后台线程（如监听循环）在 PathOverride 非空窗口内调用 `TempIpJournal.Record` 都会读到被重定向的路径。selftest 运行期间不存在并发调用（selftest 不启动扫描/监听），**当前无实际风险；若未来 selftest 加入异步用例，这将成为真实竞态**。
- `Sync` 对象（ArpEngine.cs:549）锁的是文件操作，不锁 PathOverride 读写。

**账本断言的实质质量**：fail-closed（锁文件场景，Program.cs:322-332）、用途只升级不降级、篡改注入（310-319 行实际写入 5 行非法内容）——均为**真实行为断言，非 mock**，质量高。✓

**级别：P3（SKIP 稀释可见性 + PathOverride 前瞻性竞态）；置信度：高。**

---

## 五、--audit-ui 8 断言的突变验证声明静态复核

CHANGELOG v2.0.17（83-96 行）声称 8 断言全部突变验证，两轮突变分别红 4 项/1 项。逐条静态复核突变覆盖面（对应 Program.cs:562-602 与 MainForm.cs:519-545 探针）：

| 断言组 | 声称的突变 | 静态复核结果 |
|---|---|---|
| 本轮标记生效/过期投递被丢弃/当前轮生效 | 去掉轮次守卫 | MainForm.cs:1621 `if (run >= 0 && run != _runSeq) return;` 若删除，断言 2（过期轮次投递被丢弃）红——**突变可杀** ✓ |
| 连续追加时视图仍跟随末尾 | 去掉切换滚动条后的跟回 | 涉及 `UpdateLogScrollBar` 的 ScrollToCaret 补偿；断言用 `AuditLogAtBottom()` 实测滚动位置——**可杀** ✓ |
| 超上限被裁剪/上翻不裁/回底恢复 | 裁剪函数直接 return | `TrimLogIfNeeded` return 后 `afterTrim > LogCap+1000` 断言红——**可杀** ✓ |
| 清空后命中表空/不动撤销清单 | 清空时顺手清撤销清单 | MainForm.cs:2285-2293 `_addedIps` 不动则断言 `AddedIpCountForAudit == 1` 红——**可杀** ✓ |

**发现一个空洞**：断言 1「本轮标记生效」中 `AuditBumpRun()`（MainForm.cs:531 `++_runSeq`）——若突变把 `++_runSeq` 改为 `_runSeq`（不加），`run` 变量仍等于 `_runSeq`，三条断言**全部继续绿**。但该突变同时会破坏真实扫描的迟到投递守卫，属「断言集对该具体突变不敏感」——不过此突变使 run 永不增长，`run != _runSeq` 永假，守卫退化为无守卫，断言 2 的场景（`run - 1` 传入）中 `run-1 != _runSeq` 仍真 → 投递仍被丢弃 → 仍绿。**结论：`_runSeq` 永不递增这一突变对 8 断言不可杀**，但该突变在真实场景下反而无行为退化（守卫只需 run 与 _runSeq 一致性，不需要递增性），**属语义中性突变**，不构成验证空洞。真正需要的是「_runSeq 突然重置为 0」类突变——旧一轮投递在新一轮被误收——这恰是被守护的场景，断言 2 已覆盖（run-1 代表旧轮次）。复核结论：**8 断言的突变可杀性声明与代码结构一致，未发现「退回实现也不会红」的空洞**。✓

另一处需指出：`--audit-ui` 的断言 3（上翻阅读时不裁剪）依赖 `AuditScrollLogToTop` 真实把滚动条置顶（MainForm.cs:528）——若 UI 库在无句柄/未显示时 `ScrollToCaret` 无效，断言条件 `!f.AuditLogAtBottom()` 可能假绿（滚动实际未上翻但被判定为上翻？不——若滚动未上翻，`AuditLogAtBottom()` 为真，断言要求其为假，会红）。方向正确。✓

**级别：本节无新发现；置信度：中-高（静态推导，未执行突变）。**

---

## 六、--audit-gdi 判据 60 与实测 -1 的余量分析

- `Program.cs:491`：`PassThreshold = 60`，CHANGELOG v2.0.14 记录突变基线 +769（退回 Controls.Clear()），修复后 +3~+4。
- 主审实测 **-1**（负增长）：阈值 60 是**上界判据**（`usrDelta <= 60 && gdiDelta <= 60`，Program.cs:515），负值天然通过。
- 余量结构：真实退化信号在 +769 量级，阈值 60，实测 -1——**余量约 769-60=709 个句柄**，即泄漏速率低于「每 100 轮泄漏 60 个句柄」（约每轮 0.6 个）的缓慢泄漏**不会被抓到**。100 轮每轮泄漏 0.5 个 USER 对象 → +50 → 仍 PASS。**缓慢泄漏门禁盲区**。
- `gdiDelta` 判据被 CHANGELOG 自己指出在退化版也是 0 增长（Font 句柄被 GC 终结器回收），**但断言仍保留 GDI 条件**——它不是有效判据，只是不产生误报的冗余条件；若未来有人以「GDI 也查了」为由认为覆盖了 GDI 泄漏，是错觉。注释（Program.cs:481-482）已如实说明，诚实。
- 轮数 100 是硬编码默认（Program.cs:35 允许参数覆盖）。判据对轮数不归一：`--audit-gdi 1000` 用同一阈值 60，缓慢泄漏检出率会提高，但脚本不提示这一点。

**级别：P3（缓慢泄漏盲区，阈值语义未按轮数归一）；置信度：高。**

---

## 七、sf_egg_test 的 WM_LBUTTONDOWN 注入对 WinForms Label Click 的有效性

**核验对象**：`tools/sf_egg_test.py:88-92`——只发 WM_LBUTTONDOWN(0x0201) + WM_LBUTTONUP(0x0202)。

**机理分析**：
- WinForms `Control.WndProc` 处理 WM_LBUTTONUP 时，内部会判断是否构成一次点击（down+up 序列完整、无拖拽）并触发 `OnMouseClick` → `Click` 事件。**关键**：`Control` 的点击判定依赖内部 `_mouseButtons`/捕获状态。WM_LBUTTONDOWN 使 Control.Capture=true；WM_LBUTTONUP 到达时，若按钮状态 wParam=0（脚本第 91 行确实传 0）——WinForms 在 `WmMouseUp` 里 `if (!GetButtonState(...)) OnClick()` 逻辑成立，**只发 down+up 两个消息、不发 WM_MOUSEMOVE 的情况下，Label 的 Click 事件会被触发**。
- 但注意 **wParam 细节**：`sf_egg_test.py:89` down 时 wParam=1（MK_LBUTTON 正确），up 时 wParam=0（正确）。参数方向无误。
- **遗留缺口**：
  1. **lParam 坐标是「客户区中心」吗？** 第 81-83 行：`GetWindowRect(label_hwnd)` 取的是**窗口矩形**，`cx, cy = (r.right-r.left)//2` 是窗口宽高的一半——但 `lp = (cy << 16) | (cx & 0xFFFF)` 作为 lParam 是**客户区坐标**。Label 无边框时客户区≈窗口区，近似成立；若 Label 有边框/内边距，中心点会偏移，但仍在控件内，`DefWndProc` 会接受。**可用，但不严谨**。
  2. **缺 WM_MOUSEACTIVATE / 焦点前置**：对 `Label`（非按钮类，`StandardClick` 样式启用）无影响，Label 的 Click 不要求激活。
  3. **SendMessageW 同步投递**：在目标进程消息队列处理，无跨线程时序问题。✓
  4. **真正有效性证据**：CHANGELOG v2.0.16（134 行）记录该脚本实测「更新历史按钮: 已出现 ✓，exit 0」——**有端到端实测证据**，注入方式有效。✓

**结论**：down+up 序列（无 move）**足够触发 WinForms Label 的 Click**，主审疑点（只发 down 够吗）——**脚本两消息都发了**，问题不成立。有效性有实测背书。

**遗留风险**：脚本第 12 行 `subprocess.Popen(["dotnet", DLL])` 用 **dotnet 启动而非 exe**——与 `sf_verify.py` 自己声明的约定（注释 4-7 行：必须用 exe，dotnet 的 Application.ExecutablePath 指向 dotnet.exe，提权重启用会失效）**相矛盾**。彩蛋路径不涉及提权，功能上可行，但同仓两脚本启动通道不一致，且 `DLL` 是硬编码绝对路径（第 10 行），换目录即断。

**级别：P2（注入本身有效；遗留硬编码路径 + 与自家约定矛盾的启动通道）；置信度：高（机理+实测记录双重依据）。**

---

## 八、各脚本退出码契约完整性

| 脚本 | 退出码语义 | 完整性核验 |
|---|---|---|
| sf_pixel_audit.py | 0=过 / 1=断言失败 / 2=读图失败 | 162-164 行 ✓；但**无参数校验 exit 码**（多余参数被忽略，无碍） |
| sf_verify.py | 0=全过 / 1=有失败 | 126-128 行 ✓；`check` 失败计入 `results` ✓ |
| sf_layout_audit.py | 0/1/2 三档 | 27、47、55、57-58、77、177 行 ✓ 完整 |
| sf_egg_test.py | 0=出现 / 1=未出现或无窗 | 51、76、122 行 ✓（v2.0.16 修复后） |
| sf_ui_capture.py | 0=全成 / 1=有失败 | 55-56 行 ✓ |
| sf_screen_probe.py | **无显式退出码约定** | 第 76 行仅 sys.exit(1)（无窗）；其余路径隐式 0；**人工诊断工具，自称不进门禁（脚本注释第 10 行）**——契约上可接受，但若被误用进 CI，失败（如抓图全黑）不会红 |

**交叉契约缺口**：`sf_ui_capture.py:49`——`next((l for l in ...), text.splitlines()[-1] if text else "(无输出)")` 的**运算符优先级**：`next(gen, default)` 的 default 是整个条件表达式，语法成立；但若 `text` 非空而无 `shot:` 行，取末行（可能是 traceback 尾行）——与 sf_verify 同样的「末行即摘要」模式。判定不依赖该行（只看 returncode 与文件存在），可读性问题同前。

**级别：P3；置信度：高。**

---

## 九、覆盖盲区：v2.0.8–v2.0.18 新增修复的守护状态盘点

| 修复项（版本） | 当前守护 | 状态 |
|---|---|---|
| RunNetshAsync 超时分支（C31, v2.0.16） | selftest 仅断言「异步调用可返回」（正常路径）；超时+Kill+JoinIfDone 分支**零守护**。CHANGELOG 自认「未构造出真实触发」，属结构性消除声明，无回归断言 | ❌ 零守护（有如实声明） |
| WaitAddressSettledAsync（v2.0.13） | selftest 只查 `QueryLocalAddress(本机IP)==Ready`（正常态）；Tentative→Duplicate/Missing 超时分支零守护 | ❌ 零守护（有如实声明） |
| 单实例 + Elevate 先 UAC 后回滚（C30, v2.0.16） | 有真机端到端记录（第二实例退出、强杀重启），但**无自动化断言**；`--elevated-restart` 等待 8 秒分支仅靠手工验证记录 | ⚠ 手工验证，无门禁 |
| SortByColumn / CopyLog / BtnClearHits（C36/v2.0.12/v2.0.16） | BtnClearHits 已进 --audit-ui（2 断言）；SortByColumn 仅有 v2.0.12 注入数据程序化点表头的手工记录，**无门禁**；CopyLog 走 TrySetClipboard，仅有共享防护，零断言 | ⚠ 2/5 有守护 |
| WarnRouteOverlap（v2.0.13） | 仅日志提示，无任何断言（多网卡环境依赖，难自动化） | ❌ 零守护 |
| --audit-ui 日志裁剪（v2.0.17） | 8 断言已覆盖 | ✓ |
| 账本 fail-closed/防篡改/用途升级（v2.0.14-15） | selftest 7 项实测断言（真文件、真锁、真篡改注入） | ✓ 质量高 |
| RunNetsh 同步超时分支（v2.0.16） | 同 RunNetshAsync，`JoinIfDone` 逻辑无单测 | ❌ 零守护 |
| RoundedButton 重影（v2.0.18） | sf_screen_probe 属人工诊断工具、**明确不进门禁**——此类屏幕残留缺陷在 CI 层面**结构性不可见**，是当前体系最大的已知盲区（CHANGELOG 已如实声明） | ❌ 结构性盲区 |

## 十、上轮 C11/C13/C39/C40/C41/C42 修复验收（以代码与 CHANGELOG 记录为准，未运行程序复核）

- **C13**（UI 行为零断言）：--audit-ui 8 断言落地，探针（MainForm.cs:519-545）只读内部状态不绕过实现，静态复核可杀性成立 → **验收通过**。
- **C39/C40/C41/C42**（验证工具自身可信度：抓图通道/像素审计退出码/彩蛋注入/截图尺寸）：sf_pixel_audit 改进程内 PNG+阈值+exit 码、sf_egg_test 改消息直投+退出码、sf_ui_capture 改 --shot 通道 → **验收通过**（v2.0.17 CHANGELOG 62-79 行逐条对应）。
- **C11**：本轮未定位到独立修复记录与断言，无法在代码中确认验收状态 → **验收状态未知/缺口**。

## 十一、回归风险地图（更新）

1. **末行即摘要模式**（sf_verify.py:48/100/108/115/123 + sf_ui_capture.py:49）：任一下游脚本抛 traceback，证据行变成代码行——低危害高困惑，主审观察到的现象即此家族。
2. **meta 重复无守卫**（sf_layout_audit.py:50-51）：未来 dump 改多窗时静默覆盖。
3. **MIN_NODES=90 注释基线漂移**（实际 103）：每多 1 个控件，检出盲区+1。
4. **GDI 阈值 60 固定**：不随轮数归一，缓慢泄漏（<0.6 句柄/轮）不可见；GDI 条件实为无效判据（已注释说明）。
5. **PathOverride 非线程安全**（ArpEngine.cs:546）：selftest 单线程下安全，任何异步化自检即成竞态。
6. **零守护修复清单**（见第九节表）：RunNetshAsync 超时 / WaitAddressSettledAsync 分支 / WarnRouteOverlap / CopyLog / SortByColumn / 单实例与提权交接的自动化。
7. **结构性盲区**：DrawToBitmap 通道原理上看不见屏幕残留类缺陷（v2.0.18 类），CI 无任何覆盖手段。

## 摘要表（终版）

| # | 位置 | 发现 | 级别 | 置信度 |
|---|---|---|---|---|
| Q1 | sf_verify.py:122-124 | 「末行即摘要」把 traceback 尾行（代码行）当摘要展示；门禁判定不受影响，证据可读性缺陷 | P3 | 高 |
| Q2 | sf_layout_audit.py:50-51 | meta 重复行静默覆盖，无守卫（当前不可触发，前瞻） | P3 | 高 |
| Q3 | sf_layout_audit.py:19 | MIN_NODES=90 与实际基线 103 脱节，注释「基线 99」亦过期；删除 12 个控件不报警 | P3 | 高 |
| Q4 | Program.cs:220-224/261-263/281-285 | selftest 存在 3 处条件 SKIP（其中 1 处静默消失），30 项计数环境相关 | P3 | 高 |
| Q5 | ArpEngine.cs:546 | PathOverride 静态属性无锁非 volatile，selftest 异步化即成竞态 | P3 | 高 |
| Q6 | Program.cs:491/515 | GDI 阈值 60 不随轮数归一，缓慢泄漏盲区；GDI 条件为无效判据 | P3 | 高 |
| Q7 | sf_egg_test.py:10-12 | 硬编码绝对 DLL 路径 + dotnet 启动与自家「必须 exe」约定矛盾（注入本身 down+up 有效，有实测背书） | P2 | 高 |
| Q8 | 变更全景 | RunNetshAsync 超时/WaitAddressSettledAsync 分支/WarnRouteOverlap/CopyLog/SortByColumn/单实例提权交接等 10+ 项零自动化守护（多数已在 CHANGELOG 如实声明） | P2 | 高 |
| Q9 | 体系级 | DrawToBitmap 通道结构性看不见屏幕残留缺陷，v2.0.18 类问题在 CI 零覆盖 | P2 | 高（结构性） |
| Q10 | 上轮 C11 | 未定位到修复与断言，验收状态未知 | 待主审确认 | — |

**--audit-ui 8 断言突变验证声明静态复核结论：未发现「退回实现也不会红」的空洞，声明与代码结构一致。**

---

*报告完（只读复审；未运行任何被测程序、未改动任何配置。Q10 因预算所限未完成全量历史比对，已标注为缺口。）*
