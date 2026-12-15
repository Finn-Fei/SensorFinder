using System.Runtime.InteropServices;

namespace SensorFinder;

/// <summary>
/// 更新历史窗口：解析内嵌 CHANGELOG，按文档式排版渲染成独立对话框。
/// 从 MainForm 抽出（审核 V23）：这块是「纯解析 + 纯渲染 + 一个独立对话框」，
/// 与主窗体业务零耦合；留在 2400 行的 MainForm 里只会让回归风险随行数非线性上升。
/// 排版口径与原先完全一致（同一套 Theme 字体/颜色、EM_SETRECT 留白、自动布局标题区）。
/// </summary>
internal static class ChangelogView
{
    /// <summary>一个版本块（从 CHANGELOG 的 "## vX — 日期" 起，到下一个版本前）。</summary>
    internal sealed class ChangeVersion
    {
        public string Version = "";
        public string Date = "";
        public string Kind = "";
        public readonly List<string> Lines = new();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TEXTAREA
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")]
    internal static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref TEXTAREA lParam);
    internal const int EM_SETRECT = 0xB3;

    /// <summary>
    /// RichTextBox 的 Padding 不参与文本区布局（文字仍贴边），必须用 EM_SETRECT 设定文本矩形。
    /// EM_SETRECT 吃物理像素，不随 WinForms 缩放，故按 DeviceDpi 自行换算，否则高 DPI 下留白变窄。
    /// </summary>
    internal static void SetTextAreaPadding(RichTextBox rtb)
    {
        if (!rtb.IsHandleCreated || rtb.ClientSize.Width <= 0) return;
        double s = rtb.DeviceDpi / 96.0;
        var r = new TEXTAREA
        {
            Left = (int)(32 * s),                       // 左留白，长文阅读的基本要求
            Top = (int)(14 * s),
            Right = Math.Max((int)(40 * s), rtb.ClientSize.Width - (int)(26 * s)),
            Bottom = Math.Max((int)(40 * s), rtb.ClientSize.Height - (int)(20 * s)),
        };
        SendMessage(rtb.Handle, EM_SETRECT, IntPtr.Zero, ref r);
    }

    /// <summary>独立窗口展示内嵌的 CHANGELOG；解析成版本块后按文档式排版，而非直接倒出 markdown。</summary>
    /// <summary>列表项的悬挂缩进像素（由 Show 按 DPI 换算后写入，渲染期间只读）。</summary>
    private static int ListIndentPx;

