# 子审报告（可靠性与并发视角）— SensorFinder v2.0.18

- 评审人角色：SRE / 可靠性与并发
- 基线：.NET 9 WinForms v2.0.18，构建 0/0，sf_verify 全过（--audit-ui 8 项 PASS 含突变验证；--audit-gdi 100 轮 USER -1）
- 评审方式：全量通读 4 个源文件（MainForm.cs 分 4 段），只读推演，不做任何修改
- 范围说明：MainForm.cs 行号按文件实际行号（共 2325 行）

## 一、结论摘要

本轮共提出 **11 条发现**：**P0 = 0，P1 = 2，P2 = 4，P3 = 5**。

- **R1（P1）**：扫描路径的 UI 冻结已修（实测 78ms→0ms 可信），但 **OnFormClosing / Elevate / 启动** 三条路径仍走同步 `RollbackAll → RunNetsh(WaitForExit 5000)`，C05 的修复没有覆盖关窗链路，关窗冻结回归面仍然敞开（MainForm.cs:2309 → ArpEngine.cs:696 → :325）。
- **R2（P1）**：提权交接有真实竞态：子进程 `WaitOne(8000)`（Program.cs:142） vs 旧进程 Elevate 里同步回滚（MainForm.cs:1704，单条 netsh 最坏 ~6s，账本最多 256 条）。旧进程退出耗时 >8s 时子进程抢锁超时、误报「已经在运行」后退出——用户看到的是「点了提权，工具没了」。
- 上轮并发类修复（C60 runSeq、C24/C25 Dispose/RunGuarded、C31 netsh、C36 日志、C38 防抖）**核心机制复核通过**，各留 1 条低危边界（R4/R5/R7/R8）。
- 关键复核确认（未见问题）：LongRunning 专用线程为**后台线程**（.NET 运行时 `ThreadPoolTaskScheduler.QueueTask` 对 LongRunning 以 `new Thread{IsBackground=true}` 创建），进程退出不等待、**无退出挂死与线程泄漏**；`_runSeq` 的跨线程读取仅监听循环一处（int 原子读，无功能危害），其余全部在投递回 UI 后的回调内执行，可见性安全（详见第六节）。

### P1 列表

| 编号 | 位置 | 一句话结论 |
|---|---|---|
| R1 | MainForm.cs:2309 / Program.cs:74 / MainForm.cs:1704 | 关窗/提权/启动三处同步 RollbackAll 未异步化，C05 只修了扫描路径 |
| R2 | Program.cs:142 × MainForm.cs:1704-1711 | 提权子进程 8 秒等锁窗口 vs 旧进程 >8s 同步回滚，交接可失败 |

## 二、上轮（v2.0.7 65 条）本角色验收结论

