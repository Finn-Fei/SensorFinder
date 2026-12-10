# 可靠性 / 并发子审（SRE 视角）— SensorFinder

- 评审对象：`MainForm.cs`（1752 行）、`ArpEngine.cs`（368 行，含 TempIpJournal）、`Program.cs`（195 行）、`UiKit.cs`（502 行）。
- 方法：四文件全量静态精读 + 故障注入推演。本子审未执行运行时注入，推演表为基于源码的机理演绎，行号以当前工作区版本为准。
- 继承说明：前评审者草稿 `.reliability.md.box-agent-02582c93d83f4e80b41c69fed1e3d249.part` 在工作区已不存在（读取返回 File not found，全区 glob 无 `*.part`）。本终稿按任务交接的草稿总览口径（21 条，P1×5/P2×13/P3×3，R01~R05 主题）对源码全量复核后重建，R01~R04 结论与交接主题一致且行号已重新核实。此为唯一证据缺口：无法逐字比对草稿原文。

## 结论摘要

共 **21 条发现：P0×0，P1×5，P2×13，P3×3**。核心风险集中在三处：① 账本/互斥量异常路径（R01/R02/R16）会让"临时地址必被回收"这一产品承诺静默失效；② 提权与双实例路径会误删用户保留地址或拆走另一实例的在用地址（R03/R04）；③ 扫描状态机的全部同步重活（netsh/Ping/ARP 读/回滚）都压在 UI 线程（R05~R09），最坏分钟级冻结，直接诱发"关窗冻结→强杀→AbandonedMutex"恶性链（推演表 T8）。

## 线程模型总览

| 执行体 | 承载工作 | 依据 |
|---|---|---|
| UI 线程（STA） | 全部控件读写；扫描/监听 `async void` 主体的同步段（ReadArpCache、PickFreeHost、Add/RemoveTempIp、finally 回滚）；日志追加；关窗/启动/提权回滚；账本全部操作 | MainForm.cs:1534/1581/1737、Program.cs:54 |
| 线程池 | `Parallel.ForEachAsync` ≤64 worker（SendARP + Interlocked 计数 + BeginInvoke 投递）；`UiDelayClearProgress` 的 Task.Run；RunNetsh 双流 ReadToEndAsync | MainForm.cs:1645-1654/1329、ArpEngine.cs:196-197 |
| 跨进程 | `Local\SensorFinder_PendingIps` Mutex + `pending_ips.txt` 账本序列化多实例账本访问；**无单实例互斥** | ArpEngine.cs:279、Program.cs:9-58 |

封送统一走 `Ui()`→`BeginInvoke`（MainForm.cs:1213-1230），无同步 `Invoke`，故无经典封送死锁；但 BeginInvoke 回调内的重活仍在 UI 线程同步执行，异步化只覆盖了 ARP 探测段。

## 发现总览（21 条）

| ID | 级别 | 标题 | 主要位置 |
|---|---|---|---|
| R01 | P1 | 监听基线污染：ARP 读失败错误码无留痕→空表更新基线→全量误报 | ArpEngine.cs:113 / MainForm.cs:1554-1567 |
| R02 | P1 | AbandonedMutex 被当作获取失败：互斥量永久持有、账本停摆 | ArpEngine.cs:310 |
| R03 | P1 | 提权保留击穿：excludeUser 回滚后 Application.Exit 触发全量回滚 | MainForm.cs:1474-1478/1743 |
| R04 | P1 | 双实例拆地址：无单实例互斥，B 启动/关窗回滚拆走 A 在用地址 | Program.cs:54 / MainForm.cs:1743 |
| R05 | P1 | 扫描状态机跑 UI 线程：async void 同步段冻结界面 | MainForm.cs:1581-1690 |
| R06 | P2 | RunNetsh 同步链：WaitForExit/Task.WaitAll/.Result，Add/Remove 各≤9s | ArpEngine.cs:198-206/213-226/310 |
| R07 | P2 | 探测类 UI 阻塞：PickFreeHost≤1.6s、BtnDump/BtnSet 同步读 ARP | ArpEngine.cs:229-241 / MainForm.cs:1525/1700-1703 |
| R08 | P2 | 回滚串行阻塞：scan finally+IsClean、关窗/启动/提权 RollbackAll | MainForm.cs:1673-1681/1743/1474、Program.cs:54 |
| R09 | P2 | 监听循环 600ms 周期在 UI 线程读全量 ARP 表并 O(N) 差分 | MainForm.cs:1550-1567 |
| R10 | P2 | 关窗回滚与扫描循环时间窗：Cancel 不等待，回滚与在飞扫描交错 | MainForm.cs:1737-1750/1645-1689 |
| R11 | P2 | 扫描期「设为同网段」未锁 + 陈旧 nic/cache 快照选地址冲突 | MainForm.cs:1337-1348/1693-1708、ArpEngine.cs:323 |
| R12 | P2 | UpdatePlan 重建看板 Controls.Clear 不 Dispose，控件/句柄泄漏 | MainForm.cs:1389-1390 |
| R13 | P2 | Chip 私有 Font 无 Dispose 兜底，GDI 句柄泄漏 | UiKit.cs:329-335 / MainForm.cs:1431 |
| R14 | P2 | ShowHistory 非模态分支 extraFonts/对话框不释放 | MainForm.cs:256-270 |
| R15 | P2 | catch 过宽/空吞：探测、提权取消、Ui 兜底掩盖真实故障 | ArpEngine.cs:85/154/178/210、MainForm.cs:1480 |
| R16 | P2 | 账本 Load/Save/Acquire 静默吞错，Record 失败无感知→地址失管 | ArpEngine.cs:294/307/310/315-330/217 |
| R17 | P2 | 无全局异常兜底：未挂 ThreadException/UnhandledException 等 | Program.cs:52-58、MainForm.cs:1516 |
| R18 | P2 | 日志 TextBox 无上限：长时监听内存增长 + 追加/重绘变慢 | MainForm.cs:1249-1271 |
| R19 | P3 | 快速连点/进度代次交错：_busy/_progressGen 跨线程读无屏障 | MainForm.cs:1326-1334/1576 |
| R20 | P3 | _hits/_hitByIp 永不清空，AddHit 查重 O(n) 线性扫描 | MainForm.cs:19-20/1498 |
| R21 | P3 | UpdatePlan 每按键全量重建 chip：GDI/布局 churn 无防抖 | MainForm.cs:539/1365-1414 |## 发现明细

