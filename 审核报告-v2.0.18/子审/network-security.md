# SensorFinder v2.0.18 子审报告 — 网络协议与安全（独立复审）

- 评审人视角：Windows 网络栈（ARP / iphlpapi / netsh / 路由）/ 企业内网部署 / 协议正确性与安全
- 评审对象：v2.0.18（Program.cs 613 / ArpEngine.cs 706 / MainForm.cs 2325 / UiKit.cs 561；UiKit.cs 经确认无网络调用，未列入调用点表）
- 评审方式：只读源码逐行重读 + 对 v2.0.7 的 65 条中属本角色的 9 条重点验收 + 对 v2.0.8–v2.0.18 新机制（TryArp 源绑定 / ReadArpRows 类型保留 / FilterForNic / ProbeHost 三态 / QueryLocalAddress / WaitAddressSettledAsync / WarnRouteOverlap / netsh 异步全家 / 账本 fail-closed / RemoveTempIp 幂等）逐点核验
- 证据基础：本报告所有行号以当前源码实测为准；rc=1168 源地址实测、selftest 30 项、sf_verify 全过等以主审实测记录为事实前提，本审未复跑（见文末证据缺口）

## 结论摘要

| 项 | 数量 |
|---|---|
| 新发现总数 | 18（N1–N18） |
| P0（阻断/资损/安全） | 0 |
| P1（核心功能可失效场景） | 1 |
| P2（边界/一致性缺陷） | 7 |
| P3（低概率/文档与健壮性） | 10 |

**P1 列表：**
- **N1** `WaitAddressSettledAsync` 超时 1500ms 把 Tentative/Missing 一律按「未生效」撤销并跳过网段 —— DAD 慢环境（STP 阻塞端口、交换机端口未开 PortFast、Windows 默认 DAD ≈3 次×1s）系统性误跳过整个网段，核心扫描能力在该环境失效。

**P2 列表：**
- N2 `QueryLocalAddress` 异常吞掉返回 Missing，被 `RemoveTempIp` 幂等分支与 `BtnScan/BtnSet` 错误路径两个相反方向误用（误清账本 / 漏进回滚清单，均为孤儿地址面）。
- N3 账本 `TryLoad` 256 条上限截断后 `Save` 重写文件 → 第 257 条起静默永久丢失（回滚漏删面）。
- N4 `FilterForNic` 只留 dwType==3 → `arp -s` 手工静态绑定的真实设备在「看当前地址表」和监听里全部不可见。
- N5 监听期所选接口被拔出/禁用后，`Snapshot()` 恒空、无任何提示，监听「装聋」。
- N6 `TryArp` srcIp「强制走所选网卡接口」的保证被高估：同名 /24 存在于多网卡时出口仍由路由度量决定（跨接口假阳性/漏扫残留）。
- N7 `RollbackAll` 启动/关窗同步逐条调 `RunNetsh`（每条最多 5 秒），账本残留多时启动最长可阻塞 ~21 分钟。
- N8 `RunNetshAsync` 对输出流无界 await，与同步版「子孙进程持有管道句柄」的防死锁设计不一致。

**旧发现验收结论（本角色 9 条）：**

| 编号 | 主题 | 结论 |
|---|---|---|
| C02 | 基线污染 | **通过**。3 次重试 + 连续失败即停监听 + 循环内读失败 `continue` 不更新基线（MainForm.cs:1905-1929）+ 每次 `ClearArpError` 防串扰（ArpEngine.cs:108）。 |
| C12 | 前导零 | **通过**。byte 解析重构 + 规范化返回（ArpEngine.cs:515-524），selftest「192.168.01→192.168.1」守护（Program.cs:247）。 |
| C14 | srcIp | **主体通过，残留 N6**。不回退 + 无效源明确失败有 selftest 守护（Program.cs:259）；但「绑定=强制出口」的机理保证不成立（见 N6）。 |
| C15 | 占用判定 | **主体通过，残留 N9/N11**。三态语义 + Unknown 走 fallback 并警示（ArpEngine.cs:255-265, 475-478）；TimedOut→Free 与 ARP 缓存读失败未检查仍留缺口。 |
| C16 | dwIndex | **通过**。IfIndex/Type 保留 + FilterForNic 纯函数六样本 + 真实表 IfIndex 断言（ArpEngine.cs:97-190, Program.cs:267-285）；静态条目口径衍生 N4。 |
| C17 | 来源语义 | **通过**。「疑似通电自报」如实陈述证据强度 + 表头 tooltip 说明三来源（MainForm.cs:1937, 1111）。 |
| C32 | /24 硬编码 | **决策可接受，建议补文案（N16）**。逐 /24 加临时地址在链路层可行（ARP 不依赖 IP 掩码），但「扫当前网段」对非 /24 前缀只覆盖一个 /24，且 WarnRouteOverlap 同用三段口径。 |
| C58 | IPv6 | **未修复，记录为限制（N17）**。IPv6-only 链路工具无发现能力且 UI 无任何提示。 |
| C59 | 账本篡改 | **通过**。IP TryParse + 非空接口名 + 用途白名单 + ArgumentList 传参关闭注入面，selftest 5 行篡改样本只收 2 行（Program.cs:309-319）；新引入的 256 截断构成新面（N3）。 |

（以下为逐点核验、新发现明细、调用点结论表与干净区域。）

## 一、新机制逐点核验（按委派 ①–⑦）

### ① TryArp 的 srcIp 语义（ArpEngine.cs:202-233；MainForm.cs:2030, 2100, 2116）

