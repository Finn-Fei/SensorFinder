using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SensorFinder;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 审计/截图/自检等非生产入口的副作用隔离（审核 C05）：一律把回滚账本指向本次临时沙盒。
        // 否则在开发机上跑 --layout / --shot / --audit-ui 时，OnShown 的启动清理与关窗回滚
        // 会读写真实账本、甚至真的删掉上次扫描残留的临时地址——验证过程就会改动用户的网络现场。
        string? sandbox = null;
        if (args.Length > 0 && IsAuditMode(args[0]))
        {
            sandbox = Path.Combine(Path.GetTempPath(), "sf_audit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sandbox);
            TempIpJournal.PathOverride = Path.Combine(sandbox, "pending_ips.txt");
        }
        try { return Run(args); }
        finally
        {
            if (sandbox != null)
            {
                TempIpJournal.PathOverride = null;
                try { Directory.Delete(sandbox, true); } catch { }
            }
        }
    }

    /// <summary>非生产入口（自检 / 审计 / 截图 / 文档配图 / 调试演示）。生产运行与 --elevated-restart 不在其中。</summary>
    private static bool IsAuditMode(string arg) => arg.ToLowerInvariant() is
        "--selftest" or "--layout" or "--layout-history" or "--shot" or "--shot-demo" or "--history"
        or "--demo" or "--audit-startup" or "--audit-ui" or "--audit-gdi";

    private static int Run(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--selftest", StringComparison.OrdinalIgnoreCase))
            return SelfTest.Run();
        if (args.Length > 0 && args[0].Equals("--layout", StringComparison.OrdinalIgnoreCase))
        {
            int w = args.Length >= 3 && int.TryParse(args[1], out var pw) ? pw : 0;
            int h = args.Length >= 3 && int.TryParse(args[2], out var ph) ? ph : 0;
            return LayoutDump.Run(w, h);
        }
        // 更新历史窗口也要纳入布局审计：它曾经因为绝对坐标 + 固定高度，在 175% DPI 下标题撞行
        if (args.Length > 0 && args[0].Equals("--layout-history", StringComparison.OrdinalIgnoreCase))
            return LayoutDump.RunHistory();
        // 进程内截图：外部 PrintWindow 在高 DPI 下会抓成半幅，进程内 DrawToBitmap 才可靠
        if (args.Length > 0 && args[0].Equals("--shot", StringComparison.OrdinalIgnoreCase))
            return LayoutDump.Shot(args.Length > 1 ? args[1] : null,
                args.Length > 2 && int.TryParse(args[2], out var sw) ? sw : 0,
                args.Length > 3 && int.TryParse(args[3], out var sh) ? sh : 0);
        // 文档配图：带演示数据的截图（进程内 DrawToBitmap，不受屏幕遮挡影响）
        if (args.Length > 0 && args[0].Equals("--shot-demo", StringComparison.OrdinalIgnoreCase))
            return LayoutDump.Shot(args.Length > 1 ? args[1] : null, 0, 0, demo: true);
        // 启动清理与提权交接审计（审核 V08 / V01）
        if (args.Length > 0 && args[0].Equals("--audit-startup", StringComparison.OrdinalIgnoreCase))
            return StartupAudit.Run();
        // UI 行为审计：C13 指出 MarkChip / 日志滚动等高风险 UI 行为零自动化守护
        if (args.Length > 0 && args[0].Equals("--audit-ui", StringComparison.OrdinalIgnoreCase))
            return UiAudit.Run();
        // GDI 审计：C24 说「控件不 Dispose → 句柄泄漏」，这种话必须能被数出来，否则只是推理
        if (args.Length > 0 && args[0].Equals("--audit-gdi", StringComparison.OrdinalIgnoreCase))
            return GdiAudit.Run(args.Length > 1 && int.TryParse(args[1], out var gt) && gt > 0 ? gt : 100);
#if DEBUG
        // 假数据注入仅存在于调试构建，Release 不暴露，避免误把演示数据当真实设备
        if (args.Length > 0 && args[0].Equals("--demo", StringComparison.OrdinalIgnoreCase))
        {
            ApplicationConfiguration.Initialize();
            var f = new MainForm();
            f.InjectDemo();
            Application.Run(f);
            return 0;
        }
        // 布局审计用：直接打开更新历史窗口，无需模拟连点。
        // 注：dotnet 与 exe 都会按 ApplicationHighDpiMode=PerMonitorV2 走真实 DPI（实测 deviceDpi 均为 168）。
        // v2.0.7 曾把「96 DPI 假象」归因为 dotnet 启动是 DPI-unaware——那是错的，真因在外部抓图通道。
        // 仍约定用 exe 启动：图标与提权重启依赖 Application.ExecutablePath（dotnet 启动时它指向 dotnet.exe）。
        if (args.Length > 0 && args[0].Equals("--history", StringComparison.OrdinalIgnoreCase))
        {
            ApplicationConfiguration.Initialize();
            var f = new MainForm();
            f.Shown += (_, _) =>
            {
                var t = new System.Windows.Forms.Timer { Interval = 600 };
                t.Tick += (_, _) => { t.Stop(); t.Dispose(); f.ShowHistoryForAudit(); };
                t.Start();
            };
            Application.Run(f);
            return 0;
        }
#endif

        ApplicationConfiguration.Initialize();
        _uiThreadId = Environment.CurrentManagedThreadId;
        InstallCrashHandlers();
        // 单实例守卫：两个实例同时在线时，B 的启动回滚会删掉 A 正在用的临时地址，
        // A 的关窗回滚又会删 B 的——互拆在用配置。提权重启期间必然短暂并存，风险最高。
        // 提权重启的子进程带标记参数：它必须等前驱（自己那一份旧进程）退出后接手，否则会以为「已在运行」而直接退出。
        if (!EnsureSingleInstance(WaitForPredecessor)) return 0;
        // 上次残留的清理已改到 MainForm.OnShown 里后台做（审核 V08）：
        // 窗口先出现，清理期间锁住会动地址的入口；账本为空时直接跳过，行为与以前一致。
        var form = new MainForm();
        Application.Run(form);
        return 0;
    }

    private static Mutex? _instanceMutex;
    private static int _uiThreadId;      // Main 所在的线程；ReportCrash 只在这个线程弹框
    private const string SingleInstanceName = @"Local\SensorFinder.SingleInstance.v1";
    private const int SW_RESTORE = 9;

    /// <summary>崩溃日志落盘位置，与临时地址账本同目录。</summary>
    private static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SensorFinder", "crash.log");

    /// <summary>
    /// 全局异常兜底。原先任何未处理异常都会让窗口直接消失、没有任何提示，
    /// 用户无法区分「崩了」和「被自己关了」，也拿不到任何可反馈的信息。
    /// </summary>
    private static void InstallCrashHandlers()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception, "界面线程");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportCrash(e.ExceptionObject as Exception, "后台线程");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // 扫描取消后仍可能有 SendARP 残留任务，它们不该把进程带崩
            ReportCrash(e.Exception, "未观察的任务");
            e.SetObserved();
        };
    }

    /// <summary>是否允许弹崩溃框：必须有消息泵且当前就是 UI 线程（审核 V11）。</summary>
    internal static bool CanShowCrashDialog() =>
        Application.MessageLoop && Environment.CurrentManagedThreadId == _uiThreadId;

    private static void ReportCrash(Exception? ex, string where)
    {
        var detail = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}未处理异常{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, detail, Encoding.UTF8);
        }
        catch { /* 写日志失败不能再抛，否则递归崩溃 */ }

        // 只在 UI 线程弹框（审核 V11）：finalizer / 后台线程上弹模态框，无人值守时会永久挂起，
        // 而且模态框要跑消息循环，会把 finalizer 线程一起卡住。这些线程只留 crash.log。
        if (!CanShowCrashDialog()) return;

        try
        {
            MessageBox.Show(
                $"程序遇到未预期的问题：{Environment.NewLine}{Environment.NewLine}" +
                $"{(ex == null ? "未知异常" : ex.GetType().Name + "：" + ex.Message)}{Environment.NewLine}{Environment.NewLine}" +
                $"详细信息已写入：{Environment.NewLine}{CrashLogPath}{Environment.NewLine}{Environment.NewLine}" +
                "如果当时正在扫描，临时地址会在下次启动时自动清理，不需要手动处理。",
                "出错了", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { /* 非交互场景（如无人值守）下不阻塞 */ }
    }

    /// <summary>
    /// 单实例守卫。审计模式（--layout / --selftest / --shot 等）在前面已返回，不受影响，
    /// 否则并行跑门禁会被误拦。
    /// <para>
    /// <paramref name="waitForPredecessor"/>：提权重启的子进程用。父进程是「先拿到 UAC 成功、
    /// 再回滚、再退出」，两者的交接必然有几秒重叠；子进程若这时就抢锁失败，会误报「已在运行」
    /// 然后直接退出——用户看到的是「点了提权，窗口没了」（审核 C30）。
    /// </para>
    /// </summary>
    private static bool EnsureSingleInstance(bool waitForPredecessor = false)
    {
        _instanceMutex = new Mutex(initiallyOwned: false, SingleInstanceName);
        bool owns = TryAcquireMutex(0);
        if (!owns && waitForPredecessor)
        {
            // 提权重启：等前驱（旧进程）**真正退出**再接手实例锁。
            // 原来用固定 8s 上限，会被旧进程的慢回滚（每条 netsh 最坏 6s）击穿，
            // 结果是「点了提权，工具消失」（审核 V01）。现在旧进程已不再自己回滚，
            // 这里再等 PID 消失，双保险。
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!owns && DateTime.UtcNow < deadline)
            {
                if (!PredecessorAlive()) { owns = TryAcquireMutex(2000); break; }
                Thread.Sleep(200);
                owns = TryAcquireMutex(0);
            }
        }
        if (owns) return true;
        try { _instanceMutex.Dispose(); } catch { }
        _instanceMutex = null;

        if (waitForPredecessor)
        {
            MessageBox.Show("提权后的新窗口没能接手：旧窗口 60 秒内没有退出。\n" +
                            "请手动关闭旧窗口后重新启动工具（临时地址会在下次启动时自动清理）。",
                "提权重启未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else if (!TryActivateExisting())
        {
            MessageBox.Show("「传感器 IP 查找器」已经在运行，请切换到已打开的窗口。\n" +
                            "（同时开两个会互相删掉对方正在用的临时地址）",
                "已在运行", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        return false;
    }

    private static bool TryAcquireMutex(int timeoutMs)
    {
        try { return _instanceMutex!.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { return true; }   // 前驱被强杀：所有权已转给我们
    }

    /// <summary>提权时旧进程传过来的 PID；没有则视为「未知前驱」。</summary>
    private static int PredecessorPid
    {
        get
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
                if (args[i].Equals(ElevatedRestartFlag, StringComparison.OrdinalIgnoreCase)
                    && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid)) return pid;
            return -1;
        }
    }

    /// <summary>前驱是否还活着。PID 不存在或已不是本程序，都算已退出（防 PID 复用）。</summary>
    private static bool PredecessorAlive()
    {
        int pid = PredecessorPid;
        if (pid <= 0) return true;      // 未知前驱：保守当作还在，靠 60s 上限兜底
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Contains("SensorFinder", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>提权重启标记：子进程带它启动，表示「我应该接手，而不是报告已在运行」。</summary>
    internal const string ElevatedRestartFlag = "--elevated-restart";

    private static bool WaitForPredecessor =>
        Environment.GetCommandLineArgs().Any(a => a.Equals(ElevatedRestartFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>把已运行的实例拉到前台；找不到窗口就返回 false，由调用方提示。</summary>
    private static bool TryActivateExisting()
    {
        var h = FindWindow(null, MainForm.WindowTitle);
        if (h == IntPtr.Zero) return false;
        ShowWindow(h, SW_RESTORE);
        SetForegroundWindow(h);
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}

internal static class SelfTest
{
    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        int fail = 0;
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"{(ok ? "[PASS]" : "[FAIL]")} {name} {detail}");
            if (!ok) fail++;
        }

        Console.WriteLine("=== SensorFinder 自检（不联网、不改配置）===");
        Console.WriteLine($"管理员权限: {ArpEngine.IsAdmin()}");

        var nics = ArpEngine.GetNics();
        Check("枚举已连接网卡", nics.Count > 0, $"数量={nics.Count}");
        foreach (var n in nics)
            Console.WriteLine($"  - {n.Name} | {n.Description} | IPv4=[{string.Join(", ", n.Ipv4.DefaultIfEmpty("无"))}] | idx={n.Index}");

        ArpEngine.ClearArpError();
        var cache = ArpEngine.ReadArpCache();
        // 原为 Check(..., true, ...) 恒真断言——ReadArpCache 恰是失败路径最复杂的函数，
        // 恒真等于对它零感知。改为「读失败即 FAIL」，并输出错误码。
        Check("读取系统地址表(ARP缓存)", string.IsNullOrEmpty(ArpEngine.LastArpError),
            $"条目={cache.Count}" + (ArpEngine.LastArpError is null ? "" : $" 错误={ArpEngine.LastArpError}"));
        foreach (var kv in cache.Take(8)) Console.WriteLine($"  - {kv.Key} -> {kv.Value}");

        var nic = nics.FirstOrDefault();
        if (nic != null)
        {
            var gw = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(x => x.Name == nic.Name)?
                .GetIPProperties().GatewayAddresses
                .FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?
                .Address.ToString();
            if (!string.IsNullOrEmpty(gw))
            {
                bool ok = ArpEngine.TryArp(gw, out var mac, out var ms);
                Check("SendARP 解析网关", ok, $"网关={gw} MAC={(ok ? mac : "-")} 耗时={ms}ms");
            }
            else Console.WriteLine("[SKIP] 该网卡没有 IPv4 网关，跳过 SendARP 实测");

            var subnets = ArpEngine.SubnetsOf(nic);
            Check("从本机 IP 推导网段", subnets.Length > 0, string.Join(", ", subnets));
        }

        Check("netsh 可调用", ArpEngine.RunNetsh("interface", "ipv4", "show", "interfaces") == null);
        // 扫描路径改用异步 netsh（避免阻塞 UI），这里守护它同样能正常返回
        Check("netsh 异步调用可返回",
            ArpEngine.RunNetshAsync(new[] { "interface", "ipv4", "show", "interfaces" }).GetAwaiter().GetResult() == null);

        // === 纯函数边界断言（无联网/无副作用，守护历史回归高发区）===
        void Eq(string name, string? got, string? want) =>
            Check(name, got == want, $"got={got ?? "null"} want={want ?? "null"}");
        Eq("解析 .x", ArpEngine.ParseSubnet("192.168.20.x"), "192.168.20");
        Eq("解析 /24", ArpEngine.ParseSubnet("10.5.7/24"), "10.5.7");
        Eq("解析 .0/24（互斥链回归）", ArpEngine.ParseSubnet("192.168.1.0/24"), "192.168.1");
        Eq("解析三段 .0（历史误拒回归）", ArpEngine.ParseSubnet("192.168.0"), "192.168.0");
        Eq("解析三段中段 0", ArpEngine.ParseSubnet("10.0.0"), "10.0.0");
        Check("拒非法首字节 0/255",
            ArpEngine.ParseSubnet("0.1.2") == null && ArpEngine.ParseSubnet("255.1.1") == null);
        Check("拒非数字段", ArpEngine.ParseSubnet("192.abc.1") == null);
        // 规范化守护：直接拼原串会让 "192.168.01" 与扫描得到的 "192.168.1" 键失配 → 绿块永不点亮
        Eq("规范化前导零", ArpEngine.ParseSubnet("192.168.01"), "192.168.1");
        Eq("两端空白可裁剪", ArpEngine.ParseSubnet(" 10.5.7 "), "10.5.7");
        Check("拒符号段（+/−）",
            ArpEngine.ParseSubnet("+192.168.2") == null && ArpEngine.ParseSubnet("-1.2.3") == null);
        Check("ToSubnet 畸形输入", ArpEngine.ToSubnet("garbage") == null && ArpEngine.ToSubnet("1.2.3.4.5") == null);
        Check("ToSubnet 正常", ArpEngine.ToSubnet("192.168.1.37") == "192.168.1");
        // G1 回归守护：常见网段必须全部是合法三段，否则扫描拼接会产出失真 IP
        Check("常见网段均为三段 /24", ArpEngine.CommonSubnets.All(s => ArpEngine.ParseSubnet(s) == s),
            string.Join(", ", ArpEngine.CommonSubnets.Where(s => ArpEngine.ParseSubnet(s) != s)));

        // === 探测接口绑定（守护 C14：多网卡下不得由路由表决定出口）===
        // 源地址无效时必须明确失败；若悄悄回退到 src=0，等于放弃接口绑定，探测会从别的网卡发出去
        Check("ARP 源地址无效时明确失败", !ArpEngine.TryArp("127.0.0.1", "10.99.99.250", out _, out _));
        // 本机地址的状态必须可查询（C15 的冲突终验依赖它）
        var probeIp = ArpEngine.GetNics().SelectMany(n => n.Ipv4).FirstOrDefault();
        if (probeIp != null)
            Check("本机地址状态可查询", ArpEngine.QueryLocalAddress(probeIp) == ArpEngine.AddressState.Ready, probeIp);

        // === 监听过滤规则（纯函数，守护 C16 误报面）===
        // 只保留：同接口 + 动态 + 非本机 + 非广播 + 非多播。任何一条漏掉都会变成「设备自报」误报。
        var sample = new List<ArpEngine.ArpRow>
        {
            new("192.168.1.10", "AA:BB:CC:DD:EE:01", 5, 3),      // 应保留
            new("192.168.1.11", "AA:BB:CC:DD:EE:02", 5, 4),      // 静态条目 → 排除
            new("192.168.1.12", "AA:BB:CC:DD:EE:03", 6, 3),      // 别的接口 → 排除
            new("192.168.1.13", "FF:FF:FF:FF:FF:FF", 5, 3),      // 子网广播 → 排除
            new("224.0.0.22", "01:00:5E:00:00:16", 5, 3),        // 多播 → 排除
            new("192.168.1.99", "AA:BB:CC:DD:EE:09", 5, 3),      // 本机地址 → 排除
        };
        var kept = ArpEngine.FilterForNic(sample, 5, new HashSet<string> { "192.168.1.99" });
        Check("监听过滤：只留同接口+动态+非本机+非广播+非多播",
            kept.Count == 1 && kept[0].Ip == "192.168.1.10",
            $"保留 {kept.Count} 条：{string.Join(", ", kept.Select(k => k.Ip))}");
        // 真实表也要带得动接口索引，否则过滤规则无从生效
        var liveRows = ArpEngine.ReadArpRows();
        if (liveRows.Count > 0)
            Check("ARP 行带有效接口索引", liveRows.All(r => r.IfIndex > 0), $"条目={liveRows.Count}");
        else
            Console.WriteLine("[SKIP] 本机 ARP 表为空，跳过接口索引断言");

        // === 临时地址账本（守护 C23 fail-closed / C59 篡改注入）===
        // 用 PathOverride 把账本指向临时目录：自检绝不能碰真实的待回收记录。
        var journalDir = Path.Combine(Path.GetTempPath(), "sf_selftest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(journalDir);
            var journalPath = Path.Combine(journalDir, "pending_ips.txt");
            TempIpJournal.PathOverride = journalPath;

            Check("账本：无文件时视为干净",
                TempIpJournal.IsClean("192.168.9.10") && TempIpJournal.Snapshot().Count == 0);
            Check("账本：可登记并读回",
                TempIpJournal.Record("以太网", "192.168.9.11") && TempIpJournal.Record("以太网", "192.168.9.12"),
                $"条目={TempIpJournal.Snapshot().Count}");
            Check("账本：已登记的地址不算干净", !TempIpJournal.IsClean("192.168.9.11"));

            // 用途只升级不降级：扫描期再登记同一地址，不能把 user 改回 scan（否则提权/关窗回滚会删掉用户保留的地址）
            TempIpJournal.Record("以太网", "192.168.9.11", "user");
            TempIpJournal.Record("以太网", "192.168.9.11");
            var purpose11 = TempIpJournal.Snapshot().FirstOrDefault(x => x.Ip == "192.168.9.11").Purpose;
            Check("账本：用途只升级不降级", purpose11 == "user", $"purpose={purpose11 ?? "null"}");

            // 同权限进程可以改这个文件：非法行绝不能变成 netsh 参数
            File.WriteAllText(journalPath,
                "以太网|192.168.9.30|user\n" +
                "以太网|not-an-ip|user\n" +
                "evil|192.168.9.31; /all|\n" +
                "|192.168.9.32|user\n" +
                "\uFEFF以太网|192.168.9.33|user\r\n");
            var tampered = TempIpJournal.Snapshot();
            Check("账本：只认合法 IPv4 + 非空接口名（防篡改注入）",
                tampered.Count == 2 && tampered.Any(x => x.Ip == "192.168.9.30") && tampered.Any(x => x.Ip == "192.168.9.33"),
                string.Join(" / ", tampered.Select(x => $"{x.Nic}|{x.Ip}|{x.Purpose}")));

            // 核心：读不出来时绝不能写回——空表覆盖一次，待回收记录就全丢了
            var before = File.ReadAllText(journalPath);
            bool recordedWhileLocked;
            using (new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.None))
                recordedWhileLocked = TempIpJournal.Record("以太网", "192.168.9.40");
            var after = File.ReadAllText(journalPath);
            Check("账本：读失败时不覆盖已有记录（fail-closed）",
                !recordedWhileLocked && before == after && TempIpJournal.LastError != null,
                $"recorded={recordedWhileLocked} 错误={TempIpJournal.LastError ?? "null"}");
            Check("账本：file-lock 解除后原记录仍在",
                TempIpJournal.Snapshot().Count == 2 && TempIpJournal.Record("以太网", "192.168.9.41"),
                $"条目={TempIpJournal.Snapshot().Count}");
        }
        finally
        {
            TempIpJournal.PathOverride = null;
            try { Directory.Delete(journalDir, true); } catch { }
        }

        // === 地址终验判定（守护 V03：慢环境不得把 Tentative 当成「没生效」而跳掉整个网段）===
        Check("终验：Ready 立即返回", !ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.Ready, 0, 1500, 4000));
        Check("终验：Duplicate 立即返回", !ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.Duplicate, 0, 1500, 4000));
        Check("终验：Tentative 过 1.5s 仍继续等（慢环境）",
            ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.Tentative, 1600, 1500, 4000));
        Check("终验：Tentative 过 4s 才放弃",
            !ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.Tentative, 4100, 1500, 4000));
        Check("终验：Missing 1.5s 即放弃",
            !ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.Missing, 1600, 1500, 4000));
        Check("终验：QueryFailed 走短预算（不冒充 Missing）",
            ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.QueryFailed, 100, 1500, 4000) &&
            !ArpEngine.ShouldKeepWaiting(ArpEngine.AddressState.QueryFailed, 1600, 1500, 4000));
        Check("终验文案区分 Tentative 与 Missing",
            ArpEngine.ExplainNotReady(ArpEngine.AddressState.Tentative, "1.2.3.4", 4000).Contains("DAD") &&
            !ArpEngine.ExplainNotReady(ArpEngine.AddressState.Missing, "1.2.3.4", 1500).Contains("DAD"),
            "Tentative 提示 DAD/PortFast，Missing 不提");

        // === V07/V06/V11 的判定与闸门（纯逻辑或可在本机直接验证的部分）===
        var firstNic = ArpEngine.GetNics().FirstOrDefault();
        Check("网卡存在性：真实接口返回 true",
            firstNic != null && ArpEngine.NicIndexExists(firstNic.Index), $"接口索引={firstNic?.Index}");
        Check("网卡存在性：不存在的接口返回 false（监听据此发现拔出/禁用）",
            !ArpEngine.NicIndexExists(999999));
        var staticRows = new List<ArpEngine.ArpRow>
        {
            new("192.168.1.10", "AA:BB:CC:DD:EE:01", 5, 3),   // 本接口动态
            new("192.168.1.11", "AA:BB:CC:DD:EE:02", 5, 4),   // 本接口静态（arp -s）
            new("192.168.1.12", "AA:BB:CC:DD:EE:03", 6, 4),   // 别的接口静态
        };
        Check("静态条目计数只算本接口", ArpEngine.CountStaticOnNic(staticRows, 5) == 1,
            $"计数={ArpEngine.CountStaticOnNic(staticRows, 5)}（期望 1）");
        Check("崩溃框闸门：无消息泵/非 UI 线程不弹框（V11）", !Program.CanShowCrashDialog(),
            "自检没有消息泵，闸门必须关闭——否则后台/finalizer 线程会弹模态框挂死进程");

        // === ping 结论分级（守护 V22：超时不得当成空闲，否则多网卡下可能问错网卡后误判）===
        Check("ping 分级：Success = 占用", ArpEngine.ClassifyPing(System.Net.NetworkInformation.IPStatus.Success) == ArpEngine.HostState.Occupied);
        Check("ping 分级：网关明确回不可达 = 空闲",
            ArpEngine.ClassifyPing(System.Net.NetworkInformation.IPStatus.DestinationHostUnreachable) == ArpEngine.HostState.Free &&
            ArpEngine.ClassifyPing(System.Net.NetworkInformation.IPStatus.DestinationNetworkUnreachable) == ArpEngine.HostState.Free);
        Check("ping 分级：超时 = 无法判定（不得当成空闲）",
            ArpEngine.ClassifyPing(System.Net.NetworkInformation.IPStatus.TimedOut) == ArpEngine.HostState.Unknown);

        // === 孤儿读取任务必须被观察（守护 V02：否则 UnobservedTaskException → 误弹「出错了」+ 误写 crash.log）===
        // 双向断言：不挂观察器**必须**能探测到（证明探测本身有效），挂了**不得**探测到。
        // 任务对象必须真的被回收才会触发终结器上报，所以放在独立的不内联方法里造，用完即弃。
        {
            bool seenWithoutObserver = false, seenWithObserver = false;
            EventHandler<UnobservedTaskExceptionEventArgs> hook = (_, e) => { s_unobservedFlag = true; e.SetObserved(); };
            TaskScheduler.UnobservedTaskException += hook;
            try
            {
                MakeFaultedStreamTask(observe: false);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(150);
                seenWithoutObserver = s_unobservedFlag;
                s_unobservedFlag = false;

                MakeFaultedStreamTask(observe: true);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(150);
                seenWithObserver = s_unobservedFlag;
            }
            finally { TaskScheduler.UnobservedTaskException -= hook; s_unobservedFlag = false; }

            Check("探测本身有效：不挂观察器的孤儿任务会被上报", seenWithoutObserver, $"seen={seenWithoutObserver}");
            Check("已挂观察器的孤儿任务不再上报（V02）", !seenWithObserver, $"seen={seenWithObserver}");
        }

        // === 账本超限 fail-closed（守护 V05：截断后绝不能写回，否则第 257 条起静默丢失）===
        var capDir = Path.Combine(Path.GetTempPath(), "sf_cap_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(capDir);
            var capPath = Path.Combine(capDir, "pending_ips.txt");
            TempIpJournal.PathOverride = capPath;
            var lines = Enumerable.Range(1, 260).Select(i => $"网卡{i}|10.88.{i / 256}.{i % 256}|scan");
            File.WriteAllLines(capPath, lines);
            bool recorded = TempIpJournal.Record("新网卡", "10.99.99.99");
            int onDisk = File.ReadAllLines(capPath).Length;
            Check("账本超限：拒绝写入且不丢记录（fail-closed）",
                !recorded && onDisk == 260 && (TempIpJournal.LastError ?? "").Contains("上限"),
                $"recorded={recorded} 文件行数={onDisk} 错误={TempIpJournal.LastError ?? "null"}");
        }
        finally
        {
            TempIpJournal.PathOverride = null;
            try { Directory.Delete(capDir, true); } catch { }
        }

        // === 账本满额边界（守护 C08：恰 256 条是满额合法，出现第 257 条才是截断）===
        var edgeDir = Path.Combine(Path.GetTempPath(), "sf_edge_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(edgeDir);
            var edgePath = Path.Combine(edgeDir, "pending_ips.txt");
            TempIpJournal.PathOverride = edgePath;
            string MakeRows(int count) => string.Join("\n", Enumerable.Range(1, count).Select(i => $"网卡{i}|10.77.{i / 256}.{i % 256}|scan"));
            File.WriteAllText(edgePath, MakeRows(256));
            bool rec256 = TempIpJournal.Record("网卡Z", "10.77.9.9");
            int after256 = File.ReadAllLines(edgePath).Length;
            Check("账本恰 256 条：不算截断，可继续登记（256→257）", rec256 && after256 == 257,
                $"recorded={rec256} 文件行数={after256} err={TempIpJournal.LastError ?? "null"}");
            File.WriteAllText(edgePath, MakeRows(256));
            bool forgot256 = TempIpJournal.Forget("网卡1", "10.77.0.1");
            Check("账本恰 256 条：Forget 可销账并收缩到 255", forgot256 && TempIpJournal.Snapshot().Count == 255,
                $"forgot={forgot256} 剩余={TempIpJournal.Snapshot().Count} err={TempIpJournal.LastError ?? "null"}");

            File.WriteAllText(edgePath, MakeRows(257));
            bool rec257 = TempIpJournal.Record("网卡Y", "10.77.1.2");
            int after257 = File.ReadAllLines(edgePath).Length;
            Check("账本 257 条：截断 fail-closed（拒绝写入且不丢行）", !rec257 && after257 == 257 && (TempIpJournal.LastError ?? "").Contains("上限"),
                $"recorded={rec257} 文件行数={after257} err={TempIpJournal.LastError ?? "null"}");

            // === 销账失败必须上报（守护 C03：删了地址但没销账 → 不能报「已撤销」）===
            File.WriteAllText(edgePath, "网卡1|10.77.0.1|scan\n");
            File.SetAttributes(edgePath, FileAttributes.ReadOnly);
            bool forgotRo = TempIpJournal.Forget("网卡1", "10.77.0.1");
            string? warn = ArpEngine.ForgetAfterRemoved("网卡1", "10.77.0.1", deleteOk: true, deleteErr: null);
            bool recKept = TempIpJournal.Snapshot().Any(x => x.Ip == "10.77.0.1");
            Check("销账失败不得当成功（返回可读警告，记录保留）",
                !forgotRo && warn != null && warn.Contains("账本") && recKept,
                $"forgot={forgotRo} warn={warn ?? "null"} 记录保留={recKept}");
            File.SetAttributes(edgePath, FileAttributes.Normal);
            bool forgetAgain = TempIpJournal.Forget("网卡1", "10.77.0.1");
            Check("账本可写后重试销账成功（自愈）", forgetAgain && TempIpJournal.Snapshot().Count == 0,
                $"ok={forgetAgain} 剩余={TempIpJournal.Snapshot().Count}");
        }
        finally
        {
            TempIpJournal.PathOverride = null;
            try { if (File.Exists(Path.Combine(edgeDir, "pending_ips.txt"))) File.SetAttributes(Path.Combine(edgeDir, "pending_ips.txt"), FileAttributes.Normal); } catch { }
            try { Directory.Delete(edgeDir, true); } catch { }
        }

        // === RunNetsh 读流有界（守护 C15：进程退出后管道不 EOF 不能把调用方挂住）===
        {
            var never = new TaskCompletionSource<string>().Task;   // 永不完成：模拟孙进程占着管道写端
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            string got = ArpEngine.CollectBounded(never, Task.FromResult("tail"), 120);
            sw2.Stop();
            Check("netsh 读流有界（不 EOF 也按时返回，只取已完成部分）",
                sw2.ElapsedMilliseconds < 3000 && got == "tail", $"耗时 {sw2.ElapsedMilliseconds}ms 结果「{got}」");
        }

        // === 地址状态映射与排序键（守护 C12 / C16）===
        Check("地址状态映射：Invalid/未知不得当成 Ready（C12）",
            ArpEngine.MapDadState(DuplicateAddressDetectionState.Invalid) != ArpEngine.AddressState.Ready &&
            ArpEngine.MapDadState((DuplicateAddressDetectionState)99) != ArpEngine.AddressState.Ready &&
            ArpEngine.MapDadState(DuplicateAddressDetectionState.Preferred) == ArpEngine.AddressState.Ready &&
            ArpEngine.MapDadState(DuplicateAddressDetectionState.Duplicate) == ArpEngine.AddressState.Duplicate,
            "Invalid→非Ready / 未知→非Ready / Preferred→Ready / Duplicate→Duplicate");
        {
            var subkeys = new[] { "192.168.10.x", "192.168.2.x", "10.0.0.x" };
            var srt = subkeys.OrderBy(MainForm.SubnetKey).ToArray();
            Check("网段排序键：.2 排在 .10 前且各网段可区分（C16）",
                srt.SequenceEqual(new[] { "10.0.0.x", "192.168.2.x", "192.168.10.x" }), string.Join(" < ", srt));
            var lat = new[] { "47", "-", "12", "-" };
            var cmpAsc = Comparer<string>.Create((a, b) => MainForm.CompareLatency(a, b, true));
            var cmpDesc = Comparer<string>.Create((a, b) => MainForm.CompareLatency(a, b, false));
            var ascL = lat.OrderBy(x => x, cmpAsc).ToArray();
            var descL = lat.OrderBy(x => x, cmpDesc).ToArray();
            Check("延迟排序：无计时 '-' 升降序都排最后（C16）",
                ascL.SequenceEqual(new[] { "12", "47", "-", "-" }) && descL.SequenceEqual(new[] { "47", "12", "-", "-" }),
                $"升序={string.Join(",", ascL)} 降序={string.Join(",", descL)}");
        }

        Console.WriteLine($"=== 自检结束：失败 {fail} 项 ===");
        return fail == 0 ? 0 : 1;
    }

    private static bool s_unobservedFlag;

    /// <summary>造一个以异常完成的读取任务并（可选）挂观察器；引用出作用域即被回收。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void MakeFaultedStreamTask(bool observe)
    {
        var t = Task.Run(() =>
        {
            throw new IOException("模拟读取流失败");
#pragma warning disable CS0162
            return "";
#pragma warning restore CS0162
        });
        Thread.Sleep(150);                       // 等它 fault；**不能 Wait/await**，否则异常就被观察了
        if (observe) ArpEngine.ObserveStreams(t, Task.FromResult(""));
    }
}

