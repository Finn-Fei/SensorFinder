using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SensorFinder;

internal sealed class HitRow
{
    public string Ip { get; set; } = "";
    public string Subnet { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Source { get; set; } = "";
    public string Latency { get; set; } = "";
    public string Vendor { get; set; } = "";
}

internal sealed class MainForm : Form
{
    private readonly BindingList<HitRow> _hits = new();
    private readonly Dictionary<string, HitRow> _hitByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Nic, string Ip)> _addedIps = new();
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _quickBusy;                            // 「设为同网段 / 撤销地址」异步执行中的防重入标志
    private int _scanned;
    private int _inflight;                              // 正在探测中的地址数（进度文案用，让首批返回前也看得出在动）

    private readonly ComboBox _cmbNic = new();
    private readonly Chip _lblAdmin = new();
    private readonly Label _lblNicInfo = new();
    /// <summary>截断文本的完整内容出口。网卡描述/厂商名被省略号截断时，悬停必须能看全（WCAG 与现场排障都需要）。</summary>
    private readonly ToolTip _tip = new() { AutoPopDelay = 12000, InitialDelay = 350, ReshowDelay = 120, ShowAlways = true };
    private readonly RoundedButton _btnListen = new();
    private readonly RoundedButton _btnDump = new();
    private readonly RoundedButton _btnRefresh = new();  // 扫描期必须一并锁死，否则配置可被中途换掉（审核 C26）
    private readonly CheckBox _chkCurrent = new();
    private readonly CheckBox _chkCommon = new();
    private readonly TextBox _txtCustom = new();
    private readonly Label _lblPlan = new();
    private readonly Chip _lblCurrent = new();
    private readonly Label _lblScanned = new();         // 扫描进度分子/分母（固定宽度，避免每次刷新都推挤布局）
    private string? _sortProp;                           // 当前排序列（DataPropertyName）
    private bool _sortAsc = true;
    private readonly FlowLayoutPanel _flowBoard = new();
    private readonly Dictionary<string, Chip> _subnetChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Chip _badgeCount = new();
    private readonly RoundedButton _btnCopyLog = new();
    private readonly Label _emptyState = new();
    private readonly RoundedButton _btnScan = new();
    private readonly RoundedButton _btnStop = new();
    private readonly LineProgress _progress = new();
    private readonly DataGridView _grid = new();
    private readonly TextBox _log = new();
    private TableLayoutPanel? _resultBody;   // 结果卡片布局，用于按有无数据动态调整表格/日志配比
    private readonly RoundedButton _btnCopy = new();
    private readonly RoundedButton _btnSet = new();
    private readonly RoundedButton _btnUndo = new();
    private readonly RoundedButton _btnWeb = new();
    private readonly RoundedButton _btnClearHits = new();   // 结果集清空入口（审核 C36）
    private readonly System.Windows.Forms.Timer _planDebounce = new();  // 输入防抖（审核 C38）
    private readonly System.Windows.Forms.Timer _clearDisarmTimer = new() { Interval = 3000 };  // 「再点一次」超时恢复
    private int _runSeq;                                // 第几轮扫描/监听（审核 C60：丢弃上一轮的迟到投递）
    private bool _startupCleaning;                      // 启动清理进行中（审核 V08）：期间禁止一切会动地址的操作
    private bool _handingOff;                            // 提权交接中（审核 V01）：关窗不再自己回滚，交给新进程
    private Task<(int ok, int fail, string? err, int kept)>? _startupCleanup;
    private readonly Label _lblTitle = new();           // 主标题（连点 3 次触发彩蛋）
    private readonly Chip _lblVersion = new();          // 标题旁版本号
    private readonly RoundedButton _btnHistory = new(); // 彩蛋：连点标题 3 次后显示
    private int _titleClicks;                           // 连点计数
    private DateTime _lastTitleClick;                   // 连点时间窗（3 秒内）
    private TableLayoutPanel? _root;                    // 根容器：高度按内容需求，装不下时由 Form.AutoScroll 滚动
    private double _scale = 1.0;                        // 主显示器 DPI 缩放比（构造期算一次）
    private bool _rootHeightBusy;                       // 防重入：设高 → Layout → 再设高
    private const int RequiredContentHeight = 940;      // 96-DPI 基准的内容需求高度（五块内容约 861 + 内边距）

    /// <summary>窗口标题。单实例激活时按它找窗口，两处必须同源，避免改名后失联。</summary>
    internal const string WindowTitle = "传感器 IP 查找器 — 网线直连找设备";

    public MainForm()
    {
        Text = WindowTitle;
        StartPosition = FormStartPosition.CenterScreen;
        // 与 exe 使用同一图标（标题栏 / 任务栏一致），文件缺失时保持系统默认图标
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { /* 图标文件不可用时不影响功能 */ }
        // Size/MinimumSize 都是物理像素，高 DPI 屏上必须按缩放比换算，
        // 否则 175% 屏上 1180 只折成 674 逻辑像素宽，内容会挤成一团（实测踩过）。
        // 关键：MinimumSize 不再拿工作区高度去钳 940——那会让工控屏（1366×768）把窗口压到
        // 728 高，结果区被压缩到不可用（空状态文字挤成 1px）。改为允许窗口变小 + 内容滚动。
        double s = PrimaryDpiScale();
        _scale = s;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        MinimumSize = new Size(Math.Min((int)(900 * s), wa.Width), Math.Min((int)(600 * s), wa.Height));
        Size = new Size(Math.Min((int)(1180 * s), wa.Width), Math.Min((int)(1080 * s), wa.Height));
        AutoScroll = true;                              // 客户区 < 内容需求时出滚动条，而不是压缩内容
        BackColor = Theme.Bg;
        ForeColor = Theme.TextPrimary;
        Font = Theme.Body;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;

        BuildUi();
        // 显式无障碍名称（审核 UI-G）：讲述人/无障碍检查器需要能说出「这是什么输入」
        _cmbNic.AccessibleName = "网卡选择";
        _txtCustom.AccessibleName = "补充网段（逗号分隔，如 192.168.20）";
        _grid.AccessibleName = "找到的设备结果表";
        _log.AccessibleName = "过程说明日志";
        Resize += (_, _) => SyncRootHeight();   // 窗口尺寸变化时重算内容高度（不足则出滚动条）
        _hits.ListChanged += (_, _) => UpdateHitCount();
        RefreshNics();
        UpdatePlan();
        UpdateHitCount();
        var ver = typeof(MainForm).Assembly.GetName().Version;
        Log($"传感器 IP 查找器 v{ver?.Major}.{ver?.Minor}.{ver?.Build} 已启动。");
        Log("准备就绪。把传感器网口用网线接到电脑，确认网口灯亮。");
        // 合并为一条，避免默认窗口下启动日志超出日志区高度出现滚动条
        Log(!ArpEngine.IsAdmin()
            ? "提示：方法 1 无需管理员；方法 2 需管理员（右上角提权）。临时地址自动撤销，重启也会清除。"
            : "提示：临时地址自动撤销，重启电脑也会清除，不会改掉你原来的 IP。");
    }

    /// <summary>彩蛋：3 秒内连点主标题 3 次，显示「更新历史」按钮。</summary>
    private void Title_Click(object? sender, EventArgs e)
    {
        var now = DateTime.Now;
        _titleClicks = (now - _lastTitleClick).TotalSeconds <= 3 ? _titleClicks + 1 : 1;
        _lastTitleClick = now;
        if (_titleClicks >= 3 && !_btnHistory.Visible)
        {
            _btnHistory.Visible = true;
            _lblTitle.Parent?.PerformLayout();   // FlowLayoutPanel 需重排以容纳新显示的按钮
            _titleClicks = 0;
            Log("已显示「更新历史」入口。");
        }
    }