### R01【P1】监听基线污染：ARP 读错误码无留痕
- 位置：ArpEngine.cs:113 `if (rc != 0) return result;`（LastArpError 仅在 :129 的 catch 中赋值）；MainForm.cs:1554-1567
- 摘录：`if (rc != 0) return result;` … MainForm：`if (!string.IsNullOrEmpty(ArpEngine.LastArpError)) { … continue; } … baseline = now;`
- 机理：GetIpNetTable 返回非 0 错误码（非异常）时静默返回空表且不设 LastArpError；监听循环的"读失败不更新基线"防线只检查 LastArpError，空表被当作真实结果写入 baseline。
- 触发序列：监听中 ARP 表两次调用间暴涨→重试仍失败（rc≠0，无异常）→返回空表→基线清空→下一轮全表邻居被判为"新设备自报"。
- 影响：结果表批量误报"设备通电自报"（绿色高可信来源），用户被引导去连路由器/无关主机的 IP。
- 修复：rc≠0 时也写入 LastArpError（含错误码）；或 ReadArpCache 返回 (ok, dict) 二元组，调用方以 ok 判定。
- 置信度：高（错误码路径静态可证）。

### R02【P1】AbandonedMutex 被当作"获取失败"，账本互斥永久停摆
- 位置：ArpEngine.cs:310 `private static bool Acquire() { try { return FileMutex.WaitOne(3000); } catch { return false; } }`
- 摘录：`try { return FileMutex.WaitOne(3000); } catch { return false; }`
- 机理：持有者线程死亡时 WaitOne 抛 AbandonedMutexException，但**此刻互斥量已授予本线程**；catch 返回 false 后调用方跳过 Release（Record:319 直接 return），本进程成为新持有者且永不释放。
- 触发序列：某次 Record/RollbackAll 持锁期间线程被强终止（如 R17 崩溃兜底缺失下进程半死、调试器终止线程）→下次 Acquire 抛异常吞掉→此后本进程所有 Acquire 均 3s 超时返回 false→Record/Forget/IsClean/RollbackAll 全部静默空转。
- 影响：临时地址不再登记也不再回滚，"自动撤销"承诺失效；每次账本操作额外阻塞 UI 线程 3s（叠加 R06/R08）。
- 修复：单独 catch AbandonedMutexException 视为获取成功（return true），继续正常 try/finally Release；其余异常才返回 false 并留痕。
- 置信度：高（.NET Mutex 语义明确）。

### R03【P1】提权保留击穿：excludeUser 回滚后被 Exit 的全量回滚撤销
- 位置：MainForm.cs:1474-1478（Elevate）与 :1743（OnFormClosing）
- 摘录：Elevate：`var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true); … Application.Exit();`；OnFormClosing：`var (ok, fail) = TempIpJournal.RollbackAll();`
- 机理：Elevate 特意 excludeUser=true 保留用户"设为同网段"地址，但 Application.Exit 走正常关窗路径，OnFormClosing 无条件调用不带 excludeUser 的 RollbackAll，把 purpose=user 的地址一并删除；新提权进程启动时的 RollbackAll 再补一刀。
- 触发序列：用户"设为同网段"→正在用上位机连传感器→点提权→旧进程删掉 user 地址→连接瞬断；新进程账本已空，无从恢复。
- 影响：违背注释声明的产品语义（"提权时不应撤销"），用户连接被静默打断且无提示。
- 修复：OnFormClosing 区分退出原因（提权中传 excludeUser=true），或以字段标记 elevating 并在关窗回滚时读取。
- 置信度：高（两段代码路径直接矛盾）。

### R04【P1】双实例拆地址：无单实例互斥，启动/关窗回滚拆走对方在用地址
- 位置：Program.cs:54 `var (ok, fail) = TempIpJournal.RollbackAll();`；MainForm.cs:1743 同调用
- 摘录：`// 上次运行若被强杀/关窗…启动即同步回滚` + `TempIpJournal.RollbackAll()`
- 机理：账本 Mutex 只序列化读写，不表达"地址正被某实例使用"；实例 B 启动即把账本里 A 正在扫描/正在 user 使用的地址全部 RemoveTempIp，A 关窗时同理拆 B。
- 触发序列：A 扫描中添加临时地址→用户双击再开一个 B→B 启动回滚删掉 A 的扫描地址→A 的 SendARP 源地址消失，该网段静默漏扫；A 的 finally RemoveTempIp 报"元素不存在"假失败。
- 影响：跨实例互相破坏网络配置与扫描结果；user 地址被对方启动流程拆走，连接中断。
- 修复：单实例互斥（Global Mutex 或激活已有窗口）；或账本记录 PID+心跳，回滚只清理确认死亡实例的条目。
- 置信度：高。