- **实测事实可解释**：Windows 的 `SendARP` 把 srcIp 直接下传给 ARP 请求的 Sender Protocol Address 字段。指定不存在的本机地址时栈内校验失败返回 1168（ERROR_NOT_FOUND，实测由主审记录，本审采信）；指定本机真实地址时 rc=0。因此「源地址无效 → 明确失败、不静默换接口」的 selftest 断言（Program.cs:259）成立。
- **不回退的语义正确**：null/空 → src=0（路由决定出口）；指定了但解析失败 → return false（ArpEngine.cs:209-216）。与注释一致，符合 C14 修复意图。
- **跨网段源地址**：srcIp 取自 `nic.Ipv4.FirstOrDefault(匹配该网段)`（MainForm.cs:2030），保证 src 与目标在同 /24。但 SendARP 的 srcIp 参数本身**不做任何“src 必须与 dest 同前缀”的栈级校验**——若未来调用方传入非同段本机地址，Windows 行为是发出 Sender IP 与目标不同段的 ARP 请求；对端（严格反向路径校验的交换机/传感器）可能丢弃。当前两处调用（probeSrc、PickFreeHost 内 `TryArp(ip, null)`）前者同段、后者显式不绑定，无实际越界；列为观察项（N14 附件）而非缺陷。
- **保留缺口（N6，P2）**：见下文明细——同 /24 出现在两块网卡时，仅凭 srcIp 不能保证出口走所选接口。

### ② FilterForNic 的 dwType==3 过滤（ArpEngine.cs:178-190；MainForm.cs:1849-1870）

- **静态设备漏报（N4，P2）**：工业现场用 `arp -s` 把传感器做成静态条目排查是常见操作；这些条目 dwType=4，被「看当前地址表」和监听全部排除，用户看到的是空表/零自报，没有任何提示告知这一口径。
- **监听期本机 IP 全集快照（MainForm.cs:1889-1890）**：`localIps` 在监听开始时一次性快照所有接口 IP。网卡热插后：
  - 快照不含新接口的 IP，但 `FilterForNic` 是按 `r.IfIndex != nic.Index` 先过滤——新接口的 IP 出现在**别的接口**的邻居里时本来就会被 IfIndex 排除，不会误报；只有新接口与所选接口**同一 IfIndex 复用**（拔插 USB 网卡重插后 index 被重用）时，新接口上自己的 IP 才可能以 `dwIndex==nic.Index` 的动态条目形式出现并被误报。快照过期不是主要面，IfIndex 重用才是（N5 的分支面）。结论：热插快照过期本身影响有限，归并入 N5 观察项。
  - 另注意「看当前地址表」按钮的 localIps 是**现读现算**（MainForm.cs:1862），口径与监听不同但更实时，无缺陷。

### ③ WaitAddressSettledAsync 超时 1500ms（ArpEngine.cs:294-305；MainForm.cs:2063-2079）

- **DAD 慢环境误跳过（N1，P1）**：Windows IPv4 DAD 默认约 1 秒发 3 次探测；但探测丢包（交换机端口 STP listening/learning、802.1X 认证中、hub 直连瞬断）时每次重试间隔拉长，地址可停留在 Tentative 数秒。1500ms 内未 Ready 即被撤销并**跳过整个网段**（MainForm.cs:2072-2078），该网段 254 个地址全部漏扫，且用户只看到「没有在网卡上生效（状态 Tentative）」，无从知道该网段其实可达。这是核心扫描能力在真实工业网络中的可失效场景。
- **Missing 与 Tentative 未区分**：`WaitAddressSettledAsync` 把两者都返回（ArpEngine.cs:298-304），日志统一打印「状态 {state}」，可读但不可诊断；配合 N1 一起修（重试/区分语义）即可。

### ④ QueryLocalAddress 同 IP 多接口（ArpEngine.cs:270-291）

- 遍历 `GetAllNetworkInterfaces()`，**返回第一个匹配接口的状态**（ArpEngine.cs:277 命中即 return）。同一 IP 落在两块网卡（常见于：桥接成员口、故障转移对、用户手动在两卡都配了该地址）时，状态取决于枚举顺序（内部大致按 ifIndex 升序，但 .NET 不承诺）。
- 实际影响链：
  - `RemoveTempIp` 幂等分支（N2）：若地址实际在所选网卡上、而 QueryLocalAddress 先枚举到了另一块也持有该 IP 的**且该接口上地址正常**，返回 Ready，账本不清 → 尚属保守方向；反向（所选卡有、先枚举的卡刚好已删）则 Missing → 误清。低概率但方向不可控。
  - `WaitAddressSettledAsync` 终验（MainForm.cs:2063）：若临时地址意外落在了别的接口（netsh name= 弱匹配异常场景），终验会读到那个接口的状态 → 假 Ready，探测源地址与实际出口接口脱钩 → ARP 从错误接口发出。
- 记为 N2 的机理来源之一（P2）。

### ⑤ RemoveTempIp 幂等分支 vs QueryLocalAddress 异常即 Missing（ArpEngine.cs:428-446, 289-290）

- **机理**：`QueryLocalAddress` 的 try-catch 吞掉一切异常（含 `NetworkInformationException`、`Win32Exception`）返回 Missing。`RemoveTempIp` 在 netsh 返回错误（如权限失败、netsh 二进制被策略禁用、路径不可达超时被 Kill）后调它，`== Missing` 即 `TempIpJournal.Forget` 清账本。
- **后果**：地址真实存在，但 netsh 删除失败（非管理员残余场景、netsh 被 AppLocker 拦截）+ 恰逢查询异常（枚举接口失败）→ 账本被清，地址成为孤儿，启动回滚再也找不到它。这正好击穿账本的核心承诺「地址只要还在，账本里就必须有它」（ArpEngine.cs:421 注释自述的不变量）。
- **同反方向误用（N2 的一部分）**：`BtnScan`（MainForm.cs:2054）与 `BtnSet`（MainForm.cs:2215）用 `QueryLocalAddress(temp) != Missing` 判断「netsh 报错但地址可能还在」——同样的吞异常语义下，枚举异常 → 误判 Missing → **不进** `added`/`_addedIps` 回滚清单，同样孤儿化。两个方向一个误清一个漏记，都源于 Missing 同时承担「确实没有」与「我不知道」两种语义。
- **修复建议**：QueryLocalAddress 三态化（`Missing / NotFound / QueryFailed`），或新增 `TryQueryLocalAddress(out state, out error)`；幂等分支只在「查询成功且确认 Missing」时 Forget，查询失败时保守保留账本并返回可读错误。

