# SensorFinder v2.0.7 独立架构评审报告（子审：architect）

- 评审视角：.NET/WinForms 架构与桌面工程（模块分层、UI 线程模型、async void 生命周期、控件/GDI 治理、布局体系、DPI/多显示器、关闭与提权路径、资源与对话框生命周期、设计令牌、可维护性、命名一致性）。
- 评审基线：全量精读 `Program.cs`（195 行）、`ArpEngine.cs`（368 行）、`MainForm.cs`（1752 行，分三段读完）、`UiKit.cs`（502 行），并通读 `CHANGELOG.md` v1.0.0–v2.0.7 全部修复历史。已修复项（H1/H2/H3、MarkChip 状态枚举、日志滚动跟随、运算符优先级括号、CTS 释放、122 重试、ParseSubnet 互斥链等）均复核确认闭环，不再作为缺陷列出。
- 评审方式：只读静态评审 + 机制推演（含 1366×768@100%、1920×1080@175% 的尺寸数学），并继承草稿；续作者对全部源码行号做了逐条回读复核。未修改任何项目文件；未在本机复现运行（见文末证据缺口）。
- 日期：2026-11-22。

## 一、结论摘要

共 **18 条发现**：**P0 阻断 0 条；P1 重要 4 条；P2 改进 9 条；P3 取舍 5 条**。

| 编号 | 严重度 | 主题 | 置信度 |
|---|---|---|---|
| A-01 | P1 | 提权「保留用户地址」被 OnFormClosing 与启动回滚双重击穿 | 确认 |
| A-02 | P1 | 崩溃后账本互斥体 AbandonedMutexException 被吞，恢复机制在其目标场景下系统性失效 | 确认 |
| A-03 | P1 | async void 扫描的 netsh/Ping/账本调用全部落在 UI 线程，消息泵周期性冻结 | 确认 |
| A-04 | P1 | WorkingArea 钳制破坏 940 最小高度不变量（1366×768@100%、1080p@175%），且布局审计存在小屏盲区 | 确认（数学）/疑似（实机裁切） |
| A-05 | P2 | UpdatePlan 用 Controls.Clear() 不 Dispose 被移除 Chip；Chip 私有粗体 Font 无 Dispose 治理 | 确认 |
| A-06 | P2 | Parallel.ForEachAsync 伪异步 + 64 路阻塞 SendARP，弱机线程池饥饿 | 确认（机制） |
| A-07 | P2 | Ui() 只保护投递不保护回调执行，关窗竞态下回调可在已释放控件上抛异常 | 疑似 |
| A-08 | P2 | 扫描期「刷新网卡」未锁定、SelectedIndexChanged 无 _busy 守卫，配置脱节缺陷回潮 | 确认 |
| A-09 | P2 | Clipboard.SetText 无防护，剪贴板被占用时未处理异常崩溃 | 确认（机制） |
| A-10 | P2 | ReadArpCache 非异常失败路径不置 LastArpError，监听基线可被污染致批量误报「自报」 | 疑似 |
| A-11 | P2 | 多显示器混合 DPI：PrimaryDpiScale 与 DeviceDpi 混用、MinimumSize 不随当前屏重钳 | 疑似 |
| A-12 | P2 | 无全局异常兜底（ThreadException/UnhandledException/UnobservedTaskException） | 确认（缺失） |
| A-13 | P2 | MainForm 1752 行职责混杂，约 360 行零耦合的 Changelog 子系统应拆出 | 确认 |
| A-14 | P3 | ShowHistory 模态/非模态资源释放不对称；StreamReader 未 using | 确认 |
| A-15 | P3 | Elevate 先回滚后 UAC：取消提权后 _addedIps 陈旧致撤销假失败；Process.Start 返回值未检查 | 确认 |
| A-16 | P3 | 命名/注释与实现漂移（_hitByIp 实为复合键、右留白 26 vs 文档 32、--shot 注释与实测相反等） | 确认 |
| A-17 | P3 | 设计令牌只覆盖颜色/字体，间距魔法数散落各处 | 确认 |
| A-18 | P3 | GetNics 按英文描述串过滤虚拟网卡，本地化系统下脆弱 | 疑似 |

### 指定检查项结论速览

| 主审指定检查项 | 结论 |
|---|---|
| OnFormClosing 与后台扫描竞态 | 同步回滚方向正确（账本兜底有效），但发现 A-01（提权策略被击穿）、A-07（回调释放竞态）；详见对应条目与「干净区域」第 2 条 |
| Controls.Clear() 是否 Dispose | 不 Dispose，确认缺陷 A-05 |
| Font 所有权 | Theme 共享字体策略正确；Chip.Bold 私有字体与 Controls.Clear 叠加成 A-05；ShowHistory 模态路径正确、非模态不对称（A-14） |
| MinimumSize 小屏数学 | 确认不变量被钳制破坏，A-04（含审计盲区推演） |
| ShowHistory 两条路径资源差异 | 模态正确 / 非模态泄漏 extraFonts，A-14 |
| async void 中哪些同步调用在 UI 线程 | 全部 netsh/PickFreeHost/账本调用均在 UI 线程，A-03（逐行清单） |