### R05【P1】扫描状态机跑 UI 线程：async void 的同步段全部冻结界面
- 位置：MainForm.cs:1581-1690（BtnScan_Click），同步段 :1617/1628/1630/1660/1673-1681
- 摘录：`private async void BtnScan_Click(...) { … var err = ArpEngine.AddTempIp(nic.Name, temp); … await Parallel.ForEachAsync(…); … var err = ArpEngine.RemoveTempIp(nic.Name, temp); … }`
- 机理：async void 事件处理器在首个 await 前及每个 await 续体间都回到 UI 线程；ReadArpCache、PickFreeHost（≤8×200ms Ping）、AddTempIp/RemoveTempIp（netsh ≤5s+读流 ≤1s+账本锁 ≤3s）、finally 逐项回滚+IsClean 全在 UI 线程同步执行。真正异步的只有 200ms Delay 与 ARP 探测段。
- 触发序列：勾选常见网段（15 段）开扫→每段进入/退出各一次 netsh 同步调用→netsh 慢（DHCP 媒体断开/策略拦截）时每段冻结数秒→用户点任何按钮无响应→点 X 关窗也无响应→强杀（进入 T8 链）。
- 影响：扫描期间界面周期性冻结，最坏累计分钟级；冻结期 Cancel 按钮同样失效（消息泵停转），用户唯一手段是强杀进程。
- 修复：把网段循环整体移入 Task.Run，仅经 Ui() 封送显示更新；或至少将 PickFreeHost/Add/Remove/回滚 await 化到线程池。
- 置信度：高（WinForms SynchronizationContext 语义明确）。### R06【P2】RunNetsh 同步链：WaitForExit + Task.WaitAll + .Result
- 位置：ArpEngine.cs:198-206；调用点 :215/223（Add/RemoveTempIp）
- 摘录：`if (!p.WaitForExit(5000)) { … Task.WaitAll(new Task[]{outTask,errTask},1000); … } … outText = (outTask.Result ?? "") + (errTask.Result ?? "");`
- 机理：单次 netsh 上界 = WaitForExit 5000ms + WaitAll 1000ms ≈ 6s；叠加 Record/Forget 的 Acquire 最坏 3s，AddTempIp/RemoveTempIp 各 ≤9s。正常路径 :204 也 WaitAll ≤1s；:206 .Result 在 WaitAll 超时后可能再无限期阻塞（流未关闭时 ReadToEndAsync 不完成）。双流并行读已避免缓冲区死锁（干净点），但超时后的 .Result 是残留风险。
- 触发序列：netsh 被安全软件注入挂起→5s 超时→Kill 树→若句柄被子进程继承，读流任务不结束→:206 .Result 卡住调用线程（UI）。
- 影响：单次地址操作最坏 9s+ 无上界尾巴，全部落在 UI 线程（R05/R07/R08 的耗时来源）。
- 修复：超时路径不再取 .Result，改用 `outTask.IsCompletedSuccessfully ? outTask.Result : ""`；整体 async 化（WaitForExitAsync + ct）。
- 置信度：高（上界推算）；.Result 悬挂为中（依赖句柄继承场景）。

### R07【P2】探测类 UI 阻塞：PickFreeHost / BtnDump / BtnSet 同步跑
- 位置：ArpEngine.cs:229-241（PickFreeHost，:237 `if (PingOk(ip)) continue;`）、ArpEngine.cs:175（`ping.Send(ip, 200)`）；MainForm.cs:1525、:1700-1703
- 摘录：`foreach (int h in prefer) { … if (PingOk(ip)) continue; return ip; }`（prefer 共 8 个候选）
- 机理：PickFreeHost 最坏 8×200ms=1.6s 同步 Ping；BtnDump_Click 在 UI 线程 ReadArpCache+逐条 AddHit；BtnSet_Click 在 UI 线程 ReadArpCache+PickFreeHost+AddTempIp，合计最坏 ≈1.6+9s。
- 触发序列：候选地址全被占用（大型办公网）→点「设为同网段」→UI 冻结 ~10.6s→用户重复点击（消息泵恢复后连发，见 R11/R19）。
- 影响：交互卡顿、重复操作放大地址添加次数。
- 修复：三个入口 async 化，Ping 用 SendPingAsync；Busy 期间禁用相应按钮。
- 置信度：高。

### R08【P2】回滚串行阻塞：finally + IsClean、关窗/启动/提权 RollbackAll
- 位置：MainForm.cs:1673-1681（finally）、:1743（OnFormClosing）、:1474（Elevate）、Program.cs:54（启动）
- 摘录：finally：`foreach (var (n, ip) in added.AsEnumerable().Reverse()) { var err = ArpEngine.RemoveTempIp(n, ip); … } … _addedIps.AddRange(added.Where(x => !TempIpJournal.IsClean(x.Ip)));`
- 机理：每条 RemoveTempIp ≤9s（R06），每条 IsClean 再 Acquire ≤3s；k 条残留最坏 ≈12k 秒。OnFormClosing 在消息泵停止前同步执行 RollbackAll，窗口"点 X 后白屏"直至全部 netsh 完成；启动回滚在窗体创建前执行，残留多时进程长时间无窗口。
- 触发序列：扫描 15 段中途停止→added 残留若干→finally 串行撤销+IsClean→UI 冻结数十秒→用户强杀（T8）。
- 影响：停止/关窗/启动三个高频路径都有秒~分钟级冻结；冻结是强杀的直接诱因，与 R02 构成恶性闭环。
- 修复：回滚移后台并显示进度对话框（带"稍后清理"选项）；IsClean 改为单次 Load 批量比对；启动回滚延迟到 Shown 后异步执行。
- 置信度：高。

