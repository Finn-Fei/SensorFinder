using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace SensorFinder;

/// <summary>统一设计令牌：颜色、字体、圆角。所有界面元素只从这里取色取字体，保证风格一致。</summary>
internal static class Theme
{
    public static Color Hex(string s) => ColorTranslator.FromHtml(s);

    /// <summary>sRGB 分量转线性值（WCAG 相对亮度计算用）。</summary>
    private static double Linear(byte c)
    {
        double s = c / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    /// <summary>WCAG 相对亮度。</summary>
    public static double Luminance(Color c) =>
        0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    /// <summary>两色对比度（1–21）。</summary>
    public static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        if (la < lb) (la, lb) = (lb, la);
        return (la + 0.05) / (lb + 0.05);
    }

    /// <summary>
    /// 焦点框颜色：按底色明暗自动反色。
    /// 必须这样做——曾固定用 Accent 画焦点框，而 Primary 按钮底色恰好也是 Accent，
    /// 键盘聚焦时框线与底色同色，等于完全没有焦点提示（WCAG 2.4.7 不达标）。
    /// </summary>
    public static Color FocusRing(Color background)
    {
        if (background.IsEmpty || background == Color.Transparent) background = Surface;
        return Luminance(background) < 0.45 ? Color.White : Hex("#1E3A8A");
    }

    // 背景与容器
    public static readonly Color Bg = Hex("#EDF1F7");
    public static readonly Color Surface = Hex("#FFFFFF");
    public static readonly Color SurfaceAlt = Hex("#F7F9FC");
    public static readonly Color SurfaceSunken = Hex("#FBFCFE");
    public static readonly Color Border = Hex("#E3E9F2");
    public static readonly Color BorderSoft = Hex("#EEF2F7");

    // 文本层级
    public static readonly Color TextPrimary = Hex("#101828");
    public static readonly Color TextSecondary = Hex("#475467");
    /// <summary>三级文本。原 #667085 在 Bg(#EDF1F7) 上实测对比度 4.39，未达 WCAG AA 的 4.5；
    /// 调深至 #5F6B7D 后为 4.76，仍保持"弱于正文"的层次感。</summary>
    public static readonly Color TextTertiary = Hex("#5F6B7D");
    public static readonly Color TextInverse = Hex("#FFFFFF");

    // 语义色
    public static readonly Color Accent = Hex("#2563EB");
    public static readonly Color AccentHover = Hex("#1D4ED8");
    public static readonly Color AccentPress = Hex("#1E40AF");
    public static readonly Color AccentSoft = Hex("#EBF1FF");
    /// <summary>浅蓝底（AccentSoft）上的文字色：Accent 只有 4.57 余量太薄，换成 AccentHover（审核 V21）。</summary>
    public static readonly Color AccentText = Hex("#1D4ED8");
    public static readonly Color AccentDisabled = Hex("#C7D3EA");

    public static readonly Color Success = Hex("#0E7A56");
    public static readonly Color SuccessSoft = Hex("#DEF5E7");
    public static readonly Color Warning = Hex("#96530A");
    public static readonly Color WarningSoft = Hex("#FDF0D5");
    public static readonly Color Danger = Hex("#C0372B");
    public static readonly Color DangerHover = Hex("#AE3128");
    public static readonly Color DangerPress = Hex("#9E2B22");
    public static readonly Color DangerSoft = Hex("#FDECEA");

    // 按钮交互态 / 进度轨道 / 品牌渐变终点：原为内联色值，集中于此便于换肤
    public static readonly Color GhostPress = Hex("#E7ECF5");
    public static readonly Color GhostHover = Hex("#F0F4FA");
    public static readonly Color ButtonPress = Hex("#E8EDF5");
    public static readonly Color ButtonHover = Hex("#F4F7FB");
    public static readonly Color BorderHover = Hex("#CBD5E4");
    public static readonly Color ProgressTrack = Hex("#E6EBF3");
    public static readonly Color LogoGradientEnd = Hex("#5B8DEF");

    // 字体
    public const string UiFamily = "Microsoft YaHei UI";
    public const string MonoFamily = "Consolas";