internal static class LayoutDump
{
    // JSONL：每行一个独立对象。旧格式用空格缩进 + 单引号包裹 Text，
    // 而 Text 里的 \r 未转义会让 splitlines 在 \r 处断行 → 该控件整节点被丢弃
    // （空状态 Label 与日志 TextBox 因此长期漏审）。JSON 转义彻底消除这个坑。
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static int Run(int w = 0, int h = 0)
    {
        ApplicationConfiguration.Initialize();
        Console.OutputEncoding = Encoding.UTF8;   // 全链统一 UTF-8，避免审计按 GBK 解码导致中文乱码
        using var form = new MainForm();
        if (w > 0 && h > 0) form.Size = new Size(w, h);
        form.Show();
        for (int i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(30); }
        EmitMeta(form, w, h);
        int n = Dump(form, 0);
        Console.Error.WriteLine($"nodes={n}");
        return 0;
    }

    /// <summary>非模态打开更新历史并 dump 其控件坐标，供布局审计复用（本窗口曾漏审导致标题撞行）。</summary>
    public static int RunHistory()
    {
        ApplicationConfiguration.Initialize();
        Console.OutputEncoding = Encoding.UTF8;
        using var form = new MainForm();
        form.Show();
        for (int i = 0; i < 8; i++) { Application.DoEvents(); Thread.Sleep(30); }
        form.ShowHistoryForAudit();
        for (int i = 0; i < 12; i++) { Application.DoEvents(); Thread.Sleep(30); }
        if (form.HistoryDialog == null)
        {
            Console.Error.WriteLine("历史窗口未创建");
            return 2;
        }
        EmitMeta(form.HistoryDialog, 0, 0);
        int n = Dump(form.HistoryDialog, 0);
        Console.Error.WriteLine($"nodes={n}");
        return 0;
    }