### R09【P2】监听循环 600ms 周期在 UI 线程读全量 ARP 表
- 位置：MainForm.cs:1550-1567
- 摘录：`while (!ct.IsCancellationRequested) { await Task.Delay(600, ct); var now = ArpEngine.ReadArpCache(); … foreach (var kv in now) { … } baseline = now; }`
- 机理：await 续体回 UI 线程，每 600ms 同步执行 GetIpNetTable×2 + Marshal.PtrToStructure 逐行封送 + O(N) 字典差分 + 可能批量 AddHit/Log。表大（数千条，企业网/VPN）时单轮数十~数百 ms。
- 触发序列：接在大型办公网上开监听→每 600ms UI 被占空 30%+→拖动窗口掉帧、按钮迟滞；叠加 R18 日志膨胀后进一步恶化。
- 影响：监听期间持续性能税；极端表规模下接近不可交互。
- 修复：读取与差分移 Task.Run，仅新命中经 Ui() 封送；周期内跳过重入（上轮未完成不启动下轮）。
- 置信度：高（机理）；耗时量级为中（未实测）。

### R10【P2】关窗回滚与扫描循环时间窗：Cancel 不等待在飞操作
- 位置：MainForm.cs:1737-1750 与 :1645-1689
- 摘录：OnFormClosing：`_cts?.Cancel(); … var (ok, fail) = TempIpJournal.RollbackAll();`
- 机理：Cancel 只发信号；Parallel.ForEachAsync 在飞 SendARP、以及正在执行的 AddTempIp 不会被立即打断。OnFormClosing 同步 RollbackAll 可能先删掉某临时地址，扫描续体随后仍在跑（进程未退出前消息泵仍在处理已排队续体），甚至 RemoveTempIp/账本操作与关窗回滚交错；反向：关窗回滚删地址后扫描 finally 再删→报假失败进 _addedIps。
- 触发序列：扫描中点 X→Cancel→RollbackAll 删 temp→Parallel 收尾续体在 Dispose 竞态中执行 Ui()（被 ObjectDisposedException 吞掉，尚可）→finally 的 RemoveTempIp 报错记日志到已停泵窗口。
- 影响：退出日志失真/丢失、假失败提示；极端时序下账本条目被 Forget 后地址又被并发路径重加。窗体 Dispose 与续体竞态由 Ui() 的 catch 兜住（见干净区域），未见崩溃级后果。
- 修复：关窗时先置 shuttingDown 标志并等待扫描 Task 完成（带超时），再回滚；或扫描循环每步检查该标志提前退出。
- 置信度：中（时序推演，未复现）。

### R11【P2】扫描期「设为同网段」未锁 + 陈旧快照选址冲突
- 位置：MainForm.cs:1337-1348（LockConfig 清单）、:1693-1708（BtnSet_Click）；ArpEngine.cs:323（Record 按 Ip 覆盖）
- 摘录：LockConfig 只锁 `_cmbNic/_chkCurrent/_chkCommon/_txtCustom/_btnDump/_btnUndo`；BtnSet_Click 无 `_busy` 检查。
- 机理：扫描期间 _btnSet/_btnCopy 仍可点。BtnSet 用启动后未刷新的 nic.Ipv4 与即时 cache 选地址，可能选中扫描刚加的 temp（cache 尚未含它、Ping 200ms 内本机地址通常应答会挡掉，但媒体断开时 Ping 不通）→AddTempIp 重复添加同 IP 报错或成功；Record 以 Ip 为键覆盖 purpose，可把 scan 条目升级成 user，扫描 finally 撤销后账本已标 user，下次 excludeUser 回滚跳过已不存在地址（无害）但语义混乱；反向可把用户地址误标 scan。
- 触发序列：扫描 192.168.1 段中→用户选中结果点「设为同网段」→PickFreeHost 撞上在飞 temp/目标→报错弹窗或 purpose 串写。
- 影响：操作失败困扰、账本 purpose 语义污染，联动 R03 的保留判断。
- 修复：_busy 时禁用 _btnSet（或入口检查 _busy 提示稍候）；Record 升级 purpose 仅允许 scan→user 单向。
- 置信度：中（冲突需特定网络时序；未锁与覆盖语义为静态确证）。### R12【P2】UpdatePlan 重建看板：Controls.Clear 不 Dispose
- 位置：MainForm.cs:1388-1390
- 摘录：`_flowBoard.SuspendLayout(); _flowBoard.Controls.Clear(); _subnetChips.Clear();`
- 机理：ControlCollection.Clear 只解除父子关系，不 Dispose 控件；旧 Chip（含已创建的窗口句柄、Bold 私有 Font）成为无根对象，句柄要等 GC+终结器才回收，Font 则彻底泄漏（叠加 R13）。每次改勾选/输入/换网卡/点扫描都全量重建。
- 触发序列：用户在补充网段框连续输入 20 字符→20 次重建×17 chip≈340 个孤儿控件；长会话反复配置→句柄水位持续上涨。
- 影响：USER/GDI 句柄泄漏、内存增长；极端时 CreateWindow 失败界面异常。
- 修复：Clear 前 `foreach (Control c in _flowBoard.Controls) c.Dispose();`（先 ToArray 快照）；或按网段 diff 复用 chip。
- 置信度：高（WinForms Clear 语义明确）。