    internal static Form? Show(IWin32Window? owner, bool modal, double dpiScale)
    {
        string md;
        try
        {
            using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("SensorFinder.CHANGELOG.md");
            md = stream == null ? "" : new StreamReader(stream, System.Text.Encoding.UTF8).ReadToEnd();
        }
        catch (Exception ex) { md = "读取更新历史失败：" + ex.Message; }

        var versions = ParseChangelog(md);
        ListIndentPx = (int)(14 * dpiScale);

        double s = dpiScale;
        var dlgWa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var dlg = new Form
        {
            Text = "更新历史 — 传感器 IP 查找器",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(Math.Min((int)(900 * s), dlgWa.Width - (int)(40 * s)),
                            Math.Min((int)(780 * s), dlgWa.Height - (int)(40 * s))),
            MinimumSize = new Size((int)(640 * s), (int)(420 * s)),
            BackColor = Theme.Surface,
            Font = Theme.Body,
            ShowInTaskbar = false,
        };

        // 顶部标题区：大标题 + 统计副标题 + 发丝分割线，建立文档层级。
        // 必须用自动布局：绝对坐标 + 固定高度在高 DPI 下会撞行（大标题行高随字体缩放，硬编码的 y 间距不变）。
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.Surface,
            Padding = new Padding((int)(32 * s), (int)(16 * s), (int)(32 * s), (int)(14 * s)),
            Margin = new Padding(0),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));

        header.Controls.Add(new Label
        {
            Text = "更新历史", Font = Theme.DocTitle, ForeColor = Theme.TextPrimary,
            AutoSize = true, Margin = new Padding(0, 0, 0, (int)(6 * s)),
        }, 0, 0);
        header.Controls.Add(new Label
        {
            Text = versions.Count == 0 ? "暂无记录" : $"{versions.Count} 个版本 · 最近更新 {versions[0].Date}",
            Font = Theme.Small, ForeColor = Theme.TextTertiary,
            AutoSize = true, Margin = new Padding((int)(1 * s), 0, 0, (int)(12 * s)),
        }, 0, 1);
        header.Controls.Add(new Panel { Dock = DockStyle.Fill, Height = 1, BackColor = Theme.Border }, 0, 2);

        var box = new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface, ForeColor = Theme.TextPrimary,
            Font = Theme.DocBody, WordWrap = true,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            DetectUrls = false,
        };

        var extraFonts = new List<Font>();
        try
        {
            if (versions.Count == 0) AppendRun(box, md, Theme.DocBody, Theme.TextPrimary);
            else RenderVersions(box, versions, extraFonts);

            box.SelectionStart = 0;
            box.SelectionLength = 0;
            box.HandleCreated += (_, _) => SetTextAreaPadding(box);
            box.Resize += (_, _) => SetTextAreaPadding(box);
            // AppendText 会把视图留在末尾，窗口显示后需显式滚回顶部，否则一打开就停在最旧的记录
            dlg.Shown += (_, _) =>
            {
                box.SelectionStart = 0;
                box.SelectionLength = 0;
                box.ScrollToCaret();
                SetTextAreaPadding(box);
            };

            // 底部关闭按钮 + 绑定为 CancelButton：按 Esc 也能关（审核 V20，原来只能点右上角 X）
            var footer = new Panel { Dock = DockStyle.Bottom, Height = (int)(56 * s), BackColor = Theme.Surface };
            var btnClose = new RoundedButton
            {
                Text = "关闭", Kind = BtnKind.Secondary, Size = new Size((int)(96 * s), (int)(34 * s)),
                Anchor = AnchorStyles.Right | AnchorStyles.Top,
                DialogResult = DialogResult.Cancel,
            };
            btnClose.Location = new Point(footer.ClientSize.Width - btnClose.Width - (int)(24 * s), (int)(11 * s));
            footer.Controls.Add(btnClose);
            dlg.CancelButton = btnClose;
            dlg.AcceptButton = btnClose;

            dlg.Controls.Add(box);
            dlg.Controls.Add(footer);
            dlg.Controls.Add(header);        // 后添加者先 Dock，header 占顶部
            if (modal)
            {
                dlg.ShowDialog(owner);
            }
            else
            {
                // 非模态（审计）路径原来永不释放字体与对话框（审核 V24）。
                // 改为关窗时释放：审计读控件坐标只在窗口开着时发生，关了就不再需要。
                dlg.FormClosed += (_, _) =>
                {
                    foreach (var f in extraFonts) f.Dispose();
                    dlg.Dispose();
                };
                dlg.Show(owner);
                return dlg;                // 审计用：调用方保留引用以便抓控件坐标
            }
        }
        finally
        {
            if (modal)
            {
                foreach (var f in extraFonts) f.Dispose();   // 行内粗体变体字体，用完即释放
                dlg.Dispose();
            }
            // 非模态（审计）不释放：窗口仍在显示，字体被 RichTextBox 持有
        }
        return null;   // 模态路径已释放
    }

    /// <summary>把 CHANGELOG 按 "## 版本 — 日期" 切成版本块；首个版本之前的说明性文字丢弃。</summary>
    internal static List<ChangeVersion> ParseChangelog(string md)
    {
        var list = new List<ChangeVersion>();
        ChangeVersion? cur = null;
        bool inTable = false;
        foreach (var raw in md.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("## "))
            {
                var h = line[3..];
                int dash = h.IndexOf('—');
                cur = new ChangeVersion
                {
                    Version = (dash > 0 ? h[..dash] : h).Trim(),
                    Date = dash > 0 ? h[(dash + 1)..].Trim() : "",
                };
                list.Add(cur);
                inTable = false;
                continue;
            }
            if (cur == null || line.Length == 0) { inTable = false; continue; }

            if (line.StartsWith("**类型**"))
            {
                // **类型**：xxx → 只取冒号后的值
                cur.Kind = line.Replace("**", "").TrimStart('类', '型', '：', ':').Trim();
                inTable = false;
                continue;
            }
            if (line.StartsWith("|"))
            {
                // |---|---| 分隔线不显示
                if (line.Replace("|", "").Replace("-", "").Replace(":", "").Trim().Length == 0) continue;
                if (!inTable) { inTable = true; continue; }   // 每个表格第一行是表头，跳过
                cur.Lines.Add(line);
                continue;
            }
            inTable = false;
            if (line.StartsWith("---")) continue;   // 版本内分隔线用间距替代
            cur.Lines.Add(line);
        }
        return list;
    }

    internal static void RenderVersions(RichTextBox rtb, List<ChangeVersion> versions, List<Font> extraFonts)
    {
        for (int i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            if (i > 0) rtb.AppendText("\n");    // 版本之间留呼吸

            // 版本行：版本号（强调色大字）· 日期 · 类型
            AppendRun(rtb, v.Version, Theme.DocVersion, Theme.Accent);
            if (v.Date.Length > 0)
            {
                AppendRun(rtb, "    ", Theme.Small, Theme.TextTertiary);
                AppendRun(rtb, v.Date, Theme.Small, Theme.TextTertiary);
            }
            if (v.Kind.Length > 0)
            {
                AppendRun(rtb, "    ", Theme.Small, Theme.TextTertiary);
                AppendRun(rtb, v.Kind, Theme.Small, Theme.TextSecondary);
            }
            rtb.AppendText("\n");

            foreach (var line in v.Lines)
            {
                if (line.StartsWith("### "))
                {
                    rtb.AppendText("\n");
                    AppendRun(rtb, line[4..], Theme.H2, Theme.TextPrimary);
                    rtb.AppendText("\n");
                }
                else if (line.StartsWith("|"))
                    RenderTableRow(rtb, line, extraFonts);
                else if (line.StartsWith("- ") || line.StartsWith("* "))
                {
                    AppendRun(rtb, "•  ", Theme.DocBody, Theme.Accent);
                    AppendInline(rtb, line[2..], Theme.DocBody, Theme.TextPrimary, extraFonts);
                    rtb.AppendText("\n");
                }
                else
                {
                    AppendInline(rtb, line, Theme.DocBody, Theme.TextPrimary, extraFonts);
                    rtb.AppendText("\n");
                }
            }
        }
    }

    /// <summary>
    /// 表格行渲染：4 列（问题修复表）→ 级别·位置·问题 + → 修复；
    /// 2 列（影响范围表）→ 键值行；其余降级为等宽文本。
    /// </summary>
    /// <summary>列表项缩进：首行顶格、折行与正文对齐（悬挂缩进），不再靠空格凑列位（审核 V20）。</summary>
    private static void SetListIndent(RichTextBox rtb, bool on)
    {
        rtb.SelectionIndent = on ? ListIndentPx : 0;
        rtb.SelectionHangingIndent = on ? ListIndentPx : 0;
    }

    internal static void RenderTableRow(RichTextBox rtb, string line, List<Font> extraFonts)
    {
        var cells = SplitTableRow(line);

        if (cells.Length == 3)
        {
            // 三列表格（如 v2.0.22 的「条 | 问题 | 修复」）：编号 + 问题 / 修复：…（审核 UI-E）
            // 原实现只认 4 列和 2 列，三列落到普通文本分支，竖线被替换成空格后长条目连成一段。
            SetListIndent(rtb, true);
            var no = cells[0].Replace("`", "").Replace("**", "");
            AppendRun(rtb, "● ", Theme.Small, Theme.AccentText);
            AppendRun(rtb, no, Theme.SmallBold, Theme.TextTertiary);
            AppendRun(rtb, "  ", Theme.Small, Theme.TextTertiary);
            AppendInline(rtb, cells[1], Theme.DocBody, Theme.TextPrimary, extraFonts);
            rtb.AppendText("\n");
            if (cells[2].Length > 0)
            {
                AppendRun(rtb, "   → ", Theme.DocBody, Theme.Success);
                AppendInline(rtb, cells[2], Theme.DocBody, Theme.TextSecondary, extraFonts);
                rtb.AppendText("\n");
            }
            SetListIndent(rtb, false);
            return;
        }

        if (cells.Length == 4)
        {
            SetListIndent(rtb, true);
            var level = cells[0].Replace("`", "").Replace("**", "");
            var levelColor = level.Contains("阻断") || level.Contains("严重") ? Theme.Danger
                           : level.Contains("一般") ? Theme.Warning
                           : Theme.TextTertiary;

            AppendRun(rtb, "● ", Theme.Small, levelColor);
            AppendRun(rtb, level, Theme.SmallBold, levelColor);
            AppendRun(rtb, "  ", Theme.Small, Theme.TextTertiary);
            AppendInline(rtb, cells[1], Theme.Small, Theme.TextTertiary, extraFonts);
            AppendRun(rtb, "   ", Theme.DocBody, Theme.TextPrimary);
            AppendInline(rtb, cells[2], Theme.DocBody, Theme.TextPrimary, extraFonts);
            rtb.AppendText("\n");

            if (cells[3].Length > 0)
            {
                AppendRun(rtb, "     → ", Theme.DocBody, Theme.Success);
                AppendInline(rtb, cells[3], Theme.DocBody, Theme.TextSecondary, extraFonts);
                rtb.AppendText("\n");
            }
            SetListIndent(rtb, false);
            return;
        }

        if (cells.Length == 2)
        {
            // 键值表（如「影响范围」）：键加粗，值次要色
            SetListIndent(rtb, true);
            AppendRun(rtb, "•  ", Theme.DocBody, Theme.Accent);
            AppendInline(rtb, cells[0], Theme.BodyBold, Theme.TextPrimary, extraFonts);
            AppendRun(rtb, "   ", Theme.DocBody, Theme.TextPrimary);
            AppendInline(rtb, cells[1], Theme.DocBody, Theme.TextSecondary, extraFonts);
            rtb.AppendText("\n");
            SetListIndent(rtb, false);
            return;
        }

        AppendInline(rtb, line.Replace("|", "  "), Theme.DocBody, Theme.TextSecondary, extraFonts);
        rtb.AppendText("\n");
    }

    /// <summary>
    /// 拆分表格行。不能直接 Split('|')——单元格内容里的 `|`（如描述符号本身的「（`#`、`|`、`**`）」）
    /// 会把列切错，必须跳过反引号内的竖线。
    /// </summary>
    internal static string[] SplitTableRow(string line)
    {
        var cells = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inCode = false;
        var body = line.Trim();
        if (body.StartsWith("|")) body = body[1..];
        if (body.EndsWith("|")) body = body[..^1];
        foreach (var c in body)
        {
            if (c == '`') { inCode = !inCode; sb.Append(c); continue; }
            if (c == '|' && !inCode) { cells.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        cells.Add(sb.ToString().Trim());
        return cells.ToArray();
    }

    /// <summary>
    /// 行内渲染：**粗体** → 粗体，`代码` → 等宽（保留内容，只去反引号字符）。
    /// 注意不能整体删除反引号——「（`#`、`|`、`**`）」这类描述符号本身的句子会变成「（#、、）」语义断裂。
    /// </summary>
    internal static void AppendInline(RichTextBox rtb, string line, Font baseFont, Color color, List<Font> extraFonts)
    {
        var sb = new System.Text.StringBuilder();
        int i = 0;
        while (i < line.Length)
        {
            if (line[i] == '*' && i + 1 < line.Length && line[i + 1] == '*')
            {
                int e = line.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (e > i + 1)
                {
                    if (sb.Length > 0) { AppendRun(rtb, sb.ToString(), baseFont, color); sb.Clear(); }
                    var bold = new Font(baseFont, FontStyle.Bold);
                    extraFonts.Add(bold);
                    AppendRun(rtb, line[(i + 2)..e], bold, color);
                    i = e + 2;
                    continue;
                }
            }
            if (line[i] == '`')
            {
                int e = line.IndexOf('`', i + 1);
                if (e > i)
                {
                    if (sb.Length > 0) { AppendRun(rtb, sb.ToString(), baseFont, color); sb.Clear(); }
                    AppendRun(rtb, line[(i + 1)..e], Theme.Mono, Theme.TextSecondary);
                    i = e + 1;
                    continue;
                }
            }
            sb.Append(line[i]);
            i++;
        }
        if (sb.Length > 0) AppendRun(rtb, sb.ToString(), baseFont, color);
    }

    internal static void AppendRun(RichTextBox rtb, string text, Font font, Color color)
    {
        if (text.Length == 0) return;
        rtb.SelectionStart = rtb.TextLength;
        rtb.SelectionLength = 0;
        rtb.SelectionFont = font;
        rtb.SelectionColor = color;
        rtb.AppendText(text);
    }
}