### 主审实测补充（可直接引用的实测事实）

1. 【主审实测】175% DPI 下 `--layout` 请求 1024×940 与 1366×768 均被钳制为 1792×1645 物理（=1024×940 逻辑）——低于 MinimumSize 的尺寸从未被测到，直接证实 A-04 的审计盲区推演。
2. 【主审实测】进程内 DrawToBitmap（`--shot`）不渲染 `_emptyState` 标签且主按钮渲染为杂色抖动，而 PrintWindow(PW_RENDERFULLCONTENT) 与真实屏幕渲染均正常 → 截图验证路径存在保真缺陷（记入 A-16 注释漂移与「干净区域」第 9 条）。
3. 【主审实测】真实渲染中空状态文字与日志首行均完整存在 → 排除「空状态被压扁/日志首行被裁」的疑似回归。

## 二、P1 重要（4 条）

### A-01 提权「保留用户主动设置的地址」机制被两条后续回滚路径击穿 【确认】

**位置与摘录**

`MainForm.cs:1474-1478`（Elevate）：
```csharp
var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);
...
Process.Start(psi);
Application.Exit();
```
`MainForm.cs:1743`（OnFormClosing）：
```csharp
var (ok, fail) = TempIpJournal.RollbackAll();   // excludeUser 默认 false
```
`Program.cs:54`（新进程启动）：
```csharp
var (ok, fail) = TempIpJournal.RollbackAll();   // 同样不 excludeUser
```

**机理**：`Application.Exit()` 会对所有打开的窗体触发 `FormClosing`（可取消的关闭流程），因此 Elevate 里精心设计的 `excludeUser: true` 回滚之后，`OnFormClosing` 立即以 `excludeUser: false` 再滚一次，把 purpose=user 的地址一并删除；即便这一步侥幸跳过，提权后的新进程在 `Program.Main` 启动时还有第三次无差别回滚。三层路径中只有第一层遵守「保留用户地址」策略，后两层必然执行，策略事实上是死代码。CHANGELOG v2.0.0 H1/M 明确承诺「提权保留用户主动设置的地址」，实现与承诺矛盾。

**用户可见影响**：用户先「设为同网段」建立与传感器的连接，再点提权（或扫描触发的提权询问选「是」），其正在使用的同网段地址被静默移除，连接中断；日志里会出现两条回滚记录但用户难以归因。这正是 v2.0.0 声称已修复的「提权过度回滚」缺陷的残留形态。

**修复建议**：把「本次退出是否保留 user 地址」做成显式状态（如 `MainForm._keepUserIpsOnExit`，Elevate 置 true），`OnFormClosing` 据此传 `excludeUser`；`Program.Main` 的启动回滚改为 `RollbackAll(excludeUser: true)`（启动时保留 user 地址不影响安全——它们本就是用户要求保留的，且下次正常退出仍会清理），或通过命令行参数 `--elevated` 让新进程跳过启动回滚。三处策略必须单一来源。
### A-02 崩溃恢复账本在 AbandonedMutexException 下静默失效 【确认】

**位置与摘录**

`ArpEngine.cs:310`：
```csharp
private static bool Acquire() { try { return FileMutex.WaitOne(3000); } catch { return false; } }
```
`ArpEngine.cs:353`（RollbackAll）：`if (!Acquire()) return (0, 0);`
`ArpEngine.cs:319/336/344`（Record/Forget/IsClean）：`if (!Acquire()) return;`

**机理**：账本的存在意义就是兜底「进程被强杀/崩溃」后的临时 IP 残留（Program.cs:53 注释自述）。但进程被强杀时命名互斥体处于 abandoned 状态；.NET 语义下，后续 `WaitOne` 会**成功获得互斥体并抛出 `AbandonedMutexException`**（异常是「你拿到了一个被遗弃的锁」的通知，不是获取失败）。`catch { return false; }` 把它误判为获取失败，造成双重后果：
1. 本次启动 `RollbackAll` 直接返回 (0,0)，残留地址不清理、不提示——恰好在账本唯一要服务的场景下失效；
2. 互斥体实际已被本线程持有却永不 Release，本进程后续 Record/Forget 靠同线程重入侥幸工作，进程退出后互斥体再次 abandoned，**下一次启动重复同样的失败**，形成跨会话的持久失效链。此外 Record 在 Acquire 失败时静默 return，意味着临时地址已加进系统却没登记账本，安全网出现洞。