### R13【P2】Chip 私有 Font 无 Dispose 兜底
- 位置：UiKit.cs:329-335（Bold setter）；MainForm.cs:1431（`chip.Bold = true;`）
- 摘录：`var old = Font; Font = new Font(old.FontFamily, old.Size, …); if (!Theme.IsSharedFont(old)) old.Dispose();`
- 机理：Bold 切换时正确释放旧私有字体，但 Chip 未 override Dispose 释放"当前持有的非共享 Font"；MarkChip 每次都置 Bold=true，首次为每个 chip new 一个 9pt Bold 私有 Font，chip 被 R12 的 Clear 抛弃后该 Font 无人释放。另外 MarkChip 无条件 `chip.Bold = true` 后 Text 前缀 "✓ " 变化触发 MeasureChip，字体本身不重复创建（setter 有 _bold 短路，干净点），泄漏主体是孤儿 chip 的最后一代 Font。
- 触发序列：扫描发现设备→MarkChip 建私有 Font→用户改配置→UpdatePlan Clear 抛弃 chip→Font 句柄泄漏；每轮循环累积。
- 影响：GDI 句柄泄漏（进程上限 1 万），长会话+频繁重配可耗尽，表现为全局绘制异常。
- 修复：Chip.Dispose(bool) 中 `if (!Theme.IsSharedFont(Font)) Font.Dispose();`；配合 R12 的显式 Dispose。
- 置信度：高。

### R14【P2】ShowHistory 非模态分支：extraFonts 与对话框不释放
- 位置：MainForm.cs:256-270
- 摘录：`else { HistoryDialog = dlg; dlg.Show(this); } … finally { if (modal) { foreach (var f in extraFonts) f.Dispose(); dlg.Dispose(); } // 非模态（审计）不释放… }`
- 机理：非模态路径（--history/--layout-history/--shot 审计入口）关闭 dlg 后无人 Dispose 对话框与 extraFonts（每个 **粗体** 片段一个 Font）；多次调用 ShowHistoryForAudit 还会覆盖 HistoryDialog 引用，旧窗口及其字体全部悬空。注释自认"仍在显示故不释放"，但未挂 FormClosed 兜底。
- 触发序列：审计脚本反复开历史窗→每次泄漏数十个 Font+一个 Form；普通用户走 modal 路径不受影响。
- 影响：仅审计/DEBUG 场景资源泄漏，量级有限，故 P2 偏低档。
- 修复：非模态分支挂 `dlg.FormClosed += (_,_) => { foreach(var f in extraFonts) f.Dispose(); dlg.Dispose(); };`。
- 置信度：高。

### R15【P2】catch 过宽/空吞掩盖真实故障
- 位置：ArpEngine.cs:85（`try { index = … } catch { }`）、:154（TryArp `catch { … return false; }`）、:178（PingOk）、:210（RunNetsh 返回 ex.Message）；MainForm.cs:1480（`catch (Win32Exception ex) when (…1223) { }`）、:1225-1229（Ui 兜底仅 Trace）
- 摘录：TryArp：`catch { sw.Stop(); return false; }`；Elevate：`catch (…NativeErrorCode == 1223) { }`
- 机理：探测层 catch-all 把 DllNotFound、AccessViolation 前兆、参数错误统统折成"没探测到"，与"设备不存在"不可区分；UAC 取消(1223)静默合理，但 Elevate 在取消前已执行了 excludeUser 回滚——取消后扫描地址已被删而进程继续跑，状态与日志不符；Ui() 的 catch-all 只写 Trace，Release 现场无留痕。
- 触发序列：iphlpapi 调用异常→TryArp 全 false→用户看到"扫完了没设备"，实际是引擎故障；UAC 取消→临时地址已回滚但界面仍显示旧状态。
- 影响：故障不可观测，现场排障无从下手；提权取消路径状态漂移。
- 修复：探测层区分"预期失败"（rc≠0/超时）与异常，异常计数并采样上报日志；Elevate 把回滚移到确认 UAC 成功之后（先 Process.Start 成功再回滚+Exit）。
- 置信度：高（静态确证；后果推演为中）。

### R16【P2】账本 Load/Save/Acquire 静默吞错，Record 失败无感知
- 位置：ArpEngine.cs:294（Load `catch { }`）、:307（Save `catch { }`）、:310（Acquire）、:315-330（Record void）、:217（AddTempIp 成功后 Record）
- 摘录：Save：`File.WriteAllLines(tmp, …); File.Move(tmp, Path, true); } catch { }`；AddTempIp：`if (err == null) TempIpJournal.Record(nicName, ip);`
- 机理：磁盘满/ACL 拒绝/杀软锁文件时 Save 静默失败，Record 返回 void，AddTempIp 仍报成功——地址已加到网卡但账本无记录，崩溃/关窗后 RollbackAll 无从回收；Load 吞错返回空表叠加 Save 会把既有账本整体覆盖为空（读失败→空 list→写回），一次瞬时读错误即可抹掉全部待回滚记录。
- 触发序列：LocalAppData 被重定向到满盘→Record 失败无提示→进程被强杀→地址永久残留（store=active 直到重启），违背"重启也会清除"之外的所有兜底承诺。
- 影响：临时地址失管，是"自动撤销"承诺最隐蔽的失效路径。
- 修复：Save/Load 失败抛出或返回 bool，Record 失败时 UI 显著告警并记入内存清单；Load 失败时禁止 Save 覆盖（fail-closed）。
- 置信度：高。

### R17【P2】无全局异常兜底
- 位置：Program.cs:52-58（Main 正常路径）；MainForm.cs:1516（`Clipboard.SetText(h.Ip);` 无 try）
- 摘录：Main：`ApplicationConfiguration.Initialize(); var (ok, fail) = TempIpJournal.RollbackAll(); … Application.Run(form);`
- 机理：未挂 Application.ThreadException、AppDomain.UnhandledException、TaskScheduler.UnobservedTaskException；ApplicationConfiguration.Initialize 默认 SetUnhandledExceptionMode 未显式配置。UI 事件里的未捕获异常（典型：Clipboard 被 RDP/剪贴板管理器占用时 SetText 抛 ExternalException）走 WinForms 默认对话框或直接崩溃；UiDelayClearProgress 的 Task.Run 内异常无人观察。
- 触发序列：远程桌面会话中点「复制 IP」→剪贴板被占用→ExternalException→默认错误对话框/进程终止→若正处扫描中，临时地址残留待下次启动回收（依赖 R16 账本健在）。
- 影响：单点小故障升级为进程崩溃；崩溃时无日志落盘，事后不可追溯。
- 修复：挂三类兜底事件写本地日志+友好提示；CopyIp 包 try/catch 重试（Clipboard.SetText 自带重试仍可能抛）。
- 置信度：高。

