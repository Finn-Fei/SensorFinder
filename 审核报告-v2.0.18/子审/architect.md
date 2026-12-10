# SensorFinder v2.0.18 架构与桌面工程独立复审（子审：首席架构师视角）

- 复审人：.NET/WinForms 首席架构师（独立复审，未见其他评审者结论）
- 日期：2026-12-09
- 范围：MainForm.cs（2325 行，4 段全量精读）、Program.cs（613 行全量）、ArpEngine.cs（706 行全量）、UiKit.cs（561 行全量）、CHANGELOG.md v2.0.8–v2.0.18
- 方法：对每处历史修复执行三问（真的修好了 / 修彻底了吗·所有调用点 / 修出新的了吗），并对 async 化改造后的线程归属做逐调用点复核
- 结论速览：**P0 = 0，P1 = 2，P2 = 3，P3 = 7**。无阻断性缺陷；两条 P1 分别在「提权重启接力」与「netsh 超时分支的孤儿任务」上。

## 摘要表

| 编号 | 严重度 | 位置 | 摘要 | 置信度 |
|---|---|---|---|---|
| A-01 | P1 | Program.cs:142 + MainForm.cs:1704/2309 | 提权重启接力：子进程 8s 等待上限可被旧进程同步回滚（每条 netsh 最长 5s+1s）击穿，超时后误判「已在运行」退出，用户得到「提权成功却没有任何窗口」 | 确认（机理+耗时推算） |
| A-02 | P1 | ArpEngine.cs:372-389 | RunNetshAsync 超时分支的 outTask/errTask 成为未观察孤儿任务：Kill 后 Process.Dispose 与管道读取竞争可能令其以异常完成，GC 时进入 UnobservedTaskException → ReportCrash 弹「出错了」对话框 + 写 crash.log | 通道确认；触发概率疑似 |
| A-03 | P2 | MainForm.cs:1675-1719/2298-2322、Program.cs:74 | 三处同步 RollbackAll（Elevate 内 + 关窗 + 启动）全部在 UI/主线程逐条执行，每条最长 5s 超时 + 1s Kill 确认；Elevate 路径还叠加双重回滚，N 条残留时窗口无响应数十秒 | 确认 |
| A-04 | P2 | MainForm.cs:68/86-87/634 | `_scale` 构造期取主屏 DPI 后固化；PerMonitorV2 跨屏移动/系统缩放变化后 SyncRootHeight 的需求高度（940×_scale）失真 | 疑似 |
| A-05 | P2 | MainForm.cs:1615-1621/1734/2116-2119 | C60 轮次守卫未覆盖 AddHit→MarkChip(run=-1) 链路：探测线程在 ct 检查与投递之间存在竞态窗口，新一轮开始后仍可投递无守卫的 MarkChip(Found) | 疑似 |
| A-06 | P3 | MainForm.cs:1442-1450 | TrimLogIfNeeded 的 `_log.Text = keep` 重置撤销栈、选中与光标位置；因只在底部视角裁剪，实际影响有限 | 确认机理 |
| A-07 | P3 | MainForm.cs:2285-2296/1799/1830-1831 | 清空结果不重置 _sortProp/_sortAsc 与排序箭头：清空后首次点同一表头延续旧升降序、旧箭头残留在空表上 | 确认 |
| A-08 | P3 | MainForm.cs:32 | ToolTip 组件未加入任何容器、无 Dispose；其原生 tooltip HWND 靠 GC 终结器回收 | 确认 |
| A-09 | P3 | ArpEngine.cs:383-385 | RunNetshAsync 超时分支丢弃 partial output；同步版 RunNetsh（ArpEngine.cs:332-336）会附带已读到的输出尾部，两版语义不一致 | 确认 |
| A-10 | P3 | ArpEngine.cs:469 | PickFreeHost 的占用探测 TryArp(ip, null, …) 未绑定源接口：多网卡下占用判定可能从错误接口发出 | 确认机理，影响低 |
| A-11 | P3 | MainForm.cs | 2325 行单文件：UI 构建（~600 行）、业务流程（扫描/监听 ~450 行）、Win32 互操作、审计探针（~40 个 internal 入口）混杂，继续演进的可维护性风险 | 确认 |
| A-12 | P3 | MainForm.cs:251/289 | 历史窗口非模态（审计）路径 extraFonts 永不释放且窗口关闭无回收钩子；当前仅审计模式使用，可接受但未在代码注明 | 确认 |

## 目录