    /// <summary>首行元信息：请求尺寸 vs 实际尺寸、DPI、滚动策略、最小尺寸。审计据此判断请求是否真的生效。</summary>
    private static void EmitMeta(Form form, int reqW, int reqH)
    {
        var meta = new
        {
            kind = "meta",
            requestedW = reqW,
            requestedH = reqH,
            actualW = form.Width,
            actualH = form.Height,
            clientW = form.ClientSize.Width,
            clientH = form.ClientSize.Height,
            dpi = form.DeviceDpi,
            scale = Math.Round(form.DeviceDpi / 96.0, 3),
            autoScroll = form.AutoScroll,
            minW = form.MinimumSize.Width,
            minH = form.MinimumSize.Height,
        };
        Console.WriteLine(JsonSerializer.Serialize(meta, JsonOpts));
    }

    /// <summary>
    /// 进程内截图。用于验证真实 DPI 下的视觉：外部工具（PrintWindow）在 PerMonitorV2 高 DPI 窗口上
    /// 会抓成半幅，DrawToBitmap 由本进程渲染，坐标与窗口一致。
    /// </summary>
    public static int Shot(string? path, int w = 0, int h = 0, bool demo = false)
    {
        ApplicationConfiguration.Initialize();
        Console.OutputEncoding = Encoding.UTF8;   // 全链 UTF-8：外部脚本按 utf-8 解码，否则中文乱码（审核 C08）
        using var form = new MainForm();
        if (w > 0 && h > 0) form.Size = new Size(w, h);   // 物理像素；低于 MinimumSize 会被钳住，调用方应自行换算
        if (demo) form.InjectDemo();                      // 文档配图用：填入演示数据
        form.Show();
        for (int i = 0; i < 8; i++) { Application.DoEvents(); Thread.Sleep(30); }

        string file = path ?? Path.Combine(Path.GetTempPath(), "sf_shot.png");
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);   // 目标目录可能已不存在（Temp 被清理）
        using (var bmp = new Bitmap(form.Width, form.Height))
        {
            // 进程内 DrawToBitmap 是唯一可信的抓图通道：外部 PrintWindow 在高 DPI 下会撕裂/半幅（审核 C09）
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            bmp.Save(file);
        }
        Console.WriteLine($"shot: {file} 实际尺寸 {form.Width}x{form.Height}（请求 {(w > 0 ? w + "x" + h : "默认")}）");