### R18【P2】日志 TextBox 无上限
- 位置：MainForm.cs:1249-1271（Log/AppendText），:1299（GetLineFromCharIndex）
- 摘录：`_log.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");`
- 机理：只增不减；监听误报风暴（R01）或长扫描每网段多条日志，数小时会话可积数十 MB 文本。TextBox 全量文本驻内存，AppendText/滚动恢复/GetLineFromCharIndex 成本随长度上涨，UI 线程逐条承担。
- 触发序列：挂机监听整夜+邻居表抖动→日志数万行→每条追加卡顿可感，内存数百 MB。
- 影响：长时运行性能退化与内存增长；工控机低内存场景可致 OOM。
- 修复：环形截断（超 N 行删头部，配合首可见行补偿）；或改虚拟滚动列表控件；日志同时落滚动文件。
- 置信度：高（无上限确证）；量级推算为中。### R19【P3】快速连点/进度代次交错：_busy/_progressGen 跨线程读无屏障
- 位置：MainForm.cs:1326-1334（UiDelayClearProgress）、:1576/:1682-1688（finally）、:1536/:1583（_busy 检查）
- 摘录：`int gen = Interlocked.Increment(ref _progressGen); _ = Task.Run(async () => { await Task.Delay(1200); Ui(() => { if (!_busy && gen == _progressGen) _progress.Value = 0; }); });`
- 机理：_progressGen 写用 Interlocked 但比较读是普通读；_busy 是普通 bool，写读都在 UI 线程续体上（BeginInvoke 封送后串行），故实际竞态窗口极小：清零回调经 Ui() 排队到 UI 线程时 _busy 已是最新值。残留问题：监听 finally 直接把 Value=0 而不走代次机制，若上一轮扫描的延迟清零恰在监听启动后 1.2s 内到期，`!_busy` 为 false 会正确跳过——防线成立；真正的毛刺是 finally 里 `Ui(() => { …UiDelayClearProgress(); })` 嵌套封送使 gen 递增晚于新一轮开始的极端排队序，以及快速「停止→立即再开始」时旧续体的 SetCurrent/MarkChip 迟到覆盖新状态（无代次防护）。
- 触发序列：停止扫描→200ms 内再点开始→旧 Parallel 收尾的 MarkChip(Idle) 在新轮 MarkChip(Scanning) 之后到达→看板黄色被灰色覆盖，进度显示与实扫脱节。
- 影响：纯视觉状态错乱，无数据/配置后果，故 P3。
- 修复：为扫描轮次引入 runId，所有 Ui 回调携带 runId 并在执行时比对；_progressGen 读改 Volatile.Read。
- 置信度：中（排队时序推演）。

### R20【P3】_hits/_hitByIp 永不清空，AddHit 查重 O(n)
- 位置：MainForm.cs:19-20（集合定义）、:1498（`_hitByIp.Where(x => x.Key.StartsWith(ip + "|") …)`）
- 摘录：`var otherMac = _hitByIp.Where(x => x.Key.StartsWith(ip + "|"…) && x.Key != key).Select(x => x.Value.Mac).FirstOrDefault();`
- 机理：无"清空结果"入口，跨多轮扫描/监听持续累积；每条新命中都全字典线性扫描找同 IP 异 MAC，且触发 _hits.ListChanged→UpdateHitCount→布局重算。万级条目时每条 AddHit 的 O(n) 在 UI 线程执行（R01 误报风暴时放大）。
- 触发序列：整日多轮扫描+误报风暴→数万行→表格滚动卡顿、每条新命中处理变慢。
- 影响：长会话性能退化；DataGridView 万行本身尚可承受，故 P3。
- 修复：提供「清空结果」；同 IP 索引改 Dictionary<ip, List<mac>>；超阈值提示归档。
- 置信度：高（无清空确证）。

### R21【P3】UpdatePlan 每按键全量重建 chip：GDI/布局 churn
- 位置：MainForm.cs:539（`_txtCustom.TextChanged += … UpdatePlan();`）、:1365-1414
- 摘录：`_txtCustom.TextChanged += (_, _) => { if (!_busy) UpdatePlan(); };`
- 机理：每个按键触发 BuildSubnetPlan+全量 Clear+新建最多几十 chip（每个 MeasureText×2、CreateHandle、可能新建私有 Font），无防抖；粘贴长文本一次触发尚可，逐字输入 20 字符即 20 轮全量重建，叠加 R12/R13 泄漏。
- 触发序列：用户逐字输入 "192.168.20,10.5.7"→17 次重建→输入迟滞+句柄水位上涨。
- 影响：输入体验卡顿与资源 churn，功能正确，故 P3。
- 修复：TextChanged 防抖 300ms；chip 按网段 diff 增量更新；配合 R12 显式 Dispose。
- 置信度：高。

## 表一：UI 线程阻塞点清单