**用户可见影响**：强杀/蓝屏/任务管理器结束后的下一次启动，临时 IP 残留在网卡上污染 on-link 路由（v2.0.0 H1 的原始症状复发），且无任何日志提示；用户可能长期带着错误网段配置运行。

**修复建议**：`catch (AbandonedMutexException) { return true; }`（此时已持有锁，正常走 finally Release）；超时/其他异常返回 false 时至少 `Trace.WriteLine` 留痕，Record 失败应让调用方感知（返回 bool 或抛出）以便 UI 提示「账本不可用，临时地址可能无法自动回收」。可选：为互斥体显式设置 MutexSecurity，避免高/中完整性级别进程间的访问拒绝（见 A-18 相关讨论）。

### A-03 async void 扫描的网络/账本调用全部落在 UI 线程 【确认】
- **位置**：`MainForm.cs:1581`（`private async void BtnScan_Click`）、`MainForm.cs:1628-1634`：
```csharp
temp = ArpEngine.PickFreeHost(s, nic, cache);
var err = ArpEngine.AddTempIp(nic.Name, temp);
...
await Task.Delay(200, ct);
```
- **机理**：async void 事件处理器从 UI 线程启动，`await Task.Delay`（1634/1652 之外）与 `Parallel.ForEachAsync` 完成后的 continuation 都回到 UI 同步上下文；每个网段前的 `PickFreeHost`（含最多 8 次同步 `Ping.Send`，ArpEngine.cs:170-179，每次超时 200ms）、`AddTempIp`/`RemoveTempIp`（1630/1660，netsh 同步 `WaitForExit(5000)`，ArpEngine.cs:198）、`ReadArpCache`（1617）、finally 中的账本回滚（1673-1681，每条一次 netsh）全部在 UI 线程同步执行。单个网段最坏可阻塞消息泵约 1.6s（Ping）+10s（netsh 双次），监听循环的 ReadArpCache（1548/1553）同理。
- **用户可见影响**：扫描期间窗口周期性「未响应」：拖动卡顿、按钮点击延迟、「停止」按钮按下后要等当前 netsh 返回才生效；弱机上体感明显。
- **修复建议**：把每网段的「挑地址→加地址→撤销」与 finally 回滚包进 `await Task.Run(...)`，仅 UI 更新经 Ui() 回投；netsh 改 `WaitForExitAsync`。注意与 OnFormClosing 同步兜底（1743）保持兼容。
- **置信度**：确认（continuation 回 UI 上下文 + 同步阻塞调用逐行可数）。

### A-04 WorkingArea 钳制破坏 940 最小高度不变量，布局审计存在小屏盲区 【确认（数学）/疑似（实机裁切）】
- **位置**：`MainForm.cs:70-72`：
```csharp
MinimumSize = new Size(Math.Min((int)(1024 * s), wa.Width), Math.Min((int)(940 * s), wa.Height));
Size = new Size(Math.Min((int)(1180 * s), wa.Width), Math.Min((int)(1080 * s), wa.Height));
```
- **机理**：注释（65-66 行）自述 940 逻辑像素是五块内容约 861px 的硬下限，但 `Math.Min(940*s, wa.Height)` 在 1366×768@100%（工作区高约 728）把最小高度钳到 728，1080p@175%（wa.Height≈1040 < 940×1.75=1645）同样钳穿。窗口被压到下限以下时结果区按 45/55 配比压缩，空状态与日志可能被裁——不变量在代码层面已不成立。【主审实测】175% 下 `--layout` 请求 1024×940 与 1366×768 均被钳为 1792×1645 物理（=1024×940 逻辑），即审计从未真正测过低于 MinimumSize 的尺寸，CHANGELOG「5 尺寸 0 问题」存在系统性盲区（Program.cs:135 的 `form.Size = new Size(w, h)` 会被 MinimumSize 拦下）。
- **用户可见影响**：工控小屏/高分屏用户看到被裁切的结果区或无法缩到可用高度；审计报告显示通过但实际未覆盖。
- **修复建议**：小屏时保 940 逻辑高度改为允许窗口超出工作区+顶部对齐（或引入紧凑布局降级）；LayoutDump.Run 输出实际 Size 与请求值比对，钳制发生时显式打印警告并标注「未测到」。
- **置信度**：确认（数学）/疑似（实机裁切程度未实测；主审实测已证实盲区本身）。

## 三、P2 改进（9 条）