| 编号 | 验收项 | 结论 | 依据 |
|---|---|---|---|
| C04 | 单实例 Mutex | **通过（带 R2 残留）** | Program.cs:138-155，Mutex + AME 持锁转接；提权等待前驱 8s（:160-161）——超时路径见 R2 |
| C05 | UI 冻结 | **部分通过** | 扫描/监听路径全面异步化（PickFreeHostAsync/AddTempIpAsync/RemoveTempIpAsync/RunNetshAsync/WaitAsync(ct)）；但 OnFormClosing→RollbackAll 仍同步逐条 netsh（ArpEngine.cs:696），关窗路径漏修 → R1 |
| C22 | AME | **通过** | ArpEngine.cs:604-617：AME 按「已获得所有权」处理并 finally Release，注释明确写出了不死锁的理由；实测自检覆盖（SelfTest 锁文件用例） |
| C23 | 账本 fail-closed | **通过（带 MaxEntries 残留面）** | TryLoad 失败不写回（:628/:653）、用途只升级不降级（:635）、防篡改过滤（:577-581）、撤销失败直接记账不靠账本反查（MainForm.cs:2168-2181）；但 MaxEntries=256（:540）只是上限不是安全值——256 条 × 同步 netsh 仍可把关窗钉死 25 分钟，归入 R1 |
| C24/C25 | Dispose / RunGuarded | **通过** | Chip.Dispose 释放私有字体（UiKit.cs:446-454）、UpdatePlan 逆序 RemoveAt+Dispose（MainForm.cs:1581-1587）、RunGuarded 执行期再守（:1384-1390）；--audit-gdi 100 轮 USER -1 实证 |
| C28 | 剪贴板 | **通过（小残留 R11）** | TrySetClipboard 重试 1 次并降级（MainForm.cs:1767-1776）；Thread.Sleep(60) 在 UI 线程上，见 R11 |
| C29 | 崩溃兜底 | **通过（带 R3 残留）** | 三类兜底齐备（Program.cs:94-105），UnobservedTaskException SetObserved 正确；但 ReportCrash 的 MessageBox 在非 UI 线程（尤其 finalizer 线程）弹出 → R3 |
| C30 | Elevate 顺序 | **通过** | 先 UAC 后回滚（MainForm.cs:1683→1704），取消码 1223 单独处理（:1692-1696）；excludeUser 三处一致；交接耗时竞态归 R2 |
| C31 | netsh .Result | **通过** | RunNetshAsync 全 await + Kill(entireProcessTree) + CancelAfter(5s)（ArpEngine.cs:358-394）；同步版 RunNetsh 也不再无限等待（WaitForExit(5000)+JoinIfDone 只取已完成，:325-341），无任何 .Result 阻塞点 |
| C36 | 日志上限 | **通过（带 R7 残留）** | TrimLogIfNeeded 只在贴底时裁、一次裁到 150k（MainForm.cs:1442-1450）；--audit-ui 覆盖三态；选区/查找高亮被 Text 赋值破坏未覆盖 → R7 |
| C38 | 防抖 | **通过（带 R8 残留）** | 150ms 防抖 + Tick 内 Stop（MainForm.cs:611-618）、关窗 Stop+Dispose（:2302-2303）；「关闭被取消后 Timer 已 Dispose」的极端边界 → R8 |
| C60 | runSeq | **通过** | UiRun/ChipMark/SetCurrent 的 run 判断都在 Ui() 投递后的回调里执行（UI 线程读 UI 线程写），--audit-ui 轮次守卫 3 断言 PASS；计数器残留微竞态 → R4 |

## 三、发现明细

### R1（P1）关窗/提权/启动三条路径仍走同步 RollbackAll —— C05 修复未覆盖关窗链路

- **位置**：MainForm.cs:2298-2309（OnFormClosing）；Program.cs:74（Main 启动回滚）；MainForm.cs:1704（Elevate）；ArpEngine.cs:682-705（RollbackAll）；ArpEngine.cs:307-348（同步 RunNetsh）
- **摘录**：
  - `MainForm.cs:2304` 「关键：不能依赖 async finally 回滚——进程随之退出，continuation 不会执行。账本里剩余的地址在这里同步清理」
  - `ArpEngine.cs:696` `var err = ArpEngine.RemoveTempIp(nic, ip);`（循环内同步调用）
  - `ArpEngine.cs:325` `if (!p.WaitForExit(5000))`
- **机理**：RollbackAll 的 foreach 里对每条记录调同步版 RemoveTempIp → RunNetsh（`p.WaitForExit(5000)`，超时后再 `WaitForExit(1000)`，最坏 ~6s/条）。这是在 **UI 线程**（OnFormClosing）或 **Main 线程**（启动路径）上执行。v2.0.16 修复 C05 时把扫描路径全部换成 Async 版，但 RollbackAll 内部写死同步版，导致「扫描时点关窗」这个最高频的用户动作仍可能长时间冻结窗口（无响应、白屏、被 Windows 标记）。
- **触发序列**：① 扫描中途连扫多网段（每个网段一个临时地址，账本累积 N 条 scan 记录）→ 扫描未正常收尾或撤销失败（如 netsh 抖动，撤销失败项保留在账本）→ ② 用户直接点 X 关窗 → ③ OnFormClosing 同步执行 N × netsh（最坏 6s/条）→ 窗口长时间「未响应」。`MaxEntries=256`（ArpEngine.cs:540）意味着理论最坏可达 25 分钟。
- **影响**：关窗卡死观感（用户可能直接任务管理器强杀 → 崩溃兜底日志也不会写，因为 OnFormClosing 还在跑）；启动路径同理，但 `Program.cs:74` 在 Run(form) 之前执行，用户会看到长时间无窗口的假死（连标题栏都没有）。
- **修复建议**：RollbackAll 提供并行/异步版本（`await Task.WhenAll(list.Select(x => RemoveTempIpAsync(...)))`）；OnFormClosing 若担心 async continuation 不执行，可以只同步回滚**本次扫描会话内新增的 `added` 列表**（通常 1-15 条），把账本回滚交给下一轮启动的异步路径；或给同步回滚加进度提示。启动路径建议改成「先显示窗体、后台异步回滚、结果用 NoteStartupRollback 追加」，避免启动假死。
- **置信度**：高（代码路径确凿；最坏耗时依赖 netsh 实际响应，正常 <1s/条，但超时设计 5s+1s 是代码事实）

