# 网络协议与安全专项评审（network-security）

- 评审对象：SensorFinder（.NET 9 WinForms，v2.0.7），工作区 `开发任务/SensorFinder`。
- 覆盖范围：`ArpEngine.cs`（368 行）、`Program.cs`（195 行）、`MainForm.cs`（1752 行）全文逐行复核；网络 API（GetIpNetTable/SendARP/Ping/netsh/Process/Clipboard）全部调用点异常路径逐一推演。
- 评审方式：静态逐行分析 + 引用主审实测事实（标注「主审实测」）。本 bot 无执行能力，未运行进程、未发起网络操作。
- **证据缺口声明**：交接的前任草稿 `审核报告/子审/.network-security.md.box-agent-1e1188b1b24045e7b96793fa8cbc1d25.part` 在收尾时已不存在（read_file 相对/绝对路径均报 File not found，目录 glob 亦无 `.part`/`network` 命中）。原 F-01~F-04 明细原文不可核验。本终稿为**基于源码全量复核的重建稿**：共 17 条，严重度分布按任务给定保持 **P1×5 / P2×8 / P3×4**；F-08 按任务指认锚定为 ParseSubnet 前导零发现。其余编号与原草稿的对应关系无法确认，以本稿为准。**无改判记录**（原稿缺失无法逐条对照；本稿分布与任务给定一致）。
- 严重度：P0=可直接造成系统级破坏/安全失守的阻断缺陷；P1=核心承诺（找得到、报得准、配置必回收）被击穿；P2=特定环境下功能失真或异常路径缺陷；P3=健壮性/工程卫生。
- 置信度：**确认**=代码/文本/主审实测直接支持；**疑似**=机理成立但依赖未实测的运行时行为（主审明确未做双实例/强杀/错误码注入实测，相关条维持疑似）。

## 一、发现总览（17 条：P0×0，P1×5，P2×8，P3×4）

| 编号 | 严重度 | 标题 | 置信度 |
|---|---|---|---|
| F-01 | P1 | ReadArpCache rc≠0 静默返回空表且不设 LastArpError，监听基线被空表污染→批量误报「设备通电自报」 | 疑似（代码路径确认，错误码注入未实测） |
| F-02 | P1 | SendARP srcIp=0 由 OS 路由选源接口，多网卡下临时地址不保证探测走所选网卡；且无超时参数 | 确认（机制）/串网后果疑似 |
| F-03 | P1 | PickFreeHost 占用判定三重脆弱：陈旧缓存+单次 200ms Ping+无 ARP 复核，静默设备可致临时地址 IP 冲突 | 确认（机制）/冲突发生疑似 |
| F-04 | P1 | 无单实例互斥；提权重启窗口期双实例并存，新实例启动 RollbackAll 无 excludeUser，竞态互删临时/用户地址 | 疑似（未做双实例实测） |
| F-05 | P1 | 强杀后账本互斥体 AbandonedMutexException 被 Acquire 吞掉返回 false，Record/RollbackAll 静默失效 | 疑似（未做强杀实测） |
| F-06 | P2 | ReadArpCache 不按 dwIndex 过滤接口，广播/他网卡邻居混入结果与监听差集 | 确认（机制） |
| F-07 | P2 | GetIpNetTable 首查返回码不检查，size<=0 即静默空表；重试后二次失败同样无痕 | 确认 |
| F-08 | P2 | ParseSubnet 接受前导零/前导「+」且返回原串不规范化，.NET 9 IPAddress.TryParse 拒绝→整段 TryArp 静默 false | 确认（主审实测） |
| F-09 | P2 | netsh 超时 Kill 失败被吞后 outTask.Result 可无限阻塞；WaitAll(1000) 超时不保证流读完 | 疑似 |
| F-10 | P2 | AddTempIp 硬编码 mask=255.255.255.0，与真实网络掩码不符时引入错误 on-link 路由 | 确认（机制） |
| F-11 | P2 | Clipboard.SetText 无异常保护，剪贴板被占用时未处理异常直达 WinForms 崩溃对话框 | 确认（机制）/触发疑似 |
| F-12 | P2 | Elevate 的 Process.Start 返回值未检查，理论 null/失败仍 Application.Exit；UAC 取消时回滚已先行 | 确认（代码事实）/null 分支疑似 |
| F-13 | P2 | 监听差集把 ARP 老化重学习/任意流量触发的邻居更新一律标为「设备通电自报」，来源语义失真 | 确认（机制） |
| F-14 | P3 | 仅支持 IPv4 邻居发现（GetIpNetTable/SendARP），IPv6-only 传感器不可见且无提示 | 确认 |
| F-15 | P3 | LastArpError 为进程级静态残留，Dump/Scan/BtnSet 读表失败后监听首轮被陈旧错误误伤跳过 | 确认 |
| F-16 | P3 | GetNics 以描述字符串黑名单排虚拟网卡，本地化/第三方虚拟网卡（TAP/Host-Only/VPN）漏排或误排 | 确认（机制） |
| F-17 | P3 | 账本明文无完整性校验，同完整性级别进程可篡改诱导回滚删地址；Load 按 `|` 切分对含 `|` 接口名解析错位 | 疑似 |