| # | 位置 | 同步调用 | 最坏耗时上界 | 触发频率 |
|---|---|---|---|---|
| B1 | MainForm.cs:1628 → ArpEngine.cs:229-241 | PickFreeHost：≤8 次同步 Ping(200ms) | ≈1.6s/网段 | 每个非本机网段一次（默认 15 段计划中约 14 次） |
| B2 | MainForm.cs:1630 → ArpEngine.cs:213-218 | AddTempIp = RunNetsh(WaitForExit 5s + WaitAll 1s) + Record(Acquire ≤3s + 磁盘 IO) | ≈9s+IO/次 | 每个非本机网段一次；BtnSet 每次点击一次 |
| B3 | MainForm.cs:1660/1675/1717 → ArpEngine.cs:221-226 | RemoveTempIp = RunNetsh(≤6s) + Forget(Acquire ≤3s + IO) | ≈9s+IO/次 | 每网段扫完一次 + finally 残留逐条 + Undo 逐条 |
| B4 | MainForm.cs:1673-1681（scan finally） | 串行 RemoveTempIp ×k + IsClean(Acquire ≤3s) ×k | ≈12k s（k=残留数，k≤15 时可达 ~180s） | 每次停止/出错/完成有残留时一次 |
| B5 | MainForm.cs:1743（OnFormClosing） | RollbackAll：Acquire ≤3s + 账本逐条 RemoveTempIp | ≈3+9m s（m=账本条数） | 每次关窗一次（含 Application.Exit 提权路径） |
| B6 | Program.cs:54（启动） | RollbackAll（窗体创建前，无窗口反馈） | ≈3+9m s | 每次启动一次 |
| B7 | MainForm.cs:1474（Elevate） | RollbackAll(excludeUser) | ≈3+9m s | 每次提权一次 |
| B8 | MainForm.cs:1548/1553（监听循环） | ReadArpCache：GetIpNetTable×2 + 逐行封送 + O(N) 差分 | 常态 <10ms；表数千条时数十~数百 ms | 每 600ms 一次，持续整个监听期 |
| B9 | MainForm.cs:1525（BtnDump）/ :1700（BtnSet） | ReadArpCache（+BtnSet 续接 B1+B2） | BtnDump ≈ 同 B8；BtnSet ≈1.6+9s | 每次点击一次 |
| B10 | ArpEngine.cs:206（RunNetsh 尾段） | outTask.Result / errTask.Result（WaitAll 超时后） | 理论上无界（流未关闭时） | 仅 Kill 后句柄被子进程继承的罕见场景 |
| B11 | MainForm.cs:1255（Log） | AppendText + 滚动恢复 + UpdateLogScrollBar | 随文本量线性增长（数十 MB 时可感卡顿） | 每条日志一次；误报风暴时高频 |
| B12 | MainForm.cs:1385-1414（UpdatePlan） | Clear+重建 ≤几十 chip（MeasureText/CreateHandle） | 单次几十 ms；每按键重复 | 每按键/每勾选/每换网卡一次 |
| B13 | ArpEngine.cs:310（所有账本入口） | FileMutex.WaitOne(3000)（对方实例持锁或 R02 停摆时） | 3s/次调用 | Record/Forget/IsClean/RollbackAll 每次都可能 |

注：上界为源码常量推算（5000/1000/3000/200ms、prefer 8 候选、常见网段 15 段），未含磁盘 IO 与系统调度抖动；B4/B5 的 m、k 上限受账本历史残留影响，理论上无固定上界。

## 表二：故障注入推演表

| # | 注入场景 | 代码路径 | 推演结果 | 关联发现 |
|---|---|---|---|---|
| T1 | netsh 挂起 5s 超时 | ArpEngine.cs:198-203：WaitForExit(5000)→Kill(entireProcessTree)→WaitAll(1000)→返回超时串 | 有界失败（≈6s），调用方按 err≠null 跳过/记失败，账本不登记（Add 失败不 Record，正确）；但若 netsh 实际已加地址后被杀，地址存在而账本无记录→失管残留 | R06/R16 |
| T2 | netsh 被外部杀死（非超时） | ArpEngine.cs:208：ExitCode≠0→返回错误串 | 同 T1 的"半成功"窗口：add 已生效但进程被杀→err≠null→不 Record→残留无账本兜底 | R06/R16 |
| T3 | ARP 表暴涨（两次调用间增长） | ArpEngine.cs:99-112：+256 余量→rc=122 按新尺寸重试一次 | 一次重试仍不足则 rc≠0 静默返回空表：监听基线被清→下轮全量误报；扫描 cache 为空→PickFreeHost 少一层占用防线（仍有 Ping 兜底） | R01 |
| T4 | 扫描中拔网卡 | SendARP 返回错误→TryArp false；netsh add/delete 报"接口不存在"类错误 | 扫描继续空转整段（每地址 ARP 超时），进度照常推进；RemoveTempIp 失败→留账本次启动重试（设计正确）；UI 每段仍付 B1~B3 冻结税；无网卡消失的主动检测/中止 | R05/R09/R15 |
| T5 | UAC 取消（错误 1223） | MainForm.cs:1480：catch 空吞 | 进程继续运行，但 :1474 的 excludeUser 回滚已执行——扫描临时地址已被删，界面无任何提示；用户随后扫描依赖的旧 temp 已不存在 | R03/R15 |
| T6 | 剪贴板被占用（RDP/管理器） | MainForm.cs:1516：Clipboard.SetText 无 try | ExternalException 未捕获→无全局兜底→默认崩溃对话框/进程退出；扫描中崩溃则地址残留，靠下次启动 RollbackAll 回收（前提账本 Save 成功） | R17/R16 |
| T7 | 双实例并发 | Program.cs:54 + MainForm.cs:1743 + 账本 Mutex | Mutex 保证账本文件不互踩（原子写+互斥），但语义上 B 启动即拆 A 在用地址；A 扫描源地址消失漏扫、RemoveTempIp 假失败；user 地址被对方拆走连接中断 | R04 |
| T8 | 关窗冻结→强杀→AbandonedMutex 链 | B4/B5 冻结（R05/R08）→用户任务管理器强杀→store=active 地址残留（账本已记录，可回收）→下次启动 RollbackAll 正常回收；但若强杀恰逢某进程持 FileMutex 且另一存活实例随后 WaitOne→AbandonedMutexException 被吞→该实例互斥永久持有→其账本操作全部静默失败→此后残留永不回收 | 单实例场景强杀可自愈（启动回滚兜底成立）；多实例场景一次强杀可让存活实例账本永久停摆，是最恶性组合链 | R02/R04/R08/R16 |
| T9 | 崩溃后账本恢复（磁盘满/ACL） | ArpEngine.cs:298-308：Save 静默失败；:281-296 Load 失败返回空表 | Record 失败无感知→崩溃后账本缺条→启动回滚漏掉该地址→永久残留至重启；Load 瞬时失败+后续 Save 成功→账本被空表覆盖，全部待回收记录丢失 | R16 |
| T10 | 关窗与在飞扫描交错 | MainForm.cs:1739 Cancel→:1743 同步回滚；扫描续体仍排队 | 回滚先删地址→finally 再删报假失败入 _addedIps；Ui() 吞 ObjectDisposedException 防住崩溃；日志部分丢失（泵将停） | R10 |## 干净区域（复核确认，≥6 条）