### R2（P1）提权交接竞态：子进程 8 秒等锁 vs 旧进程 >8s 同步回滚

- **位置**：Program.cs:142 `if (_instanceMutex.WaitOne(waitForPredecessor ? 8000 : 0))`；MainForm.cs:1701-1711（Elevate 内 RollbackAll + Application.Exit）；MainForm.cs:2298-2309（Application.Exit → OnFormClosing 再次 RollbackAll）
- **摘录**：`MainForm.cs:1704` `var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);` → `:1711` `Application.Exit();`
- **机理**：提权重启的完整时序是——旧进程：弹 UAC → 子进程启动（带 --elevated-restart）→ 子进程 `WaitOne(8000)` 等锁 → 旧进程 Elevate 里同步 RollbackAll（R1 的最坏 6s×N）→ Application.Exit → OnFormClosing 里**第二次** RollbackAll（又一遍 6s×N）→ 进程真正退出、释放 Mutex。注意 OnFormClosing 的 excludeUser:true 虽然防止了「保留地址被删」，但 **RollbackAll 本身执行了两遍**：Elevate 里一遍 + Exit 触发的 OnFormClosing 里一遍（Elevate 遍历完账本只剩 user 记录，OnFormClosing 遍历时通常为空，但仍有锁竞争与 netsh 调用成本；若账本里有 fail 记录，两遍都会重试）。
- **触发序列**：用户曾设置同网段地址并保留（user 记录多）或账本有 fail 记录 → 扫描失败留下多条 scan 残留 → 点提权 → 旧进程回滚超 8s → 子进程 `WaitOne(8000)` 超时返回 false → 走 `TryActivateExisting()`：旧进程窗口还在（还在跑 netsh），FindWindow 找得到 → ShowWindow/SetForegroundWindow 把**正在关窗的旧进程**拉到前台，子进程退出 → 旧进程回滚完退出 → 桌面上什么都没有。用户视角：点了提权，UAC 过了，工具消失。
- **影响**：提权重启失败，工具退出无新实例。低频（需要 >8s 回滚）但触发条件与 R1 叠加（残留越多越易触发）。
- **修复建议**：子进程改为长等待（前驱必然退出，因为旧进程持有锁的唯一结局就是退出）；或旧进程在 Elevate 里先 `Close()`（同步走完 OnFormClosing）再 `Application.Exit()`，消除 Exit 触发的第二遍回滚；或至少把 `WaitOne(8000)` 提到 30000ms 并在超时后重试 FindWindow。
- **置信度**：高（两段时间是硬编码事实；触发需要最坏情形，属真实但低频）

### R3（P2）ReportCrash 的 MessageBox 在非 UI 线程弹出 —— finalizer 线程模态死锁面