        form.ShowHistoryForAudit();
        for (int i = 0; i < 12; i++) { Application.DoEvents(); Thread.Sleep(30); }
        if (form.HistoryDialog != null)
        {
            string file2 = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + "_history.png");
            using var bmp2 = new Bitmap(form.HistoryDialog.Width, form.HistoryDialog.Height);
            form.HistoryDialog.DrawToBitmap(bmp2, new Rectangle(0, 0, form.HistoryDialog.Width, form.HistoryDialog.Height));
            bmp2.Save(file2);
            Console.WriteLine($"history shot: {file2}");
        }
        return 0;
    }

    /// <summary>递归输出控件树（JSONL），返回节点数。</summary>
    private static int Dump(Control c, int depth)
    {
        var row = new
        {
            kind = "node",
            depth,
            type = c.GetType().Name,
            text = c.Text ?? "",
            x = c.Left,
            y = c.Top,
            w = c.Width,
            h = c.Height,
            ml = c.Margin.Left,
            mt = c.Margin.Top,
            mr = c.Margin.Right,
            mb = c.Margin.Bottom,
            auto = c.AutoSize,
            visible = c.Visible,
        };
        Console.WriteLine(JsonSerializer.Serialize(row, JsonOpts));

        int n = 1;
        foreach (Control child in c.Controls) n += Dump(child, depth + 1);
        return n;
    }
}