### A-05 Controls.Clear() 不 Dispose 被移除 Chip，私有粗体 Font 无治理 【确认】
- **位置**：`MainForm.cs:1389-1390`：`_flowBoard.Controls.Clear(); _subnetChips.Clear();`；`UiKit.cs:333`：`Font = new Font(old.FontFamily, old.Size, ...)`。
- **机理**：WinForms `ControlCollection.Clear()` 只移除不 Dispose；每次 UpdatePlan（勾选/输入/换网卡都会触发，537-540）整板重建约 16+ 个 Chip。Chip.Bold（UiKit.cs:324-337）虽正确释放旧私有字体（334），但控件本身被 Clear 丢弃时其当前持有的私有粗体 Font 与控件句柄无人 Dispose，只能等 GC 终结器；MarkChip（1431）令几乎每个被扫网段的 chip 都持私有字体。
- **用户可见影响**：长时间反复改配置/扫描会累积 GDI 字体句柄与窗口句柄，极端时触发句柄耗尽或内存增长；短期无感。
- **修复建议**：Clear 前 `foreach (Control c in _flowBoard.Controls) c.Dispose();`（Chip 内加 Dispose override 释放非共享 Font），或改为差量更新复用 chip。
- **置信度**：确认（API 语义明确）。

### A-06 Parallel.ForEachAsync 伪异步 + 64 路阻塞 SendARP 【确认（机制）】
- **位置**：`MainForm.cs:1645-1653`：
```csharp
await Parallel.ForEachAsync(targets,
    new ParallelOptions { MaxDegreeOfParallelism = 64, ... },
    async (ip, token) => { if (ArpEngine.TryArp(...)) AddHit(...); ... await ValueTask.CompletedTask; });
```
- **机理**：委托体内 `TryArp` 是同步 P/Invoke `SendARP`（ArpEngine.cs:146，无超时参数，未响应地址可阻塞数百 ms 至秒级），`await ValueTask.CompletedTask` 只是伪装成异步；64 路并发实际占用最多 64 个线程池线程做纯阻塞等待。低核数弱机上线程池注入新线程有节流（约每秒 1-2 个），会造成启动爬坡缓慢并饿死其他线程池工作（含 Task.Delay 回调、ReadToEndAsync 的 IO 完成）。
- **用户可见影响**：弱机上扫描吞吐低于预期、进度启动慢；与 A-03 叠加时 UI 更卡。功能结果正确。
- **修复建议**：改用 `SemaphoreSlim` + `Task.Run` 显式限并发并标注 LongRunning，或降 MaxDegreeOfParallelism 至 `Environment.ProcessorCount*4` 级别；理想方案是 IP Helper API 的异步重叠式 ARP。
- **置信度**：确认（机制推演；饥饿程度依机器而异）。

### A-07 Ui() 只保护投递不保护回调执行，关窗竞态可抛未处理异常 【疑似】
- **位置**：`MainForm.cs:1213-1230`：
```csharp
if (InvokeRequired) BeginInvoke(a);
else a();
} catch (ObjectDisposedException) { ... }
```
- **机理**：try/catch 包住的是 BeginInvoke 投递瞬间；委托 a 真正执行发生在稍后的消息泵里，那时抛出的 ObjectDisposedException 不会被这里的 catch 捕获。扫描 worker（1650-1652）在窗体 Dispose 后仍可能投递 AddHit/进度回调；多数回调有 IsDisposed 守卫（1181/1194/1387 等），但 Log 回调（1249-1271）访问 `_log.AppendText`/`_log.Handle` 无守卫，Ui(() => _btnListen.Text...)（1576）同样。OnFormClosing 只 Cancel 不等待任务结束，窗口销毁与在飞回调存在竞态窗口。
- **用户可见影响**：扫描中直接关窗，小概率弹出未处理异常崩溃对话框而非静默退出。
- **修复建议**：Ui() 内包装 `a` 为带 try/catch 与 IsDisposed 检查的安全委托再投递；或 OnFormClosing 等待扫描任务短超时收口。
- **置信度**：疑似（竞态窗口窄，未实机复现）。