    public static readonly Font H1 = new(UiFamily, 15F, FontStyle.Bold);
    public static readonly Font H2 = new(UiFamily, 10.5F, FontStyle.Bold);
    /// <summary>核心输出区的标题（比 H2 大一档，突出「找到的设备」）。</summary>
    public static readonly Font SectionTitle = new(UiFamily, 12F, FontStyle.Bold);
    public static readonly Font Body = new(UiFamily, 9F);
    public static readonly Font BodyBold = new(UiFamily, 9F, FontStyle.Bold);
    public static readonly Font Small = new(UiFamily, 8.5F);
    public static readonly Font SmallBold = new(UiFamily, 8.5F, FontStyle.Bold);
    public static readonly Font Large = new(UiFamily, 11F, FontStyle.Bold);
    public static readonly Font Mono = new(MonoFamily, 9F);
    /// <summary>过程说明日志：等宽但比 Mono 大一档，长时间阅读不费眼。</summary>
    public static readonly Font LogMono = new(MonoFamily, 9.5F);
    // 文档阅读器（更新历史窗口）：长文阅读需要比界面正文更大的字号与更清晰的层级
    public static readonly Font DocTitle = new(UiFamily, 17F, FontStyle.Bold);
    public static readonly Font DocVersion = new(UiFamily, 13F, FontStyle.Bold);
    public static readonly Font DocBody = new(UiFamily, 10F);
    // 结果表格专用：比正文大一档，设备清单是全界面最重要的数据
    public static readonly Font GridBody = new(UiFamily, 10F);
    public static readonly Font GridBodyBold = new(UiFamily, 10F, FontStyle.Bold);
    public static readonly Font GridHeader = new(UiFamily, 10F, FontStyle.Bold);
    public static readonly Font MonoBold = new(MonoFamily, 10.5F, FontStyle.Bold);
    /// <summary>网段看板方块：7→9pt，核心状态指示不能再小到看不清。</summary>
    public static readonly Font BoardChip = new(UiFamily, 9F, FontStyle.Bold);
    public static readonly Font EmptyState = new(UiFamily, 10.5F);
    public static readonly Font LegendGlyph = new(UiFamily, 10F);
    public static readonly Font LogoFont = new(UiFamily, 11F, FontStyle.Bold);

    // 共享字体由 Theme 持有，控件不得 Dispose，否则其他控件会引用到已释放对象
    private static readonly HashSet<Font> SharedFonts = new()
    {
        H1, H2, SectionTitle, Body, BodyBold, Small, SmallBold, Large, Mono, LogMono,
        DocTitle, DocVersion, DocBody,
        GridBody, GridBodyBold, GridHeader, MonoBold, BoardChip, LogoFont, EmptyState, LegendGlyph
    };
    public static bool IsSharedFont(Font f) => SharedFonts.Contains(f);

    public const int Radius = 12;
    public const int RadiusBtn = 8;
}

internal static class Gfx
{
    /// <summary>生成圆角矩形路径。半径自动收敛到不超过半边尺寸。</summary>
    public static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        if (r.Width <= 1 || r.Height <= 1) { p.AddRectangle(r); return p; }
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 2) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

internal enum BtnKind { Primary, Secondary, Danger, Ghost, GhostDanger }

/// <summary>圆角卡片容器。高度随内容自动调整（AutoFit），避免固定行高在不同 DPI 下被裁。</summary>
internal class Card : Panel
{
    [DefaultValue(Theme.Radius)]
    public int Radius { get; set; } = Theme.Radius;
    [DefaultValue(typeof(Color), "White")]
    public Color SurfaceColor { get; set; } = Theme.Surface;
    [DefaultValue(typeof(Color), "White")]
    public Color BorderColor { get; set; } = Theme.Border;
    /// <summary>左侧强调竖条颜色，用于区分主/次模块。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? AccentStrip { get; set; }
    [DefaultValue(true)]
    public bool AutoFitHeight { get; set; } = true;

    public Card()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        Padding = new Padding(16, 12, 16, 12);
        Margin = new Padding(0);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { /* 全部在 OnPaint 内绘制，避免直角底边露出 */ }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Gfx.Round(r, Radius);
        using (var b = new SolidBrush(SurfaceColor)) g.FillPath(b, path);
        using (var p = new Pen(BorderColor)) g.DrawPath(p, path);