### ⑥ 账本 TryLoad 256 条上限截断（ArpEngine.cs:540, 584）

- **机理**：`if (list.Count >= MaxEntries) break;` 只停止收集，**返回 true**。随后任何成功的 `Record`/`Forget` 都会 `Save(list)`——截断后的 256 条覆盖原文件，第 257 条起的记录被物理抹掉。
- **触发条件**：同权限进程/用户写入（恶意灌入或用户误粘超大文件；或长期异常导致条目只进不出）。256 条之后新登记的地址在下次 Save 时全部失踪，启动/关窗回滚永远扫不到它们 → 地址失管。
- **评估**：正常使用远达不到 256（单次扫描最多同时 1 个临时地址）；但 N3 之所以成立是因为截断与「Save 必然发生」的组合是静默的。合理修复：超限时拒绝加载并 fail-closed（`return false`），或 Save 时检测到截断标记则拒绝写回。置信度高（代码路径直读可证）。
- **顺序性附带**：`File.ReadAllLines` + 截断保留**前 256 行**；若攻击者把恶意接口名塞前 256 行、把真实条目挤到后面，真实条目先死——安全影响与功能影响同向（都是丢记录），无提权放大。

### ⑦ ProbeHost 的 ping 出口接口（ArpEngine.cs:255-265；MainForm.cs:471）

- `ping.Send(ip, 200)` 用 .NET 默认（源地址由路由表决定）。多网卡/VPN 下：若路由表为该目标选了 VPN/默认路由（WLAN 192.168.0.3），探测的 ICMP 从错误的接口发出 → 传感器直连口收不到 → `TimedOut` → `ProbeHost` 返回 **Free**（ArpEngine.cs:262 把一切非 Success 状态归 Free）→ `PickFreeHost` 把该地址当空闲返回（MainForm.cs:473 `return ip`），后续 netsh 加到直连网卡上，可能与传感器同 IP。
- 缓解链：`TryArp(ip, null)`（MainForm.cs:469）在 ping 之前，同样不绑定源，路由决定出口 → 多数场景下同样问错接口、ARP 解析失败 → 落到 ping。也就是说：**PickFreeHost 的两次探测都从错误接口发出时，「占用」被系统性漏判**，整个选号依据失效。这正是委派问题⑦的答案。记为 N9（P2，因为扫描主路径的临时地址撞车有 N1 同级别的 Duplicate 终验兜底；但 BtnSet 路径同样有终验兜底；真实撞车后果由 Duplicate 检测承担，风险降级）。

### 附加核验（委派未列但属本角色）

- **RunNetshAsync 输出流无界等待（N8，P2）**：`p.WaitForExitAsync` 已退出后再 `await outTask/errTask`（ArpEngine.cs:387-389），netsh 若 spawn 子进程（netsh helper DLL 场景）继承管道未关闭，此 await 可能永不完成且**无超时保护**——与同步版（ArpEngine.cs:325-341 明确防死锁）的设计意图不一致；`ct` 只在用户取消时救场，扫描主路径传 CancellationToken.None 的回滚调用（MainForm.cs:2067, 2148, 2174, 2230, 2261）则完全无界。回滚链最长可挂 5 秒×N（配合 N7 为关窗挂死的组合面）。
- **netsh 参数注入面复核**：`RunNetsh/Async` 用 `ArgumentList.Add(a)`（ArpEngine.cs:316, 367），参数不经过 shell 拼接；nicName/ip 进入账本前有 TryParse/IP 白名单（C59 通过），从账本回读也再次校验。注入面干净。
- **store=active 复核**：`add address` 与 `delete address` 均带 `store=active`（ArpEngine.cs:398, 412, 431, 442），不会持久化进注册表，重启即消失；与账本的「下次启动重试回滚」承诺一致。
- **ReadArpRows 内存处理**：两次调用 122 重试、AllocHGlobal/FreeHGlobal 配对、`ptr+4+i*stride` 布局偏移（Pack=4 与 x64 MIB_IPNETROW 实际布局核对无冲突：4+4+8+4+4=24 字节，dwAddr/dwType 偏移 16/20 正确）。`count` 未做上限校验（依赖 GetIpNetTable 本身按 size 写入），无越界读风险；干净。
- **MibIpNetRow.dwAddr 字节序**：`BitConverter.GetBytes(row.dwAddr)` 转 `IPAddress`（ArpEngine.cs:148）——GetIpNetTable 的 dwAddr 是网络字节序存储于 uint，GetAddressBytes 原样还原 → ToString 正确产出点分十进制。正确。
- **TryArp 全零 MAC**：`mac.All(c => c=='0' || c==':')`（ArpEngine.cs:229）在 `string.Join` 后执行，过滤「返回 rc=0 但 MAC 全零」的虚拟占位响应；干净。

## 二、新发现明细（N1–N18）

> 编号 N*，P0–P3 定级：P0=阻断/资损/安全；P1=核心功能可失效场景；P2=边界/一致性缺陷；P3=低概率/文档与健壮性。