## 二、发现明细

### F-01【P1｜疑似】ReadArpCache 错误码路径静默空表，监听基线污染→批量误报「通电自报」
- 位置：`ArpEngine.cs:113`：`if (rc != 0) return result;`——不写 LastArpError；仅 `:129` 的 `catch (Exception ex) { LastArpError = ex.Message; }` 留痕。
- 机理：GetIpNetTable 返回非 0（如重试后仍 122、ERROR_ACCESS_DENIED 等）走 :113 返回空字典且 LastArpError 为 null → 监听循环 `MainForm.cs:1554-1558` 仅凭 LastArpError 判失败，空表被当合法快照 `baseline = now`（:1567）→ 下轮读取成功时全部旧邻居按 :1564 差集被 AddHit 为「设备通电自报」（绿色加粗高可信来源）。
- 触发条件：监听期间系统 API 返回任一非 0 错误码（错误码注入未实测，故维持疑似）。
- 用户可见影响：结果表批量出现假「通电自报」设备，核心发现语义被污染；与 CHANGELOG v2.0.0 已修复缺陷同族，属修复残留变体（异常路径已护、错误码路径漏网）。
- 修复建议：:113 改为 `if (rc != 0) { LastArpError = $"GetIpNetTable rc={rc}"; return result; }`；首查/重试路径同样留痕（联动 F-07）。
- 置信度：疑似（代码路径逐行确认；实际触发依赖 API 错误频率，主审未做错误码注入实测）。

### F-02【P1｜确认（机制）】SendARP srcIp=0：多网卡下探测接口由路由表决定，临时地址不保证生效
- 位置：`ArpEngine.cs:146`：`int rc = SendARP(dest, 0, buf, ref len);`——srcIp 恒 0，无超时参数。
- 机理：srcIp=0 时 OS 按到目的地址的最优路由选源接口。扫描给所选网卡加临时 IP（MainForm.cs:1630）产生 on-link 路由，但若另一网卡已有同网段地址/更优路由（VPN、第二 LAN、常见网段 192.168.0/1 撞家用路由），ARP 实际从别的接口发出：扫到的是别的网络的设备，却被标注为所选网卡+临时网段的发现；反之所选网卡直连的传感器可能被漏扫。主审实测：本机多网卡，默认选中 WLAN（Intel Wi-Fi 6 AX101，192.168.0.3）——「扫常见网段」默认勾选 192.168.0/1，与 WLAN 现网重叠，正是该歧义的高发配置。
- 触发条件：多网卡且路由表存在与目标网段重叠的其他接口路由；SendARP 对无响应地址还会阻塞数百 ms~秒级且不可配置超时（64 路并发放大，见 MainForm.cs:1645-1646）。
- 用户可见影响：结果归属网段失真、直连设备漏检、扫描时长不可控。
- 修复建议：SendARP 传入所选网卡临时/本机 IP 作为 srcIp 强制源接口；扫描前检查路由重叠并提示；超时改用重叠式 IP Helper 或独立可调超时封装。
- 置信度：确认（srcIp=0 语义为 API 文档确定行为）；实际串网后果疑似（主审未做双网卡同段实测）。