### A-08 扫描期「刷新网卡」未锁定，SelectedIndexChanged 无 _busy 守卫 【确认】
- **位置**：`MainForm.cs:664`：`btnRefresh.Click += (_, _) => RefreshNics();`；`MainForm.cs:540`：`_cmbNic.SelectedIndexChanged += (_, _) => { UpdateNicInfo(); UpdatePlan(); };`
- **机理**：LockConfig（1337-1348）锁了 _cmbNic/_chkCurrent/_chkCommon/_txtCustom/_btnDump/_btnUndo，唯独漏掉 btnRefresh（局部变量，未存字段）。扫描中点「刷新网卡」→ RefreshNics 重建 Items 并 `SelectedIndex = 0`（1458），触发无 _busy 守卫的 540 回调 → UpdatePlan 整板重建 chip，而后台仍按启动时的 nic/subnets 快照扫描（536 注释明言要防此脱节）；_subnetChips 重建后 MarkChip 的 Found 状态靠 _hits 恢复，但「正在扫」黄块丢失，且界面显示的网卡可能已不是实扫网卡。
- **用户可见影响**：扫描中看板与实际扫描对象脱节、黄色进度块消失——正是 536 注释声称已修掉的缺陷经由另一入口回潮。
- **修复建议**：btnRefresh 提为字段并纳入 LockConfig；540 回调加 `if (_busy) return;` 双保险。
- **置信度**：确认（代码路径完整可追）。
### A-09 Clipboard.SetText 无防护 【确认（机制）】
- **位置**：`MainForm.cs:1516`：`Clipboard.SetText(h.Ip);`（CopyIp，双击表格 987 与按钮 896 均入此）。
- **机理**：Windows 剪贴板是全局独占资源，被其他进程（远程桌面、剪贴板管理器、Office）短暂占用时 SetText 抛 `ExternalException`（CLIPBRD_E_CANT_OPEN）。此处无 try/catch，异常沿事件处理器上抛且无全局兜底（A-12），直接进程崩溃。WinForms 的 Clipboard.SetDataObject 自带重试的版本是 `SetText(text, copy, retryTimes, retryDelay)` 重载，此处未用。
- **用户可见影响**：偶发「复制 IP」直接把程序打崩，正在进行的扫描/未撤销临时地址只能靠账本兜底。
- **修复建议**：try/catch 后 Log 提示「剪贴板被占用，请重试」，或改用带重试参数的重载。
- **置信度**：确认（API 失败模式明确；触发频率依环境）。

### A-10 ReadArpCache 非异常失败不置 LastArpError，监听基线可被污染 【疑似】
- **位置**：`ArpEngine.cs:98`：`if (size <= 0) return result;`；`ArpEngine.cs:113`：`if (rc != 0) return result;`（仅 129 行 catch 设置 LastArpError）。
- **机理**：GetIpNetTable 返回非 0 错误码（如 ERROR_NOT_SUPPORTED、接口抖动期的其他失败）或首次探测 size<=0 时，静默返回空表且 LastArpError 保持 null。监听循环（MainForm.cs:1553-1558）只凭 LastArpError 判断失败——空表被当成功，`baseline = now`（1567）把基线清空，下一轮所有旧邻居都被判为「新出现」→ 批量误报「设备通电自报」。1558 注释描述的防线恰好被这条非异常路径绕过。
- **用户可见影响**：监听中偶发一整屏路由器/打印机被标为「设备通电自报」（绿色高可信来源），误导用户选错设备。
- **修复建议**：98/113 两处失败也设置 LastArpError（含错误码），或改返回 `(bool ok, dict)` 让调用方显式区分。
- **置信度**：疑似（错误码路径真实存在，但未实测触发条件与频率）。

### A-11 多显示器混合 DPI：PrimaryDpiScale 与 DeviceDpi 混用、MinimumSize 不随屏重钳 【疑似】
- **位置**：`MainForm.cs:69-72`（构造期用 `PrimaryDpiScale()`+PrimaryScreen.WorkingArea）；`MainForm.cs:133`（运行期用 `rtb.DeviceDpi`）；`SensorFinder.csproj:20`：`<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>`。
- **机理**：PerMonitorV2 下窗口可拖到不同缩放比的显示器，WM_DPICHANGED 会重算字体与部分尺寸，但 MinimumSize 是构造期按主屏 s 一次性算死的物理值，不随当前屏重钳；主屏 100%、副屏 175% 时窗口拖到副屏后 MinimumSize 仍按 100% 的物理值，逻辑下限缩水（940 物理在 175% 屏只等于 537 逻辑），A-04 的裁切问题在副屏重现。ShowHistory 对话框（177-185）同样按主屏 s 定尺寸，CenterParent 落在副屏时比例失配。
- **用户可见影响**：混合 DPI 多屏用户把窗口拖到高分屏后内容偏小/被裁，或对话框尺寸异常。
- **修复建议**：处理 WM_DPICHANGED（或 OnDpiChangedAfterParent）按当前 DeviceDpi 重算 MinimumSize/Size；对话框尺寸改用 owner.DeviceDpi。
- **置信度**：疑似（PerMonitorV2 已确认启用，但未在混合 DPI 实机验证 WinForms 对 MinimumSize 的自动缩放行为）。