### N1（P1）DAD 慢环境超时即跳过整个网段
- **位置**：ArpEngine.cs:294-305（WaitAddressSettledAsync）；MainForm.cs:2063-2079（终验撤销+跳过）
- **摘录**：`var state = await ArpEngine.WaitAddressSettledAsync(temp, 1500, ct);` / `if (state != ArpEngine.AddressState.Ready) { ... 跳过该网段; }`
- **机理**：netsh 加地址后 Windows 做 IPv4 DAD（默认 ~1s×3 次）；探测帧丢失或交换机端口处于 STP/802.1X 过程中时地址滞留 Tentative 超过 1500ms。超时返回 last（Tentative/Missing），调用方按「未生效」撤销并 `continue` 跳过整个网段。
- **触发条件**：直连交换机端口未开 PortFast（STP listening/learning ~30s）、802.1X 认证中、hub/劣质线缆、工业现场广播风暴压高丢包。
- **影响**：该网段 254 个地址全部漏扫——核心功能（找传感器）在该环境系统性失效，且日志只写「状态 Tentative」，用户无从归因。
- **修复建议**： Tentative 与 Missing 分开处理——Missing 走撤销跳过，Tentative 延长等待（如 5s 或可配置）或降级为「先用后观」——DAD 未完成期间 Windows 已持有该 IP 并会代答 ARP，Duplicate 终验可后置到首个冲突信号；至少把超时从 1500 提到 ≥3000 并在日志写明「DAD 未在 N ms 内完成」。
- **置信度**：高（机理与代码路径直读可证；触发概率依赖环境）。

### N2（P2）QueryLocalAddress 异常→Missing 被 RemoveTempIp/回滚清单两个方向误用
- **位置**：ArpEngine.cs:270-291（吞异常返 Missing）；ArpEngine.cs:436, 444（幂等分支 Forget）；MainForm.cs:2054, 2215（≠Missing 才回滚清单）
- **摘录**：`catch { } return AddressState.Missing;` / `if (QueryLocalAddress(ip) == AddressState.Missing) { TempIpJournal.Forget(nicName, ip); return null; }`
- **机理**：Missing 同时承载「确实没有」和「查询失败」。netsh 删除失败（权限/策略）+ 枚举接口抛异常 → 账本被误清（地址在、账本没了，孤儿地址，击穿「地址在则账本在」不变量）；反向：netsh 加地址报错 + 枚举异常 → 误判 Missing → 不进 added 清单（MainForm.cs:2054 走 `Log(...跳过)` 分支），同样孤儿化。
- **触发条件**：`GetAllNetworkInterfaces` 抛 `NetworkInformationException`/`Win32Exception`（系统服务异常、WMI 抖动）恰好落在 netsh 失败之后；netsh 被组策略/AppLocker 禁止。
- **影响**：孤儿临时地址无任何回滚入口，直到重启系统；账本信任承诺被击穿。
- **修复建议**：QueryLocalAddress 输出区分「确认不在」与「查询失败」（三态或 out error）；幂等 Forget 只在确认不在时执行；扫描/Btset 的 `!= Missing` 判断在查询失败时保守进清单。
- **置信度**：高（代码路径直读可证）。

### N3（P2）账本 256 条截断 + Save 重写 → 第 257 条起静默永久丢失
- **位置**：ArpEngine.cs:584（`if (list.Count >= MaxEntries) break;` 返回 true）；ArpEngine.cs:591-602（Save 覆盖）
- **摘录**：见上。
- **机理**：TryLoad 截断仍返回成功；任何后续 Record/Forget 的 Save 都把截断后的 ≤256 条写回，多出的条目物理消失。
- **触发条件**：同权限进程/用户把账本灌到 >256 行（恶意或误操作）；或异常环境导致条目只进不出累积。
- **影响**：被截掉的临时地址永远无人回滚（地址失管）；防灌入的目标（注释自述「防关窗回滚卡住消息泵」）本身达成，但代价是静默丢记录。
- **修复建议**：达到上限时 TryLoad 返回 false（fail-closed，与 C23 同口径）并在 LastError 写明「条目超上限」；或 Save 前检测到截断即拒绝写回并告警。
- **置信度**：高。

### N4（P2）dwType==3 过滤使手工静态绑定的设备全部不可见
- **位置**：ArpEngine.cs:100, 183（IsDynamic 判定）；MainForm.cs:1864-1869（看当前地址表）、1894-1899（监听 Snapshot）
- **摘录**：`if (r.IfIndex != ifIndex || !r.IsDynamic) continue;`
- **机理**：`arp -s ip mac`、部分 DHCP 保留/代理 ARP 场景、以及某些工业设备驱动建立的静态邻居均为 dwType=4（static），被一刀切排除。
- **触发条件**：现场工程师用静态绑定排查、或传感器侧以静态 ARP 呈现。
- **影响**：「看当前地址表」漏掉真实在线设备；监听对静态设备的「同 IP 换设备」变化也永远不可见。用户无从知道该口径存在（日志只写过滤条数）。
- **修复建议**：看表与监听过滤拆分口径——看表保留 static（4）并标注「静态条目」，监听维持仅 dynamic（动态条目才是“刚出现”的证据，维持现状合理）；至少在日志/tooltip 写明「静态条目已排除」。
- **置信度**：高（行为确定；是否构成缺陷取决于现场习惯，判 P2）。