- **位置**：Program.cs:98-104（TaskScheduler.UnobservedTaskException / AppDomain.UnhandledException）→ Program.cs:107-127（ReportCrash）
- **摘录**：`Program.cs:102` `ReportCrash(e.Exception, "未观察的任务"); e.SetObserved();`
- **机理**：UnobservedTaskException 几乎总是在 **GC finalizer 线程**触发；AppDomain.UnhandledException 在崩溃的后台线程上触发。ReportCrash 里 `MessageBox.Show` 从非 UI 线程调用虽然技术上可行（MessageBox 是原生 API），但：① 没有 owner 窗口，弹出的框可能落在 Z 序底层或另一屏；② 在 finalizer 线程上弹**模态**框会阻塞 GC 终结队列——期间所有其他对象的 finalizer 都不执行（本工具进程将死，影响有限，但若发生在「扫描取消后残留任务」这种非致命场景，进程还活着，模态框会一直挂着直到用户点掉，终结队列持续堆积）；③ catch{/**非交互场景不阻塞*/} 包裹了 Show，但 Show 正常路径是阻塞等到用户点 OK——无人值守机器上这个模态框永远不消失。
- **触发序列**：扫描取消后某残留 Task 抛异常未被观察 → GC 触发 UnobservedTaskException → finalizer 线程弹模态框 → 用户不在机器旁 → 框挂起，进程看似存活但终结器停摆。
- **影响**：无人值守场景进程滞留；正常场景用户看到无主错误框（体验问题，非崩溃）。
- **修复建议**：UnobservedTaskException 分支只写 crash.log 不弹框（`e.SetObserved()` 已防崩）；或非 UI 线程一律不弹模态框、改用日志 + 退出码。
- **置信度**：中（模态框阻塞 finalizer 是 .NET 行为事实；「无人值守滞留」依赖使用场景）

### R4（P2）_inflight 跨轮残留污染新轮进度文案

- **位置**：MainForm.cs:26（字段）；MainForm.cs:2113 `Interlocked.Increment(ref _inflight)`；:2128 `finally { Interlocked.Decrement(ref _inflight); }`；:2125 `Volatile.Read(ref _inflight)`
- **摘录**：`MainForm.cs:2118` `if (ct.IsCancellationRequested) break;`（SendARP 返回后检查，位于 Increment(_scanned) 之前）
- **机理**：用户点停止 → 旧轮 cts.Cancel → worker 在下一次 ct 检查处 break，但**当前在飞的那次 SendARP 最多还要数百 ms~秒级**（ARP 超时）才返回。停止后扫描 finally 立刻恢复 `_busy=false`、按钮可用；用户立刻再扫 → 新一轮 `_scanned=0` 重置、新 worker 开始计数。旧轮残留 worker 的 SendARP 返回后：检查的是**旧轮的 ct**（已取消）→ break，`Interlocked.Increment(ref _scanned)` 在 break 检查**之后**不会执行——所以 `_scanned` **不会被污染**（方向正确）。但 `_inflight` 是跨轮共享计数器且 finally 里无条件 Decrement：旧 worker 的减量与新轮的增量混叠，新轮「已扫 0/253（N 个在问）」的 N 短暂虚高（最多 +64，随旧 worker 陆续返回而消失）。
- **触发序列**：扫大网段 → 点停止 → 立刻点开始扫描 → 新轮首屏「N 个在问」虚高。
- **影响**：进度文案短暂失真，无数据/状态影响。
- **修复建议**：`_inflight` 每轮重置，或改用带 run 维度的计数；或文案用静态 `Math.Min(workers, targets.Count)`。
- **置信度**：高（代码时序确凿，仅影响文案）

### R5（P2）TrimLogIfNeeded 的 Text 整体赋值破坏用户选区/查找高亮

- **位置**：MainForm.cs:1442-1450
- **摘录**：`_log.Text = keep;`
- **机理**：裁剪只在「贴底」时发生——贴底意味着用户大概率不在选择文本。但「贴底」由滚动条位置判定（IsLogAtBottom），用户可以**在贴底状态下选中文本**（例如正要复制最后几行）时触发裁剪：`Text = keep` 会清除全部 Selection 与控件内高亮。触发面：>200k 字符日志 + 用户在底部选字 + 新日志到来。窗口很窄，但一旦发生用户观感是「我选的东西自己没了」。
- **影响**：偶发选区丢失；日志内容本身不受影响。
- **修复建议**：裁剪前记录 `SelectionStart/Length`，裁剪后按偏移恢复选区；或改用保留选区的等价裁剪方式。
- **置信度**：中（行为是 WinForms 事实；触发窗口窄）