        if (AccentStrip is Color stripColor)
        {
            var strip = new Rectangle(0, 14, 4, Math.Max(16, Height - 28));
            using var sp = Gfx.Round(strip, 0);
            using var sb = new SolidBrush(stripColor);
            g.FillRectangle(sb, strip);
        }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (!AutoFitHeight) return;
        int need = 0;
        foreach (Control c in Controls)
        {
            if (c.Visible) need = Math.Max(need, c.Bottom + c.Margin.Bottom);
        }
        need += Padding.Top + Padding.Bottom;
        if (need > 0 && Height != need)
        {
            Height = need;
            Invalidate();
        }
    }
}

/// <summary>圆角按钮：自绘背景与文字，支持主/次/危险/幽灵四种语义与悬停、按下反馈。</summary>
internal sealed class RoundedButton : Button
{
    private BtnKind _kind = BtnKind.Secondary;
    private bool _hover, _down;

    public RoundedButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        AutoSize = true;
        MinimumSize = new Size(0, 36);
        Cursor = Cursors.Hand;
        Font = Theme.BodyBold;
        BackColor = Theme.Surface;
        ForeColor = Theme.TextPrimary;
        Margin = new Padding(0);
    }

    [DefaultValue(BtnKind.Secondary)]
    public BtnKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var m = TextRenderer.MeasureText(Text ?? "", Font);
        return new Size(m.Width + 36, Math.Max(36, m.Height + 16));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);

        Color back, fore;
        Color border = Color.Empty;
        switch (_kind)
        {
            case BtnKind.Primary:
                back = !Enabled ? Theme.AccentDisabled : _down ? Theme.AccentPress : _hover ? Theme.AccentHover : Theme.Accent;
                fore = !Enabled ? Theme.TextSecondary : Theme.TextInverse;
                break;
            case BtnKind.Danger:
                back = !Enabled ? Theme.SurfaceAlt : _down ? Theme.DangerPress : _hover ? Theme.DangerHover : Theme.Danger;
                fore = !Enabled ? Theme.TextTertiary : Theme.TextInverse;
                border = !Enabled ? Theme.Border : Color.Empty;
                break;
            case BtnKind.Ghost:
                back = !Enabled ? Color.Transparent : _down ? Theme.GhostPress : _hover ? Theme.GhostHover : Color.Transparent;
                fore = !Enabled ? Theme.TextTertiary : Theme.TextSecondary;
                break;
            case BtnKind.GhostDanger:
                // 破坏性但低频的动作：仍是幽灵按钮（不抢视觉），文字用危险色表明「不可撤销」
                back = !Enabled ? Color.Transparent : _down ? Theme.GhostPress : _hover ? Theme.GhostHover : Color.Transparent;
                fore = !Enabled ? Theme.TextTertiary : Theme.Danger;
                break;
            default:
                back = !Enabled ? Theme.SurfaceAlt : _down ? Theme.ButtonPress : _hover ? Theme.ButtonHover : Theme.Surface;
                fore = !Enabled ? Theme.TextTertiary : Theme.TextPrimary;
                border = _hover || _down ? Theme.BorderHover : Theme.Border;
                break;
        }

        using var path = Gfx.Round(r, Theme.RadiusBtn);

        // 先用父容器底色把整个控件区域擦一遍——**包括圆角外的四个角**。
        // Ghost 样式没有自己的底色（back 为 Transparent 时下面会跳过填充），若不主动擦除，
        // 屏幕缓冲区里上一帧的内容会残留：实测（真实屏幕 BitBlt 抓图）未悬停时文字出现两遍重影、
        // 鼠标移开后悬停灰底不消失。DrawToBitmap 每次都是全新渲染，永远看不到这类残留，
        // 所以只有抓真实屏幕才能验证（tools/sf_screen_probe.py）。
        var erase = Parent?.BackColor ?? Theme.Surface;
        if (erase.A == 0) erase = Theme.Surface;
        using (var eb = new SolidBrush(erase)) g.FillRectangle(eb, new Rectangle(0, 0, Width, Height));

        if (back != Color.Transparent)
        {
            using var b = new SolidBrush(back);
            g.FillPath(b, path);
        }
        if (border != Color.Empty)
        {
            using var p = new Pen(border);
            g.DrawPath(p, path);
        }

        TextRenderer.DrawText(g, Text ?? "", Font, r, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        // 键盘焦点指示：只在系统启用"键盘提示"时绘制，鼠标点击不出现虚框。
        // 颜色随底色反色，保证深色按钮上也能看见。
        if (Focused && ShowFocusCues)
        {
            using var fp = Gfx.Round(Rectangle.Inflate(r, -3, -3), Math.Max(2, Theme.RadiusBtn - 2));
            using var pen = new Pen(Theme.FocusRing(back), 2) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, fp);
        }
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}