### A-12 无全局异常兜底 【确认（缺失）】
- **位置**：`Program.cs:8-59`（Main 全文）：无 `Application.ThreadException`、`AppDomain.CurrentDomain.UnhandledException`、`TaskScheduler.UnobservedTaskException` 挂接；`Program.cs:52` 仅 `ApplicationConfiguration.Initialize()`。
- **机理**：WinForms 消息泵内事件处理器的未捕获异常默认弹 ThreadExceptionDialog（用户可「继续」带伤运行或直接退出）；线程池/Task 内异常（如 A-07 竞态、Parallel 委托内 AddHit 抛出）走 UnhandledException 直接终止进程。全项目仅局部 try/catch（Elevate/BtnWeb/监听/扫描主体），Clipboard（A-09）、Ui 回调（A-07）等漏网点无任何最后防线，也无崩溃日志落盘可供排障。
- **用户可见影响**：任何漏网异常都是裸崩溃对话框或闪退，现场无日志可查；与账本兜底叠加时 A-02 又把善后打断。
- **修复建议**：Main 里挂三个全局处理器：记录到本地日志文件 + 友好提示 + 尝试同步 RollbackAll 后退出；ThreadException 建议 SetUnhandledExceptionMode(ThrowException) 统一路径。
- **置信度**：确认（缺失可直接从代码证实）。

### A-13 MainForm 1752 行职责混杂，Changelog 子系统应拆出 【确认】
- **位置**：`MainForm.cs:108-482`（ChangeVersion/TEXTAREA/SetTextAreaPadding/ShowHistory/ParseChangelog/RenderVersions/RenderTableRow/SplitTableRow/AppendInline/AppendRun，约 375 行）。
- **机理**：该区块是完整的「Markdown→RichTextBox 文档渲染器」，与找 IP 主业务零耦合（仅依赖 Theme 与 SetTextAreaPadding），却内嵌在 MainForm 里，使主窗体同时承担 UI 构建、扫描编排、监听编排、账本交互、文档渲染五种职责；1752 行的单文件让评审与回归定位成本高（本次评审需分三段读）。
- **用户可见影响**：无直接影响；维护成本与回归风险上升（改渲染逻辑须重读整个主窗体）。
- **修复建议**：拆 `Changelog/ChangelogParser.cs` + `ChangelogRenderer.cs` + `HistoryForm.cs`（顺带解决 A-14 的对话框生命周期），MainForm 保留 ShowHistory 薄入口。
- **置信度**：确认。

## 四、P3 取舍（5 条）

### A-14 ShowHistory 模态/非模态释放不对称；StreamReader 未 using 【确认】
- **位置**：`MainForm.cs:262-270`：
```csharp
finally {
    if (modal) { foreach (var f in extraFonts) f.Dispose(); dlg.Dispose(); }
    // 非模态（审计）不释放：窗口仍在显示，字体被 RichTextBox 持有
}
```
- **机理**：非模态路径（审计用，159/258-259）把 dlg 存入 HistoryDialog 后永不释放——extraFonts（450-451 每个粗体段一个 Font）、dlg 及其控件树在窗口关闭后仍被字段引用，无 FormClosed 清理钩子；模态路径 finally 正确。另 `MainForm.cs:171` 的 `new StreamReader(stream, ...)` 未 using/dispose（stream 本身有 using），reader 的内部缓冲依赖 GC。仅审计/DEBUG 路径使用非模态，故降为 P3。
- **用户可见影响**：正常用户走模态无影响；审计进程反复开历史窗口会累积字体句柄。
- **修复建议**：非模态挂 `dlg.FormClosed += (_, _) => { foreach (var f in extraFonts) f.Dispose(); HistoryDialog = null; dlg.Dispose(); };`；StreamReader 改 using var。
- **置信度**：确认。

### A-15 Elevate 先回滚后 UAC：取消提权后 _addedIps 陈旧；Process.Start 返回值未检查 【确认】
- **位置**：`MainForm.cs:1474-1480`：
```csharp
var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);
...
Process.Start(psi);
Application.Exit();
} catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
```
- **机理**：回滚发生在 UAC 弹窗之前；用户在 UAC 点「否」（1223 被静默吞掉）后进程继续运行，但扫描用临时地址已被删且账本已 Forget，而 `_addedIps` 未同步清理——之后点「撤销临时地址」（1715-1719）对已不存在的地址执行 netsh delete 报假失败并弹警告。另 `Process.Start(psi)` 返回值未检查（理论可返回 null），失败时仍 Application.Exit 把旧进程也关掉。
- **用户可见影响**：取消提权后撤销按钮报「撤销失败」误导用户手动去网卡删不存在的地址；极端时提权失败旧进程也退出。
- **修复建议**：回滚移到 Process.Start 成功之后（或 UAC 取消分支里重建 _addedIps/账本一致性）；检查 Start 返回值非 null 再 Exit。
- **置信度**：确认。