1. **共享状态线程归属清晰**：_hits/_hitByIp/_subnetChips/_addedIps/_busy 的全部读写都发生在 UI 线程（事件处理器 + async 续体 + Ui()/BeginInvoke 回调），后台 worker 只做 SendARP、Interlocked 计数与投递，不直接触碰共享集合（MainForm.cs:1484-1503/1645-1654）。无跨线程集合撕裂风险。
2. **Interlocked 计数正确**：_scanned 用 Interlocked.Increment（:1651），进度按 n%40 节流封送，且 `n * 100L` 用 long 防溢出、Math.Min(100,…) 钳制上界（:1652）；分母偏差由 finally 显式置 100 收口（:1686，注释如实说明近似口径）。
3. **CTS 生命周期闭环**：DisposeCurrentCts 先置空再 Dispose（:1318-1323），停止按钮 `_cts?.Cancel()`（:780）在置空后自然无害；监听/扫描 finally 均释放；Token 以值捕获传入循环，避免 Dispose 后访问 Token 抛异常。取消经 Task.Delay(600/200, ct) 与 ParallelOptions 双通道生效。
4. **账本原子写**：Save 走 tmp 文件 + File.Move(overwrite:true)（ArpEngine.cs:303-305），同卷 Move 原子替换，进程崩溃不会留下半截账本；进程内 lock(Sync) + 跨进程 Mutex 双层互斥，Record/Forget/IsClean/RollbackAll 全部 try/finally Release（正常路径无泄漏持有）。
5. **Mutex 线程亲和被尊重**：FileMutex 的 WaitOne/Release 始终在同一调用线程的 lock 块内成对执行（ArpEngine.cs:317-329 等），无跨线程 Release 的 ApplicationException 风险；RollbackAll 持锁期间调用的 Forget 走 lock 重入（Monitor 可重入）+ 再次 WaitOne（同线程 Mutex 可重入），语义正确——虽放大持锁时长（已计入 B5 上界），但不自死锁。
6. **日志滚动防震荡**：UpdateLogScrollBar 用 _updatingScrollBar 防重入 + 进/退双阈值滞后（MainForm.cs:1293-1306），避免 ScrollBars 切换→SizeChanged→判定翻转的死循环；IsLogAtBottom 用滚动条位置而非行数换算（:1280-1286），用户上翻阅读时按首可见行差值回滚视野（:1264-1268），不误拉到底部。
7. **netsh 双流并行读**：stdout/stderr 各起 ReadToEndAsync（ArpEngine.cs:196-197），规避了任一管道缓冲区填满导致的经典 WaitForExit 死锁；Kill 用 entireProcessTree 防孤儿。
8. **ReadArpCache 非托管内存安全**：先分配新块再释放旧块（ArpEngine.cs:107-110），分配失败时 finally 不会二次释放/释放悬空指针；行数按 dwPhysAddrLen 界检（1..8）、过滤全 0 占位 MAC，防 PickFreeHost 误判占用。
9. **共享字体保护**：Theme.SharedFonts 集合 + IsSharedFont 检查（UiKit.cs:82-88），Chip.Bold 换字体时只 Dispose 非共享旧字体（:334），modal ShowHistory 的 extraFonts 用完即释放（MainForm.cs:266）；LineProgress 在 Dispose 中释放 Timer（UiKit.cs:473-477）。泄漏点仅在 R12/R13/R14 所列的孤儿路径。
10. **监听读失败防线（异常路径）**：LastArpError 非空时跳过本轮且不更新基线（MainForm.cs:1554-1558），异常型读失败不会引发基线污染——缺口仅在错误码路径（R01），防线本身设计正确。

## 修复优先级建议（SRE 视角）

1. **先断恶性链**：R02（AbandonedMutex 单独 catch 视为成功）+ R16（账本 fail-closed、失败告警）——两处小改动即可保住"自动撤销"承诺的底座。
2. **再治冻结**：R05/R08 扫描与回滚整体后台化 + 进度对话框；这是消除强杀诱因（T8 链起点）的根本手段。
3. **然后堵语义漏洞**：R03（关窗回滚感知提权态）、R04（单实例互斥）、R01（错误码留痕）。
4. R17 全局兜底与日志落盘随后补齐，其余 P2/P3 按迭代节奏排入。

---
*评审人：可靠性/并发子审（续作执行者）。方法：全量静态精读 + 推演；运行时注入未执行，推演表各行为机理演绎，标注置信度见各条明细。*