### R6（P2→复核记录，降级）LongRunning×64 的资源成本、退出归宿与 ThreadPool 饥饿结论复核

- **位置**：MainForm.cs:2102-2130
- **摘录**：`MainForm.cs:2106` `loops.Add(Task.Factory.StartNew(..., TaskCreationOptions.LongRunning, TaskScheduler.Default))`
- **机理（三项复核）**：
  1. **前后台归宿（关键）**：`TaskCreationOptions.LongRunning` 经默认调度器（`ThreadPoolTaskScheduler.QueueTask`）创建**专用新线程且 `IsBackground=true`**——**后台线程**。因此进程退出**不等待**这些线程：关窗 → `Application.Run` 返回 → Main 返回 → CLR 直接终止后台线程并退出。即使在飞 SendARP 卡住 3.5s，也不会挂住退出。**结论：无退出挂死、无线程泄漏**。反向代价：若 worker 正在写共享状态（`_hits` 等均经 Ui 投递且 RunGuarded 守卫，投递队列在关窗后被 RunGuarded 丢弃），后台线程被硬终止无清理动作——但 worker 本身不持锁、不写文件，可接受。
  2. **64×1MB 栈**：虚拟内存预留 64MB（物理页按需提交，实际 RSS 影响远小于此）；每轮创建、轮末由 GC 回收。桌面工具可接受，非缺陷。
  3. **饥饿是否真解**：是——LongRunning 不占池线程，扫描期间 UI 的 await 续体（ThreadPool）与消息泵不再与 64 个阻塞工作者争抢；实测 16.2s/253 地址、停止响应 24-51ms 与「取消后不再取新地址、也不等在做的那次 SendARP」的机制自洽。
- **影响**：非缺陷；退出不受在飞 SendARP 拖尾影响（后台线程直接终止）。
- **修复建议**：无需修改；建议在 CHANGELOG/注释中把「后台线程、退出不等」写明，防止后续误改成 `Thread.Sleep` 类等待。
- **置信度**：高（.NET 运行时 LongRunning→专用后台线程是公开实现事实）

### R7（P3）--audit-ui 日志三态断言未覆盖「选中文本时贴底裁剪」——R5 对应的守护缺口

- **位置**：Program.cs:576-593；MainForm.cs:1442-1450
- **机理**：现有断言覆盖 贴底/上翻/回底 三态的**长度**，但无选区断言（裁剪后 SelectionStart/Length 应有定义行为）。R5 的回归无法被现有门禁抓住。
- **修复建议**：AuditAppendLog 前设 `_log.Select(起点,10)`，断言裁剪后选区要么显式恢复要么长度=0 且不抛异常。
- **置信度**：高（断言覆盖面是事实）

### R8（P3）OnFormClosing 里防抖 Timer Dispose 后，若关窗被取消（e.Cancel），防抖永久失效

- **位置**：MainForm.cs:2302-2303
- **摘录**：`_planDebounce.Stop(); _planDebounce.Dispose();`
- **机理**：OnFormClosing 无条件 Dispose 防抖计时器。本窗体当前没有任何代码设置 `e.Cancel = true`，故现状不可触发；但若未来引入「关窗前确认」（如扫描中询问），取消后 `_txtCustom.TextChanged → _planDebounce.Start()` 会在已 Dispose 的 Timer 上抛 ObjectDisposedException → 事件处理无 try/catch → Application.ThreadException 兜底弹 ReportCrash。
- **影响**：潜在回归面（当前不可触发）。
- **修复建议**：改为只 `Stop()`（组件随容器默认释放）；或 Tick/Start 前查 `IsDisposed`；或引入 e.Cancel 时同步重建 Timer。
- **置信度**：中（依赖「未来引入 e.Cancel」的假设）

### R9（P3，复核排除）UiDelayClearProgress 的 `_busy`/`_progressGen` 竞态疑点