### A-16 命名/注释与实现漂移 【确认】
- **位置**：①`MainForm.cs:20/1490`：`_hitByIp` 实际键为 `ip + "|" + macUp` 复合键；②`MainForm.cs:138` 右留白 `26 * s` vs `CHANGELOG.md:59/75` 声称「左右各 32px」（左 32 右 26 不对称）；③`Program.cs:22/158-159` 注释称「外部 PrintWindow 抓半幅、DrawToBitmap 才可靠」——【主审实测】恰好相反：DrawToBitmap 丢 _emptyState 且按钮杂色，PrintWindow(PW_RENDERFULLCONTENT) 正常。
- **机理**：三处均为文档性漂移：复合键命名误导后续维护者按 IP 去重；留白文档与实现不一致使像素审计基准失真；--shot 注释把不可靠路径写成可靠路径，直接误导验证结论（v2.0.7 CHANGELOG:93 的「截图实证」若基于 --shot 则证据失效）。
- **用户可见影响**：无直接功能影响；误导维护与验收判断。
- **修复建议**：_hitByIp 改名 _hitByKey；统一留白为 32 或改文档；--shot 改用 PrintWindow(PW_RENDERFULLCONTENT) 或至少在注释/输出中标注 DrawToBitmap 的已知失真。
- **置信度**：确认（③由主审实测证实）。

### A-17 设计令牌只覆盖颜色/字体，间距魔法数散落 【确认】
- **位置**：`UiKit.cs:90-91` 仅有 `Radius/RadiusBtn` 两个尺寸令牌；对照 `MainForm.cs:519`（root Padding 20,18,20,16）、`UiKit.cs:134`（Card Padding 16,12,16,12）、`MainForm.cs:929/932`（表头 40/行高 38）、`UiKit.cs:191/209`（按钮 36/+16）等数十处硬编码间距。
- **机理**：Theme 注释宣称「统一设计令牌」，但间距/行高/内边距全是散落魔法数，无 Space1..N 刻度；高 DPI 适配时这些值有的乘 s（ShowHistory 路径）有的不乘（BuildUi 路径依赖 AutoScaleMode.Dpi），两套口径并存，改一处间距需全文件搜索。
- **用户可见影响**：无直接影响；视觉一致性靠人工维持，改版成本上升。
- **修复建议**：Theme 增加 Spacing 刻度常量（4/8/12/16/20/32），逐步替换；明确「哪些尺寸交给 AutoScale、哪些手动乘 s」的单一约定。
- **置信度**：确认。

### A-18 GetNics 按英文描述串过滤虚拟网卡，本地化系统脆弱 【疑似】
- **位置**：`ArpEngine.cs:77-80`：
```csharp
if (nic.Description.Contains("WAN Miniport", ...) ||
    nic.Description.Contains("LightWeight Filter", ...) ||
    nic.Description.Contains("WFP", ...) ||
    nic.Description.Contains("QoS Packet Scheduler", ...)) continue;
```
- **机理**：过滤依赖驱动描述字符串的英文原文；部分本地化 Windows/第三方驱动会把描述本地化或改写，导致虚拟过滤网卡漏过滤（列表混入不可用网卡）或误过滤。86 行的 `index <= 0` 兜底能挡住多数无 IPv4 索引的过滤器，但持有有效索引的虚拟适配器（VPN/Hyper-V 交换机）仍可能混入。英文系统上当前串匹配有效。
- **用户可见影响**：非英文系统网卡下拉列表出现「选了也扫不到」的虚拟网卡，用户困惑。
- **修复建议**：改用 `NetworkInterfaceType`/`GetIsolationInfo` 或接口 GUID 特征过滤，字符串匹配仅作补充；对疑似虚拟网卡在 UI 标注。
- **置信度**：疑似（未在本地化系统实测）。
## 五、干净区域（续作者复核确认，≥6 条）

以下重点区域经逐行回读确认无缺陷或历史修复已闭环，不再列为发现：