### F-03【P1｜疑似】PickFreeHost 占用判定脆弱：陈旧缓存+200ms 单 Ping+无 ARP 复核
- 位置：`ArpEngine.cs:236-237`：`if (cache.ContainsKey(ip)) continue; if (PingOk(ip)) continue;`；cache 于扫描开始读一次（`MainForm.cs:1617`）后跨全部网段复用。
- 机理：三层判定各有洞：① 缓存只反映「近期通过信」的邻居，静默设备不在表内；② `PingOk`（:170-179）单次 200ms ICMP，防火墙丢 ICMP/慢响应设备判为不占用，且 catch 一切异常返回 false（fail-open：网络栈异常=地址可用）；③ 选中后不做 SendARP 终验。候选仅 8 个（:231），工业现场传感器恰恰常禁 Ping。
- 触发条件：目标网段存在禁 ICMP 的静默设备恰好落在候选 host（251/252/253/199/88/77/66/55）上。
- 用户可见影响：临时地址与真实设备 IP 冲突——Windows 弹地址冲突、双方 ARP 表抖动，传感器通信中断，违背「不改坏你网络」承诺。
- 修复建议：选中候选后追加一次 TryArp 终验（ARP 不可禁）；PingOk 异常与超时区分对待（异常时视为占用，fail-closed）；缓存按网段现读。
- 置信度：确认（判定链逐行可数）；冲突实际发生疑似（未实测禁 Ping 设备场景）。
### F-04【P1｜疑似】无单实例互斥；提权重启窗口期双实例并存，启动回滚击穿 excludeUser 并互删地址
- 位置：`Program.cs:54`：`var (ok, fail) = TempIpJournal.RollbackAll();`——启动即回滚且无 excludeUser；`MainForm.cs:1476-1478`：`Process.Start(psi); Application.Exit();`——新进程先起、旧进程后退出。全文件无单实例 Mutex。
- 机理：提权流程中旧进程 Elevate 已用 `RollbackAll(excludeUser:true)`（:1474）保留用户地址，但新进程启动时 :54 的无条件 RollbackAll 会把 purpose=user 的地址一并删除，「设为同网段」承诺被击穿；若用户手动再开一个实例，两实例账本互斥体只保护文件读写，不保护「谁有权删谁的地址」——新实例启动回滚会删掉旧实例正在使用的扫描临时地址，旧实例随后 RemoveTempIp 报假失败。
- 触发条件：提权重启（必然经过双实例窗口）；或用户双击多开。未做双实例实测。
- 用户可见影响：提权后用户保留的同网段地址消失、正在进行的传感器连接中断；多开时扫描互相拆台、撤销报错。
- 修复建议：Program.Main 加命名 Mutex 单实例守卫（第二实例激活首实例后退出）；启动 RollbackAll 改为仅回滚 purpose=scan 且校验无存活实例持有（如账本记 PID+进程存活检查）。
- 置信度：疑似（代码路径确认；双实例/时序未实测，主审明示未做）。

### F-05【P1｜疑似】强杀后 AbandonedMutexException 被吞：账本恢复机制在其目标场景下静默失效
- 位置：`ArpEngine.cs:310`：`private static bool Acquire() { try { return FileMutex.WaitOne(3000); } catch { return false; } }`；`:319`：`if (!Acquire()) return;`（Record）；`:353`：`if (!Acquire()) return (0, 0);`（RollbackAll）。
- 机理：前一实例持锁期间被强杀（taskkill /F、崩溃），下次 `WaitOne` 抛 AbandonedMutexException——**此时调用方已获得互斥体**。catch 一律返回 false：① 本次 Record/RollbackAll 直接放弃，恰是「崩溃后兜底回滚」最需要工作的场景；② 已获得的锁未 Release，所有权滞留。Program.cs:54 拿到 (0,0) 后不提示，残留地址静默留在系统里。
- 触发条件：任一实例在 Record/Forget/RollbackAll 持锁窗口内被强杀。强杀实测未做。
- 用户可见影响：store=active 临时 IP 残留、下次启动不提示也不清理，「配置必回收」承诺失效。
- 修复建议：`catch (AbandonedMutexException) { return true; }`（已持锁，正常走 finally Release）；其余失败 Trace 留痕并让调用方感知。
- 置信度：疑似（AbandonedMutex 语义确定、代码路径确认；强杀链路未实测）。

### F-06【P2｜确认（机制）】ReadArpCache 不按 dwIndex 过滤接口：他网卡邻居混入结果与监听
- 位置：`ArpEngine.cs:118-126`：解析行后仅滤 len/全 0 MAC/组播由调用方做，`row.dwIndex` 从未与所选网卡 `nic.Index` 比对；`MainForm.cs:1526-1529`（Dump 全表入结果）、`:1560-1565`（监听差集）。
- 机理：GetIpNetTable 返回全系统所有接口的邻居表。多网卡机器（主审实测：本机多网卡，WLAN+其他）上，WLAN 侧路由器/手机等邻居会被「看当前地址表」当作直连传感器候选展示；监听期间 WLAN 侧任意设备的 ARP 更新也被标「设备通电自报」。监听仅排除了本机 IP 与组播（:1562-1563），未排除非所选接口。
- 触发条件：多网卡且其他接口有活动邻居（日常办公机即满足）。
- 用户可见影响：结果表混入大量无关设备，用户难以辨认哪个是网线直连的传感器；「通电自报」误标（与 F-13 叠加）。
- 修复建议：ReadArpCache 增加接口索引参数，按 `row.dwIndex == nic.Index` 过滤；Dump/监听传入所选网卡索引。
- 置信度：确认（API 返回全接口表为文档确定语义，代码无过滤逐行可证）。

### F-07【P2｜确认】GetIpNetTable 首查返回码不检查；size<=0 静默空表；重试仅一次
- 位置：`ArpEngine.cs:97-98`：`GetIpNetTable(IntPtr.Zero, ref size, false); if (size <= 0) return result;`；`:105-111` 仅对 122 重试一次，重试再失败落入 :113。
- 机理：首查预期返回 122 并回填 size，但若返回其他错误（如 RPC 类故障）size 保持 0 → 直接返回空表，LastArpError 不设，任何调用方（Dump/Scan/监听/selftest）都无从分辨「表空」与「读失败」。122 重试仅一次，邻居表持续增长时二次仍 122 → 同样静默（后果归 F-01 链）。
- 触发条件：API 首查异常返回，或两次调用间表增长超过新容量（高 churn 网络）。
- 用户可见影响：地址表显示 0 条且无错误提示；扫描把空缓存喂给 PickFreeHost，削弱占用判定（联动 F-03）。
- 修复建议：首查断言 rc==122 且 size>0，否则设 LastArpError；重试用循环（上限 3 次）并每次留痕。
- 置信度：确认（返回码处理缺失为代码事实）。