/// <summary>
/// 网段方块状态（审核 UI-B）：把「是否扫过」与「是否找到」拆开。
/// Idle=未扫；Scanning=正在扫；DoneEmpty=扫完无设备；Skipped=被跳过/临时地址没生效；Found=找到设备。
/// </summary>
internal enum ChipState { Idle, Scanning, DoneEmpty, Skipped, Found }

/// <summary>胶囊标签/徽章：颜色即语义（灰=待处理、黄=进行中、绿=成功）。同时用于状态徽章与网段方块。</summary>
internal sealed class Chip : Control
{
    private bool _bold;
    private bool _interactive;

    /// <summary>
    /// 可交互模式：允许 Tab 聚焦、Enter/Space 触发 Click、绘制焦点框。
    /// 默认关闭——网段方块数量多，若全部进 Tab 序列会严重干扰键盘导航。
    /// </summary>
    [DefaultValue(false)]
    public bool Interactive
    {
        get => _interactive;
        set
        {
            if (_interactive == value) return;
            _interactive = value;
            SetStyle(ControlStyles.Selectable, value);
            TabStop = value;
            Cursor = value ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    /// <summary>业务状态独立于颜色，避免改配色时用颜色反推状态导致逻辑错乱。</summary>
    [DefaultValue(ChipState.Idle)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ChipState State { get; set; } = ChipState.Idle;

    public Chip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        Text = "";
        Font = Theme.Small;
        ForeColor = Theme.TextSecondary;
        BackColor = Theme.SurfaceAlt;
        Margin = new Padding(0, 0, 6, 6);
        Size = MeasureChip();
    }

    [DefaultValue(false)]
    public bool Bold
    {
        get => _bold;
        set
        {
            if (_bold == value) return;   // 避免每次 MarkChip 都 new Font 泄漏 GDI 句柄
            _bold = value;
            // 只切换字重，保留调用方设定的字号（网段方块 9pt 不能被 SmallBold 的 8.5pt 覆盖）
            var old = Font;
            Font = new Font(old.FontFamily, old.Size, value ? FontStyle.Bold : FontStyle.Regular);
            if (!Theme.IsSharedFont(old)) old.Dispose();
            Invalidate();
        }
    }

    private int _reserveWidth;

    /// <summary>
    /// 宽度下限：给「状态符号会变宽」的方块预留位置，避免换态时宽度跳动（审核 V14）。
    /// 赋值必须重新测量——否则常态仍是按无符号文本算出的窄宽度，一换态就跳（--audit-ui 抓出来的）。
    /// </summary>
    [DefaultValue(0)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ReserveWidth
    {
        get => _reserveWidth;
        set
        {
            if (_reserveWidth == value) return;
            _reserveWidth = value;
            Size = MeasureChip();
            Invalidate();
        }
    }

    private Size MeasureChip()
    {
        var m = TextRenderer.MeasureText(Text ?? "", Font);
        return new Size(Math.Max(m.Width + 16, ReserveWidth), m.Height + 6);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Size = MeasureChip();
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Size = MeasureChip();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Gfx.Round(r, (Height - 1) / 2);
        using (var b = new SolidBrush(BackColor)) g.FillPath(b, path);
        TextRenderer.DrawText(g, Text ?? "", Font, r, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        // 可交互胶囊的键盘焦点指示（颜色随底色反色，避免与胶囊底色同色而隐形）
        if (_interactive && Focused && ShowFocusCues)
        {
            using var fp = Gfx.Round(Rectangle.Inflate(r, -2, -2), Math.Max(2, (Height - 5) / 2));
            using var pen = new Pen(Theme.FocusRing(BackColor), 2) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, fp);
        }
    }

    // Enter 默认会被容器当作对话框键吞掉，这里声明为输入键才能收到 KeyDown
    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_interactive && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
        {
            OnClick(EventArgs.Empty);   // 与鼠标点击等效，触发已绑定的 Click 处理器
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    /// <summary>
    /// Bold 会 new 一个私有 Font。控件被 Remove/销毁时若只丢引用不 Dispose，字体对象要等 GC 终结器回收，
    /// 期间窗口句柄也不会释放——实测（--audit-gdi）：退化为 Controls.Clear() 后重建 100 轮，
    /// USER 对象 +769；GDI 对象数反而不涨（Font 句柄被终结器回收了），说明「靠 GC」的代价是句柄滞留。
    /// 共享字体（Theme.*）绝不能在这里释放：其它控件还在用同一个实例。
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        var f = Font;
        base.Dispose(disposing);
        if (disposing && f != null && !Theme.IsSharedFont(f))
        {
            try { f.Dispose(); } catch { /* 已被别处释放，忽略 */ }
        }
    }
}

/// <summary>细线进度条：替代系统 ProgressBar，保留同名 Style / Value 接口，调用方无需改动。</summary>
internal sealed class LineProgress : Control
{
    private ProgressBarStyle _style = ProgressBarStyle.Blocks;
    private int _value;
    private int _offset;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };

    public LineProgress()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 8;
        MinimumSize = new Size(60, 8);
        _timer.Tick += (_, _) =>
        {
            _offset = (_offset + 10) % Math.Max(1, Width);
            Invalidate();
        };
    }

    [DefaultValue(ProgressBarStyle.Blocks)]
    public ProgressBarStyle Style
    {
        get => _style;
        set
        {
            _style = value;
            if (value == ProgressBarStyle.Marquee) { _offset = 0; _timer.Start(); }
            else _timer.Stop();
            Invalidate();
        }
    }

    [DefaultValue(0)]
    public int Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 100); Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int h = Math.Min(8, Height);
        if (h <= 2) return;
        var track = new Rectangle(0, (Height - h) / 2, Width, h);