1. **OnFormClosing 同步回滚方向正确**（MainForm.cs:1737-1750）：不依赖 async finally，账本同步清理 + netsh 同步调用不依赖消息泵；`_cts?.Cancel()` 先行；运算符优先级括号（1745）已修复；用同步 AppendText 避免 BeginInvoke 日志丢失。缺陷仅在 excludeUser 策略（A-01），机制本身正确。
2. **Theme 共享字体治理正确**（UiKit.cs:81-88）：SharedFonts 集合覆盖全部 21 个共享字体，`IsSharedFont` 供 Chip.Bold（334）判别，避免误 Dispose 共享字体；Chip.Bold 的 `_bold == value` 短路（329）防重复 new Font。泄漏点仅在 Controls.Clear 路径（A-05）。
3. **CTS 生命周期闭环**（MainForm.cs:1317-1323）：DisposeCurrentCts 先置空后 Dispose，`_cts?.Cancel()` 调用点（780/1536/1739）在 Dispose 后自然安全；监听/扫描 finally 均调用（1575/1682）。
4. **日志滚动跟随与防震荡**（MainForm.cs:1249-1309）：上翻阅读时按 EM_GETFIRSTVISIBLELINE 差值回滚视野（1266-1268），IsLogAtBottom 用滚动条位置而非折行行数（1280-1286），UpdateLogScrollBar 有 `_updatingScrollBar` 防重入 + 1 行滞后阈值（1293-1304）——三处历史坑均已闭环。
5. **ReadArpCache 的 122 重试与内存安全**（ArpEngine.cs:105-112）：先分配新块再释放旧块，分配失败时 finally 不会二次释放；MIB_IPNETROW 显式 StructLayout(Pack=4) 取代手工偏移（28-36）；全 0 MAC 过滤（123）防 PickFreeHost 误判。非异常失败路径见 A-10，异常路径本身干净。
6. **ParseSubnet 互斥链与边界**（ArpEngine.cs:254-267）：`.x`/`.0/24`/`/24` 用 else-if 互斥（259-261），首字节 1-254、b/c 允许 0；SelfTest（Program.cs:110-122）对历史回归高发区有断言守护，CommonSubnets 全部为合法三段（243-252，169.254 已展开）。
7. **RunNetsh 双流并行读 + 超时杀进程树**（ArpEngine.cs:196-208）：stdout/stderr 并行 ReadToEndAsync 避免缓冲区死锁，WaitForExit(5000) 超时 Kill(entireProcessTree)，ArgumentList 传参无注入拼接问题。
8. **监听失败轮次的基线保护（异常路径）**（MainForm.cs:1554-1558）：LastArpError 非空时跳过本轮且不更新 baseline，注释明示防批量误报——异常路径防线正确（非异常路径缺口见 A-10）。
9. **真实渲染下空状态与日志完整**：【主审实测】真实屏幕渲染中空状态文字与日志首行均完整存在；结合 _log.MinimumSize 130（1029）、结果区 45/55 动态配比（1202-1208）、OnShown 重算滚动条（1311-1315），排除「空状态被压成 1px」的历史症状回归。--shot 截图中的缺失是截图路径保真缺陷（A-16③），不是 UI 缺陷。
10. **撤销失败项保留与 Undo 防假失败**（MainForm.cs:1673-1681/1714-1727）：扫描 finally 只把 `!IsClean` 的真失败项登记 _addedIps；BtnUndo 失败项回填清单可重试，并给出手动移除指引。提权取消场景的陈旧问题见 A-15，正常扫描/撤销路径干净。
11. **LineProgress 定时器释放**（UiKit.cs:473-477）：Dispose override 释放 _timer；Marquee 切 Blocks 时 Stop（426-427），无泄漏。
12. **AddHit 复合键去重与同 IP 换 MAC 告警**（MainForm.cs:1488-1501）：IP+MAC 去重保留设备替换信号，全 0 MAC 拒绝入表，发现第二 MAC 时日志显式告警——业务语义正确（仅命名漂移见 A-16①）。

## 六、截图验证路径专项说明（承接主审实测）

- 【主审实测】`--shot`（Program.cs:161-187）的 DrawToBitmap 输出：_emptyState 标签不渲染、主按钮（RoundedButton 自绘）呈杂色抖动；同一窗口用 PrintWindow(PW_RENDERFULLCONTENT) 与真实屏幕渲染均正常。
- 定性：**UI 本身无渲染缺陷**；缺陷在验证工具链——DrawToBitmap 对 UserPaint/自绘控件（RoundedButton/Chip/Card 均 SetStyle(UserPaint)，UiKit.cs:184/312/131）与某些子控件层级存在已知保真问题。Program.cs:22/158-159 的注释把 DrawToBitmap 写成「才可靠」与事实相反（A-16③）。
- 处置建议：sf_ui_capture/sf_pixel_audit 等以 --shot 为输入的验证结论须重新用 PrintWindow(PW_RENDERFULLCONTENT) 或真实屏幕截图复核；CHANGELOG v2.0.7「截图实证」条目（93 行）中依赖 --shot 的部分证据效力存疑。本报告的视觉相关判定均以主审实测的真实渲染为准。

## 七、证据缺口与边界

- 本评审为只读静态评审 + 机制推演，未在本机运行程序；A-04 实机裁切程度、A-07 竞态触发、A-10 错误码触发条件、A-11 混合 DPI 行为、A-18 本地化过滤均未实机复现，置信度已如实标注「疑似」。
- 主审实测三项事实（小屏钳制、截图保真、真实渲染完整）已直接引用并标注「主审实测」，未重复实验。
- 未修改任何项目源码；本报告为唯一交付物。行号基于当前工作区版本（MainForm.cs 1752 行 / UiKit.cs 502 行 / ArpEngine.cs 368 行 / Program.cs 195 行），续作者已对 A-01~A-18 全部行号逐条回读核实，与草稿判定一致，无改判。