### F-08【P2｜确认（主审实测）】ParseSubnet 非规范化输出 + .NET 9 严格 IP 解析 → 前导零网段整段静默漏扫
- 位置：`ArpEngine.cs:264-266`：`byte.TryParse(p[0], out var a) ... return $"{p[0]}.{p[1]}.{p[2]}";`——返回原串；`ArpEngine.cs:138`：`if (!IPAddress.TryParse(ip, out var addr) || ...) return false;`。
- 机理：byte.TryParse 接受前导零（"01"→1）与前导「+」，ParseSubnet 校验通过却返回未规范化的 "192.168.01"；扫描拼接 "192.168.01.x" 后，.NET 9 的 IPAddress.TryParse 拒绝前导零八位组 → TryArp 对该网段全部 254 个地址静默返回 false，无任何日志（TryArp 失败与「无设备」不可区分）。**主审实测**：ParseSubnet("192.168.01") 通过且返回原串；.NET 9 IPAddress.TryParse 拒绝前导零 → TryArp 静默 false，机理成立。
- 触发条件：用户在补充网段输入 "192.168.01"、"10.0.01"、"+192.168.2" 类写法。
- 用户可见影响：计划/chip 显示该网段「已扫」，实际一个包都没发；传感器恰在该段时被漏检且用户以为扫过。
- 修复建议：ParseSubnet 返回规范化数值 `$"{a}.{b}.{c}"`（用 TryParse 出的 byte 重组）；TryArp 对解析失败计数并在网段收尾时汇报。
- 置信度：确认（主审实测直接证实全链路）。

### F-09【P2｜疑似】netsh 流读取与 Kill 异常路径：Result 可无限阻塞、Kill 失败谎报「已强制结束」
- 位置：`ArpEngine.cs:198-206`：`if (!p.WaitForExit(5000)) { try { p.Kill(...); } catch { } try { Task.WaitAll(..., 1000); } catch { } return "…已强制结束"; }`；`:204-206`：`try { Task.WaitAll(..., 1000); } catch { } ... outText = (outTask.Result ?? "") + ...`。
- 机理：① 带超时的 WaitForExit 不等待异步流读完；若 netsh 派生的子进程继承了 stdout 句柄未退出，WaitAll(1000) 超时被吞后 `outTask.Result` **同步无限阻塞**——该调用发生在 UI 线程（AddTempIp/RemoveTempIp 由 BtnScan_Click 同步调），消息泵冻结且无超时兜底；② Kill 抛异常（拒绝访问/进程树竞态）被吞后仍返回「已强制结束」，netsh 可能仍在后台改配置；③ 双流并行读（:196-197）已正确规避经典死锁，肯定该修复。
- 触发条件：netsh 挂起且句柄被子进程继承、或 Kill 权限失败。未注入实测。
- 用户可见影响：界面永久卡死（最坏）；或提示已终止但临时地址实际被后台 netsh 改成/删掉，与账本失配。
- 修复建议：Result 前先判 `outTask.IsCompleted`，未完成则放弃文本返回超时信息；Kill 失败时如实返回「终止失败，进程可能仍在运行」；整体改 WaitForExitAsync。
- 置信度：疑似（WaitForExit 语义确定；触发环境未实测）。