1. [P1 明细](#p1-明细)
2. [P2 明细](#p2-明细)
3. [P3 明细](#p3-明细)
4. [七项指定核验的三问验收结论](#七项指定核验)
5. [线程模型总表（async 化改造复核）](#线程模型总表)
6. [干净区域（≥8 条）](#干净区域)

（以下各节分批写入）

## P1 明细

### A-01｜提权重启接力：8 秒等待上限可被旧进程回滚击穿（P1，确认）

**位置**：Program.cs:138-155（EnsureSingleInstance/WaitOne 8000）；MainForm.cs:1675-1719（Elevate 回滚 + Application.Exit）；MainForm.cs:2298-2322（OnFormClosing 再回滚）；ArpEngine.cs:307-348（RunNetsh 同步版）

**摘录**：
```csharp
// Program.cs:142
try { owns = _instanceMutex.WaitOne(waitForPredecessor ? 8000 : 0); }
// MainForm.cs:1711
Application.Exit();
// MainForm.cs:2309
var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);
```

**机理**：Elevate 成功路径的退出序列是「子进程已带 `--elevated-restart` 启动 → 旧进程 Elevate 内同步 RollbackAll → Application.Exit → OnFormClosing 内**再一次** RollbackAll → 进程真正退出 → 子进程 WaitOne 返回」。三处耗时叠加：
1. Elevate 内 RollbackAll：每条残留地址走同步 RunNetsh，进程正常退出路径约 0.1–0.5s/条；若某条 netsh 挂起则最长 5s（超时）+ 1s（Kill 确认）= **6s/条**（CHANGELOG v2.0.16 自己写明「每条 6 秒」量级）。
2. OnFormClosing 的第二次 RollbackAll：账本已被第一次清空时通常 0 开销，但第一次部分失败（fail>0 条目保留）时**逐条再耗 5s+**。
3. Application.Exit 只触发消息循环退出，非同步点——等待子进程的只有 8s。

N≥3 条慢回滚（或第 1 条 netsh 挂 5s + 2 条正常慢）即可令总耗时超 8s：子进程 WaitOne 超时 → `owns=false` → 走 TryActivateExisting。此时旧进程可能已退出（FindWindow 找不到旧窗口，返回 false）→ 弹「已经在运行」提示框后子进程退出。**用户看到的是：点了 UAC「是」，UAC 过了，然后既没有旧窗口也没有新窗口，只剩一个莫名其妙的「已在运行」框**——这正是 C30 修复要防的现象，以另一种形式复活。

另外注意 Elevate → Application.Exit → OnFormClosing 是**双重回滚**设计（Elevate 一次、关窗一次）。第二次通常空转，但在第一次部分失败时会串行叠加，属于放大项。

**影响**：提权重启的「必达」承诺（子进程必然接手）在残留条目多的机器上系统性失效；越是在「临时地址撤销失败」的病态环境（恰恰是最需要提权修配置的环境），接力越容易断。

**修复建议**：
- 子进程侧：WaitOne 超时后不要立即判「已在运行」，先回查前驱是否仍在（e.g. 探测 `--elevated-restart` 父进程句柄是否仍存活，或旧进程退出前写一个「handoff-done」标记文件/命名 EventWaitHandle）；前驱还活着就继续等（无上限或更长上限）。
- 或旧进程侧：Elevate 内回滚挪到后台线程并先 `Mutex.ReleaseMutex()` 再回滚，让子进程立即接手（回滚与子进程启动回滚本就有账本锁 + 实例锁双保险，串行等待并无必要）。
- 消除双重回滚：Elevate 已回滚过的条目从账本 Forget，OnFormClosing 天然空转即可，无需叠加耗时（当前实现其实已如此，但 Elevate 失败保留条目时仍叠加——建议 OnFormClosing 跳过「本轮 Elevate 已处理过的同一批」）。

**三问**：真的修好了吗——常规场景（0–2 条残留、netsh 正常）修好了；修彻底了吗——8s 是硬上限且无回查机制，未覆盖慢 netsh/多残留；修出新的了吗——双重回滚叠加是新引入的放大项。置信度：确认（机理 + CHANGELOG 自述耗时 + 代码路径三重印证；本机未实测 UAC 成功路径）。

### A-02｜RunNetshAsync 超时取消分支遗留未观察任务（P1，通道确认）

**位置**：ArpEngine.cs:372-389

**摘录**：
```csharp
var outTask = p.StandardOutput.ReadToEndAsync(ct);   // 372
var errTask = p.StandardError.ReadToEndAsync(ct);    // 373
...
catch (OperationCanceledException)
{
    try { p.Kill(entireProcessTree: true); } catch { }   // 383
    if (ct.IsCancellationRequested) throw;               // 384
    return "netsh 执行超时（5 秒），已强制结束";          // 385
}
string outText;
try { outText = (await outTask ...) + (await errTask ...); }   // 388 —— 仅超时-未取消路径会走到
catch { outText = ""; }
```

**机理**（分两条路径核验，这是任务指定的第 ① 问）：

- **用户取消路径（ct 已取消，384 行 throw）**：`ReadToEndAsync(ct)` 的 ct 就是同一个已取消令牌，管道读取会以 OperationCanceledException 完成。但 **throw 之后 outTask/errTask 再无人 await**——若它们尚未完成（Kill 与取消令牌触发有竞态），就是孤儿任务。它们最终会以 OCE 完成；OCE 是「可接受」异常，`TaskScheduler.UnobservedTaskException` 对 OperationCanceledException 有豁免（.NET Core 2.0+ 不再升级为进程崩溃），所以此路径**不会**触发崩溃兜底，但也没有任何回收动作。
- **超时路径（limit.Token 取消、ct 未取消，385 行 return）**：此时 outTask/errTask 的 ct **没有**被取消。Kill(entireProcessTree) 之后进程树的句柄管道关闭，ReadToEndAsync 正常情况下会随之完成——但存在两个真实缺口：
  1. **Process.Dispose 与读取竞争**：370 行 `using var p` 在 return 时触发 Dispose，netsh 进程句柄被释放。管道读取基于独立的管道句柄，通常仍能完成；但若 Kill 失败（383 行 catch 吞掉）且进程树持有管道写端的子进程存活，读取永不完成——孤儿任务挂到进程结束，泄漏一个线程池读取状态机。
  2. **若读取以非 OCE 异常完成**（IOException/管道断裂时序问题）：无人 await，进入 GC 终结 → `TaskScheduler.UnobservedTaskException` → Program.cs:99-104 的处理器**弹 MessageBox「出错了」并写 crash.log**。扫描中一次 netsh 超时的几秒后，用户可能突然看到与本次操作无关的崩溃框——严重干扰排障。

**关键对比**：同步版 RunNetsh（ArpEngine.cs:325-341）在同一场景下用 `JoinIfDone`（只取 `IsCompletedSuccessfully` 的结果）+ 有界 `Task.WaitAll(1000)` 收尾，结构性避免了此问题；异步版没有对称的收尾，两版语义不一致（见 A-09）。v2.0.16 CHANGELOG 明言该教训（「只拼接已完成的流」），但只修了同步版。

**影响**：低概率但高干扰——非确定性的延迟崩溃弹窗 + 无根据的 crash.log 记录；Kill 失败时每次超时泄漏一个挂起的管道读取。

**修复建议**：超时分支复用 JoinIfDone 语义：return 前对 outTask/errTask 做一次有界等待（如 `Task.WhenAll(outTask, errTask).Wait(500)`，异常吞掉）；或至少把两个任务的异常显式观察（`_ = outTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted)`）；用户取消路径同样补一个 ContinueWith 观察器，统一收口。

**三问**：真的修好了吗——主流程（netsh 正常返回）修好了；修彻底了吗——超时/取消两个出口的任务收尾没做，同步版的 JoinIfDone 经验没有移植；修出新的了吗——是，`UnobservedTaskException` 处理器（v2.0.12 新增）与孤儿任务组合出「延迟弹窗」这一新失败模式。置信度：通道确认（代码路径确凿）；实际触发概率为疑似（需要 Kill 后管道异常/永不完成的具体时序）。


## P2 明细

### A-03｜三处同步 RollbackAll 阻塞 UI/主线程（P2，确认）

**位置**：MainForm.cs:1704（Elevate，UI 线程）、MainForm.cs:2309（OnFormClosing，UI 线程）、Program.cs:74（Main，主线程，Application.Run 之前）

**摘录**：`var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);`（三处相同）

**机理**：RollbackAll 内部逐条调用**同步版** `ArpEngine.RemoveTempIp`（ArpEngine.cs:696），每条含同步 RunNetsh：正常 0.1–0.5s、超时 5s + Kill 确认 1s。账本条目上限 256（TempIpJournal.cs:540）。
- 关窗路径：UI 线程上最长 256 × 6s ≈ 25 分钟——虽有 MaxEntries 防灌入，但正常使用几十条残留 + 一两条 netsh 挂起就会让「点关闭」无响应十几秒到数十秒，Windows 会给窗口盖「未响应」白影。CHANGELOG v2.0.16 的 C31 修复动机正是「UI 线程 WaitForExit 堵死消息泵」，但**只修了扫描路径**（RunNetshAsync），回滚路径仍全部同步。
- 启动路径（Program.cs:74）：Main 线程上同步回滚，回滚期间无消息泵——表现为「双击后过了 N 秒窗口才出来」，用户易再双击一次（被单实例守卫拦住，反而显得「打不开」）。
- Elevate 路径叠加 A-01 的双重回滚（见 A-01）。

**为什么当初不能 async**：OnFormClosing/启动时消息泵即将停转，async continuation 不会执行——代码注释（MainForm.cs:2304）自己说清了这一点，判断正确。但正确解法是「**同步但移出 UI 线程**」或「有界」：例如关窗时先 Cancel 扫描，再同步回滚但每条带短超时（RunNetsh 加 timeout 参数，如 2s）；或启动路径在显示主窗后用 Loading 态异步回滚（新进程的启动回滚不急于在 Application.Run 前完成——单实例锁已保证无并发实例）。

**影响**：残留多/netsh 慢的机器上，关窗卡顿、启动延迟、提权卡死（A-01）；用户体验退化且有「窗口未响应」观感。

**修复建议**：启动路径改为「先出窗、后台回滚、完成后 Log」；关窗路径给同步回滚加每条超时上限与总量上限（超限则只 Log 剩余条目交给下次启动）；Elevate 路径按 A-01 建议移出 UI 线程或先行释放 Mutex。

**三问**：修好了吗——回滚语义（excludeUser、fail-closed、幂等）是好的；修彻底了吗——线程模型上没有，v2.0.11 的 async 化只覆盖扫描路径，回滚路径全部漏网；修出新的了吗——A-01 的 8s 击穿正是这套同步回滚与接力机制组合出来的。置信度：确认。

### A-04｜`_scale` 构造期固化，跨屏/DPI 变化后需求高度失真（P2，疑似）

**位置**：MainForm.cs:68/86-87（构造期 PrimaryDpiScale 固化）、MainForm.cs:634（SyncRootHeight 使用）、MainForm.cs:96（AutoScaleMode.Dpi + PerMonitorV2）

**摘录**：
```csharp
private double _scale = 1.0;   // 主显示器 DPI 缩放比（构造期算一次）
...
int need = (int)(RequiredContentHeight * _scale);
```

**机理**：注释自己写明「窗口构造期还没有句柄，Control.DeviceDpi 恒为 96」，因此取**主屏** DC DPI 固化。但项目启用 PerMonitorV2（Program.cs:47 注释、ApplicationConfiguration.Initialize 默认）。后果：
1. 窗口拖到副屏（不同缩放，如主屏 175% 副屏 100%）后，WinForms 会对控件做 PerMonitorV2 重缩放，但 `_scale` 仍是 175% → `need = 940×1.75 = 1645`，而副屏逻辑客户区按 100% 算只需 940 → 内容比需要的撑出一倍高度，Form.AutoScroll 出「不该有的滚动」且滚动范围虚高；反向（主屏 100% 拖到 175%）则 need=940 太小 → 内容被压回 C06 想防的形态。
2. 用户改系统缩放后重开窗口不受影响（构造期重读），但运行中改缩放（PerMonitorV2 会实时 WM_DPICHANGED）同样失真。
3. `RequiredContentHeight = 940` 是逻辑像素经验值，与实际内容高度之间靠 Resize→SyncRootHeight 的 max() 兜底——但 `_root` 的行全是 AutoSize + 最后一行 Percent 100，根容器自身 AutoSize=false， Dock=Top 高度完全由 SyncRootHeight 决定，没有任何「按内容实测」的反馈环。940 是否还对得上五块内容的当前真实需求，纯靠人工维护（CHANGELOG v2.0.8 写过 861+padding≈940 的推导，其后 v2.0.12–v2.0.18 多次动过结果区行高/字号，未见 940 复核记录）。

**影响**：混合 DPI 双屏用户布局错位（多滚动条或内容被压）；单屏 175% 本机（本机实测环境）不受影响——所以 sf_verify 全过。这解释了为什么门禁抓不到。

**修复建议**：SyncRootHeight 里不用 `_scale`，改用 `_root.DeviceDpi`（运行时随 WM_DPICHANGED 更新）；并补一个 `WmDpiChanged`/`DpiChanged` 事件处理调用 SyncRootHeight。更进一步：`need` 从 `_root` 的 PreferredSize 实测推导，940 只做下限。

**三问**：C06 修好了吗——单屏修好了；修彻底了吗——PerMonitorV2 承诺了跨屏，`_scale` 固化令承诺漏气；修出新的了吗——v2.0.8 引入的这套 root Dock=Top+SyncRootHeight 机制本身是新代码，带着这个固化假设出生。置信度：疑似（机理确凿，混合 DPI 实测未做；本机单屏 175% 无法复现）。

### A-05｜轮次守卫的漏网调用点：AddHit→MarkChip(run=-1) 与探测线程竞态（P2，疑似）

**位置**：MainForm.cs:1615-1621（MarkChip 默认 run=-1）；MainForm.cs:1734（AddHit 内 MarkChip(subnet, Found) 无 run）；MainForm.cs:2116-2119（探测线程：`if (ct.IsCancellationRequested) break; if (found) AddHit(...)`）；MainForm.cs:2002-2003（UiRun/ChipMark 封装只覆盖扫描循环自身的投递）

**摘录**：
```csharp
// 2108-2119 探测线程
while (!ct.IsCancellationRequested) {
    ...
    bool found = ArpEngine.TryArp(...);          // 阻塞数秒
    if (ct.IsCancellationRequested) break;
    if (found) AddHit(target, mac, "主动扫描", ms);   // ← run 守卫在这里断链
```

**机理**（任务指定第 ⑤ 问）：C60 的守卫体系是「扫描循环自身的投递带 run（UiRun/ChipMark），MarkChip/SetCurrent 有 run>=0 检查」。但 **AddHit 是公共入口，内部 `MarkChip(subnet, ChipState.Found)` 用默认 run=-1，`run >= 0 && run != _runSeq` 对 -1 恒放行**。漏网链条：
1. 探测线程在 2117 行 `ct.IsCancellationRequested` 检查通过（还没停）；
2. UI 线程此刻用户点「停止」→ finally → `_busy=false` → 立刻再点「开始监听」→ `run = ++_runSeq`（+1）→ 监听循环启动、把某些网段 chip 标记为监听中状态；
3. 探测线程继续执行 2119 行 `AddHit(...)` → 该投递在 UI 线程执行时**无轮次守卫** → `MarkChip(subnet, Found)` 把上一轮的网段绿块打上（该网段属于上一轮的 subnets，新一轮监听不涉及，但 _subnetChips 若因 UpdatePlan 重建前恰逢其时——`UpdatePlan` 在监听开始时不会重建 chip，风险窗口较小；更直接的是 `AddHit` 本身会把 `_hitByIp/_hits` 写进新一轮的结果表——上一轮的迟到命中被计入新一轮「本次新增」计数，且日志多出一条上一轮的「★ 发现设备」）。

竞态窗口是「TryArp 返回后、BeginInvoke 排队执行前」的一段，真实存在但窄（毫秒级到数十毫秒）。`_hits` 数据污染比 chip 状态污染更实际：新一轮的「本次新增 N 条」统计会把上一轮迟到命中算进去。

**注意**：监听循环自己的 `AddHit`（1937-1939 行）前有 `if (run != _runSeq) break;`（1933）守卫；扫描循环的探测线程 AddHit **没有任何等效守卫**。这是不对称的，注释（2117「取消后不再写任何 UI」）只挡了「已取消」，没挡「已换轮」。

**修复建议**：给 AddHit 加 run 参数（默认 -1 保持现有监听/审计调用兼容），扫描探测线程传本轮 run，AddHit 内与 MarkChip 同样 `run >= 0 && run != _runSeq` 时丢弃。

**三问**：C60 修好了吗——MarkChip/SetCurrent 主链路修好了；修彻底了吗——AddHit 入口漏网，扫描探测线程与监听循环守卫不对称；修出新的了吗——_runSeq 机制本身是新引入，其边界遗漏是新问题。置信度：疑似（代码路径确凿，触发需要毫秒级竞态窗口，未实测复现；建议按机理修复）。


## P3 明细

### A-06｜TrimLogIfNeeded 的 Text 赋值重置选择/撤销栈/滚动状态（P3，确认机理）

**位置**：MainForm.cs:1442-1450

**摘录**：`_log.Text = keep;`

**机理**（任务指定第 ⑥ 问）：TextBox.Text 赋值会：①清空系统撤销栈（对 ReadOnly 日志无功能影响，但 EM_CANUNDO 归零——无实际害处）；②把光标与 SelectionStart 重置为 0；③触发一次全量重排/重绘。缓解因素（设计者显然考虑过）：只在 `atBottom==true`（用户视角在底部）时裁剪，随后 Log 的 `if (atBottom)` 分支立即 `SelectionStart=TextLength; ScrollToCaret()` 恢复跟随——**滚动位置被正确恢复**。遗留小缺口：a) 用户若在日志框里有选中内容（在底部视角时选中一段正在复制），裁剪瞬间选中丢失——只读日志的选中通常短暂，影响极小；b) `_log.Text = keep` 与 AppendText 之间没有 `_updatingScrollBar` 保护——Text 赋值改变 ClientSize 触发 SizeChanged → UpdateLogScrollBar（1474 行防重入在，但 Text 变化引发的折行数变化 → 判定翻转 → ScrollBars 切换 → 复位顶部的风险由 follow 逻辑兜住，`--audit-ui` 已断言过该行为链）。**结论：三问上 v2.0.16→v2.0.17 的修复是合格的（20 万上限真正生效、视角恢复正确），本条只余选中丢失这一边缘项**。建议：裁剪前记录 `SelectionStart/SelectionLength`，若跨过裁剪点则置 0，否则按偏移恢复。置信度：确认机理；用户影响 P3。

### A-07｜清空结果不重置 _sortProp/_sortAsc 与排序箭头（P3，确认）

**位置**：MainForm.cs:2285-2296（BtnClearHits_Click）；MainForm.cs:1798-1831（SortByColumn 读取 _sortProp）；MainForm.cs:1830-1831（箭头绘制）

**机理**（任务指定第 ⑦ 问）：SortByColumn 的升降序逻辑依赖 `_sortProp != prop || !_sortAsc`；`_hits.Clear()`（2290）清数据但不清 `_sortProp/_sortAsc`，也不清各列 `SortGlyphDirection`（空表 `_grid` 上旧箭头仍显示）。后果：清空 → 首次点**上次排过的同一列**表头：`_sortProp == prop` 且 `_sortAsc` 保留旧值 → 第一次点击就呈现「降序」语义（用户预期第一次点击=升序）；新数据进来后按错误初相排序。同时空表上残留的箭头方向具有误导性。属交互卫生问题，不影响数据正确性。**建议**：BtnClearHits_Click 里重置 `_sortProp=null; _sortAsc=true;` 并清各列 glyph（与 SortByColumn:1830 同一循环）。三问：C36 修好了核心承诺（不动日志/撤销清单，audit-ui 有断言）；交互状态的收尾没做。置信度：确认。

### A-08｜ToolTip 组件未 Dispose（P3，确认）

**位置**：MainForm.cs:32（`private readonly ToolTip _tip = new()...`）

**机理**：ToolTip 是组件（非 Control），`Components` 集合为空——它不会被 Form 的 Dispose 链释放，代码中无任何 Dispose 调用。其原生 tooltip 控件 HWND 靠 GC 终结器释放（WinForms ToolTip 有终结器）。对单窗体、进程退出的本工具，无实质泄漏（进程退出全回收）；但与项目「Dispose 治理有据可查」（--audit-gdi 判据、Chip.Dispose 兜底）的标准不一致。**建议**：加入 `components` 容器或 OnFormClosing 显式 Dispose。三问：C24（控件 Dispose 治理）修得很好——Chip/字体治理是全项目最扎实的部分；但 ToolTip 这个非控件组件漏在治理体系外。置信度：确认；严重度 P3（单进程生命周期无实际泄漏）。

### A-09｜RunNetshAsync 超时分支丢弃 partial output，与同步版语义不一致（P3，确认）

**位置**：ArpEngine.cs:385（`return "netsh 执行超时（5 秒），已强制结束";` 无输出尾部）对比 ArpEngine.cs:332-336（同步版 JoinIfDone + tail）

**机理**：超时返回的错误文本不含任何 netsh 已产出的 stdout/stderr——用户只看到「超时」不知道 netsh 报了什么（netsh 挂起时输出往往恰是排障关键：如「另一个 netsh 实例持有配置」）。outTask/errTask 此刻未完成是常态，但 Kill 后它们通常**很快**完成——同步版给了 1 秒收尾窗口（331 行 WaitForExit(1000)），异步版 return 前零等待。**建议**：return 前对 outTask/errTask 做 `Task.WhenAll(...).Wait(300)` 级的有界等待，取到的拼进 tail；同时这也是 A-02 的观察器收口点，一举两得。三问：C31 修复——同步版修彻底了，异步版（v2.0.11 新增）没有继承该语义，「修出新实现时忘了老教训」。置信度：确认。

### A-10｜PickFreeHost 的 TryArp 占用探测未绑定源接口（P3，确认机理、影响低）

**位置**：ArpEngine.cs:469（`if (TryArp(ip, null, out _, out _)) continue;`）

**机理**：v2.0.13 给扫描路径的 TryArp 加了 srcIp 绑定（C14），但 PickFreeHost 内判定「候选地址是否有人用」的 TryArp 仍传 null（由路由表决定出口）。多网卡/VPN 下，对目标网段候选地址的占用探测可能从别的接口发出——别人用着该地址却探测为「空闲」→ 临时地址与之撞车（正是 C14 想防的事故，在选地址环节重新开了一个口子）。缓解：判定链前置了「本机已用 + ARP 缓存」两道与路由无关的检查，且 TryArp 探测本身就是对**目标网段**发 ARP，源未绑定时内核会按路由选出口——若目标网段只挂在所选网卡上（直连场景），路由通常正确。**建议**：PickFreeHost 增加 srcIp 参数（扫描路径调用处传本机地址；本机无该网段地址时本来就是「要加临时地址」的场景，可保持 null 并注释说明）。三问：C14 修好了主链路；调用点没修彻底（PickFreeHost 是 TryArp(ip,srcIp) 的第二个内部调用者，v2.0.13 未同步）。置信度：确认机理；直连单网卡场景影响低，多网卡场景疑似可触发。

### A-11｜MainForm.cs 2325 行单文件的可维护性（P3，确认）

**位置**：MainForm.cs 整体

**机理**：单文件承担：UI 构建（579-1322，约 740 行）、显示刷新（1324-1673）、业务流程（监听 1872-1952 / 扫描 1978-2191 / 地址操作 2194-2275）、Win32 互操作（137-160/1392-1407）、CHANGELOG 渲染器（128-502，约 375 行，与主窗体职责无关）、审计探针（519-576）。CHANGELOG 渲染器（ParseChangelog/RenderVersions/RenderTableRow/AppendInline）是纯文本渲染域，迁出即可减 350+ 行；Win32 互操作可归并入 NativeMethods；扫描/监听流程可提为 ScanController（其 `_busy/_quickBusy/_runSeq/_cts` 状态群是天然的聚合边界）。**值得注意的是**：项目注释质量极高（每处修复带编号、动机、实测数据），这是单文件尚可维护的主因；但 12 轮迭代 +75% 行数的增速下，下一个 v2.1 若继续在此文件累积，回归风险将非线性上升。置信度：确认（架构判断，非缺陷）。

### A-12｜历史窗口非模态路径的资源生命周期（P3，确认）

**位置**：MainForm.cs:251/278-290

**机理**：`ShowHistory(modal:false)`（审计用）时 `HistoryDialog = dlg` 持引用，extraFonts 与 dlg **永不 Dispose**，窗口关闭亦无回收钩子。注释说明了原因（「窗口仍在显示，字体被 RichTextBox 持有」），字体对象由 GC 终结器兜底。当前仅 `--layout-history`/`--shot` 审计模式走此路径（进程随后退出），无实际泄漏；但该方法是 `internal`，若未来复用于「并排显示历史与主窗」的产品功能，将成真实泄漏点。**建议**：给 dlg 挂 FormClosed 处理器 Dispose extraFonts 与自身，并置 HistoryDialog=null。置信度：确认；当前影响为零。


## 七项指定核验

### ① RunNetshAsync 超时取消分支 Kill 后 outTask 的 ReadToEndAsync(ct) 是否必然完成

**不必然。** 分两条路径（详 A-02）：
- ct 已取消（用户停止）：ReadToEndAsync(ct) 收到取消信号，以 OperationCanceledException 完成——**会**完成，但完成时无人 await（384 行 throw 后即弃），成为孤儿；OCE 属豁免异常，不会触发 UnobservedTaskException 弹窗。
- ct 未取消（纯超时）：outTask 的 ct **未被取消**，其完成依赖管道写端全部关闭。`Kill(entireProcessTree:true)` 正常会令其完成；但 **Kill 可能失败且被 383 行 catch 静默吞掉**（权限/竞态），此时若有子进程持有管道写端，读取**永不完成**——孤儿任务挂到进程结束。若其以非 OCE 异常完成，GC 终结时触发 UnobservedTaskException → ReportCrash 弹「出错了」。对比同步版 RunNetsh 的 JoinIfDone + 有界 WaitAll（331-341 行），异步版缺同等收口。**置信度：通道确认；触发时序疑似。**

### ② EnsureSingleInstance 的 _instanceMutex 进程生命周期持有（finalizer 释放风险）

**设计正确，无风险。** `_instanceMutex` 是静态字段（Program.cs:82），从 EnsureSingleInstance 成功（owns=true）起，被 GC 静态根引用直至进程退出——**Mutex 句柄随进程终止由 OS 回收，内核对象在所有句柄关闭时销毁**，不存在「finalizer 过早释放导致锁失守」：Mutex 的 finalizer 释放句柄会令 OS 视为 abandoned（下一个 WaitOne 抛 AbandonedMutexException——143 行已正确处理该场景）。唯一隐患是静态字段理论上可在进程存活期内被置 null——代码无任何此操作。抢锁失败路径（145-146 行）Dispose 后置 null 也正确。**结论：干净。**

### ③ Elevate 成功后子进程等 8 秒，旧进程回滚慢超 8 秒会怎样

**会击穿接力（详 A-01）。** WaitOne(8000) 超时 → owns=false → Dispose mutex → TryActivateExisting：旧窗口已退出则 FindWindow 落空 → 弹「已经在运行」→ 子进程 return 0 退出。用户视角：UAC 点了「是」，之后无任何窗口。旧进程回滚耗时 = Elevate 内 RollbackAll + OnFormClosing 二次 RollbackAll 叠加，每条 netsh 挂起时 5s+1s，≥3 条慢回滚即超 8s。**置信度：确认（机理 + 耗时上界推算）。**

### ④ SyncRootHeight 与 AutoScroll 的交互：Dock=Top 高度设置是否真的触发 Form AutoScroll

**机制成立。** Form.AutoScroll 对**超出 DisplayRectangle 的子控件**出滚动条；Dock=Top 子控件设置 Height 且该值 > ClientSize.Height 时，DisplayRectangle 被扩展（ScrollableControl 的布局会把 Dock 子控件的 bounds 纳入 DisplayRectangle），垂直滚动条出现——这正是 v2.0.8 修复后 `--layout 1792x1200` 实测「根容器保持 1645 需求高度、出滚动条」的已验证行为（CHANGELOG v2.0.8 验证记录）。防重入 `_rootHeightBusy`（628-639）处理了「设高→Layout→Resize→再SyncRootHeight」的递归链，OnShown 补调（1500）覆盖首帧。**残留缺口**：a) 只在 Resize/OnShown/BuildUi 三点调用，Form 载体上非 client 区变化（菜单/边框变化）无钩子——本窗无边框动态元素，可接受；b) `_scale` 固化问题见 A-04；c) Dock=Top 宽度上不设限，水平方向无滚动（AutoScroll 会同时开水平滚动 if 超宽——根容器 Dock=Top 实际上会拉伸至 ClientSize.Width，不会水平超宽，正确）。**结论：机制成立，边缘缺陷归 A-04。**

### ⑤ MarkChip(run=-1) 默认值与双重轮次守卫的漏网调用点

**有漏网（详 A-05）。** MarkChip 的 `run >= 0 && run != _runSeq` 对默认 -1 恒放行——这是设计意图（非轮次上下文调用不受守卫），但 **AddHit→MarkChip(1734) 是轮次上下文里走默认值的调用**：扫描探测线程 2119 行 AddHit 无 run 参数，与监听循环 1933 行 `if (run != _runSeq) break` 守卫不对称。竞态窗口=TryArp 返回后至投递执行前。另外 InjectDemo/BtnDump/AuditMark 等非轮次调用走 -1 是正确语义，无需改。**建议 AddHit 加可选 run 参数。置信度：代码路径确认；触发疑似（毫秒级窗口）。**

### ⑥ TrimLogIfNeeded 的 Text 赋值是否破坏用户当前选择/撤销栈

**部分破坏，设计上已做主要补救（详 A-06）。** 破坏面：撤销栈清空（只读日志无实际功能）、SelectionStart/Length 重置（底部视角下用户的临时选中丢失）。补救面：只在 atBottom 时裁剪 + Log 后续分支立即恢复跟随滚动（`--audit-ui` 三条断言锁定该行为）。撤销栈对本控件无用户可达功能。**结论：验收合格，余选中丢失一项 P3。**

### ⑦ _sortAsc/_sortProp 与 _hits.Clear() 的交互

**有遗留（详 A-07）。** Clear 不重置排序状态：清空后点同一表头初相错误（可能直接降序）、旧 glyph 残留空表。数据无害，交互卫生问题。另外 `BtnClearHits_Click` 正确保留了 `_addedIps`（audit-ui 断言锁定）与日志，`UpdatePlan` 重建 chip 不会恢复绿块（`found` 集合由 `_hits` 推导，此时为空——正确）。**结论：主承诺合格，排序状态收尾遗漏。**

## 线程模型总表

async 化改造（v2.0.11）后各调用的线程归属与续体回 UI 线程复核：

| 调用/块 | 执行线程 | 续体/结果回 UI 线程方式 | 判定 |
|---|---|---|---|
| BuildUi/构造链（RefreshNics 等） | UI | 同步执行（IsHandleCreated=false 时 Ui() 直通，1368 行） | ✅ |
| BtnScan_Click 入口段（SelectedNic/BuildSubnetPlan/UpdatePlan） | UI | —（纯 CPU，快） | ✅ |
| await RunNetshAsync / AddTempIpAsync / RemoveTempIpAsync / PickFreeHostAsync / WaitAddressSettledAsync | 线程池（await 前后无 ConfigureAwait(true) 但默认即回 UI 上下文；ArpEngine 内部全部 ConfigureAwait(false) 不影响外层） | BtnScan_Click 是 async void、SynchronizationContext=WinForms → await 后续体回 UI 线程 | ✅ |
| SendARP 探测（Task.Factory.StartNew LongRunning） | 专用线程 ×64（每次扫描新建，扫完销毁） | 不直接触 UI；经 AddHit/UiRun→Ui()→BeginInvoke 投递 | ✅（AddHit 守卫缺口见 A-05） |
| BtnListen_Click 整个循环 | UI 线程上的 async：Task.Delay/await 之间消息泵持续运转（RunNetsh 不出现，读 ARP 表是同步 P/Invoke，微秒级） | 全程 UI 线程 | ✅（600ms 轮询节奏合理） |
| BtnSet/BtnUndo（_quickBusy 防重入） | UI + await netsh（线程池） | async void 回 UI 线程；await 期间 _quickBusy=true 防重入、LockConfig 在扫描期另有 _busy 拦截 | ✅ |
| UiDelayClearProgress 的 Task.Run+Delay | 线程池 | Ui()→BeginInvoke；_progressGen 代次号防旧代清零 | ✅ |
| RollbackAll ×3（启动/Elevate/关窗） | **主线程/UI 线程同步** | 无续体（这正是它们必须同步的原因） | ⚠️ 阻塞（A-03） |
| UpdateHitCount（ListChanged→Ui） | ListChanged 由 UI 线程上的 _hits.Add 触发 → Ui() 走 InvokeRequired=false 直通 | ✅ | ✅ |
| _hitByIp 字典/BindingList _hits | 读写均在 UI 线程（AddHit 内层包在 Ui() 里） | — | ✅ |
| TaskScheduler.UnobservedTaskException | GC 终结器线程 | ReportCrash 弹 MessageBox（MessageBox 跨线程弹窗可工作但可能 Z 序异常） | ⚠️（A-02 的出口） |
| RunNetshAsync 内部 | 线程池（ConfigureAwait(false) 全对） | 结果字符串返回给调用方 | ✅ |

**总评**：v2.0.11 的 async 化在线程归属上是干净的——所有 UI 触碰经 Ui()/UiRun 包裹，ArpEngine 层全部 ConfigureAwait(false)，64 探测线程用 LongRunning 专用线程避免了线程池饥饿（CHANGELOG 记录了 36.8s→16.8s 的实测依据，判断正确）。两处遗留：回滚路径未 async 化（A-03，有合理原因但无补偿）、AddHit 缺轮次参数（A-05）。

## 干净区域

1. **Ui()/RunGuarded 双层防线（MainForm.cs:1362-1390）**：投递端查生命周期 + 执行端 RunGuarded 再守一次，吞 ObjectDisposedException/InvalidOperationException，并区分「关窗竞态正常结局」与真异常（Trace 落痕）。这是 C25 修复的教科书实现。
2. **Chip 字体 Dispose 治理（UiKit.cs:366-454）**：Bold 切换防抖（`if (_bold == value) return`）+ 共享字体白名单（Theme.IsSharedFont）+ Dispose 兜底 + --audit-gdi 突变验证（+769 判据）。全项目最扎实的资源治理。
3. **TempIpJournal 的锁纪律（ArpEngine.cs:536-705）**：进程内 lock + 跨进程 Mutex + AbandonedMutexException 的唯一正确处理（v2.0.15，含突变实测 26ms vs 6ms）+ fail-closed + 原子写（tmp+Move）。并发设计完整。
4. **RunNetsh 同步版的超时收口（ArpEngine.cs:325-345）**：JoinIfDone 只取已完成流、Kill 后 WaitForExit(1000) 确认、ExitCode 取不到不抛。C31 修复彻底（异步版未继承该语义，见 A-09，属异步版自身的债）。
5. **扫描取消的线程设计（MainForm.cs:2094-2142）**：不用 Parallel.ForEachAsync/Task.Run 的理由（等在途委托 vs 线程池饥饿）均有实测数据支撑；WhenAll().WaitAsync(ct) 让「等待」可取消；循环顶 + 本网段收尾后（2154）双重 ThrowIfCancellationRequested 修正了停止语义反向的 C60 前身问题。
6. **UpdateLogScrollBar 防震荡（MainForm.cs:1470-1495）**：`_updatingScrollBar` 防重入 + 进出双阈值滞后（±1/±2 行）+ 切换后 follow 恢复——v2.0.17 抓出的「视图永久卡顶」问题被完整闭环，--audit-ui 断言锁定。
7. **设计令牌治理（UiKit.cs Theme）**：全项目零内联色值/字体散落；FocusRing 按底色明暗反色解决了 Accent-on-Accent 隐形焦点（v2.0.12，含对比度实测 5.17/9.14）；TextTertiary 的 4.39→4.76 调整有计算依据。
8. **Elevate 的顺序修正（MainForm.cs:1675-1719）**：先 UAC 后回滚、1223 取消码单独 catch、子进程标记参数——C30 的主路径修复正确（遗留的 8s 上限问题在 Program 侧，见 A-01）。
9. **监听基线的三重防线（MainForm.cs:1902-1929）**：ClearArpError 防污染、读失败不更新基线（continue）、重试 3 次后放弃——C16/C35 的误报面被系统性关闭。
10. **布局审计链路本身**：JSONL dump + meta 首行 + 空输入 exit 2 + 历史窗纳入审计——验证工具的可信度工程（v2.0.8 重写 + v2.0.17 抓截图通道失真）在同类项目中罕见。

## 总评

这套代码在「修复—验证—防回归」的工程纪律上属于高水平：65 条历史发现逐条闭环、门禁可突变验证、覆盖盲区如实声明。本轮 12 条新发现中无 P0，2 条 P1 都集中在**进程边界**（提权重启接力、孤儿任务收口）——恰好是单进程内自动化门禁最难覆盖的区域，与 CHANGELOG 自认的覆盖盲区（「提权成功路径未端到端验证」「超时分支未真实触发」）吻合。建议 v2.0.19 优先修 A-01（子进程等待改为无上限回查前驱存活）与 A-02（超时分支任务观察器，兼修 A-09），二者改动面小、互不纠缠；A-03/A-04 可合并为一次「回滚线程模型 + DPI 响应」的专项。

（完）