### N5（P2）监听期所选接口被拔出/禁用 → Snapshot 恒空且无提示
- **位置**：MainForm.cs:1894-1900（Snapshot 内 FilterForNic 按 nic.Index）；ArpEngine.cs:104-156（ReadArpRows 读全表）
- **摘录**：`foreach (var r in ArpEngine.FilterForNic(ArpEngine.ReadArpRows(), nic.Index, localIps))`
- **机理**：网卡拔出后其 IfIndex 不再出现于邻居表，FilterForNic 输出恒空；若地址表整体读失败则被 1924-1928 的 continue 保护（C02 已修），但「接口消失但读表正常」不会触发任何提示——监听静默变聋。
- **触发条件**：监听期间拔网线/换网卡口/禁用连接；USB 网卡掉电重枚举（IfIndex 变化）。
- **影响**：设备通电自报永远收不到，用户以为「设备没喊话」；若 USB 网卡重插后 IfIndex 复用同号且落到别的网卡，监听差集会把别的网卡的邻居误报为自报（快照 localIps 过期分支同理）。置信度低（IfIndex 复用撞上同号罕见）。
- **修复建议**：监听循环每 N 轮用 `NetworkInterface.GetAllNetworkInterfaces` 校验所选 nic 仍存在且 Up，消失即日志告警「所选网卡已不在，监听结果不可信」并可自动停止。
- **置信度**：中（拔出分支机理确定；IfIndex 复用误报分支为低概率推理）。

### N6（P2）TryArp srcIp ≠ 强制出口接口——同 /24 多网卡时保证失效
- **位置**：ArpEngine.cs:192-233（TryArp）；MainForm.cs:2029-2030（srcIp 来源）；MainForm.cs:2099-2100（probeSrc）；MainForm.cs:1956-1976（WarnRouteOverlap 自述「探测已绑定到所选网卡」）
- **摘录**：注释「srcIp 指定源地址以强制走所选网卡的接口」；`bool found = ArpEngine.TryArp(target, probeSrc, out var mac, out var ms);`
- **机理**：Windows ARP 出口由路由查找决定（最长前缀 + 度量），SendARP 的 srcIp 影响的是 ARP 请求帧的 Sender Protocol Address 与部分栈内校验，**并不创建路由覆盖**。当两块接口（如 WLAN 与有线）都持有/覆盖同一 /24（或有更具体路由），帧仍可能从度量更低的那块发出、但 Sender IP 是 probeSrc；对端回 ARP 时回给同一 IP，本机仍可能收到（两接口同段互通时）→「扫到别的网络的设备标成本网卡发现」。
- **触发条件**：同 /24 双网卡、VPN 拉平段、Windows 自动跃点数翻转的瞬间。
- **影响**：WarnRouteOverlap 的文案「探测已绑定到所选网卡」承诺过强；跨接口假阳性/漏扫在罕见拓扑残留。缓解事实：WarnRouteOverlap 本来就提示了该场景并建议断开其它网卡（MainForm.cs:1972-1973），故定 P2 而非 P1。
- **修复建议**：不改代码至少改文案（「已指定源地址，正常情况下从所选网卡发出」）；根治需按接口索引发 ARP（如 CreateIpNetEntry + 按接口的 SendARP 变体不可行时，改用 IPHLPAPI GetBestInterface 校验出口接口与所选一致，不一致即告警跳过）。
- **置信度**：高（srcIp 不影响路由决策是 Windows 栈的标准行为；实际假阳性率依赖拓扑）。

### N7（P2）RollbackAll 同步逐条 netsh（每条 ≤5s）→ 启动最坏阻塞 ~21 分钟
- **位置**：ArpEngine.cs:682-705（RollbackAll 用同步 RemoveTempIp→RunNetsh）；Program.cs:74（Main 里同步调用）；MainForm.cs:2309（OnFormClosing 同步调用）
- **摘录**：`var err = ArpEngine.RemoveTempIp(nic, ip);`（RollbackAll 内）+ `var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);`（Main）
- **机理**：每条回滚一个 netsh 进程，WaitForExit 上限 5000ms；账本残留 N 条（历史失败累积）时启动路径最长 5N 秒。设计初衷（防灌入卡消息泵）被 N3 的 256 上限钉住 → 理论 256×5=1280 秒。
- **触发条件**：netsh 因系统策略/路径异常持续超时 + 账本多条残留；正常环境 netsh 毫秒级，无感。
- **影响**：极端场景启动假死；关窗路径同理（OnFormClosing 在 UI 线程）。
- **修复建议**：RollbackAll 全量并行（条目间无序依赖）或单线程但缩短单条超时并聚合报告；启动路径可异步化并在 UI 报告进度。
- **置信度**：高（算术与代码直读；触发依赖异常环境）。

### N8（P2）RunNetshAsync 输出流无界 await，与同步版防死锁设计不一致
- **位置**：ArpEngine.cs:387-390
- **摘录**：`outText = (await outTask...) + (await errTask...);`（进程已退出后）
- **机理**：`WaitForExitAsync` 返回不代表子/孙进程关闭了继承的 stdout/stderr 管道句柄。netsh 加载第三方 helper DLL 时可 spawn 子进程。同步版对该场景有 Kill(entireProcessTree)+只取已完成结果（ArpEngine.cs:325-341）的保护；异步版退出后 await 无超时、无 Kill，且多数回滚调用传 CancellationToken.None。
- **触发条件**：netsh helper（如第三方诊断扩展）持管道存活；概率低。
- **影响**：回滚 await 永不返回（扫描 finally 挂起、关窗/提权路径同步版无关但 BtnUndo 用 Async 版）。
- **修复建议**：await 外包 500-1000ms 超时（`Task.WhenAny` 模式，与 JoinIfDone 同哲学），未完成当空。
- **置信度**：高（代码不对称直读；触发低概率）。