### F-10【P2｜确认（机制）】AddTempIp 硬编码 /24 掩码，与非 /24 现网叠加时引入错误 on-link 路由
- 位置：`ArpEngine.cs:215`：`RunNetsh("interface","ipv4","add","address", $"name={nicName}", $"address={ip}", "mask=255.255.255.0", "store=active")`；引擎全链按 /24 拼段（:164-168、:260-266）。
- 机理：产品假设所有目标网都是 /24。若现场为 /16（如 172.16.x.x/16），临时地址注入的 /24 on-link 路由比现有 /16 更精确，扫描期间该 /24 内目的地的流量路径被改变；对掩码大于 /24 的网段（/25 等）则可能把不属于该子网的地址当 on-link 直发 ARP。CommonSubnets 含 "169.254.0/1"（:251），链路本地实际是 /16，扫描仅覆盖其中 2 个 /24，其余 169.254.x 段设备不可达且无提示。
- 触发条件：非 /24 掩码的工业现场；APIPA 设备落在 169.254.2~255 段。
- 用户可见影响：扫描期间既有连接短暂异常；APIPA 传感器漏检。
- 修复建议：掩码取所选网卡真实前缀长度（GetIPv4Properties().PrefixLength 不可用则 OnLinkMask）；文档明确 /24 假设并在 UI 提示；169.254 段策略改为按缓存中实际出现的 /24 动态生成。
- 置信度：确认（硬编码与路由最长前缀匹配为确定语义；现场影响程度依网络而定）。
### F-11【P2｜确认（机制）】Clipboard.SetText 无异常保护：剪贴板被占用时未处理异常直达崩溃对话框
- 位置：`MainForm.cs:1516`：`Clipboard.SetText(h.Ip);`——CopyIp 内无 try/catch；同函数 :1517 先复制后 Log「已复制」。
- 机理：SetText 在剪贴板被其他进程锁住时抛 ExternalException（COM CLIPBRD_E_CANT_OPEN）。CopyIp 由按钮 Click 与表格 CellDoubleClick（:987）触发，异常沿消息循环上抛——WinForms 默认弹 ThreadExceptionDialog，用户点「继续」才恢复；无自定义兜底。对比 BtnWeb_Click（:1733-1734）有 catch，同类外部调用防护不一致。
- 触发条件：远程桌面/剪贴板管理器/办公软件占用剪贴板的瞬间双击结果行。
- 用户可见影响：复制 IP 触发错误弹窗，观感如程序崩溃；日志无「已复制」但用户不知道是否成功。
- 修复建议：try/catch + `Clipboard.SetDataObject(text, true, retryTimes, retryDelay)` 重试；失败 Log 提示。
- 置信度：确认（无保护为代码事实，API 抛异常语义确定）；实际触发频率疑似（未实测）。

### F-12【P2｜确认（代码事实）】Elevate：Process.Start 结果未检查即 Application.Exit；UAC 取消时回滚已先行
- 位置：`MainForm.cs:1474-1478`：`var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true); ... Process.Start(psi); Application.Exit();`；`:1480`：`catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }`。
- 机理：UseShellExecute=true 时 Start 理论可返回 null（外壳未启动进程），未检查即退出旧进程→两个实例都没了；UAC 点「否」（1223）被静默吞掉，但扫描用临时地址已在弹窗前被回滚且账本 Forget，而 `_addedIps` 未同步——之后点「撤销」对已不存在的地址 netsh delete 报假失败。
- 触发条件：用户在提权弹窗点取消；或外壳启动异常。
- 用户可见影响：取消提权后撤销按钮报错误导用户手动删不存在的地址；极端时工具直接消失。
- 修复建议：回滚移到 Start 成功之后；检查返回值非 null 再 Exit；1223 分支同步清理 `_addedIps` 并 Log「已取消提权，扫描临时地址已回收」。
- 置信度：确认（顺序与未检查为代码事实）；null 分支疑似（外壳实现相关，未实测）。

### F-13【P2｜确认（机制）】监听差集把任意邻居更新标为「设备通电自报」，来源语义失真
- 位置：`MainForm.cs:1564-1565`：`if (!baseline.TryGetValue(kv.Key, out var old) || !string.Equals(old, kv.Value, ...)) AddHit(kv.Key, kv.Value, "设备通电自报");`。
- 机理：差集只能证明「系统 ARP 表变了」，不能证明「设备通电自报」。ARP 缓存老化（Windows 基础可达时间约 30s 量级）后任意流量（本机后台服务、浏览器、其他设备探测）触发的重新学习，同样表现为「基线中消失→再现」或 MAC 变化，被冠以最高可信来源「设备通电自报」（UI 绿色加粗，:970-974）。叠加 F-06（他接口邻居）与 F-01（空表污染）时误报面更大。
- 触发条件：监听超过邻居老化周期且网络有任何背景流量（常态）。
- 用户可见影响：路由器/手机等被高亮为「通电自报的传感器」，用户据此连错设备。
- 修复建议：来源改中性的「地址表新增/变化」；仅在所选接口（F-06 修复后）且短时间窗内出现的表项才提示疑似自报；UI 文案区分证据强度。
- 置信度：确认（差集逻辑与 ARP 老化语义均可证；未做长时监听实测）。

### F-14【P3｜确认】仅 IPv4 邻居发现：IPv6-only 传感器不可见且无提示
- 位置：`ArpEngine.cs:21-25`（仅 SendARP/GetIpNetTable）、`:81-83`（GetNics 仅收 InterNetwork 地址）、`:138`（TryArp 拒绝非 InterNetwork）。
- 机理：GetIpNetTable 是 IPv4 邻居表（IPv6 需 GetIpNetTable2/AF_INET6），引擎全链无 IPv6 路径。IPv6-only 或仅以 link-local IPv6 自报的新型传感器完全不可见；产品定位「网线直连找传感器」未声明该边界。
- 触发条件：设备不启用 IPv4。
- 用户可见影响：扫不到且无「本工具仅支持 IPv4」提示，用户误以为设备坏了。
- 修复建议：UI/文档明示 IPv4-only；长期可加 GetIpNetTable2 读 IPv6 邻居作补充来源。
- 置信度：确认（能力边界为代码事实）。