/// <summary>
/// 控件释放审计（--audit-gdi N）：反复重建网段方块 N 轮，数进程的 USER/GDI 对象数。
/// 光看代码「我加了 Dispose」不算证据——句柄数才是。
/// 判据来自突变测试：把 Dispose 退回 Controls.Clear() 后，100 轮 USER 对象 +769；
/// 修复后应基本不变。注意 GDI 数在退化版本里也是 0 增长（Font 句柄会被 GC 终结器回收），
/// 所以只有 USER 对象（窗口句柄）能真正区分「Dispose 了」和「只是丢引用」。
/// </summary>
internal static class GdiAudit
{
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    private const uint GR_GDIOBJECTS = 0;
    private const uint GR_USEROBJECTS = 1;
    private const int PassThreshold = 60;   // 允许的抖动（布局/计时器等一次性对象）

    public static int Run(int times)
    {
        Console.OutputEncoding = Encoding.UTF8;
        ApplicationConfiguration.Initialize();
        int exit = 1;
        var f = new MainForm();
        f.Shown += (_, _) =>
        {
            // 等首帧布局跑完再取基线，否则基线本身偏小，结论会失真
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (_, _) =>
            {
                t.Stop(); t.Dispose();
                uint gdiBefore = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
                uint usrBefore = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);
                f.AuditRebuildPlan(times);
                Application.DoEvents();      // 让 Dispose 的销毁消息真正走完
                uint gdiAfter = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
                uint usrAfter = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);

                long gdiDelta = (long)gdiAfter - gdiBefore;
                long usrDelta = (long)usrAfter - usrBefore;
                bool pass = usrDelta <= PassThreshold && gdiDelta <= PassThreshold;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] 重建 {times} 轮网段方块（方块数 {f.PlanChipCount}）");
                Console.WriteLine($"  GDI  前={gdiBefore} 后={gdiAfter} 增长={gdiDelta}");
                Console.WriteLine($"  USER 前={usrBefore} 后={usrAfter} 增长={usrDelta}（判据 ≤ {PassThreshold}；退化为 Clear() 同场景实测 +769）");
                f.Close();
                exit = pass ? 0 : 1;
            };
            t.Start();
        };
        Application.Run(f);
        return exit;
    }
}