### N9（P2）PickFreeHost 的 TryArp/ping 均不绑定接口——错误出口下系统性漏判占用
- **位置**：ArpEngine.cs:457-480（PickFreeHost：`TryArp(ip, null, ...)`、`ProbeHost(ip)`）；MainForm.cs:2034-2035
- **摘录**：`if (TryArp(ip, null, out _, out _)) continue;` / `var st = ProbeHost(ip); if (st == HostState.Free) return ip;`
- **机理**：委派问题⑦：`ping.Send(ip, 200)` 的源地址由路由表定；多网卡/VPN 下 ICMP 与前置的未绑定 ARP 都可能从 WLAN/VPN 出口发出，直连口上真实被占用的地址探测不到 → 返回 Free。
- **触发条件**：多网卡 + 目标网段路由被默认路由/VPN 抢走。缓解事实：加地址后的 Duplicate 终验（WaitAddressSettledAsync→Duplicate 分支 MainForm.cs:2064-2070）能在冲突时撤销跳过，兜住了主要资损。
- **影响**：临时地址选号依据失效，靠终验挽救；终验依赖 DAD 回包路径正确，若交换机丢弃 DAD 的免费 ARP/ARP 探测，冲突检测同样失明（与 N1 同根）。
- **修复建议**：PickFreeHost 的探测改用扫描同款 srcIp 绑定（调用方已知 nic 的该网段地址或先加地址再选号）；ProbeHost 至少记录「探测出口接口」供诊断。
- **置信度**：高。

### N10（P3）ProbeHost 把 TimedOut 当 Free——ICMP 被管理域禁用时误判空闲
- **位置**：ArpEngine.cs:262
- **摘录**：`return reply.Status == IPStatus.Success ? HostState.Occupied : HostState.Free;`
- **机理**：企业内网常见防火墙/交换机 ACL 丢 ICMP → TimedOut → Free。C15 修复只覆盖「异常≠空闲」，未覆盖「正常超时但被过滤」。前置 ARP（MainForm.cs:469）通常能拦住真实占用，但错误出口（N9）下两层同时失明。
- **影响**：单点影响有限（与 N9 叠加时放大）；Unknown→fallback 的警示（MainForm.cs:2038）已减轻静默面。
- **修复建议**：TimedOut 至少按「弱证据」处理——要么 Unknown（与 fallback 汇合）、要么返回值附证据级别。
- **置信度**：中（TimedOut→Free 的行为确定；真实占用被漏判需 ARP 层同时失明）。

### N11（P3）PickFreeHost 的 ARP 缓存来源 ReadArpCache 读失败无检查
- **位置**：MainForm.cs:2034；ArpEngine.cs:159-164（ReadArpCache 吞读失败）
- **机理**：`ReadArpCache` 内部调 ReadArpRows，失败时返回空 dict 且不检查 LastArpError；`cache.ContainsKey(ip)` 判定「无记录」——读失败被当成空缓存，占用判定退化到只靠 ARP 直问+ping。
- **影响**：低（后续两层兜底）；但与 C02/C35 修过的「读失败当空表」同类，口径不一致。
- **修复建议**：ReadArpCache 读失败时抛出或让调用方检查 LastArpError，失败时记日志降级说明。
- **置信度**：高（代码直读）。

### N12（P3）ReadArpRows 的 rc==122 重试后仍 122（表剧烈增长）未继续重试/告警
- **位置**：ArpEngine.cs:124-137
- **机理**：两次都 122 时按 `rc != 0` 返回空表 + LastArpError——行为安全（fail 提示），仅健壮性观察。
- **置信度**：高；影响极低，列出供完整性。

### N13（P3）Vendor OUI 库覆盖面小且写死三段前缀
- **位置**：ArpEngine.cs:40-61
- **机理**：`mac.Split(':')` 依赖自己生成的格式（X2 冒号），正确；但仅 11 个前缀，真实传感器厂商（如西门子 00:1B:1B、倍福 00:01:05）不在库中，显示「未识别」。tooltip 已如实说明（MainForm.cs:1113），无误导。
- **修复建议**（可选）：扩充工业传感器厂商前缀。
- **置信度**：高；定 P3。

### N14（P3）SendARP srcIp 无「同段校验」——防御缺失而非现实缺陷
- **位置**：ArpEngine.cs:209-216；MainForm.cs:2030
- **机理**：见第一节①。当前调用点 src 与目标恒同 /24，无现实缺陷；作为 API 契约（其他调用方复用 TryArp 时）缺保护。
- **修复建议**：TryArp 内校验 src 与 dest 同 /24，不同段时直接 return false（或 log）。
- **置信度**：高。

### N15（P3）WarnRouteOverlap 只提示 IP 落在其它网卡的同段，不覆盖 VPN/默认路由抢占
- **位置**：MainForm.cs:1960-1976
- **机理**：判定基础是 `ArpEngine.GetNics()` 的 IPv4 掩码前缀（ToSubnet 三段），不读路由表；VPN（TUN 接口被 GetNics 的 Tunnel 过滤排除，ArpEngine.cs:76）或默认路由抢出的跨段路径探测不出。
- **影响**：提示盲区——VPN 开着时无路由重叠警告；但探测源绑定（尽力）+ 结果异常人工核对兜底。
- **修复建议**：调用 `GetBestInterfaceEx` 对代表性目标（如 {s}.1）查询实际出口接口索引，与 nic.Index 不一致时告警。
- **置信度**：高（Tunnel 过滤导致盲区是代码直读事实）。

### N16（P3）C32「/24 已知限制不改」决策评估
- **位置**：ArpEngine.cs:242-246（ToSubnet）、398（mask=255.255.255.0 硬编码）；MainForm.cs:2087-2092
- **机理**：加临时地址用 /24 掩码 + 探测逐 /24 ——ARP 是链路层解析，只要地址落在网卡上即可对任意目标发 ARP，netsh 加一个 /24 地址后对其他 /25、/16 网段的探测仍可发（src 绑定仍在）；但 UI 的「扫当前网段」从本机 IP 推导时把 192.168.0.0/16 环境下非 /24 部署只覆盖首个 /24。
- **评估**：工具定位（直连传感器 + 常见家用/工业 /24）下，逐 /24 扫描的成本-收益合理；CHANGELOG 记录为已知限制是诚实决策。**建议**：在「扫当前网段」tooltip 或文档标注「按 /24 推导；非 /24 网络请用补充网段手动输入」，避免大网用户误以为全覆盖。
- **置信度**：高；结论为决策可接受。