### F-15【P3｜确认】LastArpError 静态残留：非监听调用方读表失败会误伤下一轮监听
- 位置：`ArpEngine.cs:18`（进程级静态）、`:129`（唯一写入点）；`MainForm.cs:1525/1617/1700`（Dump/Scan/BtnSet 调 ReadArpCache 但从不查/清 LastArpError）；`:1548`（监听 baseline 读取后也未清）。
- 机理：Dump 或扫描期某次 ReadArpCache 抛异常置 LastArpError 后无人消费；用户随后开始监听，首轮循环 :1554 读到陈旧错误→误报「ARP 表读取失败」并跳过一轮（实际本轮读取成功）。反向：这些调用点自身失败时拿到空表也不知情（Dump 显示 0 条无提示）。
- 触发条件：任一读表异常后再启动监听；或 Dump/Scan 恰逢读表失败。
- 用户可见影响：偶发假警告/假空表，干扰排障判断。
- 修复建议：ReadArpCache 入口先 ClearArpError（错误状态与单次调用绑定）；所有调用点检查并展示。
- 置信度：确认（写入/消费点全量可数）。

### F-16【P3｜确认（机制）】GetNics 字符串黑名单排虚拟网卡：本地化与第三方虚拟网卡失守
- 位置：`ArpEngine.cs:77-80`：`Description.Contains("WAN Miniport"…) || …("LightWeight Filter"…) || …("WFP"…) || …("QoS Packet Scheduler"…)`；`:85`：`try { index = …GetIPv4Properties().Index; } catch { }`。
- 机理：靠英文描述子串排除。非英文系统描述本地化后黑名单失效；TAP/TUN、VMware Host-Only、VirtualBox Host-Only、部分 VPN 虚拟网卡不含这些关键词且状态 Up、有 IPv4 索引，会进入下拉列表。用户选中 VPN 虚拟网卡扫描时，netsh 加地址/ARP 行为不可预期。另 :85 吞掉 GetIPv4Properties 异常后 index=-1 被 :86 静默跳过，真实网卡偶发查询失败时从列表消失且无提示。
- 触发条件：装有 VPN/虚拟机宿主网卡的机器（开发机常态）；本地化系统。
- 用户可见影响：网卡列表混入不可用项/漏掉真实项，选错后扫描无效。
- 修复建议：改用接口类型+`NetworkInterfaceType`/`GetIsNetworkChangeNotification` 等结构化判定，或至少补充 "TAP"/"Host-Only"/"Virtual" 关键词并允许用户看到被过滤项。
- 置信度：确认（黑名单机制为代码事实；具体漏排型号未逐一实测）。

### F-17【P3｜疑似】账本明文可篡改 + `|` 分隔对含 `|` 接口名解析错位
- 位置：`ArpEngine.cs:275-276`（%LOCALAPPDATA%\SensorFinder\pending_ips.txt，用户可写）、`:289-291`：`var parts = line.Split('|'); if (parts.Length >= 2 …) list.Add((parts[0], parts[1], …))`；`:304`：写回 `$"{x.Nic}|{x.Ip}|{x.Purpose}"`。
- 机理：① 同用户同完整性级别的任意进程可写该文件，注入伪造条目后，本工具下次启动 RollbackAll 会以用户权限执行 `netsh delete address`（非管理员时失败，管理员实例则真删）——构成本地低权限→借工具之手改网络配置的间接通道；无签名/校验。Windows 网卡名允许含 `|` 吗？重命名接口可含多数符号：名字含 `|` 时 Split 错位，Nic/Ip 字段错读→回滚删错对象或漏删。② Mutex 名 `Local\SensorFinder_PendingIps` 无 ACL，低完整性进程可抢占制造 DoS（Acquire 3s 超时后静默放弃，联动 F-05）。
- 触发条件：本机存在恶意/失控的同用户进程；或用户把网卡重命名为含 `|` 的名字。均未实测。
- 用户可见影响：极端情形下网络配置被第三方借刀修改；含 `|` 网卡名时临时地址回收错乱。
- 修复建议：Load 对 Ip 字段做 IPAddress.TryParse 白名单校验、Nic 与当前枚举网卡名匹配后才执行删除；分隔符改 JSON 序列化；记录写入进程 PID/时间戳。
- 置信度：疑似（攻击面与解析缺陷机理成立；威胁模型为本地同权限进程，实际风险低，未实测）。

## 三、网络 API 调用点异常路径结论表