        var clip = g.Clip;
        using (var trackPath = Gfx.Round(track, h / 2))
        {
            using var tb = new SolidBrush(Theme.ProgressTrack);
            g.FillPath(tb, trackPath);
            g.SetClip(trackPath, CombineMode.Replace);

            if (_style == ProgressBarStyle.Marquee)
            {
                int w = Math.Max(80, Width / 4);
                int x = (int)((_offset / (double)Math.Max(1, Width)) * (Width + w)) - w;
                var seg = new Rectangle(x, track.Y, w, h);
                using var sb = new SolidBrush(Theme.Accent);
                using var segPath = Gfx.Round(seg, h / 2);   // 原实现直接传给 FillPath，每帧漏一条 GraphicsPath（审核 C17）
                g.FillPath(sb, segPath);
            }
            else if (_value > 0)
            {
                int w = Math.Max(h, (int)(Width * _value / 100.0));
                var seg = new Rectangle(0, track.Y, Math.Min(Width, w), h);
                using var sb = new SolidBrush(Theme.Accent);
                using var segPath = Gfx.Round(seg, h / 2);   // 同上（审核 C17）
                g.FillPath(sb, segPath);
            }
            g.Clip = clip;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>左上角品牌标记。</summary>
internal sealed class LogoMark : Control
{
    public LogoMark()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(44, 44);
        Margin = new Padding(0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Gfx.Round(r, 13);
        using (var b = new LinearGradientBrush(r, Theme.Accent, Theme.LogoGradientEnd, 55f))
            g.FillPath(b, path);
        TextRenderer.DrawText(g, "IP", Theme.LogoFont, r, Theme.TextInverse,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}