- **位置**：MainForm.cs:1512-1521
- **摘录**：`Ui(() => { if (!_busy && gen == _progressGen) _progress.Value = 0; });`
- **机理**：`_busy` 在扫描 finally 里同步复位（UI 线程），Ui 回调也在 UI 线程——同线程串行，无数据竞态。**结论：无问题**。留档原因：若未来 `_busy=false` 移到后台线程复位，此处将出现真竞态。
- **置信度**：高（复核排除）

### R10（P3，复核排除）`run == _runSeq` 跨线程可见性疑点

- **位置**：MainForm.cs:2000-2003（UiRun 定义）；MainForm.cs:1933（监听循环 `if (run != _runSeq) break`）
- **机理**：闭包捕获 `run`（局部值，线程安全）；`_runSeq` 的写全部在 UI 线程（BtnScan_Click/BtnListen_Click 入口、AuditBumpRun）；扫描路径的读（UiRun/ChipMark/SetCurrent 回调）经 `Ui()` 转投 UI 线程执行——写读同线程串行，int 读写原子，**安全**。唯一真正的跨线程读在监听循环（MainForm.cs:1933）：await 续体在线程池读 UI 线程写的 `_runSeq`——int 读原子，最坏读到过期值多跑一轮差集后 break，无功能危害。另 AddHit→MarkChip(subnet, Found)（:1734）不带 run——AddHit 自身经 Ui 投递，且命中是事实数据而非轮次状态，标记合理。**结论：无缺陷**。
- **置信度**：高（复核排除）

### R11（P3）TrySetClipboard 的 Thread.Sleep(60) 在 UI 线程

- **位置**：MainForm.cs:1772
- **摘录**：`catch (ExternalException) { Thread.Sleep(60); }`
- **机理**：重试间隔睡在调用线程——CopyIp/CopyLog 都从 UI 线程调用 → 剪贴板被占用时 UI 线程冻结 60~120ms。低于可感知阈值，但与「UI 阻塞点清零」的口径不完全一致。
- **修复建议**：改 async + Task.Delay（按钮处理器可 async）；或接受现状并在 UI 阻塞清单中如实记录。
- **置信度**：高（阻塞是事实，影响极小）

## 四、UI 线程阻塞点清单（v2.0.18 更新版）

改造后仍残留在 UI 线程（或启动 Main 线程）上的同步调用点全量清点：

| # | 位置 | 调用链 | 最坏单次耗时 | 触发条件 | 严重度 |
|---|---|---|---|---|---|
| 1 | MainForm.cs:2309（OnFormClosing） | RollbackAll → RemoveTempIp → RunNetsh（WaitForExit 5000 + Kill + WaitForExit 1000） | ~6s × 账本条数（上限 256 条） | 关窗且账本有 scan 残留 | **高（R1）** |
| 2 | Program.cs:74（Main 启动） | 同上，Main 线程（窗口出现前） | ~6s × N | 上次残留未清 | **高（R1）** |
| 3 | MainForm.cs:1704（Elevate） | 同上，UI 线程 | ~6s × N | 点提权且账本有残留 | **高（R1/R2）** |
| 4 | MainForm.cs:1660-1672（RefreshNics） | GetNics → GetAllNetworkInterfaces + GetIPProperties + IsAdmin（WindowsIdentity） | 数十~数百 ms | 点「刷新网卡」/构造期 | 中低（离散动作可容忍） |
| 5 | MainForm.cs:1854/1862（BtnDump_Click）、1889-1890（监听基线 Snapshot） | ReadArpRows（P/Invoke）+ GetNics | 数十 ms | 点「看当前地址表」/开始监听 | 低（离散动作） |
| 6 | MainForm.cs:1964（WarnRouteOverlap） | GetNics | 数十 ms | 每次点扫描 | 低 |
| 7 | MainForm.cs:2047（AddTempIpAsync 取消补偿）/2054 | RemoveTempIp 同步版 / QueryLocalAddress → GetAllNetworkInterfaces | ~6s / 数十 ms | 取消恰好落在 netsh 改配置后 | 低频中 |
| 8 | MainForm.cs:1772（TrySetClipboard） | Thread.Sleep(60) × 重试 | 60~120ms | 剪贴板被占用 | 低（R11） |
| 9 | MainForm.cs:1745 等（SelectedHit/MessageBox 系列） | 模态框 | 用户节奏 | 交互 | 信息性 |