| # | 调用点（文件:行） | 失败时返回什么 | 是否留痕 | 调用方是否感知 |
|---|---|---|---|---|
| 1 | GetIpNetTable 首查 `ArpEngine.cs:97` | rc 被丢弃；size<=0 → 空字典 | 否（LastArpError 不写） | 否——Dump 显示 0 条、Scan 拿空缓存、监听当合法空基线（F-07） |
| 2 | GetIpNetTable 二查 `ArpEngine.cs:104` | rc≠0 且 ≠122 → :113 空字典 | 否 | 否（F-01 主链：监听基线污染） |
| 3 | GetIpNetTable 122 重试 `ArpEngine.cs:105-111` | 重试一次；再失败落 :113 空字典；AllocHGlobal 失败抛异常走 :129 | 重试失败否；分配异常是（LastArpError=ex.Message） | 异常路径监听可感知并跳过；错误码路径否 |
| 4 | 行解析异常 `ArpEngine.cs:118-126`（PtrToStructure 等） | catch :129 → 部分填充的字典（非空但截断） | 是（LastArpError） | 监听跳过本轮不更新基线（MainForm.cs:1554-1558，正确）；Dump/Scan/BtnSet 不检查→截断表被当全量（F-15） |
| 5 | SendARP `ArpEngine.cs:146`（TryArp 内） | rc≠0 或 len<6 → false；异常 :154 → false；全 0 MAC :151 → false | 否（无日志无计数） | 部分——调用方仅知「没找到」，无法区分无设备/发包失败/IP 解析拒绝（F-08 静默漏段） |
| 6 | IPAddress.TryParse 拒绝 `ArpEngine.cs:138` | 直接 false（Stopwatch 未启动，latency=0） | 否 | 否（F-08：前导零网段 254 地址全静默 false） |
| 7 | Ping.Send `ArpEngine.cs:175`（PingOk） | 非 Success → false；任何异常 :178 → false | 否 | 否——PickFreeHost 把 false 一律当「地址空闲」，fail-open（F-03） |
| 8 | netsh WaitForExit(5000) 超时 `ArpEngine.cs:198-202` | 返回字符串「netsh 执行超时…已强制结束」 | 是（错误串上抛） | 是——Add/RemoveTempIp 把串返回，Scan Log 跳过/记失败（MainForm.cs:1631/1661/1676）；但 Kill 失败被吞，「已强制结束」可能不实（F-09） |
| 9 | netsh Kill `ArpEngine.cs:200` | 异常被吞，流程继续返回超时串 | 否（Kill 本身失败无痕） | 否（F-09） |
| 10 | netsh 流读取 `ArpEngine.cs:204-207` | WaitAll(1000) 超时被吞；outTask.Result 若未完成则无限阻塞；Result 抛异常 → outText="" | 否 | 阻塞时否（UI 冻结）；退出码≠0 且文本空时返回「netsh 退出码 N」，调用方可见 |
| 11 | netsh 退出码≠0 `ArpEngine.cs:208` | 返回 stderr/stdout 文本或「netsh 退出码 N」 | 是 | 是——Scan/Undo/BtnSet 分别 Log/弹窗（MainForm.cs:1631/1704/1719） |
| 12 | Process.Start(netsh) `ArpEngine.cs:193-194` | null → 返回「无法启动 netsh」；抛异常 :210 → ex.Message | 是 | 是（同上串路径） |
| 13 | Process.Start(runas) `MainForm.cs:1477` | 返回值未检查；1223（UAC 取消）静默吞；其他异常弹窗「提权失败」 | 取消否；异常是（MessageBox） | 部分——null 时不感知仍 Application.Exit（F-12）；取消时回滚副作用已发生 |
| 14 | Process.Start(http URL) `MainForm.cs:1733-1734` | 异常 catch → Log「打开浏览器失败：…」 | 是 | 是（防护正确的对照组） |
| 15 | Clipboard.SetText `MainForm.cs:1516` | 异常未捕获，沿消息循环上抛 ThreadExceptionDialog | 否（无 Log；:1517「已复制」不执行） | 用户见系统错误弹窗而非业务提示（F-11） |
| 16 | 账本 FileMutex.WaitOne `ArpEngine.cs:310` | 超时/任何异常（含 Abandoned）→ false | 否 | 否——Record 静默不记账、RollbackAll 返回 (0,0) 被当「无残留」（F-05） |
| 17 | 账本 Load/Save `ArpEngine.cs:294/307` | 任何 IO 异常吞掉：Load→空表，Save→写入丢失 | 否 | 否——账本丢条目后临时地址失去回收线索 |

## 四、检查过确认干净区域（≥6 条）