/// <summary>
/// UI 行为审计（--audit-ui）：给此前「只有代码、没有断言」的三处 UI 行为补可判定检查（审核 C13）。
/// 1. MarkChip 的轮次守卫：过期轮次的投递不得改状态，当前轮次必须生效（否则守卫等于永久失效）。
/// 2. 日志裁剪：超上限要裁；用户上翻看历史时不裁；回到底部后恢复裁剪。
/// 3. 「清空结果」只清命中表，不得动临时地址撤销清单。
/// 门禁原则：每条断言都能在退回实现后变红（已做突变验证）。
/// </summary>
internal static class UiAudit
{
    private const int LogCap = 200_000;

    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        ApplicationConfiguration.Initialize();
        int fail = 0;
        void Check(string name, bool ok, string detail) =>
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}" + (ok ? "" : "  <-- 断言不成立"));

        var f = new MainForm();
        f.Shown += (_, _) =>
        {
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (_, _) =>
            {
                t.Stop(); t.Dispose();
                int localFail = 0;
                void C(string name, bool ok, string detail)
                {
                    if (!ok) localFail++;
                    Check(name, ok, detail);
                }

                // ---- 0. 审计副作用隔离（审核 C05）----
                C("审计模式已隔离真实账本（临时沙盒）",
                    TempIpJournal.PathForAudit != null && TempIpJournal.PathForAudit != TempIpJournal.DefaultPathForAudit,
                    $"账本={TempIpJournal.PathForAudit ?? "null（真实路径！）"}");
                f.AuditRefreshActions();
                C("初始空状态：命令全部禁用（审核 UI-F）",
                    f.AuditActions == (false, false, false, false, false), $"actions={f.AuditActions}");

                // ---- 1. MarkChip 轮次守卫 ----
                f.AuditEnsurePlan();
                string subnet = f.AuditFirstSubnet();
                int run = f.AuditBumpRun();
                f.AuditMark(subnet, ChipState.Scanning, run);
                C("本轮标记生效", f.AuditChipState(subnet) == ChipState.Scanning, $"state={f.AuditChipState(subnet)}");

                f.AuditMark(subnet, ChipState.Idle, run - 1);   // 过期轮次（上一轮迟到的投递）
                C("过期轮次的投递被丢弃", f.AuditChipState(subnet) == ChipState.Scanning,
                    $"state={f.AuditChipState(subnet)}（期望仍是 Scanning）");

                f.AuditMark(subnet, ChipState.Idle, run);
                C("当前轮次的投递生效", f.AuditChipState(subnet) == ChipState.Idle, $"state={f.AuditChipState(subnet)}");

                // ---- 2. 日志裁剪 ----
                f.AuditScrollLogToBottom();
                f.AuditAppendLog(1300, 200);                    // ≈ 26 万字符，必须被裁到上限内
                int afterTrim = f.LogLengthForAudit;
                C("连续追加时视图仍跟随末尾", f.AuditLogAtBottom(), f.AuditScrollState());
                C("超上限被裁剪", afterTrim <= LogCap + 1000, $"长度={afterTrim}（上限 {LogCap}）");

                f.AuditScrollLogToTop();                        // 模拟用户上翻看历史
                f.AuditAppendLog(120, 200);                     // 追加到超过上限
                int whileReading = f.LogLengthForAudit;
                C("上翻阅读时不裁剪（不抽走用户正在读的内容）",
                    whileReading > LogCap && !f.AuditLogAtBottom(),
                    $"长度={whileReading}（应大于 {LogCap}），视图在底部={f.AuditLogAtBottom()}");

                f.AuditScrollLogToBottom();
                f.AuditAppendLog(1, 200);
                int backAtBottom = f.LogLengthForAudit;
                C("回到底部后恢复裁剪", backAtBottom <= LogCap + 1000, $"长度={backAtBottom}");

                // ---- 3. 清空结果：二次点击确认 + 不动撤销清单（审核 V13）----
                f.AuditAddHit("192.168.77.11");
                f.AuditAddHit("192.168.77.12");
                f.AuditSeedAddedIp();
                int before = f.HitCountForAudit;
                f.AuditSelectFirstRow();
                f.AuditRefreshActions();
                C("选中行后：复制/设为同网段/打开网页可用（审核 UI-F）",
                    f.AuditActions.Copy && f.AuditActions.Set && f.AuditActions.Web, $"actions={f.AuditActions}");
                C("有临时地址/有结果：撤销与清空可用（审核 UI-F）",
                    f.AuditActions.Undo && f.AuditActions.Clear, $"actions={f.AuditActions}");
                f.AuditClearHits();                       // 第一次点击：只武装
                C("第一次点击只武装、不清空",
                  f.HitCountForAudit == before && f.AuditClearLabel() != "清空结果",
                  $"命中 {before} → {f.HitCountForAudit}，按钮文字「{f.AuditClearLabel()}」");
                f.AuditClearHits();                       // 第二次点击：执行
                C("第二次点击执行清空且按钮文字复原",
                  f.HitCountForAudit == 0 && f.AuditClearLabel() == "清空结果",
                  $"命中 {f.HitCountForAudit}，按钮文字「{f.AuditClearLabel()}」");
                C("清空结果不动临时地址撤销清单", f.AddedIpCountForAudit == 1, $"撤销清单 {f.AddedIpCountForAudit} 条");
                f.AuditRefreshActions();
                C("清空后：清空/复制/网页禁用（空表无选中）",
                    !f.AuditActions.Clear && !f.AuditActions.Copy && !f.AuditActions.Web, $"actions={f.AuditActions}");

                // ---- 5. 方块宽度不随状态变化（审核 V14）----
                f.AuditEnsurePlan();
                string sn = f.AuditFirstSubnet();
                int runW = f.AuditBumpRunForHit();
                f.AuditMark(sn, ChipState.Idle, runW); int w0 = f.AuditChipWidth(sn);
                f.AuditMark(sn, ChipState.Scanning, runW); int w1 = f.AuditChipWidth(sn);
                f.AuditMark(sn, ChipState.Found, runW); int w2 = f.AuditChipWidth(sn);
                f.AuditMark(sn, ChipState.DoneEmpty, runW); int w3 = f.AuditChipWidth(sn);
                f.AuditMark(sn, ChipState.Skipped, runW); int w4 = f.AuditChipWidth(sn);
                C("方块宽度不随状态变化（含新增 已扫/跳过 两态）", w0 > 0 && w0 == w1 && w1 == w2 && w2 == w3 && w3 == w4,
                  $"Idle={w0} Scanning={w1} Found={w2} DoneEmpty={w3} Skipped={w4}");

                // ---- 6. 清空命中不抹掉「已扫」覆盖状态（审核 UI-B）----
                int runC = f.AuditBumpRun();
                f.AuditMark(sn, ChipState.Found, runC);
                f.AuditAddHit("192.168.88.9");
                f.AuditClearHits(); f.AuditClearHits();   // 武装 + 确认
                C("清空命中后绿块转为已扫无设备（不退回未扫）", f.AuditChipState(sn) == ChipState.DoneEmpty,
                  $"state={f.AuditChipState(sn)}");

                // ---- 4. AddHit 轮次守卫与每轮计数重置（审核 V10）----
                f.AuditSeedCounters(42, 7);
                f.AuditResetRunCounters();
                C("每轮开始计数归零", f.AuditCounters == (0, 0), $"scanned/inflight={f.AuditCounters}");

                int runNow = f.AuditBumpRunForHit();
                int hitsBefore = f.HitCountForAudit;
                f.AuditAddHit("192.168.66.11", runNow - 1);      // 上一轮迟到的工作线程命中
                C("过期轮次的命中被丢弃", f.HitCountForAudit == hitsBefore,
                  $"命中数 {hitsBefore} → {f.HitCountForAudit}");
                f.AuditAddHit("192.168.66.12", runNow);
                C("当前轮次的命中生效", f.HitCountForAudit == hitsBefore + 1,
                  $"命中数 {hitsBefore} → {f.HitCountForAudit}");

                Console.WriteLine($"=== UI 审计结束：失败 {localFail} 项 ===");
                fail = localFail;
                f.Close();
            };
            t.Start();
        };
        Application.Run(f);
        return fail == 0 ? 0 : 1;
    }
}