### N17（P3）IPv6-only 链路零能力且零提示（C58 未修，记录为限制）
- **位置**：ArpEngine.cs:206（TryArp 拒 IPv6）、248-253（ProbeHost 无 v6 绑定面之外的 v6 处理）；GetIpNetTable 仅 IPv4。
- **机理**：IPv6-only 传感器网口（现代工业设备渐多）完全不在发现能力内；ARP 表不覆盖 ND，工具无 ND 监听。UI 无任何「仅支持 IPv4」提示（日志亦无）。
- **修复建议**：至少在启动日志/方法卡片写明「本工具仅发现 IPv4 设备」；根治需 GetIpNetTable2/ND 监听，超出当前范围。
- **置信度**：高；与 CHANGELOG 声明一致则定 P3。

### N18（P3）ProbeHost 的 ping 无源绑定 API 可用性——`Ping.Send(string,int)` 与 SendARP 口径差异未记录
- **位置**：ArpEngine.cs:260
- **机理**：.NET 实际有 `Ping.Send(IPAddress, int, byte[], PingOptions)` 但**无源地址参数**（源绑定需 raw socket 或 Bind 到本地端点的 TcpClient 方案）；当前签名下源不可选是框架限制而非疏忽。列此条用于澄清 N9 的修复路径：建议改用 `Socket` + `Bind(本地该网段地址)` + ICMP 自构，或干脆删除 ping 层只留 ARP+N9 修复。
- **置信度**：高（API 事实）。


## 三、网络 API 调用点异常路径结论表（v2.0.18 更新版）

| # | 调用点（文件:行号） | API | 异常/失败路径处理 | 结论 |
|---|---|---|---|---|
| 1 | ArpEngine.cs:111-137 | GetIpNetTable（探测+实读+122 重试） | rc≠0/122 双败 → LastArpError+空表；调用方（监听/BtnDump）都检查 | ✅ 干净（残留 N12 观察项） |
| 2 | ArpEngine.cs:138-151 | PtrToStructure 逐行解析 | 长度/全零 MAC 过滤；catch 外层兜底 → LastArpError | ✅ 干净 |
| 3 | ArpEngine.cs:224 SendARP | SendARP | rc≠0/len<6/全零 MAC → false；源地址解析失败 → false（不回退） | ✅ 干净（srcIp 语义残留 N6/N14） |
| 4 | ArpEngine.cs:230-232 | SendARP 外层 catch | `catch { return false; }` 吞 SendARP 罕见异常 → 与「无响应」同结果 | ✅ 可接受（ARP 层无法区分，语义同） |
| 5 | ArpEngine.cs:260-264 ProbeHost | Ping.Send(ip,200) | 异常→Unknown；TimedOut→Free（N10）；出口接口不绑定（N9） | ⚠ 残留 N9/N10 |
| 6 | ArpEngine.cs:270-291 QueryLocalAddress | GetAllNetworkInterfaces/GetIPProperties | 异常吞掉 → Missing（N2 双向误用）；同 IP 多接口取首个（④） | ⚠ 残留 N2 |
| 7 | ArpEngine.cs:294-305 WaitAddressSettledAsync | 循环调 QueryLocalAddress | 超时返回 last（Tentative/Missing 不区分 → N1）；Task.Delay 带 ct 可取消 | ⚠ 残留 N1 |
| 8 | ArpEngine.cs:307-348 RunNetsh | Process.Start(netsh) | 启动失败/超时 Kill(entireTree)/ExitCode 异常/双流 JoinIfDone 有界——多层防死锁 | ✅ 干净 |
| 9 | ArpEngine.cs:358-394 RunNetshAsync | 同上（异步版） | 取消与超时分离；**输出流 await 无界（N8）** | ⚠ 残留 N8 |
| 10 | ArpEngine.cs:396-407 AddTempIp | RunNetsh+Record | netsh 失败→返回错；Record 失败→自动撤销（撤销失败则文字求助） | ✅ 干净（撤销失败面由 JournalFailText 如实披露） |
| 11 | ArpEngine.cs:409-419 AddTempIpAsync | 同上（异步版） | 同上；ct 取消落 netsh 后由调用方 catch 撤销（MainForm.cs:2044-2049） | ✅ 干净 |
| 12 | ArpEngine.cs:428-446 RemoveTempIp/Async | RunNetshAsync+QueryLocalAddress+Forget | netsh 错 → QueryLocalAddress==Missing 即 Forget（N2：异常也 Missing → 误清账本） | ⚠ 残留 N2 |
| 13 | ArpEngine.cs:457-480 PickFreeHost | TryArp(null)+ProbeHost | ct 每候选可中断；三层判定+Unknown fallback（N9/N10/N11） | ⚠ 残留 N9/N10/N11 |
| 14 | ArpEngine.cs:486-492 PickFreeHostAsync | Task.Run 包裹 | 同步语义在线程池执行；ct 传入 | ✅ 干净 |
| 15 | ArpEngine.cs:561-589 TempIpJournal.TryLoad | File.ReadAllLines | 读失败 → false（fail-closed 不写回）；**256 截断返回 true（N3）** | ⚠ 残留 N3 |
| 16 | ArpEngine.cs:591-602 TempIpJournal.Save | WriteAllLines+File.Move(overwrite) | 失败 → false+LastError；tmp 残留文件未清理（低危） | ✅ 基本干净 |
| 17 | ArpEngine.cs:604-617 Acquire/Release | Mutex.WaitOne | AbandonedMutexException → 接管并照常释放（注释核实正确） | ✅ 干净 |
| 18 | ArpEngine.cs:620-659 Record/Forget | Acquire+TryLoad+Save | 读失败即返回 false；用途只升级不降级（merge 正确） | ✅ 干净 |
| 19 | ArpEngine.cs:682-705 RollbackAll | 同步逐条 RemoveTempIp | Acquire/TryLoad 失败 → (0,0)+LastError；**同步 5s×N（N7）** | ⚠ 残留 N7 |
| 20 | Program.cs:74 启动回滚 | RollbackAll(excludeUser:true) | 结果+LastError 均透出给 NoteStartupRollback | ✅ 干净（N7 计入） |
| 21 | MainForm.cs:1849-1870 BtnDump | ReadArpRows+FilterForNic | 读失败 → 日志+return（空表不当合法结果） | ✅ 干净 |
| 22 | MainForm.cs:1886-1942 BtnListen 差集环 | ReadArpRows 循环 | 基线 3 次重试+失败即停；循环内失败 continue 不更新基线；run 守卫 | ✅ 干净（接口消失静默 N5） |
| 23 | MainForm.cs:1960-1976 WarnRouteOverlap | GetNics（本地） | catch → 日志跳过（不阻断扫描） | ✅ 干净（盲区 N15） |
| 24 | MainForm.cs:2018-2157 扫描主循环 | 全上（netsh Async/PickFreeHost/WaitSettled/TryArp 64 线程） | 取消/异常/finally 回滚链分层正确；QueryLocalAddress 判定点（N2 反向） | ⚠ 残留 N1/N2/N6 |
| 25 | MainForm.cs:2298-2324 OnFormClosing 回滚 | RollbackAll 同步版 | 同步 AppendText 防 BeginInvoke 丢日志；LastError 透出 | ✅ 干净（N7 计入） |