已消除（对照验证）：扫描主循环（PickFreeHostAsync / AddTempIpAsync / RemoveTempIpAsync / WaitAddressSettledAsync / WhenAll().WaitAsync(ct)）、监听循环（await Task.Delay + Snapshot 在线程池续体）、进度 UI（UiRun 投递）、RunNetshAsync 全 await、UiDelayClearProgress 的延时在 Task.Run。

**结论：主工作流阻塞已清零；残余阻塞集中在「回滚账本」这一条未异步化的链路（#1-#3），以及离散按钮内的本机枚举（#4-#7）。#1-#3 同根因（RollbackAll 内写死同步 RemoveTempIp），一次修复可同时消除三个入口。**

## 五、故障注入推演表（v2.0.18 更新版）

| # | 注入点 | 旧版行为 | v2.0.18 行为（推演） | 残余风险 |
|---|---|---|---|---|
| F1 | 扫描中点停止（64 在飞 SendARP） | UI 冻结 2542ms | ct.Cancel → 在飞 SendARP 各自返回后 break；UI 由 WaitAsync(ct) 立即恢复（24-51ms 口径）；loops 任务静默结束，不弹框 | 退出拖尾：后台线程直接终止，无拖尾（R6 复核） |
| F2 | 停止后立即再扫 | 旧轮迟到投递污染新轮 UI | UiRun/ChipMark/SetCurrent 带 run：旧投递被 `run != _runSeq` 丢弃；`_scanned` 因 break-before-increment 不污染 | `_inflight` 无轮次维度 → 新轮「N 个在问」短暂虚高（R4，仅文案） |
| F3 | 扫描中关窗 | 同步等待/冻结或地址残留 | OnFormClosing：Cancel + 同步 RollbackAll；RunGuarded 丢弃后续 UI 投递；loops 后台线程随进程退出直接终止 | 关窗冻结 ≤6s×N（R1） |
| F4 | 提权（账本有 N 条 scan 残留） | C30 顺序错误毁现场 | 先 UAC 后回滚；excludeUser 三处一致 | N 大时旧进程回滚 >8s → 子进程等锁超时退出（R2）；RollbackAll 执行两遍（Elevate + OnFormClosing） |
| F5 | netsh 挂起 6s+ | .Result 无限阻塞 | RunNetshAsync：CancelAfter(5s) → Kill(entireProcessTree) → 失败文案；扫描路径不卡 UI | 同步链路（RollbackAll）仍按 5s+1s 上限阻塞所在线程（R1） |
| F6 | 账本文件被第三方独占 | 读失败 → Save 覆盖 → 全丢 | fail-closed：Acquire 3s 超时/读失败均不写回；AME 持锁转接 | 扫描中账本被锁 3s → AddTempIp 报账本失败 → 撤地址，本轮网段跳过（设计内降级） |
| F7 | 日志灌到 200k+ 且用户上翻阅读 | 不裁 → 掉帧 / 裁剪抽走阅读内容 | 不贴底不裁；AppendText 自动滚动被 EM_LINESCROLL 回滚 | 贴底且有选区时 Text 赋值清选区（R5）；--audit-ui 无选区断言（R7） |
| F8 | 关窗瞬间 worker 投递 AddHit | 访问已释放控件异常 | Ui() 投递 + RunGuarded 执行期双守，吞掉并 Trace | 无（C25 复核通过） |
| F9 | 残留 Task 抛未观察异常 | 静默或崩 | SetObserved + crash.log | finalizer 线程弹模态框（R3） |
| F10 | 双实例并发 / 前驱被强杀 | 互相删地址 | 单实例 Mutex + AME 持锁 + 子进程等前驱 8s | 交接 >8s 失败面（R2） |
| F11 | 剪贴板被占用 | 未处理异常弹框 | 重试 1 次 + 降级日志 | UI 冻结 60-120ms（R11） |
| F12 | 临时地址与网络设备冲突 | 顶掉对方 | WaitAddressSettledAsync 1500ms 终验 → Duplicate → 撤销并跳网段 | 无新增 |
| F13 | 关窗后防抖 Timer 残响 | —（C38 前无此对象） | OnFormClosing Stop+Dispose；Tick 先 Stop 自断 | 若未来引入 e.Cancel，复用已 Dispose Timer 抛 ODE（R8，当前不可触发） |