/// <summary>
/// 启动清理与提权交接审计（--audit-startup），对应审核 V08 / V01。
/// A. 账本为空 → 不进入清理（常见路径零影响）
/// B. 有残留 → 窗口先可见、清理期间入口锁定、完成后解锁并清掉残留
/// C. 提权交接 → 关窗不再回滚（由新进程的启动清理接手）
/// 三条都做过突变验证（退回实现即变红）。
/// </summary>
internal static class StartupAudit
{
    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        ApplicationConfiguration.Initialize();
        int fail = 0;
        void Check(string name, bool ok, string detail)
        {
            if (!ok) fail++;
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
        }

        var dir = Path.Combine(Path.GetTempPath(), "sf_startup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        TempIpJournal.PathOverride = Path.Combine(dir, "pending_ips.txt");
        try
        {
            // ---- A. 账本为空 ----
            File.WriteAllText(TempIpJournal.PathOverride, "");
            var f0 = new MainForm();
            f0.Show();
            for (int i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(30); }
            Check("账本为空时不进入清理（常见路径零影响）", !f0.StartupCleaningForAudit,
                  $"cleaning={f0.StartupCleaningForAudit}");
            f0.Close();
            Application.DoEvents();

            // ---- B. 有残留：窗口先出 + 锁定 + 完成后解锁 ----
            File.WriteAllText(TempIpJournal.PathOverride, "不存在的网卡|10.99.99.9|scan\n");
            var f = new MainForm();
            f.AuditStartupCleanupDelayMs = 1200;      // 拉长清理窗口期，让断言可稳定观测
            f.Show();
            for (int i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(30); }
            Check("窗口先出现（清理未完成时已可见）",
                  f.Visible && !f.StartupCleanupCompletedForAudit,
                  $"visible={f.Visible} 清理已完成={f.StartupCleanupCompletedForAudit}");
            Check("清理期间锁定扫描入口",
                  f.StartupCleaningForAudit && !f.ScanButtonEnabledForAudit,
                  $"cleaning={f.StartupCleaningForAudit} 扫描按钮可用={f.ScanButtonEnabledForAudit}");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!f.StartupCleanupCompletedForAudit && sw.ElapsedMilliseconds < 10000)
            {
                Application.DoEvents();
                Thread.Sleep(50);
            }
            for (int i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(50); }
            Check("清理完成后解锁", !f.StartupCleaningForAudit && f.ScanButtonEnabledForAudit,
                  $"cleaning={f.StartupCleaningForAudit} 扫描按钮可用={f.ScanButtonEnabledForAudit}");
            int left = TempIpJournal.Snapshot().Count;
            Check("残留条目被清掉", left == 0, $"账本剩余 {left} 条");

            // ---- C. 提权交接：关窗不回滚 ----
            File.WriteAllText(TempIpJournal.PathOverride, "不存在的网卡|10.99.99.10|scan\n");
            f.AuditSetHandingOff(true);
            f.AuditTriggerClose();
            Application.DoEvents();
            int kept = TempIpJournal.Snapshot().Count;
            Check("提权交接时关窗不回滚（交给新进程）", kept == 1, $"账本剩余 {kept} 条（应为 1）");
        }
        finally
        {
            TempIpJournal.PathOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
        Console.WriteLine($"=== 启动/交接审计结束：失败 {fail} 项 ===");
        return fail == 0 ? 0 : 1;
    }
}