    /// <summary>
    /// 主显示器 DPI 缩放比。窗口构造期还没有句柄，Control.DeviceDpi 恒为 96 不可用，
    /// 故取屏幕 DC 的 DPI——用于把 96-DPI 设计尺寸换算成当前显示器的物理像素。
    /// </summary>
    internal static double PrimaryDpiScale()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            return g.DpiX / 96.0;
        }
        catch { return 1.0; }
    }

    /// <summary>布局审计入口：非模态打开更新历史，供 Program --layout-history 抓控件坐标。</summary>
    internal void ShowHistoryForAudit() => HistoryDialog = ChangelogView.Show(this, modal: false, PrimaryDpiScale());

    /// <summary>非模态打开时保留的对话框引用，仅审计用。</summary>
    internal Form? HistoryDialog { get; private set; }


    /// <summary>当前网段方块数量，供释放审计报告上下文。</summary>
    internal int PlanChipCount => _subnetChips.Count;

    // ===== 以下为 --audit-ui 的探针：给「没有自动化守护的 UI 行为」补可判定断言（审核 C13）=====
    internal int LogLengthForAudit => _log.TextLength;
    internal int HitCountForAudit => _hits.Count;
    internal int AddedIpCountForAudit => _addedIps.Count;
    internal void AuditEnsurePlan() { _chkCommon.Checked = true; UpdatePlan(); }
    internal void AuditAppendLog(int lines, int pad)
    {
        for (int i = 0; i < lines; i++) Log($"审计填充 {i} " + new string('x', pad));
    }
    internal void AuditScrollLogToTop() { _log.SelectionStart = 0; _log.ScrollToCaret(); }
    internal void AuditScrollLogToBottom() { _log.SelectionStart = _log.TextLength; _log.ScrollToCaret(); }
    internal bool AuditLogAtBottom() => IsLogAtBottom();
    internal int AuditBumpRun() => ++_runSeq;
    internal void AuditMark(string subnet, ChipState st, int run) => MarkChip(subnet, st, run);
    internal int AuditChipWidth(string subnet) => _subnetChips.TryGetValue(subnet, out var c) ? c.Width : -1;
    internal ChipState AuditChipState(string subnet) =>
        _subnetChips.TryGetValue(subnet, out var c) ? c.State : ChipState.Idle;
    internal string AuditFirstSubnet() => _subnetChips.Keys.First();
    internal string AuditScrollState()
    {
        var si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        bool got = _log.IsHandleCreated && GetScrollInfo(_log.Handle, SB_VERT, ref si);
        return $"got={got} pos={si.nPos} max={si.nMax} page={si.nPage} atBottom={IsLogAtBottom()} " +
               $"scrollBars={_log.ScrollBars} len={_log.TextLength}";
    }
    internal void AuditAddHit(string ip) => AddHit(ip, "AA:BB:CC:00:11:22", "主动扫描", 1);
    internal void AuditSeedAddedIp() => _addedIps.Add(("审计网卡", "10.9.9.9"));
    internal void AuditClearHits() => BtnClearHits_Click(null, EventArgs.Empty);
    internal string AuditClearLabel() => _btnClearHits.Text;

    /// <summary>
    /// 仅供释放审计（--audit-gdi）：重复「重建网段方块 → 逐个标为扫描中」，复现扫描期的真实对象流转。
    /// 若旧 Chip 没被 Dispose，每轮会稳定多出「方块数」个窗口句柄（突变测试实测 100 轮 +769）。
    /// </summary>
    internal void AuditRebuildPlan(int times)
    {
        _chkCommon.Checked = true;      // 保证有方块可重建
        for (int i = 0; i < times; i++)
        {
            UpdatePlan();
            foreach (var s in _subnetChips.Keys.ToList()) MarkChip(s, ChipState.Scanning);
        }
    }

    /// <summary>仅供界面验证：注入演示数据，不发起任何网络访问。</summary>
    internal void InjectDemo()
    {
        var nic = _cmbNic.SelectedItem as NicInfo;
        var subnets = nic == null ? new List<string>() : ArpEngine.SubnetsOf(nic).ToList();
        if (subnets.Count > 0)
        {
            MarkChip(subnets[0], ChipState.Scanning);
            SetCurrent($"{subnets[0]}.x  （第 1/{Math.Max(1, subnets.Count)} 个）");
        }
        AddHit("192.168.1.37", "AC:DE:48:00:11:22", "设备通电自报");
        AddHit("192.168.1.128", "00:1B:44:11:3A:B7", "主动扫描", 12);
        AddHit("192.168.1.200", "B8:27:EB:4C:91:0F", "主动扫描", 47);
        AddHit("192.168.1.1", "D8:47:32:5A:1E:09", "系统地址表");
        _progress.Value = 62;
    }

    // ==================== UI 构建 ====================
    private void BuildUi()
    {
        // Dock=Top 而非 Fill：高度由内容需求决定。客户区不够高时根容器保持需求高度，
        // 由 Form.AutoScroll 出滚动条——这样结果区不会被压扁（C06 的根因是 Fill + 钳制的最小尺寸）。
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(20, 18, 20, 16),
            BackColor = Theme.Bg,
        };
        _root = root;
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 标题区
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 网卡
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 两个方法
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 网段看板
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 结果 + 过程（吸收剩余高度）
        Controls.Add(root);

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildNicCard(), 0, 1);
        root.Controls.Add(BuildMethods(), 0, 2);
        root.Controls.Add(BuildBoard(), 0, 3);
        root.Controls.Add(BuildResultCard(), 0, 4);

        // 扫描中禁止改配置：后台用启动时的 nic/subnets 快照，UI 换配置会导致进度与实扫对象脱节
        _chkCurrent.CheckedChanged += (_, _) => { if (!_busy) UpdatePlan(); };
        _chkCommon.CheckedChanged += (_, _) => { if (!_busy) UpdatePlan(); };
        // 输入框逐字符重建 chip 会有明显迟滞（每键一批控件 Dispose+新建），150ms 静默后再刷（审核 C38）。
        // 勾选/换网卡是离散动作，保持立即刷新。
        _planDebounce.Interval = 150;
        _planDebounce.Tick += (_, _) => { _planDebounce.Stop(); if (!_busy) UpdatePlan(); };
        _clearDisarmTimer.Tick += (_, _) =>
        {
            _clearDisarmTimer.Stop();
            _clearArmedUntil = DateTime.MinValue;
            _btnClearHits.Text = ClearLabel;
        };
        _txtCustom.TextChanged += (_, _) =>
        {
            if (_busy) return;
            _planDebounce.Stop();
            _planDebounce.Start();
        };
        _cmbNic.SelectedIndexChanged += (_, _) => { UpdateNicInfo(); if (!_busy) UpdatePlan(); };

        SyncRootHeight();
    }

    /// <summary>
    /// 根容器高度 = max(内容需求, 客户区高)。客户区小于需求时保持需求高度，
    /// 由 Form.AutoScroll 提供滚动条——绝不压缩内容（压缩会让结果区塌成不可用）。
    /// </summary>
    private void SyncRootHeight()
    {
        if (_root is null || _root.IsDisposed || _rootHeightBusy) return;
        _rootHeightBusy = true;
        try
        {
            int need = (int)(RequiredContentHeight * _scale);
            int avail = ClientSize.Height;
            int h = Math.Max(need, avail);
            if (_root.Height != h) _root.Height = h;
        }
        finally { _rootHeightBusy = false; }
    }

    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0, 0, 0, 18),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var branding = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Bg, Margin = new Padding(0),
        };
        branding.Controls.Add(new LogoMark { Margin = new Padding(0, 2, 14, 0) });

        // 标题区两行：第一行是主标题 + 版本 + 入口，第二行一句话说明用途（信息架构完整）
        // 用 TableLayoutPanel 而非嵌套 FlowLayoutPanel：后者在多尺寸下 AutoSize 高度算不准，会与副标题重叠/溢出
        var titleCol = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Bg, Margin = new Padding(0, 2, 0, 0),
        };
        titleCol.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        titleCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        titleCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var titleRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Bg, Margin = new Padding(0),
        };
        _lblTitle.Text = "传感器 IP 查找器";
        _lblTitle.Font = Theme.H1;
        _lblTitle.ForeColor = Theme.TextPrimary;
        _lblTitle.AutoSize = true;
        _lblTitle.Margin = new Padding(0);
        _lblTitle.Cursor = Cursors.Hand;                 // 暗示可点（彩蛋）
        _lblTitle.Click += Title_Click;
        titleRow.Controls.Add(_lblTitle);

        // 版本号常驻标题旁，便于截图/工单追溯
        var ver = typeof(MainForm).Assembly.GetName().Version;
        _lblVersion.Text = $"v{ver?.Major}.{ver?.Minor}.{ver?.Build}";
        _lblVersion.Font = Theme.Small;
        _lblVersion.BackColor = Theme.AccentSoft;
        _lblVersion.ForeColor = Theme.Accent;
        _lblVersion.Margin = new Padding(10, 7, 0, 0);
        titleRow.Controls.Add(_lblVersion);

        // 更新历史入口默认隐藏，连点标题 3 次后显示
        _btnHistory.Text = "更新历史";
        _btnHistory.Kind = BtnKind.Ghost;
        _btnHistory.Visible = false;
        _btnHistory.Margin = new Padding(10, 3, 0, 0);
        _btnHistory.Click += (_, _) => ChangelogView.Show(this, modal: true, PrimaryDpiScale());
        titleRow.Controls.Add(_btnHistory);

        titleCol.Controls.Add(titleRow, 0, 0);
        titleCol.Controls.Add(new Label
        {
            Text = "网线直连传感器，几秒内找出它当前的 IP",
            Font = Theme.Small, ForeColor = Theme.TextTertiary,
            AutoSize = true, Margin = new Padding(3, 2, 0, 0),
        }, 0, 1);

        branding.Controls.Add(titleCol);
        header.Controls.Add(branding, 0, 0);

        _lblAdmin.Font = Theme.SmallBold;
        _lblAdmin.Margin = new Padding(0, 10, 0, 0);
        _lblAdmin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        // 提权入口：非管理员时可 Tab 聚焦 + Enter 触发；已是管理员时没有动作，就不该占 Tab 序列（审核 V19）
        _lblAdmin.Interactive = !ArpEngine.IsAdmin();
        _lblAdmin.Click += (_, _) => { if (!ArpEngine.IsAdmin() && !_busy && !_startupCleaning) Elevate(); };
        header.Controls.Add(_lblAdmin, 1, 0);

        return header;
    }

    private Control BuildNicCard()
    {
        var card = new Card { Margin = new Padding(0, 0, 0, 16), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        var body = new TableLayoutPanel
        {
            ColumnCount = 4, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, BackColor = Theme.Surface, Margin = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        body.Controls.Add(new Label
        {
            Text = "网卡", Font = Theme.BodyBold, ForeColor = Theme.TextPrimary,
            AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 12, 0),
        }, 0, 0);

        _cmbNic.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbNic.Font = Theme.Body;
        _cmbNic.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _cmbNic.Margin = new Padding(0, 0, 12, 0);
        body.Controls.Add(_cmbNic, 1, 0);

        _lblNicInfo.AutoSize = false;
        _lblNicInfo.AutoEllipsis = true;
        _lblNicInfo.Font = Theme.Small;
        _lblNicInfo.ForeColor = Theme.TextTertiary;
        _lblNicInfo.TextAlign = ContentAlignment.MiddleLeft;
        _lblNicInfo.Size = new Size(360, 28);
        _lblNicInfo.Anchor = AnchorStyles.Left;
        _lblNicInfo.Margin = new Padding(0, 0, 10, 0);
        body.Controls.Add(_lblNicInfo, 2, 0);

        StyleButton(_btnRefresh, "刷新网卡");
        _btnRefresh.Margin = new Padding(0);
        // 扫描中途刷新会把网卡列表连选中项一起换掉：正在扫的 nic 对象、进度方块、计划文本全部脱节
        _btnRefresh.Click += (_, _) =>
        {
            if (_busy || _quickBusy) { Log("扫描/监听或临时地址操作进行中，先等结束再刷新网卡。"); return; }
            RefreshNics();
        };
        body.Controls.Add(_btnRefresh, 3, 0);

        card.Controls.Add(body);
        return card;
    }

    private Control BuildMethods()
    {
        var methods = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0, 0, 0, 16),
        };
        methods.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        methods.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        methods.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 两张卡等高（审核 V21），但高度必须由较高的真实内容决定（审核 UI-C）：
        // 原实现关掉 AutoFit 后放在 AutoSize 行里 + Dock=Fill，实测稳定撑到 500px（卡内只有 220/240px），
        // 首屏被白白吃掉约 250px。改为按卡内 body 的首选高度 + 内边距算自然高度，两卡取大者。
        var listenCard = (Card)BuildListenCard();
        var scanCard = (Card)BuildScanCard();
        int needHeight = 0;
        foreach (var c in new[] { listenCard, scanCard })
        {
            c.AutoFitHeight = false;
            c.Dock = DockStyle.Top;            // 不用 Fill：AutoSize 表格里的 Fill 子控件会把行高撑得不可控
            var inner = c.Controls.Count > 0 ? c.Controls[0] : null;
            int h = (inner?.PreferredSize.Height ?? 0) + c.Padding.Top + c.Padding.Bottom;
            needHeight = Math.Max(needHeight, h);
        }
        foreach (var c in new[] { listenCard, scanCard }) c.Height = Math.Max(needHeight, 120);
        methods.Controls.Add(listenCard, 0, 0);
        methods.Controls.Add(scanCard, 1, 0);
        return methods;
    }

    private Control BuildListenCard()
    {
        var card = new Card { AccentStrip = Theme.Accent, Margin = new Padding(0, 0, 5, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        var body = NewBody(5);

        body.Controls.Add(StepHeader("1", "听设备自报", "推荐", Theme.SuccessSoft, Theme.Success), 0, 0);
        body.Controls.Add(Desc("点「开始监听」，然后把传感器断电 10 秒再通电。设备通电时会主动喊出自己的地址。"), 0, 1);

        StyleButton(_btnListen, "开始监听", BtnKind.Primary);
        _btnListen.Margin = new Padding(0, 4, 8, 0);
        _btnListen.Click += BtnListen_Click;
        StyleButton(_btnDump, "看当前地址表");
        _btnDump.Margin = new Padding(0, 4, 0, 0);
        _btnDump.Click += BtnDump_Click;
        body.Controls.Add(BtnRow(_btnListen, _btnDump), 0, 2);

        body.Controls.Add(Desc("听不到？用右边的方法 2 直接扫网段。"), 0, 3);
        body.Controls.Add(InfoBlock("这个方法不用管理员权限，也不会改动电脑的网络设置。"), 0, 4);

        card.Controls.Add(body);
        return card;
    }

    private Control BuildScanCard()
    {
        var card = new Card { Margin = new Padding(5, 0, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        var body = NewBody(6);

        body.Controls.Add(StepHeader("2", "主动扫描网段", null, Color.Empty, Color.Empty), 0, 0);

        _chkCurrent.Text = "扫当前网段";
        _chkCurrent.Checked = true;
        _chkCurrent.AutoSize = true;
        _chkCurrent.Font = Theme.Body;
        _chkCurrent.ForeColor = Theme.TextPrimary;
        _chkCurrent.BackColor = Theme.Surface;
        _chkCurrent.Margin = new Padding(0, 0, 18, 0);
        _chkCurrent.Padding = new Padding(0, 2, 0, 0);

        _chkCommon.Text = "扫常见网段（需管理员）";
        _chkCommon.Checked = true;
        _chkCommon.AutoSize = true;
        _chkCommon.Font = Theme.Body;
        _chkCommon.ForeColor = Theme.TextPrimary;
        _chkCommon.BackColor = Theme.Surface;
        _chkCommon.Padding = new Padding(0, 2, 0, 0);
        body.Controls.Add(BtnRow(_chkCurrent, _chkCommon), 0, 1);

        var customRow = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight, BackColor = Theme.Surface, Margin = new Padding(0, 4, 0, 0),
        };
        customRow.Controls.Add(new Label
        {
            Text = "补充网段", Font = Theme.Small, ForeColor = Theme.TextSecondary,
            AutoSize = true, Margin = new Padding(0, 8, 8, 0),
        });
        _txtCustom.Width = 220;
        _txtCustom.Font = Theme.Body;
        _txtCustom.BorderStyle = BorderStyle.FixedSingle;
        _txtCustom.PlaceholderText = "例 192.168.20,10.5.7";
        _txtCustom.Margin = new Padding(0, 2, 0, 0);
        customRow.Controls.Add(_txtCustom);
        body.Controls.Add(customRow, 0, 2);

        _lblPlan.AutoSize = true;
        _lblPlan.Font = Theme.Small;
        _lblPlan.ForeColor = Theme.TextTertiary;
        _lblPlan.Margin = new Padding(0, 6, 10, 0);

        _lblCurrent.Font = Theme.Large;
        _lblCurrent.ForeColor = Theme.Accent;
        _lblCurrent.BackColor = Theme.AccentSoft;
        _lblCurrent.Margin = new Padding(0, 2, 0, 0);
        _lblCurrent.Text = "当前网段：未开始";

        var statusRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = true,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 4, 0, 0),
        };
        statusRow.Controls.Add(_lblPlan);
        statusRow.Controls.Add(_lblCurrent);
        // 长扫描只给百分比会像"卡住"，这里补分子/分母；固定宽度避免每 40 个地址就推挤一次布局
        _lblScanned.AutoSize = false;
        // 按最坏情况文案实测宽度（字体已随 DPI 缩放）：四位数总量 + 三位数在问，210 会截断（审核 V21）
        int scannedW = TextRenderer.MeasureText("已扫 1023/2530（128 个在问）", Theme.Small).Width + 10;
        _lblScanned.Size = new Size(Math.Max(210, scannedW), 24);
        _lblScanned.Font = Theme.Small;
        _lblScanned.ForeColor = Theme.TextSecondary;
        _lblScanned.TextAlign = ContentAlignment.MiddleLeft;
        _lblScanned.Margin = new Padding(10, 4, 0, 0);
        _lblScanned.Text = "";
        statusRow.Controls.Add(_lblScanned);
        body.Controls.Add(statusRow, 0, 3);

        StyleButton(_btnScan, "开始扫描", BtnKind.Primary);
        _btnScan.Margin = new Padding(0, 8, 8, 0);
        _btnScan.Click += BtnScan_Click;
        StyleButton(_btnStop, "停止", BtnKind.Danger);
        _btnStop.Enabled = false;
        _btnStop.Margin = new Padding(0, 8, 0, 0);
        _btnStop.Click += (_, _) => _cts?.Cancel();
        body.Controls.Add(BtnRow(_btnScan, _btnStop), 0, 4);

        _progress.Dock = DockStyle.Top;
        _progress.Height = 8;
        _progress.Margin = new Padding(0, 10, 0, 0);
        body.Controls.Add(_progress, 0, 5);

        card.Controls.Add(body);
        return card;
    }

    private Control BuildBoard()
    {
        var card = new Card { Margin = new Padding(0, 0, 0, 16), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        var body = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, BackColor = Theme.Surface, Margin = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var titleRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 4),
        };
        titleRow.Controls.Add(new Label
        {
            Text = "网段进度", Font = Theme.SectionTitle, ForeColor = Theme.TextPrimary,
            AutoSize = true, Margin = new Padding(0, 2, 10, 0),
        });
        // 图例必须与方块实际显示一致（符号 + 颜色双通道；审核 V19 / UI-B）。
        // 原右侧「深绿方块 = …」与图例重复，去掉把宽度让给新增的已扫/跳过两种状态。
        titleRow.Controls.Add(LegendDot("待扫", Theme.SurfaceAlt, Theme.TextSecondary));
        titleRow.Controls.Add(LegendDot("… 正在扫", Theme.WarningSoft, Theme.Warning));
        titleRow.Controls.Add(LegendDot("· 已扫无设备", Theme.SurfaceAlt, Theme.TextSecondary));
        titleRow.Controls.Add(LegendDot("× 跳过", Theme.SurfaceAlt, Theme.Danger));
        titleRow.Controls.Add(LegendDot("✓ 找到设备", Theme.Success, Theme.TextInverse));
        body.Controls.Add(titleRow, 0, 0);

        _flowBoard.FlowDirection = FlowDirection.LeftToRight;
        _flowBoard.WrapContents = true;
        _flowBoard.AutoSize = true;
        _flowBoard.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _flowBoard.BackColor = Theme.Surface;
        _flowBoard.Dock = DockStyle.Top;
        _flowBoard.Margin = new Padding(0);
        body.Controls.Add(_flowBoard, 0, 1);
        body.SetColumnSpan(_flowBoard, 2);

        card.Controls.Add(body);
        card.SizeChanged += (_, _) => SyncBoardWidth(card);
        return card;
    }

    private void SyncBoardWidth(Card card)
    {
        int w = Math.Max(120, card.ClientSize.Width - card.Padding.Horizontal);
        if (_flowBoard.MinimumSize.Width == w && _flowBoard.MaximumSize.Width == w) return;
        _flowBoard.MinimumSize = new Size(w, 0);
        _flowBoard.MaximumSize = new Size(w, 0);
    }

    private Control BuildResultCard()
    {
        // 核心输出卡片：左侧蓝色强调条标记「这是本程序的主角」
        var card = new Card { Dock = DockStyle.Fill, AutoFitHeight = false, AccentStrip = Theme.Accent };

        var body = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 4, Dock = DockStyle.Fill,
            BackColor = Theme.Surface, Margin = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 45));   // 空状态：表格只放两行提示即可，其余高度让给过程说明
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        _resultBody = body;

        var titleRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 8),
        };
        titleRow.Controls.Add(new Label
        {
            Text = "找到的设备", Font = Theme.SectionTitle, ForeColor = Theme.TextPrimary,
            AutoSize = true, Margin = new Padding(0, 3, 10, 0),
        });
        _badgeCount.Font = Theme.BodyBold;
        _badgeCount.Text = "0 条";
        _badgeCount.ForeColor = Theme.TextTertiary;
        _badgeCount.BackColor = Theme.SurfaceAlt;
        _badgeCount.Margin = new Padding(0, 2, 0, 0);
        titleRow.Controls.Add(_badgeCount);
        // 双击复制/点表头排序都是"存在但没人知道"的功能，这里明写出来（原先零提示）
        titleRow.Controls.Add(new Label
        {
            Text = "双击复制 · 点表头排序", Font = Theme.Small, ForeColor = Theme.TextTertiary,
            AutoSize = true, Margin = new Padding(10, 6, 0, 0),
        });
        body.Controls.Add(titleRow, 0, 0);

        var actions = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0), Anchor = AnchorStyles.Right | AnchorStyles.Top,
        };
        StyleButton(_btnCopy, "复制 IP");
        _btnCopy.Margin = new Padding(0, 0, 6, 0);
        _btnCopy.Click += (_, _) => CopyIp();
        StyleButton(_btnSet, "设为同网段");
        _btnSet.Margin = new Padding(0, 0, 6, 0);
        _btnSet.Click += BtnSet_Click;
        StyleButton(_btnUndo, "撤销临时地址");
        _btnUndo.Margin = new Padding(0, 0, 6, 0);
        _btnUndo.Click += BtnUndo_Click;
        StyleButton(_btnWeb, "打开网页");
        _btnWeb.Click += BtnWeb_Click;
        StyleButton(_btnClearHits, "清空结果", BtnKind.GhostDanger);
        _btnClearHits.Margin = new Padding(6, 0, 0, 0);
        _btnClearHits.Click += BtnClearHits_Click;
        _tip.SetToolTip(_btnClearHits, "清空结果列表（不影响已加的临时地址，也不影响日志）。需连点两次确认。");
        actions.Controls.Add(_btnCopy);
        actions.Controls.Add(_btnSet);
        actions.Controls.Add(_btnUndo);
        actions.Controls.Add(_btnWeb);
        actions.Controls.Add(_btnClearHits);
        body.Controls.Add(actions, 1, 0);

        var gridHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = new Padding(0) };

        _grid.Dock = DockStyle.Fill;
        _grid.AutoGenerateColumns = false;
        _grid.ReadOnly = true;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.BackgroundColor = Theme.Surface;
        _grid.BorderStyle = BorderStyle.None;
        _grid.RowHeadersVisible = false;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.MultiSelect = false;
        _grid.Font = Theme.GridBody;                 // 核心数据：10pt，比正文大一档
        _grid.GridColor = Theme.BorderSoft;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersHeight = 40;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.RowTemplate.Height = 38;               // 行高 32→38，行间不再糊在一起

        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.SurfaceAlt;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.TextPrimary;   // 表头不再灰扑扑
        _grid.ColumnHeadersDefaultCellStyle.Font = Theme.GridHeader;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.SurfaceAlt;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Theme.TextPrimary;
        _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(10, 0, 0, 0);

        _grid.DefaultCellStyle.BackColor = Theme.Surface;
        _grid.DefaultCellStyle.ForeColor = Theme.TextPrimary;
        _grid.DefaultCellStyle.SelectionBackColor = Theme.AccentSoft;
        _grid.DefaultCellStyle.SelectionForeColor = Theme.TextPrimary;
        _grid.DefaultCellStyle.Padding = new Padding(10, 0, 0, 0);
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Theme.SurfaceAlt;  // 斑马纹加深一档，便于横向读行

        // IP 是第一眼要找的信息，权重必须高于 MAC（原先 MAC 反而更宽）
        AddColumn("Ip", "IP 地址", 24, 165);
        AddColumn("Subnet", "网段", 12, 105);
        AddColumn("Mac", "MAC 地址", 18, 150);
        AddColumn("Source", "来源", 17, 135);
        AddColumn("Latency", "响应 ms", 8, 78);
        AddColumn("Vendor", "厂商", 21, 150);

        // 列级主次：IP 等宽加粗=第一眼要找的；MAC 等宽便于逐字符比对；其余降为辅助信息
        _grid.Columns["Ip"]!.DefaultCellStyle.Font = Theme.MonoBold;
        _grid.Columns["Mac"]!.DefaultCellStyle.Font = Theme.Mono;
        _grid.Columns["Subnet"]!.DefaultCellStyle.ForeColor = Theme.TextSecondary;
        _grid.Columns["Vendor"]!.DefaultCellStyle.ForeColor = Theme.TextSecondary;
        _grid.Columns["Latency"]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;

        // 来源语义着色：通电自报=绿色加粗（最可信的发现方式）；系统地址表=灰（弱证据）
        _grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var prop = _grid.Columns[e.ColumnIndex].DataPropertyName;
            if (prop == "Source")
            {
                var s = e.Value as string ?? "";
                if (s.StartsWith("设备"))
                {
                    e.CellStyle!.ForeColor = Theme.Success;
                    e.CellStyle.Font = Theme.GridBodyBold;
                }
                else
                {
                    e.CellStyle!.ForeColor = s == "系统地址表" ? Theme.TextTertiary : Theme.TextSecondary;
                }
            }
            else if (prop == "Latency")
            {
                e.CellStyle!.ForeColor = (e.Value as string) == "-" ? Theme.TextTertiary : Theme.TextSecondary;
            }
        };

        _grid.DataSource = _hits;
        _grid.CellDoubleClick += (_, _) => CopyIp();

        // 列头语义说明：来源/响应/厂商的含义不是自明的，现场排障时需要能查到
        _grid.Columns["Source"]!.HeaderCell.ToolTipText = "怎么发现这条记录的：主动扫描 = 本机逐个问；疑似通电自报 = 监听期间新出现的邻居；系统地址表 = 从本机 ARP 缓存读出";
        _grid.Columns["Latency"]!.HeaderCell.ToolTipText = "ARP 响应耗时（毫秒）。显示「-」表示不是主动探测得到的，没有计时";
        _grid.Columns["Vendor"]!.HeaderCell.ToolTipText = "由 MAC 前三字节查厂商标识库；显示「未知厂商」表示库里没有该前缀，不代表设备有问题";
        _grid.Columns["Mac"]!.HeaderCell.ToolTipText = "设备网卡物理地址，可用来和传感器外壳标签比对";
        _grid.Columns["Subnet"]!.HeaderCell.ToolTipText = "该 IP 所属的 /24 网段";

        // 单元格被省略号截断时，悬停给出完整内容（原先全项目 0 个 ToolTip，截断后信息不可达）。
        // 只在**确实被截断**时才设：原来每格都弹，短值也弹，噪音把真正需要看的那条淹掉（审核 V12）。
        _grid.CellMouseEnter += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var cell = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
            var text = cell.Value as string ?? "";
            if (text.Length == 0) { cell.ToolTipText = ""; return; }
            var font = cell.InheritedStyle?.Font ?? _grid.Font;
            int avail = cell.Size.Width - 8;      // 扣掉单元格内边距
            int need = TextRenderer.MeasureText(text, font).Width;
            cell.ToolTipText = need > avail ? text : "";
        };

        // 排序：BindingList 不支持自动排序，改为手动排序 + 自己画排序箭头
        foreach (DataGridViewColumn c in _grid.Columns) c.SortMode = DataGridViewColumnSortMode.Programmatic;
        _grid.ColumnHeaderMouseClick += (_, e) => SortByColumn(e.ColumnIndex);
        _grid.SelectionChanged += (_, _) => RefreshActions();   // 选中行变化 → 命令可用性（审核 UI-F）

        _emptyState.Dock = DockStyle.Fill;
        _emptyState.TextAlign = ContentAlignment.MiddleCenter;
        _emptyState.Font = Theme.EmptyState;
        _emptyState.ForeColor = Theme.TextSecondary;
        _emptyState.BackColor = Theme.Surface;
        _emptyState.Text = "还没有找到设备\r\n点上方「开始扫描」，或先用「开始监听」等设备通电自报";

        gridHost.Controls.Add(_grid);
        gridHost.Controls.Add(_emptyState);
        _emptyState.BringToFront();

        body.Controls.Add(gridHost, 0, 1);
        body.SetColumnSpan(gridHost, 2);

        var logTitle = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 8, 0, 4),   // 与上方结果区拉开，但不挤占日志高度
        };
        logTitle.Controls.Add(new Label
        {
            Text = "过程说明", Font = Theme.H2, ForeColor = Theme.TextPrimary,
            AutoSize = true, Margin = new Padding(0, 0, 10, 0),
        });
        logTitle.Controls.Add(new Label
        {
            Text = "出问题先看这里", Font = Theme.Body, ForeColor = Theme.TextSecondary,
            AutoSize = true, Margin = new Padding(0, 4, 0, 0),
        });
        // 现场排障要把过程说明贴进工单，读者权限只读不能复制时很麻烦
        StyleButton(_btnCopyLog, "复制日志", BtnKind.Ghost);
        _btnCopyLog.Size = new Size(88, 28);
        _btnCopyLog.Margin = new Padding(8, 2, 0, 0);
        _btnCopyLog.Click += (_, _) => CopyLog();
        logTitle.Controls.Add(_btnCopyLog);
        body.Controls.Add(logTitle, 0, 2);

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BackColor = Theme.SurfaceSunken;
        _log.ForeColor = Theme.TextPrimary;
        _log.BorderStyle = BorderStyle.None;
        _log.Font = Theme.LogMono;                       // 9→9.5pt，行高更舒朗
        _log.Dock = DockStyle.Fill;
        _log.MinimumSize = new Size(0, 130);              // 至少容纳启动 5 行日志 + 内边距 + 余量，默认无滚动条
        _log.Margin = new Padding(0);
        _log.Padding = new Padding(8, 6, 8, 6);           // 文字不贴边
        _log.SizeChanged += (_, _) => UpdateLogScrollBar(); // 尺寸变化后重算是否真的需要滚动条
        body.Controls.Add(_log, 0, 3);
        body.SetColumnSpan(_log, 2);

        card.Controls.Add(body);
        return card;
    }

    // 注：旧的 BuildLogCard() 已删除——从未被调用，且其中 _log.Font=Mono/Height=42 与
    // BuildResultCard 里实际生效的 LogMono/动态配比冲突，留存只会误导维护。

    private static TableLayoutPanel NewBody(int rows)
    {
        var body = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = rows, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, BackColor = Theme.Surface, Margin = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows; i++) body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        return body;
    }

    private static FlowLayoutPanel StepHeader(string no, string title, string? badge, Color badgeBack, Color badgeFore)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 8),
        };
        var num = new Chip
        {
            Text = no, Font = Theme.SmallBold, ForeColor = Theme.AccentText, BackColor = Theme.AccentSoft,
            Margin = new Padding(0, 0, 8, 0),
        };
        row.Controls.Add(num);
        row.Controls.Add(new Label
        {
            Text = title, Font = Theme.H2, ForeColor = Theme.TextPrimary,
            AutoSize = true, Margin = new Padding(0, 3, 8, 0),
        });
        if (badge != null)
        {
            row.Controls.Add(new Chip
            {
                Text = badge, Font = Theme.SmallBold, ForeColor = badgeFore, BackColor = badgeBack,
                Margin = new Padding(0, 2, 0, 0),
            });
        }
        return row;
    }

    private static Control InfoBlock(string text)
    {
        var box = new Card
        {
            Padding = new Padding(12, 9, 12, 9),
            SurfaceColor = Theme.SurfaceAlt,
            BorderColor = Theme.SurfaceAlt,
            Radius = 9,
            Margin = new Padding(0, 10, 0, 0),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        // 原先固定 Height=52 + Label Dock=Fill/AutoSize=false：文字超过一行宽度就被裁掉
        //（实测「…网络设」缺字）。改为 Label 跟随卡片宽度自动换行，卡片高度按内容自适应。
        var lbl = new Label
        {
            Text = text, Font = Theme.Small, ForeColor = Theme.TextSecondary,
            AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0),
        };
        box.Controls.Add(lbl);
        box.Layout += (_, _) =>
        {
            int w = Math.Max(80, box.ClientSize.Width - box.Padding.Horizontal);
            if (lbl.MaximumSize.Width != w) lbl.MaximumSize = new Size(w, 0);
        };
        // Label 换行后高度变化必须通知卡片重算，否则文字溢出卡片底边被裁（实测「网络设置。」被切掉）
        lbl.SizeChanged += (_, _) => box.PerformLayout();
        return box;
    }

    private static Label Desc(string text) => new()
    {
        Text = text, Font = Theme.Body, ForeColor = Theme.TextSecondary,
        AutoSize = true, Margin = new Padding(0, 0, 0, 4),
    };

    private static FlowLayoutPanel BtnRow(params Control[] items)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = true,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0),
        };
        row.Controls.AddRange(items);
        return row;
    }

    private static Control LegendDot(string text, Color back, Color fore)
    {
        var wrap = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface, Margin = new Padding(0, 0, 10, 0),
        };
        wrap.Controls.Add(new Chip { Text = "■", Font = Theme.LegendGlyph, BackColor = back, ForeColor = fore, Margin = new Padding(0, 1, 5, 0) });
        wrap.Controls.Add(new Label
        {
            Text = text, Font = Theme.Body, ForeColor = Theme.TextSecondary,
            AutoSize = true, Margin = new Padding(0, 2, 0, 0),
        });
        return wrap;
    }

    private void AddColumn(string prop, string head, int weight, int minWidth)
    {
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = prop,
            DataPropertyName = prop,
            HeaderText = head,
            FillWeight = weight,
            MinimumWidth = minWidth,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            Resizable = DataGridViewTriState.True,
        });
    }

    private static void StyleButton(Button b, string text, BtnKind kind = BtnKind.Secondary)
    {
        b.Text = text;
        if (b is RoundedButton rb) rb.Kind = kind;
        b.Cursor = Cursors.Hand;
    }

    private static RoundedButton MakeButton(string text, BtnKind kind = BtnKind.Secondary)
    {
        var b = new RoundedButton();
        StyleButton(b, text, kind);
        return b;
    }

    // ==================== 显示层刷新 ====================
    private void UpdateNicInfo()
    {
        if (_lblNicInfo.IsDisposed) return;
        if (_cmbNic.SelectedItem is NicInfo n)
        {
            var ips = n.Ipv4.Length == 0 ? "无 IPv4" : string.Join(" · ", n.Ipv4);
            var text = $"{n.Description} · {ips} · 接口 {n.Index}";
            _lblNicInfo.Text = text;
            // 该行宽度有限、必被省略号截断，完整信息只能靠悬停看到
            _tip.SetToolTip(_lblNicInfo, $"网卡：{n.Name}\n描述：{n.Description}\nIPv4：{ips}\n接口索引：{n.Index}");

            // 口径提示：只按 /24 建模、只发现 IPv4（审核 V25）。同一块网卡只在换选时提示一次，不刷屏。
            if (n.IsNot24)
                Log($"提示：「{n.Name}」的掩码是 {n.Mask}，本工具只按 /24 扫一个网段，" +
                    "掩码不是 /24 时可能扫不全或扫到网段外。");
            if (n.HasIpv6)
                Log($"提示：「{n.Name}」有 IPv6 地址，但本工具只发现 IPv4 设备，纯 IPv6 的传感器在这里看不到。");
        }
        else { _lblNicInfo.Text = ""; _tip.SetToolTip(_lblNicInfo, ""); }
    }

    /// <summary>
    /// 命令可用性集中刷新（审核 UI-F）：没选中行时「复制 / 设为同网段 / 打开网页」不可点，
    /// 没有临时地址时「撤销」不可点，无结果时「清空结果」不可点——避免点了只弹无意义提示。
    /// 忙碌 / 启动清理 / 快速操作在途期间一律禁用会动地址或结果集的命令。
    /// </summary>
    private void RefreshActions()
    {
        if (_btnCopy.IsDisposed || _btnUndo.IsDisposed || _grid.IsDisposed) return;
        bool sel = _grid.CurrentRow?.DataBoundItem is HitRow;
        bool idle = !_busy && !_quickBusy && !_startupCleaning;
        _btnCopy.Enabled = sel && idle;
        _btnSet.Enabled = sel && idle;
        _btnWeb.Enabled = sel && idle;
        _btnUndo.Enabled = _addedIps.Count > 0 && idle;
        _btnClearHits.Enabled = _hits.Count > 0 && !_busy && !_startupCleaning;
    }

    internal (bool Copy, bool Set, bool Web, bool Undo, bool Clear) AuditActions =>
        (_btnCopy.Enabled, _btnSet.Enabled, _btnWeb.Enabled, _btnUndo.Enabled, _btnClearHits.Enabled);

    internal void AuditRefreshActions() => RefreshActions();

    internal void AuditSelectFirstRow()
    {
        if (_grid.Rows.Count == 0) return;
        _grid.CurrentCell = _grid.Rows[0].Cells[0];
        _grid.Rows[0].Selected = true;
    }

    private void UpdateHitCount()
    {
        Ui(() =>
        {
            if (_badgeCount.IsDisposed) return;
            _badgeCount.Text = $"{_hits.Count} 条";
            _badgeCount.BackColor = _hits.Count > 0 ? Theme.SuccessSoft : Theme.SurfaceAlt;
            _badgeCount.ForeColor = _hits.Count > 0 ? Theme.Success : Theme.TextTertiary;
            if (!_emptyState.IsDisposed) _emptyState.Visible = _hits.Count == 0;
            // 空状态没数据可看，把空间让给过程说明；有数据后表格优先
            if (_resultBody != null && !_resultBody.IsDisposed)
            {
                bool empty = _hits.Count == 0;
                int gridPct = empty ? 45 : 72;
                if (_resultBody.RowStyles[1].Height != gridPct)
                {
                    _resultBody.RowStyles[1].Height = gridPct;
                    _resultBody.RowStyles[3].Height = 100 - gridPct;
                }
            }
            RefreshActions();
        });
    }

    private void Ui(Action a)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            // 句柄未创建（构造期）时同步执行，否则 UpdatePlan 等初始化动作会被丢弃
            if (!IsHandleCreated) { a(); return; }
            // 投递时窗口还活着，不代表执行时还活着：BeginInvoke 排进消息队列后用户关窗，
            // 回调仍会执行，此时碰任何控件都是「访问已释放对象」（审核 C25）。执行端必须再守一次。
            if (InvokeRequired) BeginInvoke(new Action(() => RunGuarded(a)));
            else RunGuarded(a);
        }
        catch (ObjectDisposedException) { /* 窗口正在关闭，属预期 */ }
        catch (InvalidOperationException) { /* 句柄已释放，属预期 */ }
        catch (Exception ex)
        {
            // Trace 在 Debug/Release 均保留（Debug.WriteLine 在 Release 会被编译剔除）
            System.Diagnostics.Trace.WriteLine($"[Ui] {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>回调真正执行时的守卫：窗口已关就直接丢弃，控件已释放就吞掉（这是关窗竞态的正常结局，不是 bug）。</summary>
    private void RunGuarded(Action a)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { a(); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct SCROLLINFO
    {
        public uint cbSize; public uint fMask;
        public int nMin, nMax, nPage, nPos, nTrackPos;
    }
    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(IntPtr hWnd, int bar, ref SCROLLINFO si);

    private const int EM_GETFIRSTVISIBLELINE = 0xCE;
    private const int EM_LINESCROLL = 0xB6;
    private const int SB_VERT = 1;
    private const uint SIF_ALL = 0x17;

    private void Log(string msg) => Ui(() =>
    {
        // 用户已上翻查看历史时不再自动跟随，否则每条新日志都会把视图拉回底部（扫描期无法阅读历史）
        int first = GetFirstVisibleLine();
        bool atBottom = IsLogAtBottom();

        int selStart = _log.SelectionStart, selLen = _log.SelectionLength;   // 追加会清掉选区，先记下（审核 V18）
        TrimLogIfNeeded(atBottom);
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        if (selLen > 0 && selStart + selLen <= _log.TextLength) _log.Select(selStart, selLen);

        if (atBottom)
        {
            _log.SelectionStart = _log.TextLength;
            _log.ScrollToCaret();
        }
        else
        {
            // 关键：AppendText 自身会把视图拉到末尾（WinForms 行为），仅"不调用 ScrollToCaret"无效，
            // 必须按首可见行的差值把视野滚回用户原来看的位置。
            int nowFirst = GetFirstVisibleLine();
            if (nowFirst != first)
                SendMessage(_log.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(first - nowFirst));
        }
        UpdateLogScrollBar(atBottom);
    });

    private int GetFirstVisibleLine() =>
        _log.IsHandleCreated ? (int)SendMessage(_log.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero) : 0;

    /// <summary>
    /// 日志长度上限。不裁的话 TextBox 越大重绘越慢，扫十几分钟后界面明显掉帧（审核 C36）。
    /// 只在「视图停在底部」时裁：用户正在上翻看历史时裁掉头部会把他正在读的内容抽走。
    /// 一次裁到 150k 而不是裁到刚好 200k，避免每条日志都做一次 O(n) 的整体搬移。
    /// </summary>
    private void TrimLogIfNeeded(bool atBottom)
    {
        const int MaxLogChars = 200_000, TrimTo = 150_000;
        if (!atBottom || _log.TextLength <= MaxLogChars) return;
        // 选区按「距末尾的距离」还原：裁掉的是头部，用户选中的尾部内容相对位置不变（审核 V18）
        int len = _log.TextLength;
        int selStart = _log.SelectionStart, selLen = _log.SelectionLength;
        int startFromEnd = len - selStart;
        // 必须走 Text 赋值：日志框是只读的（ReadOnly=true），而 SelectedText = "" 在只读控件上是
        // **空操作**——v2.0.16 第一版就是这么写的，上限从未生效，是 --audit-ui 的断言把它抓出来的。
        var keep = _log.Text.Substring(len - TrimTo);
        _log.Text = keep;
        if (selLen > 0)
        {
            int newStart = Math.Max(0, keep.Length - startFromEnd);
            _log.Select(newStart, Math.Min(selLen, keep.Length - newStart));
        }
    }

    /// <summary>
    /// 日志视图是否停在末尾。用滚动条位置判断——GetLineFromCharIndex 受自动折行影响，
    /// 会算出行数远大于可视行数，导致永远判定"不在底部"而完全不跟随（实测踩过）。
    /// </summary>
    private bool IsLogAtBottom()
    {
        if (!_log.IsHandleCreated) return true;
        var si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        if (!GetScrollInfo(_log.Handle, SB_VERT, ref si) || si.nPage == 0) return true; // 无滚动条即已在底部
        return si.nPos >= si.nMax - si.nPage;
    }

    /// <summary>
    /// 内容未超出可视区时隐藏滚动条占位，避免"不需要滚动却显示滚动条"。
    /// <paramref name="follow"/>：调用方是否正在跟随末尾——切换 ScrollBars 会重建原生控件并把
    /// 滚动位置复位到顶部，不跟回去的话后续每条日志都会判成「不在底部」，视图卡在顶部、
    /// 上限裁剪也永不触发（--audit-ui 实测 pos=0 / max=3603）。
    /// </summary>
    private void UpdateLogScrollBar(bool follow = false)
    {
        // 防重入：切换 ScrollBars 会改变 ClientSize → 触发 SizeChanged → 折行数变化 → 判定翻转，
        // 不加保护会形成震荡循环（实测会让 --layout 卡死）
        if (_updatingScrollBar || _log.IsDisposed || !_log.IsHandleCreated) return;
        _updatingScrollBar = true;
        try
        {
            int lineH = Math.Max(1, _log.Font.Height);
            int visibleLines = Math.Max(1, (_log.ClientSize.Height - _log.Padding.Vertical) / lineH);
            int usedLines = _log.GetLineFromCharIndex(_log.TextLength) + 1;
            // 滞后阈值：进入需超 1 行、退出需少 2 行，避免恰好在边界反复切换
            var want = _log.ScrollBars;
            if (want == ScrollBars.None && usedLines > visibleLines + 1) want = ScrollBars.Vertical;
            else if (want == ScrollBars.Vertical && usedLines < visibleLines - 1) want = ScrollBars.None;
            if (_log.ScrollBars != want)
            {
                _log.ScrollBars = want;
                _log.Invalidate();
                if (follow) { _log.SelectionStart = _log.TextLength; _log.ScrollToCaret(); }
            }
        }
        finally { _updatingScrollBar = false; }
    }

    private bool _updatingScrollBar;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SyncRootHeight();       // 显示后客户区才最终确定（含滚动条影响），按真实尺寸重算
        UpdateLogScrollBar();   // 构造期 ClientSize 尚未确定，显示后按真实尺寸重算一次
        BeginStartupCleanup();  // 窗口已可见，再把上次残留的清理放到后台（审核 V08）
    }

    /// <summary>
    /// 启动清理：把「上次残留的临时地址」放到后台回滚，窗口先出来（审核 V08）。
    /// 清理期间禁止一切会加/删地址的操作，否则与清理互相撤销。
    /// 常见路径（账本为空）直接返回，行为与改动前完全一致、零延迟。
    /// </summary>
    internal void BeginStartupCleanup()
    {
        var pending = TempIpJournal.Snapshot();
        bool readFailed = TempIpJournal.LastError != null;
        if (pending.Count == 0 && !readFailed) return;      // 99% 的启动：零残留

        _startupCleaning = true;
        SetStartupCleaning(true);
        Log($"正在清理上次运行残留的临时地址（账本 {pending.Count} 条）…");

        int delay = AuditStartupCleanupDelayMs;
        _startupCleanup = Task.Run(() =>
        {
            if (delay > 0) Thread.Sleep(delay);           // 仅 --audit-startup 用：让「清理中」窗口期可观测
            var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);
            return (ok, fail, err: TempIpJournal.LastError, kept: TempIpJournal.LastRollbackKept);
        });
        _startupCleanup.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                string why = "启动清理异常：" + t.Exception?.GetBaseException().Message;
                Ui(() => FinishStartupCleanup(0, 0, why, 0));
                return;
            }
            var r = t.Result;
            Ui(() => FinishStartupCleanup(r.ok, r.fail, r.err, r.kept));
        });
    }

    private void FinishStartupCleanup(int ok, int fail, string? err, int kept)
    {
        _startupCleaning = false;
        SetStartupCleaning(false);
        if (ok > 0) Log($"已清理上次运行残留的 {ok} 个临时地址" + (fail > 0 ? $"（{fail} 个未成功，请手动检查）" : "") + "。");
        else if (fail > 0) Log($"⚠ 上次残留的 {fail} 个临时地址清理失败，请手动检查网络配置（下次启动会重试）。");
        if (kept > 0) Log($"保留 {kept} 个你主动设置的地址未动。");
        if (err != null) Log("⚠ 启动清理未完成：" + err + "（可能有临时地址残留，请检查网卡属性）");
    }

    /// <summary>清理期间锁住所有会动地址或会再触发回滚的入口（按钮置灰 + 处理器内再守一次）。</summary>
    private void SetStartupCleaning(bool cleaning)
    {
        Ui(() =>
        {
            _btnScan.Enabled = !cleaning;
            _btnListen.Enabled = !cleaning;
            _btnDump.Enabled = !cleaning;
            _btnSet.Enabled = !cleaning;
            _btnUndo.Enabled = !cleaning;
            _btnRefresh.Enabled = !cleaning;
            _btnClearHits.Enabled = !cleaning;
            _lblAdmin.Enabled = !cleaning;      // 提权会再触发一次回滚，清理期间不让点
            RefreshActions();
        });
    }

    // ===== --audit-startup 的探针（审核 V08/V01）=====
    internal int AuditStartupCleanupDelayMs;      // 仅 --audit-startup 用（字段而非属性：Form 上的属性会触发 WFO1000）
    internal bool StartupCleaningForAudit => _startupCleaning;
    internal bool StartupCleanupCompletedForAudit => _startupCleanup == null || _startupCleanup.IsCompleted;
    internal bool ScanButtonEnabledForAudit => _btnScan.Enabled;
    internal void AuditSetHandingOff(bool v) => _handingOff = v;
    internal void AuditSeedCounters(int scanned, int inflight) { _scanned = scanned; Interlocked.Exchange(ref _inflight, inflight); }
    internal (int Scanned, int Inflight) AuditCounters => (_scanned, Volatile.Read(ref _inflight));
    internal void AuditResetRunCounters() => ResetRunCounters();
    internal int AuditBumpRunForHit() => ++_runSeq;
    internal void AuditAddHit(string ip, int run) => AddHit(ip, "AA:BB:CC:00:11:22", "主动扫描", 1, run);
    internal void AuditTriggerClose() => Close();

    /// <summary>任务收尾时释放 CTS 并置空；置空后 Cancel 调用点自然安全，避免 Dispose 后 Cancel 抛异常。</summary>
    private void DisposeCurrentCts()
    {
        var old = _cts;
        _cts = null;
        old?.Dispose();
    }

    private int _progressGen;   // 代次号：快速反复操作时只让最后一代执行清零
    private void UiDelayClearProgress()
    {
        int gen = Interlocked.Increment(ref _progressGen);
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            Ui(() => { if (!_busy && gen == _progressGen) _progress.Value = 0; });
        });
    }

    /// <summary>扫描/监听期间锁定配置控件，避免界面配置与实际扫描对象不一致。</summary>
    private void LockConfig(bool locked)
    {
        Ui(() =>
        {
            _cmbNic.Enabled = !locked;
            _chkCurrent.Enabled = !locked;
            _chkCommon.Enabled = !locked;
            _txtCustom.Enabled = !locked;
            _btnDump.Enabled = !locked;
            _btnUndo.Enabled = !locked;
            _btnRefresh.Enabled = !locked;   // C26：刷新网卡是与勾选/输入同级的配置入口，必须一起锁
            _btnSet.Enabled = !locked;       // C27：扫描期改「设为同网段」会和扫描抢同一个网卡的临时地址
            _btnClearHits.Enabled = !locked; // C36：扫描期清空结果会让「本次新增」计数失真
            RefreshActions();                // 解锁后仍按「有无选中行 / 有无可撤销地址」收紧（审核 UI-F）
        });
    }

    // 根据界面勾选/输入，算出本次要扫的网段，并同步显示到界面
    private List<string> BuildSubnetPlan()
    {
        var nic = _cmbNic.SelectedItem as NicInfo;
        var subnets = new List<string>();
        if (_chkCurrent.Checked && nic != null) subnets.AddRange(ArpEngine.SubnetsOf(nic));
        if (_chkCommon.Checked) subnets.AddRange(ArpEngine.CommonSubnets);
        foreach (var raw in _txtCustom.Text.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = ArpEngine.ParseSubnet(raw);
            if (s != null) subnets.Add(s);
        }
        return subnets.Distinct().ToList();
    }

    private void UpdatePlan()
    {
        if (_lblPlan.IsDisposed) return;
        var list = BuildSubnetPlan();

        // 输入校验做成内联提示，不再等到点扫描才在日志里报错
        int bad = 0;
        foreach (var raw in _txtCustom.Text.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (ArpEngine.ParseSubnet(raw) == null) bad++;

        if (bad > 0)
        {
            _lblPlan.Text = $"⚠ 有 {bad} 处网段写法没看懂（正确写法如 192.168.20）";
            _lblPlan.ForeColor = Theme.Warning;
        }
        else
        {
            _lblPlan.Text = list.Count == 0 ? "将扫描：无（勾选上面的选项）" : $"将扫描 {list.Count} 个网段";
            _lblPlan.ForeColor = list.Count == 0 ? Theme.Warning : Theme.TextTertiary;
        }
        Ui(() =>
        {
            if (_flowBoard.IsDisposed) return;
            _flowBoard.SuspendLayout();
            // Controls.Clear() 只摘父子关系、不 Dispose：Chip 在 Bold 里 new 的私有 Font 会整批漏成孤儿句柄
            // （审核 C24）。每重建一次计划就漏一批，长时间反复改配置会持续涨 GDI 对象数。
            for (int i = _flowBoard.Controls.Count - 1; i >= 0; i--)
            {
                var old = _flowBoard.Controls[i];
                _flowBoard.Controls.RemoveAt(i);
                old.Dispose();
            }
            _subnetChips.Clear();
            // 已发现设备的网段集合：重建 chip 时恢复绿块，避免扫描/重配后视觉状态丢失
            var found = new HashSet<string>(_hits.Select(h => ArpEngine.ToSubnet(h.Ip)).Where(x => x != null)!, StringComparer.OrdinalIgnoreCase);
            foreach (var s in list)
            {
                var chip = new Chip
                {
                    Text = s,
                    Font = Theme.BoardChip,          // 7→9pt 粗体，网段方块是核心状态指示
                    ForeColor = Theme.TextSecondary, // 三级浅灰 → 二级深灰
                    BackColor = Theme.SurfaceAlt,
                    Margin = new Padding(0, 0, 6, 6),
                };
                // 预留最宽状态（带符号）的宽度：否则换态时 Chip 会按文本重算宽度，
                // 15 个方块反复伸缩、FlowLayoutPanel 换行位置抖动（审核 V14）
                int wFound = TextRenderer.MeasureText("✓ " + s, Theme.BoardChip).Width;
                int wScan = TextRenderer.MeasureText("… " + s, Theme.BoardChip).Width;
                int wSkip = TextRenderer.MeasureText("× " + s, Theme.BoardChip).Width;
                int wDot = TextRenderer.MeasureText("· " + s, Theme.BoardChip).Width;
                chip.ReserveWidth = Math.Max(Math.Max(wFound, wScan), Math.Max(wSkip, wDot)) + 16;
                if (found.Contains(s))
                {
                    chip.State = ChipState.Found;
                    chip.BackColor = Theme.Success;
                    chip.ForeColor = Theme.TextInverse;
                    chip.Text = "✓ " + s;
                }
                _subnetChips[s] = chip;
                _flowBoard.Controls.Add(chip);
            }
            _flowBoard.ResumeLayout(true);
        });
    }

    /// <summary>按业务状态设置网段方块；颜色映射内聚于此，改配色不会再反推错状态。</summary>
    private void MarkChip(string subnet, ChipState state, int run = -1)
    {
        Ui(() =>
        {
            // 带 run 的调用只在「仍是当前这一轮」时才生效：停止后立刻再开始，
            // 上一轮排队中的投递会带着旧编号进来，不能让它把新一轮的方块状态改回去（审核 C60）。
            if (run >= 0 && run != _runSeq) return;
            if (!_subnetChips.TryGetValue(subnet, out var chip) || chip.IsDisposed) return;
            chip.State = state;
            (chip.BackColor, chip.ForeColor) = state switch
            {
                ChipState.Found => (Theme.Success, Theme.TextInverse),       // 实心深绿 + 白字
                ChipState.Scanning => (Theme.WarningSoft, Theme.Warning),
                ChipState.Skipped => (Theme.SurfaceAlt, Theme.Danger),       // 灰底红字：跳过/失败，不是「待扫」
                _ => (Theme.SurfaceAlt, Theme.TextSecondary),                // Idle / DoneEmpty
            };
            // 每种状态各自带符号，不只靠色相区分（色觉障碍下「黄/灰」「绿/黄」难辨，WCAG 1.4.1）
            chip.Text = state switch
            {
                ChipState.Found => "✓ " + subnet,
                ChipState.Scanning => "… " + subnet,
                ChipState.DoneEmpty => "· " + subnet,                        // 已扫完、没发现设备（审核 UI-B）
                ChipState.Skipped => "× " + subnet,                          // 被跳过（无空闲地址/地址没生效/冲突）
                _ => subnet,
            };
            chip.Bold = true;
            chip.Invalidate();
        });
    }

    private void SetCurrent(string text, int run = -1) => Ui(() =>
    {
        if (run >= 0 && run != _runSeq) return;
        if (!_lblCurrent.IsDisposed)
        {
            _lblCurrent.Text = "当前网段：" + text;
            _lblCurrent.BackColor = Theme.AccentSoft;
            _lblCurrent.ForeColor = Theme.Accent;
        }
    });

    private NicInfo? SelectedNic()
    {
        if (_cmbNic.SelectedItem is NicInfo n) return n;
        Log("请先选一个网卡。");
        return null;
    }

    private void RefreshNics()
    {
        var nics = ArpEngine.GetNics();
        _cmbNic.Items.Clear();
        foreach (var n in nics) _cmbNic.Items.Add(n);
        if (nics.Count > 0) _cmbNic.SelectedIndex = 0;
        UpdateNicInfo();
        bool admin = ArpEngine.IsAdmin();
        _lblAdmin.Interactive = !admin;
        _lblAdmin.Text = admin ? "✔ 管理员权限" : "⚠ 非管理员 · 点此提权";
        _lblAdmin.ForeColor = admin ? Theme.Success : Theme.Warning;
        _lblAdmin.BackColor = admin ? Theme.SuccessSoft : Theme.WarningSoft;
        _lblAdmin.Cursor = admin ? Cursors.Default : Cursors.Hand;
        Log($"检测到 {nics.Count} 个已连接网卡：" + string.Join("；", nics.Select(n => $"{n.Name}({string.Join(",", n.Ipv4.DefaultIfEmpty("无IP"))})")));
    }

    private void Elevate()
    {
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再提权。"); return; }
        // 顺序很关键（审核 C30）：**先弹 UAC，成功了才动现场**。
        // 原实现先回滚再弹 UAC，用户点「否」时临时地址已经被删了、而 _addedIps 还留着旧条目，
        // 之后再点「撤销临时地址」全是假失败——等于用一个取消动作毁掉了现场。
        bool started;
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                // 带上自己的 PID：新进程据此等「前驱真正退出」再接手实例锁，
                // 而不是用固定 8s 上限——旧进程的慢回滚会把 8s 击穿（审核 V01）
                Arguments = $"{Program.ElevatedRestartFlag} {Environment.ProcessId}",
            };
            using var child = Process.Start(psi);
            started = child != null;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log("已取消提权，当前权限与临时地址都保持不变。");
            return;
        }
        catch (Exception ex) { MessageBox.Show("提权失败：" + ex.Message); return; }

        if (!started) { MessageBox.Show("提权进程没能启动，当前权限与临时地址都保持不变。"); return; }

        // 关键（审核 V01/V08）：旧进程**不再自己回滚**。理由：
        // ① 提权只在非忙碌时触发，此刻没有扫描在跑，残留地址不会被继续使用；
        // ② 新进程的启动清理本来就会回滚 scan 地址（excludeUser 保留你主动设的）；
        // ③ 旧进程省掉 N×6s 的同步 netsh，子进程能立刻接手实例锁，
        //    「点了提权，工具消失」的窗口被彻底关掉。
        _handingOff = true;
        Log("已启动提权进程，临时地址由新窗口接手清理（你主动设置的地址会保留）。");
        try
        {
            Application.Exit();
        }
        catch (Exception ex)
        {
            _handingOff = false;
            MessageBox.Show("新实例已启动，但旧窗口退出时出错：" + ex.Message +
                            "\n\n如果看到两个窗口，请关掉这个旧的。", "提权重启", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void AddHit(string ip, string mac, string source, long ms = 0, int run = -1)
    {
        Ui(() =>
        {
            // 带 run 的调用只在「仍是当前这一轮」时才生效（审核 V10）：
            // 停止后立刻再开始，上一轮迟到的工作线程命中会污染新一轮的「本次新增」统计与日志。
            if (run >= 0 && run != _runSeq) return;
            if (string.IsNullOrEmpty(mac) || mac.Replace(":", "").All(c => c == '0')) return;
            var macUp = mac.ToUpperInvariant();
            var key = ip + "|" + macUp;
            // 按 IP+MAC 去重：同 IP 换 MAC（设备替换/DHCP 复用）是重要信号，不能被静默丢弃
            if (_hitByIp.ContainsKey(key)) return;
            var subnet = ArpEngine.ToSubnet(ip);
            var row = new HitRow { Ip = ip, Subnet = subnet == null ? "" : subnet + ".x", Mac = macUp, Source = source, Latency = ms > 0 ? ms.ToString() : "-", Vendor = ArpEngine.Vendor(mac) };
            _hitByIp[key] = row;
            _hits.Add(row);
            if (subnet != null) MarkChip(subnet, ChipState.Found, run);
            var otherMac = _hitByIp.Where(x => x.Key.StartsWith(ip + "|") && x.Key != key).Select(x => x.Value.Mac).FirstOrDefault();
            Log(otherMac == null
                ? $"★ 发现设备：{ip}   网段={row.Subnet}   MAC={row.Mac}   来源={source}"
                : $"★ 发现设备：{ip}   网段={row.Subnet}   MAC={row.Mac}   来源={source}   ⚠ 同 IP 另一个 MAC：{otherMac}（设备可能已更换/DHCP 复用）");
        });
    }

    private HitRow? SelectedHit()
    {
        if (_grid.CurrentRow?.DataBoundItem is HitRow h) return h;
        MessageBox.Show("先在结果表里选中一个设备。");
        return null;
    }

    private void CopyIp()
    {
        var h = SelectedHit();
        if (h == null) return;
        if (TrySetClipboard(h.Ip))
        {
            Log($"已复制 IP：{h.Ip}");
            return;
        }
        // 剪贴板被别的程序独占时 SetText 会抛 ExternalException，
        // 原先没接住 → 直接弹未处理异常对话框。这里降级为可读提示 + 在日志里给出 IP 本身。
        Log($"复制失败：剪贴板正被其他程序占用。IP 是 {h.Ip}，可直接从日志或表格里抄。");
    }

    /// <summary>
    /// 写剪贴板。剪贴板是跨进程独占资源，被占用时立即失败；这里重试一次再放弃，
    /// 而不是让 ExternalException 冒到 UI 线程。
    /// </summary>
    private static bool TrySetClipboard(string text)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try { Clipboard.SetText(text); return true; }
            catch (ExternalException) { Thread.Sleep(60); }
            catch { return false; }
        }
        return false;
    }

    private void CopyLog()
    {
        var text = _log.Text;
        if (string.IsNullOrWhiteSpace(text)) { Log("过程说明还是空的，扫描或监听后再复制。"); return; }
        Log(TrySetClipboard(text)
            ? $"已复制过程说明全文（{text.Length} 字），可直接贴进工单。"
            : "复制失败：剪贴板正被其他程序占用，请稍后再试。");
    }

    /// <summary>
    /// 点表头排序。绑定源是 BindingList，本身不支持排序，只能自己排完再灌回去。
    /// 扫描进行中禁止排序：边扫边重排会让用户看着行乱跳，而且排序期间新增条目会落到错误位置。
    /// </summary>
    private void SortByColumn(int columnIndex)
    {
        if (columnIndex < 0 || _grid.Columns.Count <= columnIndex) return;
        var prop = _grid.Columns[columnIndex].DataPropertyName;
        if (string.IsNullOrEmpty(prop)) return;
        if (_busy) { Log("扫描/监听进行中不排序，等结束再点表头。"); return; }

        // 换列→默认升序；同一列再点→升降取反
        _sortAsc = _sortProp != prop || !_sortAsc;
        _sortProp = prop;

        Comparison<HitRow> cmp = prop switch
        {
            // IP 必须按数值段比，字典序会把 .10 排到 .9 前面
            "Ip" => (a, b) => IpKey(a.Ip).CompareTo(IpKey(b.Ip)),
            // 网段值是 a.b.c.x 形式，IpKey 要求四段数字会把所有网段当同值（审核 C16）
            "Subnet" => (a, b) => SubnetKey(a.Subnet).CompareTo(SubnetKey(b.Subnet)),
            "Mac" => (a, b) => string.CompareOrdinal(a.Mac, b.Mac),
            // 响应时间按数值比；"-"（无计时）无论升降序都排最后（审核 C16）
            "Latency" => (a, b) => CompareLatency(a.Latency, b.Latency, _sortAsc),
            "Vendor" => (a, b) => string.Compare(a.Vendor, b.Vendor, StringComparison.CurrentCulture),
            _ => (a, b) => string.Compare(a.Source, b.Source, StringComparison.CurrentCulture),
        };

        var sorted = _hits.ToList();
        sorted.Sort(cmp);
        // 延迟列的比较器已自带升降方向（否则「无计时」会随 Reverse 跑到最前）；其余列仍靠整体反转
        if (!_sortAsc && prop != "Latency") sorted.Reverse();

        // 重灌会丢选中行与滚动位置：先记下当前选中的 IP 与首行，灌完再按 IP 找回来（审核 V17）
        string? selectedIp = (_grid.CurrentRow?.DataBoundItem as HitRow)?.Ip;
        int firstRow = _grid.FirstDisplayedScrollingRowIndex;

        _hits.RaiseListChangedEvents = false;   // 先静音，避免 Clear/Add 期间界面闪烁
        try
        {
            _hits.Clear();
            foreach (var h in sorted) _hits.Add(h);
        }
        finally
        {
            _hits.RaiseListChangedEvents = true;
            _hits.ResetBindings();
        }

        if (selectedIp != null)
        {
            var row = _grid.Rows.Cast<DataGridViewRow>()
                .FirstOrDefault(r => (r.DataBoundItem as HitRow)?.Ip == selectedIp);
            if (row != null) row.Selected = true;
        }
        if (firstRow >= 0 && firstRow < _grid.RowCount)
            _grid.FirstDisplayedScrollingRowIndex = firstRow;

        foreach (DataGridViewColumn c in _grid.Columns) c.HeaderCell.SortGlyphDirection = SortOrder.None;
        _grid.Columns[columnIndex].HeaderCell.SortGlyphDirection = _sortAsc ? SortOrder.Ascending : SortOrder.Descending;
        Log($"已按「{_grid.Columns[columnIndex].HeaderText}」{(_sortAsc ? "升序" : "降序")}排列。");
    }

    private static (int, int, int, int) IpKey(string ip)
    {
        var p = (ip ?? "").Split('.');
        if (p.Length == 4 &&
            int.TryParse(p[0], out var a) && int.TryParse(p[1], out var b) &&
            int.TryParse(p[2], out var c) && int.TryParse(p[3], out var d))
            return (a, b, c, d);
        return (int.MaxValue, 0, 0, 0);   // 解析不了的排最后
    }

    /// <summary>
    /// 网段值形如 a.b.c.x（或 a.b.c）：按前三段数值比。原实现复用 IpKey（要求四段全是数字），
    /// 所有网段都返回 (Max,0,0,0) → 网段排序等于没排（审核 C16）。
    /// </summary>
    internal static (int, int, int, int) SubnetKey(string? subnet)
    {
        var p = (subnet ?? "").Split('.');
        if (p.Length >= 3 &&
            int.TryParse(p[0], out var a) && int.TryParse(p[1], out var b) && int.TryParse(p[2], out var c))
            return (a, b, c, 0);
        return (int.MaxValue, 0, 0, 0);
    }

    /// <summary>
    /// 延迟排序："-"（无计时）无论升降序都排最后，只翻转有值项的顺序（审核 C16）。
    /// 原实现用 int.MaxValue 表示无计时，整体 Reverse 后会从「最后」变成「最前」，与承诺相反。
    /// </summary>
    internal static int CompareLatency(string? a, string? b, bool ascending)
    {
        bool ma = !int.TryParse(a, out var va), mb = !int.TryParse(b, out var vb);
        if (ma && mb) return 0;
        if (ma) return 1;
        if (mb) return -1;
        return ascending ? va.CompareTo(vb) : vb.CompareTo(va);
    }

    private static int LatencyKey(string latency) =>
        int.TryParse(latency, out var v) ? v : int.MaxValue;   // 历史辅助（保留兼容；排序已改用 CompareLatency）

    // ---------- 方法1：听自报 ----------
    private void BtnDump_Click(object? sender, EventArgs e)
    {
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再看地址表。"); return; }
        var nic = SelectedNic(); if (nic == null) return;
        SetCurrent("读取当前地址表（不扫描）");
        ArpEngine.ClearArpError();
        var rows = ArpEngine.ReadArpRows();
        int staticOnNic = ArpEngine.CountStaticOnNic(rows, nic.Index);
        if (!string.IsNullOrEmpty(ArpEngine.LastArpError))
        {
            Log("⚠ 读取地址表失败：" + ArpEngine.LastArpError + "（未获取到任何条目）");
            return;
        }
        // 与监听保持同一口径：只看所选网卡接口、排除本机地址/广播/多播。
        // 否则会把 Wi-Fi 侧的邻居、子网广播项也塞进结果表，让人误以为是这块网卡上的设备。
        var localIps = new HashSet<string>(ArpEngine.GetNics().SelectMany(n => n.Ipv4), StringComparer.OrdinalIgnoreCase);
        int shown = 0;
        foreach (var r in ArpEngine.FilterForNic(rows, nic.Index, localIps))
        {
            AddHit(r.Ip, r.Mac, "系统地址表");
            shown++;
        }
        Log($"「{nic.Name}」当前地址表 {shown} 条（共读到 {rows.Count} 条，已按所选网卡过滤），其中可能有路由器，不一定都是传感器。");
        if (staticOnNic > 0)
            Log($"提示：另有 {staticOnNic} 条静态 ARP 条目（多为 arp -s 手工绑定）按口径未显示；" +
                "若传感器是这样绑定的，这里看不到它，请改用动态方式或直接用「开始扫描」。");
    }

    private async void BtnListen_Click(object? sender, EventArgs e)
    {
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再监听。"); return; }
        if (_busy) { _cts?.Cancel(); return; }
        if (_quickBusy) { Log("正在设置/撤销临时地址，请稍候再监听。"); return; }   // 审核 C02：互斥不能再漏这半边
        if (SelectedNic() == null) return;
        _busy = true; _btnListen.Text = "停止监听"; _btnListen.Kind = BtnKind.Danger; _btnScan.Enabled = false;
        LockConfig(true);
        int run = ++_runSeq;      // 与扫描共用编号：任何一轮开始，上一轮迟到的结果都不再生效
        _progress.Style = ProgressBarStyle.Marquee;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var nic = SelectedNic()!;
        SetCurrent("监听中（不按网段，等设备通电自报）", run);
        Log("开始监听。现在把传感器断电 10 秒再插电（或反复插拔网线）。");
        Log($"只统计「{nic.Name}」这块网卡上的邻居；新出现的地址标「疑似通电自报」，同 IP 换 MAC 标「同 IP 换设备」。");
        string endCurrent = "监听已停止";   // 终态文案（审核 UI-A）：原来 finally 不复位 _lblCurrent，停了还显示「监听中」
        try
        {
            // 本机所有接口的 IP 都要排除（不只是所选网卡），否则别的网卡自己的地址会被当成设备
            var localIps = new HashSet<string>(
                ArpEngine.GetNics().SelectMany(n => n.Ipv4), StringComparer.OrdinalIgnoreCase);

            // 只取所选网卡接口的动态邻居。别的接口（Wi-Fi 背景流量、虚拟网卡）的邻居与本工具无关，
            // 混进来会被误标成「设备通电自报」——这是误报面的主要来源（审核 C16）。
            int staticOnNic = 0;
            Dictionary<string, string> Snapshot()
            {
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var rows = ArpEngine.ReadArpRows();
                staticOnNic = ArpEngine.CountStaticOnNic(rows, nic.Index);
                foreach (var r in ArpEngine.FilterForNic(rows, nic.Index, localIps))
                    d[r.Ip] = r.Mac;
                return d;
            }

            // 初始基线必须确认「读成功」：读失败返回的空表若被当成基线，
            // 下一轮所有旧邻居都会被误报成「设备通电自报」（批量误报的起点）。
            Dictionary<string, string> baseline = new();
            for (int attempt = 1; attempt <= 3 && !ct.IsCancellationRequested; attempt++)
            {
                ArpEngine.ClearArpError();          // 防止上一处（如读地址表按钮）的旧错误误伤本轮
                baseline = Snapshot();
                if (string.IsNullOrEmpty(ArpEngine.LastArpError)) break;
                Log($"⚠ 第 {attempt} 次读取地址表失败：{ArpEngine.LastArpError}（1 秒后重试）");
                if (attempt < 3) await Task.Delay(1000, ct);
            }
            if (!string.IsNullOrEmpty(ArpEngine.LastArpError))
            {
                endCurrent = "监听已停止：连续读不到地址表";
                Log("⚠ 连续 3 次读不到地址表，已停止监听。请确认网卡状态后重试。");
                return;
            }
            Log($"已记下这块网卡当前知道的地址 {baseline.Count} 条，等待设备喊话…");
            if (staticOnNic > 0)
                Log($"提示：该网卡上有 {staticOnNic} 条静态 ARP 条目（多为 arp -s 手工绑定），按口径不参与监听；" +
                    "若传感器是这样绑定的，请改用动态方式，或直接用「开始扫描」找它。");
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(600, ct);
                // 网卡被拔出/禁用后，读到的邻居恒为空，监听会「装聋」而不报错（审核 V07）
                if (!ArpEngine.NicIndexExists(nic.Index))
                {
                    endCurrent = "监听已停止：网卡已拔出或被禁用";
                    Log("⚠ 所选网卡已拔出或被禁用，监听无法继续，已自动停止。请重新接好网卡、刷新网卡列表后再开始监听。");
                    break;
                }
                ArpEngine.ClearArpError();
                var now = Snapshot();
                if (!string.IsNullOrEmpty(ArpEngine.LastArpError))
                {
                    Log("⚠ ARP 表读取失败：" + ArpEngine.LastArpError + "（本轮跳过，不更新基线）");
                    ArpEngine.ClearArpError();
                    continue; // 关键：读失败返回空表，若更新 baseline 会把所有旧邻居误报为"新设备自报"
                }
                foreach (var kv in now)
                {
                    // 已被新一轮接管（停止后立刻又开了扫描/监听）：旧差集不得再写结果表
                    if (run != _runSeq) break;
                    // 来源必须如实陈述证据强度：差集只能证明「地址表变了」，
                    // 直接写「设备通电自报」是把推测说成事实（审核 C17）。
                    if (!baseline.TryGetValue(kv.Key, out var old))
                        AddHit(kv.Key, kv.Value, "疑似通电自报", 0, run);
                    else if (!string.Equals(old, kv.Value, StringComparison.OrdinalIgnoreCase))
                        AddHit(kv.Key, kv.Value, "同 IP 换设备", 0, run);
                }
                baseline = now;
            }
            Log("监听已停止。");
        }
        catch (OperationCanceledException) { Log("监听已停止。"); }
        catch (Exception ex) { endCurrent = "监听出错，见过程说明"; Log("监听出错：" + ex.Message); }
        finally
        {
            _busy = false; DisposeCurrentCts();
            if (_runSeq == run) _runSeq++;        // 停止即作废本轮：迟到的差集/回调不得再改状态（审核 C09）
            SetCurrent(endCurrent);               // 终态复位（审核 UI-A）：不再残留「监听中…」
            LockConfig(false);
            Ui(() =>
            {
                _btnListen.Text = "开始监听"; _btnListen.Kind = BtnKind.Primary; _btnScan.Enabled = true;
                _progress.Style = ProgressBarStyle.Blocks; _progress.Value = 0;
            });
        }
    }

    /// <summary>每轮开始把进度计数归零。上一轮残留的「在问」数不得带进新一轮（审核 V10）。</summary>
    private void ResetRunCounters()
    {
        _scanned = 0;
        Interlocked.Exchange(ref _inflight, 0);
    }

    // ---------- 方法2：主动扫描 ----------
    /// <summary>
    /// 扫描前提示路由重叠：计划扫的网段若同时存在于**另一块网卡**上，
    /// 探测可能被路由表从那块网卡发出去（扫到别的网络的设备、直连传感器反而漏扫）。
    /// 探测已绑定源地址强制走所选网卡，这里只做知情提示，不阻断。
    /// </summary>
    private void WarnRouteOverlap(List<string> subnets, NicInfo nic)
    {
        try
        {
            var others = ArpEngine.GetNics()
                .Where(n => n.Index != nic.Index)
                .SelectMany(n => n.Ipv4.Select(ip => (Nic: n.Name, Subnet: ArpEngine.ToSubnet(ip))))
                .Where(x => x.Subnet != null)
                .GroupBy(x => x.Subnet!)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Nic).Distinct().ToList(),
                              StringComparer.OrdinalIgnoreCase);

            foreach (var s in subnets.Where(s => others.ContainsKey(s)))
                Log($"提示：{s}.x 同时存在于「{string.Join("」「", others[s])}」上。探测已绑定到所选网卡，但仍可能受路由影响；若结果异常，先断开其它网卡或 VPN。");
        }
        catch (Exception ex) { Log("路由重叠检查跳过：" + ex.Message); }
    }

    private async void BtnScan_Click(object? sender, EventArgs e)
    {
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再扫描。"); return; }
        if (_busy) return;
        if (_quickBusy) { Log("正在设置/撤销临时地址，请稍候再扫描。"); return; }   // 审核 C02：扫描不认在途的设为同网段/撤销
        var nic = SelectedNic(); if (nic == null) return;
        foreach (var raw in _txtCustom.Text.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (ArpEngine.ParseSubnet(raw) == null) Log($"网段写法没看懂：{raw}（示例：192.168.20）");
        var subnets = BuildSubnetPlan();
        if (subnets.Count == 0) { Log("没有可扫的网段。检查网卡 IP，或勾选“扫常见网段”。"); return; }
        UpdatePlan();

        var localIps = new HashSet<string>(nic.Ipv4, StringComparer.OrdinalIgnoreCase);
        var needAdmin = subnets.Any(s => !nic.Ipv4.Any(ip => ArpEngine.ToSubnet(ip) == s));
        if (needAdmin && !ArpEngine.IsAdmin())
        {
            // 默认全选「当前 + 常见网段」，非管理员一上来就被整体拦住（审核 UI-D）：
            // 给出「只扫当前网段」的一键出口，别让只想扫直连网段的人被迫走 UAC。
            var localOnly = subnets.Where(s => nic.Ipv4.Any(ip => ArpEngine.ToSubnet(ip) == s)).ToList();
            if (localOnly.Count == 0)
            {
                Log("扫其他网段需要管理员权限。点右上角“非管理员”按钮重启工具即可。");
                var ask0 = MessageBox.Show("这次要扫的网段都需要管理员权限。现在重启工具并申请权限？", "需要管理员",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (ask0 == DialogResult.Yes) Elevate();
                return;
            }
            int skippedN = subnets.Count - localOnly.Count;
            var ask = MessageBox.Show(
                $"要扫的 {subnets.Count} 个网段里有 {skippedN} 个不是当前网段，需要管理员权限。\n\n" +
                $"「是」：重启工具并申请管理员权限，扫全部 {subnets.Count} 个网段\n" +
                $"「否」：只扫当前网段（{localOnly.Count} 个，无需管理员）\n" +
                "「取消」：先不扫",
                "需要管理员", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (ask == DialogResult.Cancel) return;
            if (ask == DialogResult.Yes) { Elevate(); return; }
            subnets = localOnly;
            Log($"未提权：只扫当前网段 {localOnly.Count} 个（其余 {skippedN} 个需要管理员，已跳过）。");
        }

        _busy = true; _btnScan.Enabled = false; _btnListen.Enabled = false; _btnStop.Enabled = true;
        LockConfig(true);
        int run = ++_runSeq;      // 本轮编号：所有 UI 投递都带上它，停止后迟到的投递会被丢弃
        // 局部封装：语义上是「属于本轮的 UI 操作」，而非无条件投递
        void UiRun(Action a) => Ui(() => { if (run == _runSeq) a(); });
        void ChipMark(string sn, ChipState st) => MarkChip(sn, st, run);
        _progress.Style = ProgressBarStyle.Blocks; _progress.Value = 0;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int hitsAtStart = _hits.Count;
        var added = new List<(string Nic, string Ip)>();
        // 近似分母：254/网段 减去本机已有地址；远端临时地址与目标 IP 也会被跳过但未计入，
        // 因此进度可能停在 99%，完成时由 finally 显式置 100 收口。
        int localInPlan = subnets.Count(s => localIps.Any(ip => ArpEngine.ToSubnet(ip) == s));
        int total = Math.Max(1, subnets.Count * 254 - localInPlan);
        ResetRunCounters();
        UiRun(() => { if (!_lblScanned.IsDisposed) _lblScanned.Text = $"已扫 0/{total}"; });

        Log($"开始扫描 {subnets.Count} 个网段，共约 {total} 个地址。扫描时会临时给网卡加地址，结束自动撤销。");
        WarnRouteOverlap(subnets, nic);
        try
        {
            int idx = 0;
            foreach (var s in subnets)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                SetCurrent($"{s}.x  （第 {idx}/{subnets.Count} 个）", run);
                ChipMark(s, ChipState.Scanning);
                string? temp = null;
                // 本网段用于发送探测的源地址：本机已有地址，或刚加的临时地址。
                // 指定源地址是为了强制探测走所选网卡的接口（否则多网卡/VPN 下由路由表决定出口）。
                string? srcIp = nic.Ipv4.FirstOrDefault(ip => ArpEngine.ToSubnet(ip) == s);
                if (srcIp == null)
                {
                    // 每个网段现读一次：一次读到的缓存跨 15 个网段使用会过期，占用判定会失真
                    var cache = ArpEngine.ReadArpCache();
                    var pick = await ArpEngine.PickFreeHostAsync(s, nic, cache, ct);
                    temp = pick.Ip;
                    if (temp == null) { Log($"网段 {s}.x 没有可用的临时地址（候选均被占用），跳过该网段。"); ChipMark(s, ChipState.Skipped); continue; }
                    if (pick.Uncertain) Log($"⚠ 网段 {s}.x 的候选地址都无法确认是否空闲，先试 {temp}；若结果异常请留意地址冲突。");
                    string? addErr;
                    try
                    {
                        addErr = await ArpEngine.AddTempIpAsync(nic.Name, temp, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        // 取消可能落在 netsh 已改完配置之后：尽力撤销，避免留下没登记的临时地址。
                        // 撤销失败也要保留进清单，交给 finally 再试（审核 C10：原实现丢掉返回值，失败项从此无人知道）
                        var undoErr = ArpEngine.RemoveTempIp(nic.Name, temp);
                        if (undoErr != null) added.Add((nic.Name, temp));
                        throw;
                    }
                    if (addErr != null)
                    {
                        // netsh 报错 ≠ 地址一定没加上（账本写失败后的自动撤销也可能失败）。
                        // 只要地址还在本机就必须纳入回滚清单，否则它会成为一个没人知道的残留。
                        if (ArpEngine.QueryLocalAddress(temp) != ArpEngine.AddressState.Missing)
                            added.Add((nic.Name, temp));
                        Log($"网段 {s}.x 无法临时加入（{addErr}），跳过。");
                        ChipMark(s, ChipState.Skipped);
                        continue;
                    }
                    added.Add((nic.Name, temp));

                    // 终验：地址必须真的落到网卡上，且不能与网络上其他设备重复。
                    // 这是唯一能真正发现「临时地址撞车」的检查点——加地址之前我们不在该网段，探测不出结果。
                    var state = await ArpEngine.WaitAddressSettledAsync(temp, 1500, ct: ct);
                    if (state == ArpEngine.AddressState.Duplicate)
                    {
                        // 撤销结果必须看：删失败还从清单移除，就失去重试入口、日志却谎称「已撤销」（审核 C10）
                        var rmErr = await ArpEngine.RemoveTempIpAsync(nic.Name, temp, CancellationToken.None);
                        if (rmErr == null)
                        {
                            Log($"⚠ 临时地址 {temp} 与 {s}.x 上其它设备冲突，已撤销并跳过该网段（避免把对方顶掉线）。");
                            added.RemoveAll(x => x.Ip == temp);
                        }
                        else Log($"⚠ 临时地址 {temp} 与 {s}.x 上其它设备冲突，但撤销失败：{rmErr}；已保留在撤销清单，结束时会再试。");
                        ChipMark(s, ChipState.Skipped);
                        continue;
                    }
                    if (state != ArpEngine.AddressState.Ready)
                    {
                        // 状态不同，排查方向完全不同（审核 V03）：Tentative 是环境慢，Missing 是没加上
                        var why = ArpEngine.ExplainNotReady(state, temp, 4000);
                        var rmErr = await ArpEngine.RemoveTempIpAsync(nic.Name, temp, CancellationToken.None);
                        if (rmErr == null)
                        {
                            Log("⚠ " + why);
                            added.RemoveAll(x => x.Ip == temp);
                        }
                        else Log("⚠ " + why.Replace("已撤销并跳过该网段", "撤销失败（已保留在撤销清单，结束时再试）") + $" 撤销错误：{rmErr}");
                        ChipMark(s, ChipState.Skipped);
                        continue;
                    }

                    srcIp = temp;
                    Log($"已临时把电脑放到 {s}.x 小区（地址 {temp}），开始问…");
                    await Task.Delay(200, ct);
                }
                else Log($"当前已经在 {s}.x 小区，直接问…");

                var targets = new List<string>();
                for (int i = 1; i <= 254; i++)
                {
                    var ip = $"{s}.{i}";
                    if (localIps.Contains(ip) || (temp != null && ip == temp)) continue;
                    targets.Add(ip);
                }
                // 并发探测。这里不用 Parallel.ForEachAsync：它在取消时会**等所有在途委托跑完**，
                // 而 SendARP 是不可取消的阻塞 Win32 调用，于是「点停止 → 界面卡 2.5 秒」（实测 2542ms）。
                // 也不用 Task.Run：Task.Run 占用的是线程池，而线程池对「长时间阻塞」只能每秒补 1 个线程，
                // 64 并发会退化成串行推进（实测同样 253 个地址：36.8 秒 vs 16.8 秒）。
                // 用 LongRunning 开专用线程 + 共享游标：取消后不再取新地址，也不等在做的那次 SendARP。
                // 探测源地址固定成本网段的地址，强制走所选网卡（否则多网卡/VPN 下可能从别的接口发出）
                var probeSrc = srcIp;
                int cursor = -1;
                int workers = Math.Min(64, targets.Count);
                var loops = new List<Task>(workers);
                for (int w = 0; w < workers; w++)
                {
                    loops.Add(Task.Factory.StartNew(() =>
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            int i = Interlocked.Increment(ref cursor);
                            if (i >= targets.Count) break;
                            var target = targets[i];
                            Interlocked.Increment(ref _inflight);   // 让"已扫 0/253"期间也能看出在动
                            try
                            {
                                bool found = ArpEngine.TryArp(target, probeSrc, out var mac, out var ms);
                                // 取消/换代后不再写任何计数与 UI（审核 C09）：旧轮迟到的结果不能污染新一轮
                                if (ct.IsCancellationRequested || run != Volatile.Read(ref _runSeq)) break;
                                if (found) AddHit(target, mac, "主动扫描", ms, run);
                                int n = 0;
                                if (run == Volatile.Read(ref _runSeq)) n = Interlocked.Increment(ref _scanned);
                                if (n > 0 && n % 5 == 0) UiRun(() =>
                                {
                                    _progress.Value = Math.Min(100, (int)(n * 100L / Math.Max(1, total)));
                                    if (!_lblScanned.IsDisposed)
                                        _lblScanned.Text = $"已扫 {n}/{total}（{Volatile.Read(ref _inflight)} 个在问）";
                                });
                            }
                            finally
                            {
                                // 只减自己这一轮的计数：上一轮的线程晚退出，不能把新一轮的在问数减成负数（审核 C09）
                                if (run == Volatile.Read(ref _runSeq)) Interlocked.Decrement(ref _inflight);
                            }
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
                // 首批 SendARP 要几秒才回来，先表明"正在问"，避免这几秒看起来像卡死
                UiRun(() =>
                {
                    if (_lblScanned.IsDisposed) return;
                    _lblScanned.Text = $"已扫 {_scanned}/{total}（{Math.Min(workers, targets.Count)} 个在问）";
                });
                // 关键：用 WaitAsync(ct) 而不是裸 WhenAll。
                // 裸 WhenAll 在取消后仍会等所有在途 SendARP 结束（约 3.5 秒），
                // 而「先判断 ct 再决定要不要 await」无效——64 个任务派发后毫秒级就走到这一行，
                // 那时还没取消，await 早已挂上（实测停止仍要 3.5 秒才发现这一点）。
                await Task.WhenAll(loops).WaitAsync(ct);

                if (!_subnetChips.TryGetValue(s, out var chip) || chip.State != ChipState.Found)
                    ChipMark(s, ChipState.DoneEmpty);   // 扫完无设备：与「未扫」区分（审核 UI-B）
                if (temp != null)
                {
                    var err = await ArpEngine.RemoveTempIpAsync(nic.Name, temp, CancellationToken.None);
                    if (err != null) Log($"撤销临时地址 {temp} 失败：{err}");
                    else { added.RemoveAll(x => x.Ip == temp); Log($"网段 {s}.x 扫完，已撤销临时地址。"); }
                }
                // 本网段已收尾（临时地址已撤）再抛取消：单网段场景下若只靠循环顶部的检查，
                // 会走完 foreach 打出「扫描完成」——方向正好反了
                ct.ThrowIfCancellationRequested();
            }
            SetCurrent($"扫描完成（{subnets.Count} 个网段）");
            Log($"扫描完成，共探测 {_scanned} 个地址，本次新增 {_hits.Count - hitsAtStart} 条，累计 {_hits.Count} 条。");
        }
        catch (OperationCanceledException)
        {
            // 中断在扫的网段不算「已扫完」：从「正在扫」退回待扫，已完成网段的 · / ✓ 保留（审核 UI-B）
            foreach (var kv in _subnetChips.ToList())
                if (kv.Value.State == ChipState.Scanning) MarkChip(kv.Key, ChipState.Idle);
            SetCurrent("已停止");
            Log($"扫描已停止（已探测 {_scanned} 个地址，本次新增 {_hits.Count - hitsAtStart} 条）。");
        }
        catch (Exception ex) { SetCurrent("出错，见过程说明"); Log("扫描出错：" + ex.Message); }
        finally
        {
            if (_runSeq == run) _runSeq++;     // 本轮结束即作废：迟到的命中/计数不得再改状态（审核 C09）
            int ok = 0;
            // 撤销失败项必须由这里直接记账，不能靠账本反查（TempIpJournal.IsClean）判断：
            // 账本本身写失败时反查会返回「干净」，撤销失败的地址反而被漏出清单（审核 C23 的连锁后果）。
            var rollbackFailed = new List<(string Nic, string Ip)>();
            foreach (var (n, ip) in added.AsEnumerable().Reverse())
            {
                // 回滚绝不受取消令牌影响：用户按了停止也必须把临时地址收干净
                var err = await ArpEngine.RemoveTempIpAsync(n, ip, CancellationToken.None);
                if (err != null) { rollbackFailed.Add((n, ip)); Log($"撤销临时地址 {ip} 失败：{err}（下次启动会重试）"); }
                else ok++;
            }
            if (ok > 0) Log($"已撤销 {ok} 个临时地址，电脑配置恢复原样。");
            // 只把真正撤销失败的登记到手工撤销清单，避免 Undo 二次删除报假失败
            foreach (var x in rollbackFailed)
                if (!_addedIps.Any(y => y.Nic == x.Nic && y.Ip == x.Ip)) _addedIps.Add(x);
            _busy = false; LockConfig(false); DisposeCurrentCts();
            Ui(() =>
            {
                _btnScan.Enabled = true; _btnListen.Enabled = true; _btnStop.Enabled = false;
                _progress.Value = 100;   // 先给完成态
                if (!_lblScanned.IsDisposed) _lblScanned.Text = $"已扫 {_scanned}/{total}";
                UiDelayClearProgress();
            });
        }
    }

    // ---------- 后续动作 ----------
    private async void BtnSet_Click(object? sender, EventArgs e)
    {
        if (_quickBusy) return;                     // 异步化后按钮仍可点，必须自己防重入
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再设置同网段。"); return; }
        // 扫描期扫描线程自己也在给同一张网卡加/删临时地址，此时再插一手会互相撤销（审核 C27）
        if (_busy) { Log("扫描/监听进行中，先停止再设置同网段。"); return; }
        var h = SelectedHit(); if (h == null) return;
        var nic = SelectedNic(); if (nic == null) return;
        var subnet = ArpEngine.ToSubnet(h.Ip);
        if (subnet == null) return;
        if (!ArpEngine.IsAdmin()) { MessageBox.Show("需要管理员权限。点右上角提示重启工具。"); return; }
        _quickBusy = true;
        try
        {
            var cache = ArpEngine.ReadArpCache();
            // 本机在该网段已有地址时绑定源（强制探测走所选网卡）；没有就只能靠路由表（审核 V22）
            var srcForProbe = nic.Ipv4.FirstOrDefault(ip => ArpEngine.ToSubnet(ip) == subnet);
            var pick = await ArpEngine.PickFreeHostAsync(subnet, nic, cache, srcForProbe);
            var temp = pick.Ip;
            if (temp == null) { MessageBox.Show("该网段没有可用的临时地址（候选均被占用），无法设置同网段。"); return; }
            var err = await ArpEngine.AddTempIpAsync(nic.Name, temp);
            if (err != null)
            {
                // 同扫描路径：报错不代表地址没上去，还在就必须进撤销清单，否则用户没有任何补救入口
                if (ArpEngine.QueryLocalAddress(temp) != ArpEngine.AddressState.Missing)
                {
                    _addedIps.Add((nic.Name, temp));
                    MessageBox.Show("加临时地址时出错：" + err + "\n\n该地址可能仍留在网卡上，已放入「撤销临时地址」清单，可点它清理。",
                        "需要手动确认", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                MessageBox.Show("加临时地址失败：" + err);
                return;
            }

            // 与扫描同一条终验：地址必须真的落到网卡上，且不能与网络上其他设备重复
            var state = await ArpEngine.WaitAddressSettledAsync(temp, 1500);
            if (state != ArpEngine.AddressState.Ready)
            {
                // 撤销结果必须看：删失败还报「已撤销」，用户就失去重试入口（审核 C10）
                var rmErr = await ArpEngine.RemoveTempIpAsync(nic.Name, temp, CancellationToken.None);
                if (rmErr != null)
                {
                    _addedIps.Add((nic.Name, temp));   // 保留在撤销清单，用户可点「撤销临时地址」重试
                    MessageBox.Show($"临时地址 {temp} 不符合使用条件，且自动撤销失败：{rmErr}\n\n已放入「撤销临时地址」清单，请点它重试。",
                        "未能设置且撤销失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                MessageBox.Show(state == ArpEngine.AddressState.Duplicate
                        ? $"地址 {temp} 与网络上其它设备冲突，已撤销。请换一个网段或先在路由器上确认空闲地址。"
                        : ArpEngine.ExplainNotReady(state, temp, 4000),
                    "未能设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 用户主动保留，提权时不撤销。升级失败必须说出来：账本仍是 scan 的话，
            // 下次提权重启的启动回滚会把它删掉，「保留」承诺被静默击穿。
            if (!TempIpJournal.Record(nic.Name, temp, "user"))
                Log("⚠ 已设置同网段地址，但没能标记为「你主动保留」：" + TempIpJournal.LastError +
                    "（提权重启时可能被自动撤销，请留意）");
            _addedIps.Add((nic.Name, temp));
            Log($"已给电脑加了同网段地址 {temp}。现在可以用你的软件/浏览器访问传感器 {h.Ip} 了。");
            MessageBox.Show($"完成。\n\n电脑临时地址：{temp}\n传感器地址：{h.Ip}\n\n现在可以去连传感器了。", "已设置为同一网段", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally { _quickBusy = false; RefreshActions(); }
    }

    private async void BtnUndo_Click(object? sender, EventArgs e)
    {
        if (_quickBusy) return;
        if (_startupCleaning) { Log("正在清理上次残留的临时地址，请稍候再撤销。"); return; }
        if (_busy) { Log("扫描/监听进行中，先停止再撤销临时地址。"); return; }   // 审核 C02：撤销原先不检查 _busy
        if (_addedIps.Count == 0) { Log("当前没有工具添加的临时地址。"); return; }
        _quickBusy = true;
        try
        {
            var failed = new List<(string Nic, string Ip)>();
            var pending = _addedIps.AsEnumerable().Reverse().ToList();
            Log($"开始撤销 {pending.Count} 个临时地址…");
            foreach (var (n, ip) in pending)
            {
                var err = await ArpEngine.RemoveTempIpAsync(n, ip);
                if (err == null) Log($"已撤销临时地址 {ip}");
                else { failed.Add((n, ip)); Log($"撤销 {ip} 失败：{err}（已保留，可重试）"); }
            }
            _addedIps.Clear();
            // 撤销失败项保留在清单中，否则用户再也找不到补救入口
            _addedIps.AddRange(failed);
            if (failed.Count > 0)
                MessageBox.Show($"有 {failed.Count} 个临时地址未撤销成功，已保留在清单中，可再次点击撤销重试。" +
                    Environment.NewLine + "若持续失败，请在「网络连接 → 网卡属性 → IPv4」中手动移除。",
                    "部分未撤销", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (pending.Count > 0) Log("临时地址已全部撤销。");
        }
        finally { _quickBusy = false; RefreshActions(); }
    }

    private void BtnWeb_Click(object? sender, EventArgs e)
    {
        var h = SelectedHit(); if (h == null) return;
        try { Process.Start(new ProcessStartInfo($"http://{h.Ip}") { UseShellExecute = true }); }
        catch (Exception ex) { Log("打开浏览器失败：" + ex.Message); }
    }

    /// <summary>清空结果列表。只清「找到的设备」，不动日志、不动临时地址撤销清单（审核 C36）。</summary>
    private DateTime _clearArmedUntil;      // 「再点一次确认」的截止时刻（审核 V13）
    private const string ClearLabel = "清空结果";
    private const string ClearArmedLabel = "再点一次确认清空";

    private void BtnClearHits_Click(object? sender, EventArgs e)
    {
        if (_busy) { Log("扫描/监听进行中，先停止再清空结果。"); return; }
        if (_hits.Count == 0) { Log("结果列表已经是空的，没有需要清空的内容。"); return; }

        // 不可撤销的动作不弹模态框（现场节奏快，模态框会打断），改成按钮自己说话：
        // 第一次点击把文字换成「再点一次确认清空」，3 秒内再点才执行（审核 V13）
        if (DateTime.Now > _clearArmedUntil)
        {
            _clearArmedUntil = DateTime.Now.AddSeconds(3);
            _btnClearHits.Text = ClearArmedLabel;
            Log("再点一次「再点一次确认清空」以清空结果（3 秒内有效）。");
            _clearDisarmTimer.Stop();
            _clearDisarmTimer.Start();
            return;
        }
        _clearDisarmTimer.Stop();
        _clearArmedUntil = DateTime.MinValue;
        _btnClearHits.Text = ClearLabel;

        int n = _hits.Count;
        _hits.Clear();
        _hitByIp.Clear();
        // 空表上不该留着上次的排序箭头与排序状态，否则下次点表头的「升/降」初相是错的（审核 V17）
        _sortProp = null;
        _sortAsc = true;
        foreach (DataGridViewColumn c in _grid.Columns) c.HeaderCell.SortGlyphDirection = SortOrder.None;
        UpdateHitCount();
        // 清空命中不该把「已扫过」抹成「未扫」：只把命中绿块转成「已扫无设备」，其余覆盖状态保留（审核 UI-B）
        foreach (var kv in _subnetChips.ToList())
            if (kv.Value.State == ChipState.Found) MarkChip(kv.Key, ChipState.DoneEmpty);
        Log($"已清空 {n} 条结果（日志与你添加的临时地址都不受影响）。");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cts?.Cancel();
        // 防抖计时器必须停掉：否则关窗后还可能触发一次 UpdatePlan（C38 引入的对象，自己负责回收）
        _planDebounce.Stop();
        _planDebounce.Dispose();
        _clearDisarmTimer.Stop();
        _clearDisarmTimer.Dispose();

        if (_handingOff)
        {
            // 提权交接（审核 V01）：新进程的启动清理会回滚 scan 地址，这里不能再回滚——
            // 否则白等 N×6s，还会让子进程接手时看到已被清空的账本。
            if (!_log.IsDisposed)
                _log.AppendText($"[{DateTime.Now:HH:mm:ss}] 提权交接：临时地址交给新窗口清理。{Environment.NewLine}");
            base.OnFormClosing(e);
            return;
        }

        // 启动清理还在跑：有界等它结束（最多 15s）。超时也不启动第二轮 RollbackAll——
        // 后台清理全程持有账本锁，再调 RollbackAll 会无界阻塞 UI（审核 C06；每条 netsh 最坏约 6s）。
        // 此时直接退出：后台线程随进程结束，账本记录保留，下次启动继续回滚（netsh 与销账都幂等）。
        if (_startupCleanup != null && !_startupCleanup.IsCompleted)
        {
            bool done = false;
            try { done = _startupCleanup.Wait(15000); } catch { }
            if (!done)
            {
                if (!_log.IsDisposed)
                    _log.AppendText($"[{DateTime.Now:HH:mm:ss}] 启动清理仍在进行，临时地址账本已保留，下次启动会继续清理。{Environment.NewLine}");
                base.OnFormClosing(e);
                return;
            }
        }

        // 关键：不能依赖 async finally 回滚——进程随之退出，continuation 不会执行。
        // 账本里剩余的地址在这里同步清理（netsh 是同步进程调用，不依赖消息泵）。
        // excludeUser:true —— 只清工具临时加的 scan 地址；用户「设为同网段」的地址保留，
        // 否则提权路径「先保留后退出」立即被这里的关窗回滚推翻（承诺击穿的第一个入口）。
        // 注意：此处消息泵即将停止，用同步 AppendText 而非 Ui()/BeginInvoke，避免日志丢失。
        var (ok, fail) = TempIpJournal.RollbackAll(excludeUser: true);
        // 账本读不出来时 ok/fail 都是 0，若只看计数会表现为「无残留可清」——必须把原因写进日志
        var journalErr = TempIpJournal.LastError;
        // 注意运算符优先级：&& 高于 ||，必须加括号，否则 ok>0 时会绕过控件的释放检查
        if ((ok > 0 || fail > 0 || journalErr != null) && !_log.IsDisposed)
        {
            int kept = TempIpJournal.LastRollbackKept;
            var line = ok > 0 || fail > 0
                ? $"退出前已回滚 {ok} 个临时地址" +
                  (fail > 0 ? $"（{fail} 个失败，下次启动会重试）" : "") +
                  (kept > 0 ? $"；保留 {kept} 个你主动设置的地址未动" : "")
                : "退出前清理未执行：" + journalErr;
            _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}" + Environment.NewLine);
        }
        base.OnFormClosing(e);
    }
}