（UiKit.cs 经全文确认：纯绘制/控件层，无任何网络调用，不进本表。）

## 四、「干净区域」（≥8 条）

1. **GetIpNetTable 全链**（ArpEngine.cs:104-156）：size 探测→容量余量→122 重试→先分配后释放防双重释放→逐行防御→LastArpError 贯穿；空表与读失败区分，两个消费方都正确处理。v2.0.7 时这里是空表当基线的重灾区，现已闭环。
2. **SendARP 的 rc/len/全零 MAC 三重校验 + 源地址不回退**（ArpEngine.cs:202-233）：rc=1168 实测锚定语义；selftest 有断言。
3. **netsh 同步版 RunNetsh 的死锁防御**（ArpEngine.cs:307-352）：双流并行读、超时 Kill(entireProcessTree)、只取已完成结果、ExitCode 取不到时的降级文案——这一段是本仓最扎实的进程交互代码。
4. **AddTempIp 的「Record 失败即撤销」不变量**（ArpEngine.cs:396-426）：netsh 成功但账本写不进 → 撤销地址；撤销也失败 → 明确请用户手动移除并给出 IP。地址失管的主链路已封死。
5. **账本 fail-closed + 跨进程 Mutex + AbandonedMutex 接管**（ArpEngine.cs:536-617）：读失败不写回、用途白名单、用途只升级不降级、AbandonedMutex 处理正确（注释里对锁所有权的理解准确）。篡改注入面已封（除 N3 截断面）。
6. **监听基线的 3 次重试 + 连续失败即停 + 循环内 continue 不污染基线**（MainForm.cs:1902-1929）：C02 修复彻底，读失败场景下不会产出批量误报。
7. **run 序号守卫贯穿扫描/监听/MarkChip/SetCurrent**（MainForm.cs:878, 2000-2003, 1644, 1621）：停止后立即重开的迟到投递全部被丢弃，UiAudit 有断言。
8. **扫描 finally 的回滚链**（MainForm.cs:2165-2181）：回滚不吃取消令牌、失败项直记 rollbackFailed 不靠账本反查（对 C23 连锁的正确理解）、失败项进 _addedIps 保留补救入口。
9. **提权顺序（先 UAC 后回滚）+ --elevated-restart 等待前驱 + excludeUser 贯穿三处回滚**（MainForm.cs:1675-1719, Program.cs:70-74）：承诺击穿的两个入口（提权保留 vs 关窗删除）已对齐。
10. **单实例守卫**（Program.cs:138-155）：抢锁失败 → 拉起已有窗口 + 文案直说「会互相删地址」的理由；AbandonedMutex 接管正确。

## 五、证据缺口与声明

- 本审为只读源码复审，未复跑构建、selftest、sf_verify；「构建 0/0、sf_verify 全过（含 rc=1168 实测）」以主审实测记录为事实前提采信。
- N5 的 IfIndex 复用误报分支、N6 的实际假阳性率依赖拓扑实测，本审无网络环境可验证，均标注为机理推理并给出验证建议（GetBestInterfaceEx 对照）。
- v2.0.7 的 65 条中非本角色（UI 布局、GDI、日志等）未复核，仅验收委派列出的 9 条。
- 报告分节写盘（骨架+摘要→逐点核验→明细→表格→本节），全部内容均已落盘本文件。

## 六、修复优先级建议（汇总）

1. **N1+N2 合并修**（P1+P2 根因同在 QueryLocalAddress/WaitAddressSettledAsync 语义层）：QueryLocalAddress 三态化是 N1/N2/④ 的共同根治点，一次改动收敛三个发现。
2. N3：TryLoad 超上限改 fail-closed（一行级改动）。
3. N8/N7：RunNetshAsync 输出流超时 + RollbackAll 并行化。
4. N9/N10：PickFreeHost 探测源绑定对齐扫描路径。
5. N4/N16/N17：文案与口径披露（静态条目、/24 限制、IPv6 不支持）。
6. N5/N6/N14/N15：防御性增强与文案修正，可缓。

— 完 —
