using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SensorFinder;

internal sealed record NicInfo(string Name, string Description, int Index, string[] Ipv4, string Mask = "", bool HasIpv6 = false)
{
    public override string ToString() => $"{Name}  [{string.Join(", ", Ipv4.DefaultIfEmpty("无IP"))}]";

    /// <summary>掩码不是 /24：工具只按 /24 建模，扫到的范围与真实网段不一致（审核 V25）。</summary>
    public bool IsNot24 => Mask.Length > 0 && Mask != "255.255.255.0";
}
internal sealed record ArpHit(string Ip, string Mac, string Source, long LatencyMs, DateTime Seen);

internal static class ArpEngine
{
    /// <summary>最近一次被内部吞掉的 ARP 层错误，供 UI 区分"确实没设备"和"读取失败"。</summary>
    public static string? LastArpError { get; private set; }
    public static void ClearArpError() => LastArpError = null;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref int phyAddrLen);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    // MIB_IPNETROW 的显式布局，取代手工字节偏移（偏移在 x64 下易错）
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MibIpNetRow
    {
        public uint dwIndex;
        public uint dwPhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] bPhysAddr;
        public uint dwAddr;
        public uint dwType;
    }

    // MAC 前缀 -> 厂商。只放高置信度条目；查不到就显示“未识别”，不猜。
    private static readonly Dictionary<string, string> Oui = new(StringComparer.OrdinalIgnoreCase)
    {
        ["00:1B:21"] = "Intel",
        ["00:15:5D"] = "Microsoft / Hyper-V",
        ["00:0C:29"] = "VMware",
        ["00:50:56"] = "VMware",
        ["00:05:69"] = "VMware",
        ["B8:27:EB"] = "Raspberry Pi",
        ["DC:A6:32"] = "Raspberry Pi",
        ["00:1A:2B"] = "Oracle VirtualBox",
        ["08:00:27"] = "Oracle VirtualBox",
        ["00:1C:42"] = "Parallels",
        ["52:54:00"] = "QEMU/KVM 虚拟网卡",
    };

    public static string Vendor(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return "";
        var parts = mac.Split(':');
        if (parts.Length < 3) return "";
        var prefix = string.Join(":", parts.Take(3));
        return Oui.TryGetValue(prefix, out var v) ? v : "未识别（可按 MAC 前三位自行查 OUI）";
    }

    public static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static List<NicInfo> GetNics()
    {
        var list = new List<NicInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            // 排除 Windows 虚拟过滤网卡（WFP/QoS/LightWeight Filter），只留真实网卡
            if (nic.Description.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("WFP", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("QoS Packet Scheduler", StringComparison.OrdinalIgnoreCase)) continue;
            var unicast = nic.GetIPProperties().UnicastAddresses;
            var ips = unicast
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).ToArray();
            string mask = unicast
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.IPv4Mask?.ToString() ?? "")
                .FirstOrDefault(m => m.Length > 0) ?? "";
            bool hasV6 = unicast.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
            int index = -1;
            try { index = nic.GetIPProperties().GetIPv4Properties().Index; } catch { }
            if (index <= 0) continue; // 无有效 IPv4 接口索引的多为虚拟过滤器
            list.Add(new NicInfo(nic.Name, nic.Description, index, ips, mask, hasV6));
        }
        return list;
    }

    /// <summary>
    /// ARP 邻居表的一行。保留接口索引与类型是必要的：监听只关心「所选网卡这个接口」上的邻居，
    /// 丢了 dwIndex 就会把 Wi-Fi 背景流量、虚拟网卡的邻居当成所选网卡的设备自报（误报面）。
    /// </summary>
    internal readonly record struct ArpRow(string Ip, string Mac, int IfIndex, uint Type)
    {
        /// <summary>MIB_IPNET_TYPE_DYNAMIC = 3。静态/无效条目不是「设备刚通电」的证据。</summary>
        public bool IsDynamic => Type == 3;
    }

    // 读系统邻居表（arp -a 的底层数据），不需要管理员、不需要额外驱动。
    public static List<ArpRow> ReadArpRows()
    {
        // 每次读表先清空上次的错误：LastArpError 是静态的，若不清，
        // 「看当前地址表」失败一次留下的值会污染下一轮监听对基线的判断（审核 C35）。
        LastArpError = null;
        var rows = new List<ArpRow>();
        int size = 0;
        int probeRc = GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0)
        {
            // 必须留痕：调用方（监听循环）靠 LastArpError 判断「空表是真空还是读失败」，
            // 否则读失败的空表会被当成合法基线，下一轮把全部旧邻居误报成「设备通电自报」。
            LastArpError = $"GetIpNetTable 探测失败 rc={probeRc}（size={size}）";
            return rows;
        }
        int capacity = size + 256;   // 预留增长余量，并把实际容量传给第二次调用
        var ptr = Marshal.AllocHGlobal(capacity);
        try
        {
            int need = capacity;
            int rc = GetIpNetTable(ptr, ref need, false);
            if (rc == 122) // ERROR_INSUFFICIENT_BUFFER：两次调用之间表增长，按新尺寸重试
            {
                // 先分配后释放：若新分配失败，ptr 仍指向有效内存，finally 不会二次释放
                var fresh = Marshal.AllocHGlobal(need);
                Marshal.FreeHGlobal(ptr);
                ptr = fresh;
                rc = GetIpNetTable(ptr, ref need, false);
            }
            if (rc != 0)
            {
                LastArpError = $"GetIpNetTable 失败 rc={rc}（已重试一次）";
                return rows;
            }
            int count = Marshal.ReadInt32(ptr, 0);
            int stride = Marshal.SizeOf<MibIpNetRow>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(ptr + 4 + i * stride);
                int len = (int)row.dwPhysAddrLen;
                if (len <= 0 || len > 8 || row.dwAddr == 0) continue;
                var macBytes = row.bPhysAddr.Take(len).ToArray();
                // 过滤 "未完成/占位" 项：全 0 MAC 会让 PickFreeHost 误判地址被占用
                if (macBytes.All(b => b == 0)) continue;
                var ip = new IPAddress(BitConverter.GetBytes(row.dwAddr)).ToString();
                var mac = string.Join(":", macBytes.Take(6).Select(x => x.ToString("X2")));
                rows.Add(new ArpRow(ip, mac, (int)row.dwIndex, row.dwType));
            }
        }
        catch (Exception ex) { LastArpError = ex.Message; }
        finally { Marshal.FreeHGlobal(ptr); }
        return rows;
    }

    /// <summary>ip → mac 视图。保留给「占用判定 / 读地址表」等不需要接口维度的场景。</summary>
    public static Dictionary<string, string> ReadArpCache()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in ReadArpRows()) d[r.Ip] = r.Mac;
        return d;
    }

    /// <summary>所选接口现在是否还存在且可用（监听用它发现「网卡被拔出/禁用」，审核 V07）。</summary>
    public static bool NicIndexExists(int ifIndex) => GetNics().Any(n => n.Index == ifIndex);

    /// <summary>
    /// 所选接口上的静态/非动态条目数（arp -s 手工绑定等）。它们按口径被过滤掉，
    /// 但必须告诉用户，否则会以为「设备不在」（审核 V06）。
    /// </summary>
    public static int CountStaticOnNic(IEnumerable<ArpRow> rows, int ifIndex) =>
        rows.Count(r => r.IfIndex == ifIndex && !r.IsDynamic);

    /// <summary>224.0.0.0/4 多播地址（首段 224–239）：不是设备单播地址，不该进结果表。</summary>
    public static bool IsMulticastIp(string ip)
    {
        int dot = ip.IndexOf('.');
        return dot > 0 && int.TryParse(ip.AsSpan(0, dot), out var a) && a >= 224 && a <= 239;
    }

    /// <summary>
    /// 按所选网卡接口过滤 ARP 行。监听与「读当前地址表」共用这一个口径，规则可直接单测。
    /// 排除四类：别的接口（Wi-Fi 背景流量/虚拟网卡）、非动态条目（静态/无效）、本机所有接口的 IP、
    /// 子网广播与多播。任一类漏掉都会变成「设备自报」的误报面。
    /// </summary>
    public static List<ArpRow> FilterForNic(IEnumerable<ArpRow> rows, int ifIndex, ISet<string> localIps)
    {
        var list = new List<ArpRow>();
        foreach (var r in rows)
        {
            if (r.IfIndex != ifIndex || !r.IsDynamic) continue;
            if (localIps.Contains(r.Ip)) continue;
            if (string.Equals(r.Mac, "FF:FF:FF:FF:FF:FF", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsMulticastIp(r.Ip)) continue;
            list.Add(r);
        }
        return list;
    }

    public static bool TryArp(string ip, out string mac, out long latencyMs) =>
        TryArp(ip, null, out mac, out latencyMs);

    /// <summary>
    /// ARP 探测。<paramref name="srcIp"/> 指定源地址以强制走所选网卡的接口。
    /// 传 null/空 时用 0（由路由表决定出口）——多网卡且有 VPN/第二网卡时，
    /// 路由表可能把探测从**别的接口**发出去，于是「扫到别的网络的设备却标成本网卡发现，
    /// 直连的传感器反而漏扫」。实测：src 指定本机真实地址时 rc=0、指定不存在的地址时 rc=1168，
    /// 因此源地址无效会明确失败，而不是悄悄换接口。
    /// </summary>
    public static bool TryArp(string ip, string? srcIp, out string mac, out long latencyMs)
    {
        mac = "";
        latencyMs = 0;
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        uint src = 0;
        if (!string.IsNullOrEmpty(srcIp))
        {
            // 指定了源地址就必须用它：解析不了直接判失败，绝不回退到 0（回退等于放弃接口绑定）
            if (!IPAddress.TryParse(srcIp, out var saddr) ||
                saddr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            src = BitConverter.ToUInt32(saddr.GetAddressBytes(), 0);
        }

        var sw = Stopwatch.StartNew();
        try
        {
            uint dest = BitConverter.ToUInt32(addr.GetAddressBytes(), 0);
            var buf = new byte[8];
            int len = buf.Length;
            int rc = SendARP(dest, src, buf, ref len);
            sw.Stop();
            latencyMs = sw.ElapsedMilliseconds;
            if (rc != 0 || len < 6) return false;
            mac = string.Join(":", buf.Take(6).Select(x => x.ToString("X2")));
            if (mac.All(c => c == '0' || c == ':')) return false;
            return true;
        }
        catch { sw.Stop(); return false; }
    }

    public static string[] LocalIps(NicInfo nic) => nic.Ipv4;

    public static string[] SubnetsOf(NicInfo nic)
    {
        return nic.Ipv4.Select(ip => ToSubnet(ip)).Where(s => s != null).Distinct().ToArray()!;
    }

    public static string? ToSubnet(string ip)
    {
        var p = ip.Split('.');
        return p.Length == 4 ? $"{p[0]}.{p[1]}.{p[2]}" : null;
    }

    public enum HostState { Free, Occupied, Unknown }

    /// <summary>
    /// 探测某地址是否被占用。
    /// 关键：**探测失败不等于空闲**。原实现把异常当成「没人用」，而工业传感器普遍禁 ICMP，
    /// 于是"ping 不通"被判为空闲，临时地址正好撞上它 → 双方 ARP 抖动、传感器掉线。
    /// </summary>
    public static HostState ProbeHost(string ip)
    {
        try
        {
            using var ping = new Ping();
            var reply = ping.Send(ip, 200);
            return reply == null ? HostState.Unknown : ClassifyPing(reply.Status);
        }
        catch { return HostState.Unknown; }
    }

    /// <summary>
    /// ping 结果分级（审核 V22）。**超时不再当成空闲**：System.Net 的 Ping 无法绑定源接口，
    /// 多网卡/VPN 下探测可能根本没走所选网卡，"没应答"分不清是「地址空闲」还是「问错了网卡」。
    /// fail-open 会让临时地址撞上真实设备（传感器普遍禁 ICMP，正好是这种情形）。
    /// 只有网关明确回「不可达」才算空闲——那是有人答了话。
    /// </summary>
    internal static HostState ClassifyPing(IPStatus status) => status switch
    {
        IPStatus.Success => HostState.Occupied,
        IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable => HostState.Free,
        _ => HostState.Unknown,
    };

    /// <summary>
    /// QueryFailed = **查询本身失败**（枚举网卡抛异常），与 Missing（确实不存在）必须分开：
    /// 混为一谈会让「删失败 + 查询失败」被当成「地址已经没了」而误清账本（审核 V04）。
    /// </summary>
    public enum AddressState { Missing, Tentative, Duplicate, Ready, QueryFailed }

    /// <summary>查询某地址在本机网卡上的状态。Duplicate = 与网络上其他设备冲突（Windows 会标记为重复地址）。</summary>
    /// <summary>
    /// DAD 状态 → 地址状态（审核 C12）：只把 Preferred / Deprecated 当 Ready；
    /// Invalid 与未知枚举**不能**按 Ready 处理（原实现 `_ => Ready` 会把无效地址当作可用探测源）。
    /// </summary>
    internal static AddressState MapDadState(DuplicateAddressDetectionState s) => s switch
    {
        DuplicateAddressDetectionState.Duplicate => AddressState.Duplicate,
        DuplicateAddressDetectionState.Preferred => AddressState.Ready,
        DuplicateAddressDetectionState.Deprecated => AddressState.Ready,
        _ => AddressState.Tentative,
    };

    public static AddressState QueryLocalAddress(string ip)
    {
        try
        {
            bool found = false, anyReady = false, anyNotReady = false;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    if (!string.Equals(ua.Address.ToString(), ip, StringComparison.OrdinalIgnoreCase)) continue;
                    found = true;
                    var st = MapDadState(ua.DuplicateAddressDetectionState);
                    // 同 IP 出现在多块网卡时不能只看第一条：任一 Duplicate 都可能顶掉别的设备，优先返回
                    if (st == AddressState.Duplicate) return AddressState.Duplicate;
                    if (st == AddressState.Ready) anyReady = true; else anyNotReady = true;
                }
            }
            if (!found) return AddressState.Missing;
            return anyReady && !anyNotReady ? AddressState.Ready : AddressState.Tentative;
        }
        catch { return AddressState.QueryFailed; }   // 查不到 ≠ 不存在：交给调用方按保守方向处理
    }

    /// <summary>等地址从 Tentative 走到 Ready/Duplicate。用于临时地址加完后的「终验」。</summary>
    /// <summary>
    /// 等地址从 Tentative 走到 Ready/Duplicate。用于临时地址加完后的「终验」。
    /// <paramref name="timeoutMs"/> 是「地址根本没出现」类状态（Missing/QueryFailed）的预算；
    /// <paramref name="tentativeTimeoutMs"/> 是 Tentative 的预算——DAD 在慢环境会拖过 1.5s
    /// （交换机端口未开 PortFast、802.1X 认证中、丢包），按「未生效」处理会把整个网段 254 个地址跳掉（审核 V03）。
    /// </summary>
    public static async Task<AddressState> WaitAddressSettledAsync(
        string ip, int timeoutMs = 1500, int tentativeTimeoutMs = 4000, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var last = QueryLocalAddress(ip);
            if (!ShouldKeepWaiting(last, sw.ElapsedMilliseconds, timeoutMs, tentativeTimeoutMs)) return last;
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 纯判定：还要不要继续等（审核 V03）。抽成纯函数是为了能写断言——
    /// 慢环境（STP/802.1X）无法在本机复现，但判定逻辑本身必须可验证。
    /// </summary>
    internal static bool ShouldKeepWaiting(AddressState last, long elapsedMs, int missingBudgetMs, int tentativeBudgetMs) =>
        last switch
        {
            AddressState.Ready or AddressState.Duplicate => false,
            AddressState.Tentative => elapsedMs < tentativeBudgetMs,
            _ => elapsedMs < missingBudgetMs,
        };

    /// <summary>终验失败时给用户看的原因。Tentative 与 Missing 的处置和排查方向完全不同。</summary>
    public static string ExplainNotReady(AddressState state, string ip, int waitedMs) => state switch
    {
        AddressState.Tentative =>
            $"临时地址 {ip} 一直在做地址冲突检测（DAD），等了 {waitedMs / 1000.0:0.#} 秒仍未就绪。" +
            "常见原因：交换机端口未开 PortFast（STP 收敛约 30 秒）、802.1X 认证中、或网段丢包严重。已撤销并跳过该网段。",
        AddressState.QueryFailed =>
            $"临时地址 {ip} 的状态查询失败（读取网卡列表出错），无法确认是否生效。已撤销并跳过该网段，请检查网卡驱动或系统状态。",
        _ =>
            $"临时地址 {ip} 没有出现在网卡上（netsh 报成功但地址不存在）。已撤销并跳过该网段。",
    };

    public static string? RunNetsh(params string[] args)
    {
        var psi = new ProcessStartInfo("netsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return "无法启动 netsh";
            // 双流并行读，避免 stdout/stderr 任一缓冲区填满导致的经典死锁
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(5000))
            {
                // 关键：Kill 只杀 netsh 本身，若它有子进程继承着输出管道，ReadToEnd 永远结束不了。
                // 原实现在 WaitAll 超时后仍然 .Result —— 那是无限阻塞，UI 线程直接被钉死（审核 C31）。
                // 这里只取「已完成」的结果，未完成的当没有输出，绝不等待。
                bool killed = false;
                try { p.Kill(entireProcessTree: true); killed = p.WaitForExit(1000); } catch { }
                var partial = JoinIfDone(outTask, errTask);
                var tail = partial.Trim().Length == 0 ? "" : "：" + partial.Trim();
                return killed
                    ? "netsh 执行超时（5 秒），已强制结束" + tail
                    : "netsh 执行超时（5 秒），且未能确认已结束（可能仍在后台运行）" + tail;
            }

            // 已退出：给管道 1 秒收尾（有界），读不完就用已完成的部分
            try { Task.WaitAll(new Task[] { outTask, errTask }, 1000); } catch { }
            string outText = JoinIfDone(outTask, errTask);
            int code;
            try { code = p.ExitCode; }
            catch (InvalidOperationException) { return outText.Trim() == "" ? "netsh 已结束但取不到退出码" : outText.Trim(); }
            return code == 0 ? null : (outText.Trim() == "" ? $"netsh 退出码 {code}" : outText.Trim());
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>
    /// 给不再等待的读取任务挂观察器：读一次 Exception 就算「已观察」，
    /// 避免它们以异常完成时触发 UnobservedTaskException → 误弹「出错了」（审核 V02）。
    /// </summary>
    internal static void ObserveStreams(Task<string> a, Task<string> b)
    {
        foreach (var t in new[] { a, b })
        {
            if (t.IsCompleted)
            {
                // 已完成但失败的任务同样需要"观察"：读一次 Exception 即可。
                // 漏掉这一支会让超时/取消时**已经 fault 的**读取任务仍然触发 UnobservedTaskException
                // （双向断言抓出来的：正向对照能探测到、挂了观察器却还在上报）。
                if (t.IsFaulted) _ = t.Exception;
                continue;
            }
            _ = t.ContinueWith(x => { _ = x.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>只拼接已经完成的流，未完成的一律当空——避免任何形式的无限等待。</summary>
    private static string JoinIfDone(Task<string> a, Task<string> b) =>
        (a.IsCompletedSuccessfully ? a.Result : "") + (b.IsCompletedSuccessfully ? b.Result : "");

    /// <summary>
    /// 有界收集输出：等读取任务最多 timeoutMs，超时则对未完成任务挂观察器（防止迟到异常触发
    /// UnobservedTaskException 误弹窗）并只返回已完成部分（审核 C15）。抽成 internal 供断言「永不完成也不会卡住」。
    /// </summary>
    internal static string CollectBounded(Task<string> outTask, Task<string> errTask, int timeoutMs)
    {
        try { Task.WaitAll(new Task[] { outTask, errTask }, timeoutMs); } catch { }
        if (!outTask.IsCompletedSuccessfully || !errTask.IsCompletedSuccessfully) ObserveStreams(outTask, errTask);
        return JoinIfDone(outTask, errTask);
    }

    /// <summary>
    /// 异步版 netsh。扫描期间必须用它：同步版在 UI 线程上 WaitForExit 会把消息泵堵死，
    /// 表现为「点了停止没反应，要等当前网段跑完」。
    /// </summary>
    public static async Task<string?> RunNetshAsync(string[] args, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo("netsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return "无法启动 netsh";
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            // 超时与用户取消分开处理：用户取消要向上抛，超时按失败返回
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(5000);
            try
            {
                await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Kill 失败要如实说；读取任务必须收口（审核 V02）：
                // 原来这里直接 return，outTask/errTask 成了孤儿——若孙进程还占着管道就永远挂着；
                // 若之后以异常完成，会被 UnobservedTaskException 捕到，误弹「出错了」并写 crash.log。
                bool killed;
                try { p.Kill(entireProcessTree: true); killed = p.WaitForExit(1000); } catch { killed = false; }
                if (ct.IsCancellationRequested) throw;      // 用户主动停止：交给调用方走取消分支
                // 有界收口 300ms：给管道一点时间读出 tail，未完成的一律当空（与同步版 JoinIfDone 同语义）
                var tail = CollectBounded(outTask, errTask, 300).Trim();
                var suffix = tail.Length == 0 ? "" : "：" + tail;
                return killed
                    ? "netsh 执行超时（5 秒），已强制结束" + suffix
                    : "netsh 执行超时（5 秒），且未能确认已结束（可能仍在后台运行）" + suffix;
            }
            // 进程退出 ≠ 管道读到 EOF：若子进程/外部进程继承了 stdout/stderr 写端，
            // 直接 await outTask/errTask 可能永不返回（审核 C15）。退出后给读取任务有界等待，超时只取已完成部分。
            string outText = CollectBounded(outTask, errTask, 1000);
            return p.ExitCode == 0 ? null : (outText.Trim() == "" ? $"netsh 退出码 {p.ExitCode}" : outText.Trim());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return ex.Message; }
    }

    public static string? AddTempIp(string nicName, string ip)
    {
        var err = RunNetsh("interface", "ipv4", "add", "address", $"name={nicName}", $"address={ip}", "mask=255.255.255.0", "store=active");
        if (err != null) return err;
        // store=active 不随进程退出消失：成功即登记账本，供崩溃/关窗后兜底回滚。
        // 登记失败必须按失败处理并撤销（审核 C23）：原实现只 `if (err == null) Record(...)`，
        // 账本写不进去时地址已经生效、却没有任何回滚依据 → 强杀后永久残留，谁也不知道它存在。
        if (TempIpJournal.Record(nicName, ip)) return null;
        var why = TempIpJournal.LastError;          // 先抓住原因：撤销时 Forget 会把它覆盖掉
        var undo = RemoveTempIp(nicName, ip);
        return JournalFailText(why, ip, undo);
    }

    public static async Task<string?> AddTempIpAsync(string nicName, string ip, CancellationToken ct = default)
    {
        var err = await RunNetshAsync(
            new[] { "interface", "ipv4", "add", "address", $"name={nicName}", $"address={ip}", "mask=255.255.255.0", "store=active" },
            ct).ConfigureAwait(false);
        if (err != null) return err;
        if (TempIpJournal.Record(nicName, ip)) return null;
        var why = TempIpJournal.LastError;          // 先抓住原因：撤销时 Forget 会把它覆盖掉
        var undo = await RemoveTempIpAsync(nicName, ip, CancellationToken.None).ConfigureAwait(false);
        return JournalFailText(why, ip, undo);
    }

    /// <summary>账本登记失败时的可读说明：不变量是「地址只要还在，账本里就必须有它」，做不到就把地址撤掉。</summary>
    private static string JournalFailText(string? why, string ip, string? undoError) =>
        "写入回滚账本失败（" + why + "）" +
        (undoError == null
            ? "，已自动撤销刚加入的临时地址 " + ip
            : "，自动撤销也失败（" + undoError + "），请手动移除 " + ip);

    /// <summary>
    /// 撤销成功（或地址本来就不在）后必须销账；销账失败不能当全成功（审核 C03）：
    /// 地址已删、账本还留着旧行 → 下次启动/关窗会再删同一个 IP，若它已被 DHCP/用户重新分配就误删别人。
    /// 此时返回非空警告，调用方按「未完成」保留条目——重试时走幂等分支（Missing）再 Forget 即可自愈。
    /// </summary>
    internal static string? ForgetAfterRemoved(string nicName, string ip, bool deleteOk, string? deleteErr)
    {
        if (!deleteOk) return deleteErr;
        if (TempIpJournal.Forget(nicName, ip)) return null;
        return $"地址 {ip} 已从网卡移除，但回滚账本没能更新：{TempIpJournal.LastError}（记录保留，下次会自动重试）";
    }

    public static async Task<string?> RemoveTempIpAsync(string nicName, string ip, CancellationToken ct = default)
    {
        var err = await RunNetshAsync(
            new[] { "interface", "ipv4", "delete", "address", $"name={nicName}", $"address={ip}", "store=active" },
            ct).ConfigureAwait(false);
        // 幂等化：地址其实已经不在本机（用户手动删了 / 账本里有残留行），netsh 报「找不到元素」不算失败。
        bool gone = err == null || QueryLocalAddress(ip) == AddressState.Missing;
        return ForgetAfterRemoved(nicName, ip, gone, err);
    }

    public static string? RemoveTempIp(string nicName, string ip)
    {
        var err = RunNetsh("interface", "ipv4", "delete", "address", $"name={nicName}", $"address={ip}", "store=active");
        bool gone = err == null || QueryLocalAddress(ip) == AddressState.Missing;
        return ForgetAfterRemoved(nicName, ip, gone, err);
    }

    // 挑一个当前没被占用、也不是本机已有的临时地址。全部候选被占用时返回 null，由调用方跳过该网段。
    public static string? PickFreeHost(string subnet, NicInfo nic, IReadOnlyDictionary<string, string> cache, CancellationToken ct = default)
        => PickFreeHost(subnet, nic, cache, null, out _, ct);

    /// <summary>
    /// 挑一个空闲地址。判定顺序：本机已用 → ARP 缓存有记录 → ARP 直接问 → ping。
    /// ARP 比 ping 可靠（ARP 是链路层，设备禁不掉），所以放在 ping 之前。
    /// 探测结果分「占用 / 空闲 / 无法判定」：无法判定时不当成空闲，留作兜底并在 <paramref name="uncertain"/> 里告知调用方。
    /// </summary>
    /// <param name="srcIp">
    /// 探测用的源地址，**必须与目标同网段**（实测绑到别的网段会直接 rc=1168 失败）。
    /// 挑选临时地址时通常还没有该网段的地址——那正是要加临时地址的原因——所以多数情况只能传 null，
    /// 此时出口由路由表决定（审核 V22）。有源地址时务必传进来：它能强制探测走所选网卡。
    /// </param>
    public static string? PickFreeHost(string subnet, NicInfo nic, IReadOnlyDictionary<string, string> cache,
        string? srcIp, out bool uncertain, CancellationToken ct = default)
    {
        uncertain = false;
        int[] prefer = { 251, 252, 253, 199, 88, 77, 66, 55 };
        string? fallback = null;
        foreach (int h in prefer)
        {
            ct.ThrowIfCancellationRequested();   // 每个候选之间可中断：最坏 8 次探测，不让用户干等
            var ip = $"{subnet}.{h}";
            if (nic.Ipv4.Contains(ip)) continue;      // 本机自己的地址
            if (cache.ContainsKey(ip)) continue;      // 最近通信过 → 视为占用
            if (TryArp(ip, srcIp, out _, out _)) continue;  // ARP 能解析 = 有人在用（与 ICMP 策略无关）

            var st = ProbeHost(ip);
            if (st == HostState.Occupied) continue;
            if (st == HostState.Free) return ip;

            // 无法判定（探测异常）：先记下，全部候选都不确定时才用它，避免整个网段扫不了
            fallback ??= ip;
        }
        if (fallback != null) { uncertain = true; return fallback; }
        return null;
    }

    /// <summary>
    /// 异步版选临时地址：探测是本机发出的同步调用（ping 每个最多 200ms），必须挪出 UI 线程。
    /// 内部仍保持「按优先顺序串行探测」的语义，只是换了执行线程，行为与同步版一致。
    /// </summary>
    public static Task<(string? Ip, bool Uncertain)> PickFreeHostAsync(string subnet, NicInfo nic,
        IReadOnlyDictionary<string, string> cache, CancellationToken ct = default)
        => PickFreeHostAsync(subnet, nic, cache, null, ct);

    public static Task<(string? Ip, bool Uncertain)> PickFreeHostAsync(string subnet, NicInfo nic,
        IReadOnlyDictionary<string, string> cache, string? srcIp, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var ip = PickFreeHost(subnet, nic, cache, srcIp, out var uncertain, ct);
            return (ip, uncertain);
        }, ct);

    public static string[] CommonSubnets => new[]
    {
        "192.168.0", "192.168.1", "192.168.2", "192.168.3", "192.168.4",
        "192.168.10", "192.168.100", "192.168.88",
        "10.0.0", "10.1.1", "10.10.10",
        "172.16.0", "172.16.1",
        // 扫描引擎统一按 /24（三段 a.b.c）拼接；两段 "169.254" 会被 .NET 解析成 169.254.0.x，
        // 导致 169.254.1.x 等段静默漏检、IP 显示失真。这里展开为合法三段网段。
        "169.254.0", "169.254.1",
    };

    public static string? ParseSubnet(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        // 互斥链：原实现用两个独立 if，".0/24" 先被切掉 4 字符后残留尾点，"/24" 分支不再匹配 → 合法输入被拒
        if (t.EndsWith(".x", StringComparison.OrdinalIgnoreCase)) t = t[..^2];
        else if (t.EndsWith(".0/24", StringComparison.OrdinalIgnoreCase)) t = t[..^5];
        else if (t.EndsWith("/24", StringComparison.OrdinalIgnoreCase)) t = t[..^3];
        var p = t.Split('.');
        if (p.Length != 3) return null;
        // 三段分别为 a.b.c：a 不能为 0；b、c 允许 0（192.168.0、10.0.0 都是合法 /24 网段）。
        // NumberStyles.None 拒绝符号与空格（"+"、" "），但接受前导零（"01" → 1）。
        var parts = new byte[3];
        for (int i = 0; i < 3; i++)
            if (!byte.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i])) return null;
        if (parts[0] < 1 || parts[0] > 254) return null;
        // 必须返回规范化值：直接拼原串会让 "192.168.01" 生成 chip 键 "192.168.01"，
        // 而扫描时 IPAddress.TryParse 会把地址规范化成 "192.168.1.x" → 网段键 "192.168.1"，
        // 两者失配 → 该网段绿块永不点亮（已实测复现）。
        return $"{parts[0]}.{parts[1]}.{parts[2]}";
    }
}

/// <summary>
/// 临时 IP 持久化账本：每行 "接口名|IP|用途"。进程崩溃/关窗后据此回滚，避免配置残留。
/// 三条硬约束（审核 C23 / C59）：
/// 1. **读失败 ≠ 空账本**。读不出来时一律不写回——否则一次 Save 就把待回收记录整体抹掉，
///    地址从此无人知晓（这就是「地址失管」的成因，而不是理论风险）。
/// 2. **写失败必须让调用方知道**（返回值 + <see cref="LastError"/>），不能静默吞掉。
/// 3. **只接受合法 IPv4 + 非空接口名**。账本可被同权限进程改写，非法行绝不能进 netsh 参数。
/// </summary>
internal static class TempIpJournal
{
    private const string PurposeScan = "scan";
    private const string PurposeUser = "user";   // 用户主动"设为同网段"，提权时不应撤销
    private const int MaxEntries = 256;          // 防被灌入超大文件，关窗回滚时卡住消息泵

    private static readonly string DefaultPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SensorFinder", "pending_ips.txt");

    /// <summary>仅供自检：把账本重定向到临时文件，避免测试动到真实待回收记录。</summary>
    internal static string? PathOverride { get; set; }
    private static string Path => PathOverride ?? DefaultPath;
    /// <summary>审计断言用：当前生效账本路径、真实默认路径（审核 C05 隔离验证）。</summary>
    internal static string? PathForAudit => PathOverride;
    internal static string DefaultPathForAudit => DefaultPath;

    private static readonly object Sync = new();
    // 跨进程互斥：防止多实例同时读写账本互相覆盖/误删对方地址
    private static readonly Mutex FileMutex = new(false, @"Local\SensorFinder_PendingIps");

    /// <summary>最近一次读写失败的原因。成功时为 null——调用方据此判断「静默失败」绝不会发生。</summary>
    public static string? LastError { get; private set; }
    private static void Fail(string msg) => LastError = msg;

    /// <summary>
    /// 读账本。返回 false = 文件确实存在但读不出来（被占用/权限/磁盘错），
    /// 此时调用方**不得写回**：用空表覆盖等于主动丢弃全部待回收记录。
    /// </summary>
    private static bool TryLoad(out List<(string Nic, string Ip, string Purpose)> list, out bool truncated)
    {
        truncated = false;
        list = new List<(string, string, string)>();
        try
        {
            if (!File.Exists(Path)) return true;      // 没有账本 ≠ 读失败
            foreach (var raw in File.ReadAllLines(Path))
            {
                // 容错：BOM、CR、手改留下的行尾空格
                var line = raw.Trim().TrimStart('\uFEFF').Trim();
                if (line.Length == 0) continue;
                var parts = line.Split('|');
                if (parts.Length < 2) continue;
                var nic = parts[0].Trim();
                var ip = parts[1].Trim();
                if (nic.Length == 0) continue;
                if (!IPAddress.TryParse(ip, out var addr) ||
                    addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                ip = addr.ToString();
                // 用途只认白名单：乱码/被改写的字段一律按 scan 处理（scan 更保守，会删）
                var purpose = parts.Length >= 3 && parts[2].Trim() == PurposeUser ? PurposeUser : PurposeScan;
                if (list.Any(x => x.Nic == nic && x.Ip == ip)) continue;
                // 先判上限再收：恰 256 条是满额合法，出现第 257 条才是截断（审核 C08）。
                // 原实现加完第 256 条就 break 并置 truncated，导致满 256 时 Forget 也永久拒绝。
                if (list.Count >= MaxEntries) { truncated = true; break; }
                list.Add((nic, ip, purpose));
            }
            return true;
        }
        catch (Exception ex) { Fail("读取回滚账本失败：" + ex.Message); return false; }
    }

    private static bool Save(List<(string Nic, string Ip, string Purpose)> list)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var tmp = Path + ".tmp";
            File.WriteAllLines(tmp, list.Select(x => $"{x.Nic}|{x.Ip}|{x.Purpose}"));
            File.Move(tmp, Path, true);
            return true;
        }
        catch (Exception ex) { Fail("写入回滚账本失败：" + ex.Message); return false; }
    }

    private static bool Acquire()
    {
        try { if (FileMutex.WaitOne(3000)) return true; Fail("回滚账本被其它实例占用超过 3 秒"); return false; }
        catch (AbandonedMutexException)
        {
            // 上一个持有者被强杀（任务管理器结束进程 / 提权重启）时会抛这个异常，且**所有权已经转给我们**。
            // 必须照常使用并在 finally 里 Release：如果像普通异常那样 return false，
            // 这把锁就被本线程永久占住——其它线程每次都等 3 秒后失败，
            // 叠加 v2.0.14 的 fail-closed 会变成「加地址 → 写不进账本 → 撤销地址」，扫描直接瘸掉。
            return true;
        }
        catch (Exception ex) { Fail("回滚账本互斥锁异常：" + ex.Message); return false; }
    }
    private static void Release() { try { FileMutex.ReleaseMutex(); } catch { } }

    /// <summary>登记一个临时地址。返回 false 时调用方必须处理（撤销地址或告知用户）。</summary>
    public static bool Record(string nic, string ip, string purpose = PurposeScan)
    {
        lock (Sync)
        {
            LastError = null;
            if (!Acquire()) return false;
            try
            {
                if (!TryLoad(out var list, out var truncated)) return false;   // fail-closed：读不出来就不写
                if (truncated) { Fail($"回滚账本条目超过上限 {MaxEntries}，未写回以免丢记录（审核 V05）"); return false; }
                var idx = list.FindIndex(x => x.Nic == nic && x.Ip == ip);
                // 换过网卡名（USB 网卡重插改 index/别名）时视为同一地址，只升级用途、不重复登记
                if (idx < 0) idx = list.FindIndex(x => x.Ip == ip);
                if (idx >= 0)
                {
                    // 用途只升级不降级：user 是用户显式承诺，任何后续 scan 登记都不能把它改回去
                    var merged = list[idx].Purpose == PurposeUser || purpose == PurposeUser ? PurposeUser : PurposeScan;
                    list[idx] = (nic, ip, merged);
                }
                else list.Add((nic, ip, purpose));
                return Save(list);
            }
            finally { Release(); }
        }
    }

    public static bool Forget(string nic, string ip)
    {
        lock (Sync)
        {
            LastError = null;
            if (!Acquire()) return false;
            try
            {
                if (!TryLoad(out var list, out var truncated)) return false;   // 读不出来就别动文件，残留一条只会多删一次
                if (truncated) { Fail($"回滚账本条目超过上限 {MaxEntries}，未写回以免丢记录（审核 V05）"); return false; }
                if (list.RemoveAll(x => x.Nic == nic && x.Ip == ip) == 0) return true;
                return Save(list);
            }
            finally { Release(); }
        }
    }

    /// <summary>该地址是否已不在账本里。读失败时返回 false（保守：当作仍待回收）。</summary>
    public static bool IsClean(string ip)
    {
        lock (Sync) { if (!Acquire()) return false; try { return TryLoad(out var l, out _) && !l.Any(x => x.Ip == ip); } finally { Release(); } }
    }

    /// <summary>当前账本快照，仅供自检与诊断使用（不改文件）。</summary>
    internal static List<(string Nic, string Ip, string Purpose)> Snapshot()
    {
        lock (Sync) { return TryLoad(out var l, out _) ? l : new List<(string, string, string)>(); }
    }

    /// <summary>最近一次 RollbackAll 因 excludeUser 而保留的地址数，供日志如实说明「保留了几个」。</summary>
    public static int LastRollbackKept { get; private set; }

    /// <summary>
    /// 回滚残留。excludeUser=true 时跳过用户主动保留的地址（「设为同网段」加的地址）。
    /// 三处调用（启动 / 关窗 / 提权）都应传 true：user 地址的生命周期由显式「撤销临时地址」按钮管理，
    /// 否则提权时 Elevate 保留了、紧接着 Application.Exit 触发的关窗回滚又全删，承诺直接被击穿。
    /// 读账本失败时返回 (0,0) 并置 LastError——绝不假装「已经清干净了」。
    /// </summary>
    public static (int Ok, int Fail) RollbackAll(bool excludeUser = false)
    {
        int ok = 0, fail = 0, kept = 0;
        var reasons = new List<string>();
        LastRollbackKept = 0;
        LastError = null;
        lock (Sync)
        {
            if (!Acquire()) return (0, 0);
            try
            {
                if (!TryLoad(out var list, out var truncated)) return (0, 0);
                if (truncated) reasons.Add($"回滚账本条目超过上限 {MaxEntries}：本次只处理前 {MaxEntries} 条，其余保留待下次（审核 V05）");
                foreach (var (nic, ip, purpose) in list)
                {
                    if (excludeUser && purpose == PurposeUser) { kept++; continue; }
                    var err = ArpEngine.RemoveTempIp(nic, ip);
                    if (err == null) ok++;
                    else
                    {
                        fail++;
                        // 账本销账失败要进聚合错误：否则 LastError 被后续调用覆盖，用户看不到「删了但没记账」（审核 C03）
                        if (err.Contains("账本") && reasons.Count < 3) reasons.Add(err);
                    }
                    // RemoveTempIp 成功时会 Forget；失败项保留供下次重试
                }
            }
            finally { Release(); }
        }
        LastRollbackKept = kept;
        if (reasons.Count > 0) Fail(string.Join("；", reasons.Distinct()));
        return (ok, fail);
    }
}