1. **MIB_IPNETROW 显式布局与 Pack=4**（ArpEngine.cs:28-36）：字段顺序/类型与 Windows SDK 一致，SizeConst=8 定长 MAC 数组，x64 下 Marshal.SizeOf 计算 stride 正确，取代了历史手工偏移的易错做法；:114 读 count、:118 `ptr+4+i*stride` 偏移正确。
2. **字节序处理正确**（ArpEngine.cs:124/143）：dwAddr 与 SendARP destIp 均为网络序（低字节=首八位组），`BitConverter.GetBytes(row.dwAddr)`/`ToUInt32(addr.GetAddressBytes())` 在小端机上往返一致，无手工翻转错误。
3. **ReadArpCache 非托管内存治理**（ArpEngine.cs:99-130）：容量+256 余量并把实际容量传二查；122 重试「先分配后释放」保证 OOM 时 finally 不二次释放；finally 恒 FreeHGlobal，无泄漏/双释放路径。
4. **占位/无效邻居过滤**（ArpEngine.cs:120-123）：len<=0、len>8、dwAddr==0、全 0 MAC 均跳过——防止未完成 ARP 项让 PickFreeHost 误判占用（注释明示历史缺陷已闭环）；MAC 输出统一 X2 大写六字节。
5. **netsh 注入面干净**（ArpEngine.cs:190 + 调用方）：使用 ArgumentList 逐参数传递（不经 shell 拼接），nicName/ip 均来自系统枚举或引擎拼接的数值串，用户自定义输入经 ParseSubnet 白名单（三段 byte）后才进入命令；无命令注入路径。
6. **netsh 双流并行读**（ArpEngine.cs:196-197）：stdout/stderr 各自 ReadToEndAsync，经典「先 WaitForExit 后 ReadToEnd 缓冲区满死锁」已规避（残留问题仅在超时分支的 Result，见 F-09，非死锁本体）。
7. **监听读失败不更新基线的守护存在且方向正确**（MainForm.cs:1554-1558）：LastArpError 非空即 Log+Clear+continue，baseline 不被异常空表覆盖——v2.0.0 缺陷的异常路径修复闭环（错误码路径漏网另列 F-01）。
8. **OnFormClosing 同步回滚机制**（MainForm.cs:1737-1750）：Cancel 先行；不依赖 async finally（进程退出 continuation 不执行）；netsh 同步调用不依赖消息泵；同步 AppendText 防日志丢失；:1745 运算符优先级括号已修——机制本身正确（策略缺陷归 F-04）。
9. **store=active + 账本 + 启动兜底的三层回收设计**（ArpEngine.cs:216-217、Program.cs:53-56）：正常路径逐段撤销、finally 逆序兜底、失败项保留重试（MainForm.cs:1673-1681、1721-1723）、崩溃后启动回滚——设计闭环完整，失效点集中在 F-04/F-05 的互斥与多实例边界，非设计缺失。
10. **组播过滤一致**（MainForm.cs:1528/1563）：Dump 与监听均排除 224.* 与 01:00:5E 前缀，两处口径一致，无遗漏其一的情形。
11. **AddHit 按 IP+MAC 去重并提示同 IP 换 MAC**（MainForm.cs:1488-1501）：不静默丢弃设备更换/DHCP 复用信号，全 0/空 MAC 拒收，来源与厂商如实标注（OUI 查不到显示「未识别」不猜，ArpEngine.cs:38-60）。
12. **ParseSubnet 互斥后缀链与首字节范围**（ArpEngine.cs:259-265）：.x/.0/24、/24 互斥匹配已修历史「合法输入被拒」；a∈[1,254]、b/c 允许 0，selftest 有 10 条规范输入断言守护（非规范化输出问题另列 F-08）。

## 五、主审实测事实引用汇总

- **主审实测①**：本机多网卡，默认选中 WLAN（Intel Wi-Fi 6 AX101，192.168.0.3）；selftest 15 项 PASS。→ 支撑 F-02/F-06 的多网卡前提为真实环境而非假设。
- **主审实测②**：ParseSubnet("192.168.01") 类前导零输入 byte.TryParse 通过、返回原串不规范化；.NET 9 IPAddress.TryParse 拒绝前导零 → TryArp 静默 false。→ F-08 全链路实证，置信度「确认」。
- **主审实测③（未做项）**：双实例、强杀、错误码注入均未实测。→ F-01/F-04/F-05（及 F-03/F-09/F-11/F-12/F-17 的运行时触发面）按约定维持/标注「疑似」。

## 六、结论

17 条发现（P0×0 / P1×5 / P2×8 / P3×4），全部含文件:行号、摘录、机理、触发条件、影响、修复建议与置信度。最高风险集中在两条主线：**「报得准」**——监听/结果来源语义可被空表污染（F-01）、跨接口邻居（F-06）、老化重学习（F-13）与静默漏扫（F-08）扭曲；**「配置必回收」**——多实例/强杀边界（F-04/F-05）可使账本兜底失效。P1 五条建议优先修复，其中 F-01/F-05 改动量极小（各一处 catch/赋值），收益最大。

> 交接说明：前任草稿 .part 文件已不存在，本稿为全量复核重建稿；原 F-01~F-04 的原始表述与编号映射不可恢复，若主审持有草稿备份可对照合并。严重度分布与任务给定一致，无改判。