## 六、专项复核记录（任务指定的 8 个推演点）

1. **LongRunning×64 成本与饥饿**：LongRunning 不占 ThreadPool；64 专用线程 ×1MB 栈为虚拟内存预留（RSS 实际远小）；线程池饥饿问题**真解了**（UI 续体与扫描工作者不再争池）。每轮创建、轮末 GC 回收，无跨轮累积。（R6）
2. **ct 取消后 SendARP 滞留与进程退出**：worker 在 SendARP 返回后于 `if (ct.IsCancellationRequested) break`（MainForm.cs:2118）退出，单发 SendARP 阻塞数百 ms~秒级（≈一次 ARP 超时，最坏 ~3.5s），64 线程各自独立、非叠加。`Task.Factory.StartNew(LongRunning)` 创建的是**专用后台线程**（IsBackground=true）：**进程退出不等待它们**——关窗 → Application.Run 返回 → Main 返回 → 后台线程被直接终止。**进程必能退出，无挂死、无泄漏**；代价是 worker 无清理机会（本例 worker 不持锁不写文件，可接受）。
3. **UiRun 里 `run == _runSeq` 跨线程可见性**：`run` 是闭包捕获局部值（安全）；`_runSeq` 的写全在 UI 线程，扫描路径读全在 `Ui()` 转投后的回调内执行（UI 线程），写读同线程串行，**安全**。唯一跨线程读在监听循环（MainForm.cs:1933）：int 原子读，最坏读到过期值多跑一轮差集后 break，无功能危害。AddHit→MarkChip(Found) 不带 run 属合理（见 R10）。
4. **TrimLogIfNeeded 与选区/查找高亮**：见 R5——贴底才裁 + Text 整体赋值，贴底下的选区会被清；触发窗口窄，但用户可感。
5. **_scanned/_inflight 跨轮残留**：`_scanned` 无污染（break 先于 Increment）；`_inflight` 有短暂虚高，仅文案层（R4）。
6. **OnFormClosing 回滚冻结回归面**：确认——C05 只修了扫描路径；RollbackAll 内部 ArpEngine.cs:696 调同步 RemoveTempIp，关窗路径整链同步（R1）。判定为**修复范围遗漏**（上轮验收时已按「扫描路径」口径通过，未覆盖关窗链路），非新引入。
7. **Elevate 8 秒交接竞态**：确认存在（R2）。旧进程最坏 6s×N 同步回滚 + Application.Exit 触发 OnFormClosing **第二遍** RollbackAll，两者叠加超 8s 的窗口是真实面。
8. **ReportCrash 模态框在非 UI 线程**：确认存在（R3），UnobservedTaskException 场景（finalizer 线程）最值得防。

## 七、总评

v2.0.8–v2.0.18 十一轮修复在**扫描主工作流**上的异步化是扎实的：自管并发 + WaitAsync(ct) 的组合正确解决了 Parallel.ForEachAsync / Task.Run 两个已知死点，「取消后不再取新地址、不等在做的那次 SendARP」的语义与 UI 恢复解耦是教科书式做法；LongRunning 后台专用线程让进程退出不受在飞探测拖累；runSeq 轮次守卫、RunGuarded 双守、账本 fail-closed、--audit-ui/--audit-gdi 突变验证门禁都是可信的工程证据。

**残余风险高度集中在一条链路：同步 RollbackAll**——它是关窗（R1）、启动（R1）、提权交接（R2）三个入口的共同根因，且 MaxEntries=256 使最坏面远超 CHANGELOG 已修复的 2542ms 量级（理论 25 分钟）。建议下一版单一目标：回滚链路异步化 + 提权等待预算修正，即可同时清掉仅有的 2 条 P1。

——可靠性与并发子审，完。
