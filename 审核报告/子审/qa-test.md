# SensorFinder v2.0.7 测试体系可信度独立评审（QA/测试架构视角）

- 评审日期：2026-11-22
- 评审对象：`C:\Users\KingFei\WorkBuddy\开发任务\SensorFinder`（.NET 9 WinForms，v2.0.7）
- 评审范围：`tools/` 全部 5 个脚本逐行、`Program.cs` 全部审计入口逐行、`CHANGELOG.md` 全文、`MainForm.cs`/`ArpEngine.cs`/`UiKit.cs`/`SensorFinder.csproj`/`app.manifest` 全文（作为覆盖盲区与回归映射的依据）。
- 评审方式：**纯静态逐行分析**。未运行任何进程、未执行任何网络/进程操作命令（本次工具集亦无执行能力）；未做像素级图片核验。涉及运行时行为的判断均标注机理与置信度。
- 严重度：P0=验证体系可产生"全绿假象"的阻断性缺陷；P1=守护网重大漏洞/工具自身重大缺陷；P2=显著削弱验证强度；P3=工程卫生。
- 置信度：**确认**=代码/文本证据直接支持；**疑似**=机理成立但依赖未记录的历史环境或运行时行为，未实测。

## 总览

共 **22 条发现：P0×1，P1×12，P2×7，P3×2**。

核心结论：这套验证体系的"全通过"信号强度远低于 CHANGELOG 的表述。最关键的问题是**门禁空洞化**——布局审计在输入为空/程序崩溃时输出"控件总数 0，问题 0 条"，而 `sf_verify.py` 恰好以该子串判 PASS，且不检查被测进程退出码（F-01）；叠加 dump 的 CR 转义缺陷导致 `_emptyState` 与 `_log` 两个历史缺陷高发控件**从未真正进入审计**（F-02）、utf-8→gbk 编码错配（F-03）、MinimumSize 钳制导致宣称的小尺寸测试实际从未发生（F-04），"5 尺寸/3 状态 × 97 控件 × 0 问题"的验证记录在多个维度上名不副实。截图管线文件名断裂（F-05）、PrintWindow 半幅问题工具仍在使用（F-07）、彩蛋测试无退出码且注入方式自述无效（F-08）使像素/交互两条验证线实际不构成门禁。CHANGELOG 的"dotnet run 是 DPI-unaware"关键认知**不成立**（F-09）。selftest 15 项中 1 项恒真、2 项环境条件性缺席，且对 TempIpJournal、PickFreeHost、MarkChip、日志滚动等最高风险函数零覆盖（F-10/F-12/F-13/F-14）。

---

## A. 验证工具自身缺陷

### F-01【P0｜确认】门禁空洞化：空输入/崩溃/未创建窗口均判 PASS，且不看退出码、不校验控件数

- 位置与摘录：
  - `tools/sf_layout_audit.py:76`：`print(f"控件总数 {len(nodes)}，问题 {len(issues)} 条")`——`nodes=[]` 时输出"控件总数 0，问题 0 条"，脚本无任何最小节点数断言，恒退出 0。
  - `tools/sf_verify.py:58-59`：`def fails(line): return "问题 0 条" not in line`——唯一判据是末行子串。
  - `tools/sf_verify.py:35-38`：`run_layout` 只取 `p.stdout`，**不检查 `p.returncode`**。
  - `Program.cs:151`：`if (form.HistoryDialog == null) { Console.WriteLine("历史窗口未创建"); return 2; }`——退出码 2 被 sf_verify 无视；该行不匹配审计正则 → 0 节点 → "问题 0 条" → PASS。
- 机理：三条失败路径全部通向"全绿"：① exe 启动即崩溃（如 MainForm 构造函数抛异常——v2.0.0 备注里真实发生过 Ui() 守卫导致构造期异常类回归）→ `--layout` stdout 为空 → 审计 0 节点 0 问题 → PASS；② `--layout-history` 窗口未创建返回 2 → 同样 PASS；③ 控件大量消失（v2.0.0 曾发生 92→79 网段方块全灭）→ 剩余控件 0 问题 → PASS。注意 `--selftest` 路径（`Program.cs:11-12`）**不构造 MainForm**，因此"窗体构造完全损坏"时 selftest 仍可 15 PASS——整套 sf_verify 可对一个打不开主窗口的程序报"全部通过"。
- 影响：回归守护网的最基本承诺（"程序坏了会红"）不成立；这是验证工具可信度的最高级别缺陷。
- 建议：① sf_verify 检查每次 subprocess 的 returncode≠0 即 FAIL；② 审计脚本对 `len(nodes)<阈值`（如 <90）或 stdin 为空直接报错并以非 0 退出；③ sf_verify 断言控件总数落在基线区间（如 95±3）并断言关键控件名存在（见 E-1 断言示例）；④ 以退出码而非末行子串作门禁。
- 置信度：确认（代码路径直接推演；未实测崩溃场景）。

### F-02【P1｜确认】dump 只转义 \n 不转义 \r：`_emptyState` 与 `_log` 节点被静默丢弃，历史缺陷控件长期漏审

- 位置与摘录：
  - `Program.cs:192`：`Console.WriteLine($"{pad}{c.GetType().Name} '{c.Text.Replace("\n", "\\n")}' bounds=...")`——仅替换 `\n`，`\r` 原样输出。
  - `MainForm.cs:994`：`_emptyState.Text = "还没有找到设备\r\n点上方「开始扫描」，或先用「开始监听」等设备通电自报";`
  - `MainForm.cs:1255`：`_log.AppendText($"[...] {msg}{Environment.NewLine}")`——TextBox.Text 含多个 `\r\n`。
  - `tools/sf_layout_audit.py:16`：`for line in OUT.splitlines():`——Python `splitlines()` 会在裸 `\r` 处切行。
- 机理：含 `\r` 的 dump 行被切成多个碎片：前半段无 `bounds=`、后半段以 `\` 或 `[` 开头，均不匹配 `line_re`（`sf_layout_audit.py:13`）→ 节点被**无声跳过**。空状态 Label 与日志 TextBox 恰好是 v2.0.4（日志滚动/滚动条）与 v2.0.6（空状态压成 1px）修复的核心控件。
- 影响：① 这两个控件的越界/重叠/零尺寸从未被检查；② "97 控件"是丢节点后的计数，CHANGELOG 各版控件数对比（92/93/95/97）的口径本身失真；③ 与 F-11 叠加后，"空状态被压成 1px"这一已发生过的缺陷类别在现审计下**完全不可检出**。
- 建议：Dump 同时转义 `\r`→`\\r`、`\n`→`\\n`、单引号；审计侧统计"dump 行数 vs 解析成功节点数"，不一致即报错退出（防任何未来的静默丢行）。
- 置信度：确认（转义与 splitlines 行为均为确定语义）。
### F-03【P1｜确认】编码链路错配：sf_verify 以 utf-8 喂入，sf_layout_audit 按 gbk 解码；且解码顺序与真实输出编码相反

- 位置与摘录：
  - `tools/sf_verify.py:52`：`subprocess.run([sys.executable, AUDIT], input=text.encode("utf-8"), ...)`
  - `tools/sf_layout_audit.py:7`：`OUT = sys.stdin.buffer.read().decode("gbk", errors="replace")`
  - `tools/sf_verify.py:41-48`：`decode()` 先试 utf-8 再试 gbk；而 `Program.cs:66`（selftest）显式 `Console.OutputEncoding = Encoding.UTF8`，`LayoutDump` 路径未设置 → 走控制台默认代码页（中文系统 cp936/GBK）。
- 机理：三段编码互不一致：exe（GBK）→ sf_verify.decode（先 utf-8 后 gbk，GBK 中文几乎必然 utf-8 解码失败而回退 gbk，侥幸正确）→ 再 encode utf-8 → audit 按 gbk 解码 → **中文文本全部乱码**（如"传感器"utf-8 9 字节按 gbk 变成 4-5 个错字）。`errors="replace"` 吞掉非法字节，不报错。
- 影响：① 审计的"[疑似截断]"启发式（`sf_layout_audit.py:72`）按 `ord(c)>127` 计双宽——乱码后字符数与宽度全错，截断检测输出不可信；② issue 报告中的控件文本乱码，定位困难；③ 布局几何断言（坐标为 ASCII）侥幸不受影响，这解释了"实测全通过"却掩盖了链路已坏；④ 一旦未来输出中出现恰好构成合法 utf-8 序列的 GBK 字节，decode 顺序还会选错编码。CHANGELOG v2.0.1 专门修过"审计工具忽略 stdin"的问题，但修的是通路、没修编码契约。
- 建议：统一契约：`LayoutDump.Run/RunHistory` 首行设 `Console.OutputEncoding = Encoding.UTF8`；sf_verify 与 audit 全链 utf-8；audit 解码失败（strict）即报错退出而非 replace。
- 置信度：确认（静态链路推演；乱码对几何断言无影响、对文本启发式有影响为确定结论）。

### F-04【P1｜确认】MinimumSize 钳制使"小尺寸测试"从未发生：1366x768 实测为 1366x940，1024x768 实测为 1024x940

- 位置与摘录：
  - `MainForm.cs:71`：`MinimumSize = new Size(Math.Min((int)(1024 * s), wa.Width), Math.Min((int)(940 * s), wa.Height));`
  - `Program.cs:135`：`if (w > 0 && h > 0) form.Size = new Size(w, h);`——WinForms `Form.Size` setter 会被 MinimumSize 钳制（SetBoundsCore 内部约束），设小无效。
  - `CHANGELOG.md:92`：宣称审计过 `1024x820 / 1024x940 / 1180x1040 / 1366x768 / 1920x1080` 五尺寸。
- 机理与推算（100% DPI，s=1.0，工作区足够大）：MinimumSize=1024×940。`--layout 1366 768` → 宽 1366>1024 生效，高 768<940 被钳到 940 → **实际窗口 1366×940**；`--layout 1024 768` → **实际 1024×940**。即 v2.0.6 宣称的 5 尺寸中"1366x768"与"1024x820"两项从未以宣称尺寸运行过（1024x820 同样被钳到 1024×940）；5 尺寸实际只覆盖 4 种高度中的 2 种（940/1040/1080）。另注：175% DPI 下 MinimumSize=1792×1645，若工作区高 <1645 会被 wa.Height 钳制，此时 sf_verify 传入的 `int(1024*1.75)=1792, int(940*1.75)=1645` 同样可能触发高度钳制——即 175% 下"1024×940 最小态"的实际高度取决于工作区，CHANGELOG 记录 1029/940 等数字未附实际 bounds 回读。审计 dump 首行含 Form 自身 bounds 可验证，但 sf_verify 不核对该行。
- 影响：① "低于最小高度的表现"（正是 v2.0.6 把最小高从 900 提到 940 想防的场景）不可测；② 验证记录中的尺寸标签与实际测试对象不符，属于**验证声明失真**；③ 掩盖了一个真实产品问题：768 高的工控屏（1366×768 常见）上该程序根本无法完整显示（最小高 940>768），CHANGELOG v2.0.6 自己也承认"低于此值的屏幕会受限"，但测试体系没有把这一点作为显式断言/已知限制守护。
- 建议：① `--layout` 在设置 Size 后回读 `form.Size` 并在 dump 首行输出"requested=WxH actual=WxH"，sf_verify 比对，不一致输出 WARN/FAIL；② 若要真正测试被钳前的布局，提供 `--layout-force`（临时清 MinimumSize）或明确声明"最小尺寸以下不在支持范围"并加断言 `actual.Height>=940*s`；③ 把 1366×768 屏幕列为显式不支持场景写入文档与测试。
- 置信度：确认（Form.MinimumSize 钳制为 WinForms 确定行为；尺寸为按代码推算）。

### F-05【P1｜确认】截图管线文件名断裂：sf_ui_capture 写 final*.png，sf_pixel_audit 读 demo.png，两脚本从未衔接

- 位置与摘录：
  - `tools/sf_ui_capture.py:52-56`：`for label,W,H in [("final",1180,1040),("final_min",1024,940),("final_max",1920,1080)]: ... im=capture(h, os.path.join(OUTDIR,f"{label}.png"))`
  - `tools/sf_pixel_audit.py:7`：`PATH = r"C:/Users/KingFei/AppData/Local/Temp/sf_ui/demo.png"`
- 机理：capture 只产出 `final.png / final_min.png / final_max.png`，pixel_audit 硬编码读取 `demo.png`。若 demo.png 不存在则 FileNotFoundError；若存在则是**历史遗留旧图**——像素审计审的可能是几个版本之前的界面。两者也无参数传递机制。
- 影响：像素配色审计要么直接失败、要么给出基于陈旧证据的结论；CHANGELOG 中"绿块实心绿像素 5706"类实证无法用现管线复现（该数字属于旧图或另一条未入库的流程）。
- 建议：pixel_audit 接受 argv 路径（默认 final.png），capture 结束时打印产物清单；或直接废弃 capture，统一走 `--shot`（见 F-07）并让 pixel_audit 消费 `--shot` 的输出名约定（`x.png` / `x_history.png`，`Program.cs:179`）。
- 置信度：确认。

### F-06【P1｜确认】taskkill /IM SensorFinder.exe /F 会误杀用户正在运行的实例，并制造临时 IP 残留

- 位置与摘录：
  - `tools/sf_ui_capture.py:41`、`tools/sf_egg_test.py:14`：`subprocess.run(["taskkill","/IM","SensorFinder.exe","/F"],capture_output=True)`
- 机理：按映像名强杀**所有** SensorFinder.exe 进程，不区分是否测试自己启动的实例。/F 强杀绕过 `OnFormClosing`（`MainForm.cs:1737-1751`）的同步回滚——若用户实例正处于扫描中（store=active 临时 IP 已加），地址残留系统，只能等下次启动账本兜底。测试脚本随后用 `dotnet DLL` 另起进程，杀与起对象还不对称（杀 exe、起 dll host）。
- 影响：① 用户数据/网络配置副作用（本工具的核心承诺恰是"临时地址必回收"）；② 在用户开着工具的开发机上跑测试=破坏性操作；③ 违反测试隔离基本原则。本次评审因此**未运行**这两个脚本。
- 建议：删除 taskkill；只 terminate 自己 Popen 的进程句柄（已有 `proc.terminate()`）；启动前检测同名窗口存在则拒绝运行并提示；测试实例加 `--test-instance` 类标记窗口标题以隔离找窗。
- 置信度：确认（命令语义确定；残留后果依赖被杀实例是否恰在扫描期，机理确认）。
### F-07【P1｜确认】已被定性为不可靠的 PrintWindow 仍被两个脚本使用；BGR→RGB 手工翻转叠加半幅风险，产出证据不可信

- 位置与摘录：
  - `tools/sf_ui_capture.py:34`、`tools/sf_egg_test.py:101`：`u.PrintWindow(h,mdc,2)`（flag=PW_RENDERFULLCONTENT）。
  - `CHANGELOG.md:31`：v2.0.7 明确"绕开外部 PrintWindow 在高 DPI 窗口上抓成半幅的问题"，为此新增进程内 `--shot`（`Program.cs:161-187` DrawToBitmap）。
  - `tools/sf_pixel_audit.py:9-10`：`_b,_g,_r = im.split(); im = Image.merge("RGB",(_r,_g,_b))  # PrintWindow 抓的是 BGR，交换红蓝`。
- 机理：项目自己已认定 PrintWindow 对 PerMonitorV2 高 DPI 窗口抓半幅，但 capture/egg 两脚本未迁移到 `--shot`，仍产 PrintWindow 图。capture 里 `GetDIBits` 以 biBitCount=24 取 DIB，Windows DIB 本就是 BGR 序，`Image.frombuffer(...,"RGB",...)` 直接当 RGB 读入 → pixel_audit 再手工翻转补偿——这条"错两次凑对"的链路极脆：一旦上游改用 `--shot`（PNG 已是正确 RGB），pixel_audit 的翻转会**把对的图翻错**（强调蓝 #2563EB 变成 #EB6325，主题色存在性检查全部误报 0px）。且 pixel_audit 无输入来源标记，无法区分两类图。
- 影响：像素证据链（配色落地、绿块 5706px、半幅检测）建立在已被本项目否定的采集方式上；迁移到 --shot 时会静默反转颜色。
- 建议：capture/egg 全部改为调 `EXE --shot <path>`；pixel_audit 删除通道翻转、按标准 RGB 读 PNG；加"半幅自检"断言（图像右半/下半非纯黑占比）；两代管线不共存。
- 置信度：确认（脚本用法与 CHANGELOG 自述矛盾为文本事实；半幅现象引自项目自述，未复测）。

### F-08【P1｜确认】sf_egg_test：mouse_event 注入自述无效仍在使用；无断言退出码；DPI 感知声明与实际启动方式自相矛盾

- 位置与摘录：
  - `tools/sf_egg_test.py:84-88`：`u.mouse_event(0x0002,...); u.mouse_event(0x0004,...)`（真实鼠标注入）。
  - `CHANGELOG.md:204`：v2.0.3 备注"本会话鼠标注入（mouse_event）对 WinForms 无效——连「开始监听」按钮都点不动，故彩蛋改用反射直接调用私有 Title_Click 验证"。
  - `tools/sf_egg_test.py:139-141`：`print("更新历史按钮:", "已出现 ✓" if hist[0] else "未出现 ✗"); proc.terminate()`——无论成败脚本都以 0 退出，✗ 只是打印。
  - `tools/sf_egg_test.py:15`：`Popen(["dotnet", DLL])`，而脚本第 6 行给自己设 `SetProcessDpiAwareness(2)`——被测进程经 dotnet host 启动（见 F-09），测试进程与被测进程 DPI 感知不一致时 `GetWindowRect`/`SetCursorPos` 坐标系错位，点击落点漂移。
- 机理：三重失效叠加：① 注入方式项目自述无效（原因未查明，可能与 UIPI/前台锁定/坐标虚拟化有关），却未换成已验证可行的反射方案或 `SendMessage(WM_LBUTTONDOWN)` 到 Label 句柄；② 判定只看子窗口文本枚举，无退出码，CI 无法门禁；③ 找 Label 靠 `GetWindowTextW == "传感器 IP 查找器"`，而 WinForms Label 默认窗口文本可能为空串（Label 文本常仅托管绘制）——能找到句柄本身依赖未验证的实现细节。另 `Title_Click`（`MainForm.cs:97`）要求 3 秒窗口内 3 击，脚本每次点击间隔 0.06+0.25s，节奏本身满足，但这不构成有效性证明。
- 影响：彩蛋（唯一更新历史入口）的自动化验证实际不可信；CHANGELOG v2.0.3 的"反射实测"结论没有沉淀为可重复脚本，工具库里留的是一个自述无效的旧方法。
- 建议：改为进程内审计入口 `--egg-selftest`（构造 MainForm→Show→反射调 Title_Click 三次→断言 `_btnHistory.Visible`→退出码），把 v2.0.3 的一次性反射验证固化；外部注入版删除或降级为手动工具并加退出码。
- 置信度：注入无效=疑似（引 CHANGELOG 自述，未复测）；无退出码/方式矛盾=确认。

### F-09【P1｜确认】"dotnet run / dotnet DLL 是 DPI-unaware"的关键认知不成立：ApplicationHighDpiMode 在运行时生效，与宿主无关

- 位置与摘录：
  - `SensorFinder.csproj:20`：`<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>`
  - `Program.cs:29/39/52/133/145/163`：所有 UI 入口均先调 `ApplicationConfiguration.Initialize()`——源生成器据此生成 `Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)`（内部走 SetProcessDpiAwarenessContext，**进程级、运行时 API**），在任何窗口创建前执行。
  - `app.manifest:1-9`：**没有任何 dpiAware/dpiAwareness 节点**（仅 assemblyIdentity+supportedOS）。
  - `CHANGELOG.md:33`、`tools/sf_verify.py:5-8`、`Program.cs:35-36` 注释：均声称"必须 exe 启动才有 PerMonitorV2；dotnet run 与外部测试程序是 DPI-unaware"。
- 机理：PerMonitorV2 的实际来源是 csproj → 生成代码 → 运行时 `SetHighDpiMode`，`dotnet SensorFinder.dll` 同样执行这段代码，同样获得 PMv2（Win10 1703+ 支持运行时设置，且此前无人设置过 awareness 时必然成功）。app.manifest 里根本没有 DPI 声明，"exe 带着 manifest 才是真实 DPI"的说法与文件内容直接矛盾。`dotnet run` 与 exe 的真实差异只在 apphost/图标/`Application.ExecutablePath`（影响 `MainForm.cs:61` 取图标、`MainForm.cs:1476` 提权重启路径——dotnet host 下提权会重启 dotnet.exe 而非本程序，这才是 dotnet 启动的真实坑）。当年"dotnet 启动看到 96 DPI 假象"更可能是**外部测试进程自身** DPI-unaware 导致 GetWindowRect/截图被虚拟化（观察方问题），或旧版本尚未设置 ApplicationHighDpiMode 时的历史现象，被错误归因为被测进程的启动方式。
- 影响：① 团队据此建立了错误的测试心智模型，工具注释三处传播；② 掩盖真实风险点（外部审计进程的 DPI 感知、dotnet 启动时提权路径错误）；③ 若未来有人"修复"csproj 或改用 manifest 声明 DPI，现有认知无法正确预判行为。
- 建议：实测验证（只读）：分别以 exe 与 `dotnet DLL --layout` 启动，在 dump 中输出 `Application.HighDpiMode` 与 `form.DeviceDpi` 对比（本机 175% 应同为 300/168 级别）；更正 CHANGELOG 与三处注释；若保留"必须 exe"约定，理由改为图标/提权路径而非 DPI。
- 置信度：确认（csproj+manifest+生成器语义链完整；"当年现象"的归因为疑似）。
---

## B. 覆盖盲区

### F-10【P1｜确认】selftest 含恒真断言，且 15 项中 2 项随环境条件性缺席，"15 PASS"口径失真

- 位置与摘录：`Program.cs:83`：`Check("读取系统地址表(ARP缓存)", true, $"条目={cache.Count}");`——第二参恒 `true`，ReadArpCache 返回空表/内部失败照样 PASS。`Program.cs:94-99`：无 IPv4 网关时 SendARP 项 `[SKIP]` 不计入；`Program.cs:86-103`：无网卡时"推导网段"项整个不执行。
- 机理：15 项 = 1 恒真 + 最多 2 条件缺席 + 12 实际断言（其中 10 条纯函数断言有效，见 E 节）。恒真项恰好覆盖的是失败路径最复杂的函数（ReadArpCache，见 F-13）。
- 影响：`--selftest` 的"15 项全 PASS"被 CHANGELOG 五个版本反复引用为质量证据，实际确定性断言只有 12 项左右，且对 ARP 读取失败零感知。
- 建议：改为 `Check(..., cache.Count > 0 || ArpEngine.LastArpError == null && 环境合理)` 至少断言"无异常且 rc 路径未触发"；更根本的是给 ReadArpCache 注入错误码的测试缝（见 D-4）；SKIP 项计入总数并输出"15 项中 SKIP n"。
- 置信度：确认。

### F-11【P2｜确认】布局审计容差偏宽、截断启发式失真、状态覆盖只有"空状态默认态"

- 位置与摘录：`sf_layout_audit.py:38-39`（越界 ±1px 容差）、`:66`（重叠需 `ox>2 and oy>2`，≤2px 的细条重叠漏检）、`:71-73`（截断估算 `每字符7px×0.55`，允许控件宽仅为估算宽 55% 才报；类型白名单 `Label/RoundedButton/Button` **不含 Chip**——网段方块这一核心状态指示不做截断检查；含 `\n` 的多行文本直接豁免）。`:50`：`visible=False` 全部跳过。
- 机理与盲区清单：① 禁用态（LockConfig 锁定的 6 控件）、焦点态（虚线框绘制）、悬停/按下态无任何审计入口；② 有数据态：`--layout` 只构造空状态，`InjectDemo` 仅挂在 `--demo` GUI（`Program.cs:27-34`），无 dump 路径——表格 97 控件里的 DGV 行、斑马纹、来源着色从未进审计；③ 滚动后状态（日志上翻、历史窗口滚到底）无入口；④ MessageBox 对话框（SelectedHit/BtnSet 等 6 处）无入口；⑤ RichTextBox 内部文字截断/重叠对控件级 dump 不可见——v2.0.7 修的"标题撞行"若发生在 RTB 文本内部而非控件间，现审计测不到（本次修复恰好是控件间，属侥幸可测）。
- 影响：审计名义覆盖"越界/重叠/截断"，实际只对空状态的控件骨架有效，且容差与启发式足以放过中等程度的回归。
- 建议：重叠阈值降为 >0（TLP 1px 容差单独豁免）；Chip 纳入截断检查并按 Font 实测 `TextRenderer.MeasureText` 替代 7px 估算（dump 增加 font 字段）；新增 `--layout-demo`（Debug）dump 有数据态；焦点/禁用态用进程内反射断言（D-6）。
- 置信度：确认。

### F-12【P1｜确认】ParseSubnet 非规范化输入零覆盖：前导零/符号输入可产出失真网段，链式击穿 chip 状态机

- 位置与摘录：`ArpEngine.cs:264-266`：`byte.TryParse(p[0], out var a)` 后 `return $"{p[0]}.{p[1]}.{p[2]}"`——返回**原始字符串**而非规范化数值。`byte.TryParse` 接受前导零（"01"→1）与前导 `+`（"+1"→1）。selftest（`Program.cs:110-122`）10 条断言全部是规范输入。
- 机理：输入 `192.168.01` → ParseSubnet 返回 `"192.168.01"`（合法通过）→ 扫描拼出 `192.168.01.37`，.NET IPAddress 解析为 192.168.1.37 → AddHit 里 `ToSubnet` 得 `"192.168.1"` → `MarkChip("192.168.1")` 在 `_subnetChips`（键为 `"192.168.01"`）查不到 → **绿块永不亮**；UpdatePlan 的 found 恢复集合同样失配。`"+1.2.3"` 甚至能通过首字节校验产出非法 IP 前缀。这正是 v2.0.2 修过的"IP 显示失真、chip 不标绿"缺陷家族的新变体，现有断言网完全罩不住。
- 影响：用户手写网段带前导零（常见笔误）即触发核心可视化失效，且无测试会红。
- 建议：ParseSubnet 返回规范化 `$"{a}.{b}.{c}"`（用解析后的数值重组）；selftest 增加 `Eq("前导零规范化", ParseSubnet("192.168.01"), "192.168.1")`、`Check("拒符号段", ParseSubnet("+1.2.3")==null && ParseSubnet("192.-1.3")==null)`、`Check("拒空白段", ParseSubnet("192. 1.3")==null)`。
- 置信度：确认（TryParse 语义与字符串键失配链为确定推演；未运行复现）。

### F-13【P1｜确认】ReadArpCache 的 rc≠0 失败路径静默返回空表且不设 LastArpError——v2.0.0"误报自报"缺陷的守护只修了一半

- 位置与摘录：`ArpEngine.cs:113`：`if (rc != 0) return result;`——**不写 LastArpError**；只有 `:129` 的 `catch (Exception ex) { LastArpError = ex.Message; }` 才记录。监听侧 `MainForm.cs:1554-1558` 仅凭 `LastArpError` 判断"本轮跳过，不更新基线"。
- 机理：GetIpNetTable 返回非 0 错误码（如二次 122、或其他 Win32 错误）时走 `:113` 静默空表 → LastArpError 为空 → 监听循环把空表当合法快照 `baseline = now`（`MainForm.cs:1567`）→ 下一轮读取成功时**所有旧邻居被批量误报为"设备通电自报"**。这正是 CHANGELOG v2.0.0 Medium 清单里"ARP 读取失败更新监听基线"的原缺陷，其修复只覆盖了异常路径，错误码路径漏网；selftest 恒真断言（F-10）又使该函数无任何失败路径测试。
- 影响：高置信度来源（"通电自报"绿色加粗）可被批量污染，属于产品核心语义的正确性风险，且是"已修复缺陷的残留变体"。
- 建议：`:113` 改为 `if (rc != 0) { LastArpError = $"GetIpNetTable rc={rc}"; return result; }`；测试缝注入 rc 序列（0→122→0、0→5→0）断言 LastArpError 与基线保持。
- 置信度：确认（代码路径确定；实际触发依赖系统 API 返回错误码的频率，未实测）。

### F-14【P1｜确认】最高风险函数群零自动化覆盖：TempIpJournal 全生命周期、PickFreeHost、MarkChip 状态机、UpdatePlan 重建、日志滚动

- 位置与摘录（实现均在，守护均无）：
  - `ArpEngine.cs:271-367` TempIpJournal：Record 用途升级（scan→user）、Forget、IsClean、RollbackAll(excludeUser)、Mutex 3 秒超时返回 false 的降级路径、`Load/Save` 的 `catch { }`（`:294/:307`）**静默吞掉账本读写失败**——账本坏了没人知道，"三处回滚+账本兜底"的承诺失效无告警。selftest 与 5 个脚本无一行触及。
  - `ArpEngine.cs:229-241` PickFreeHost：候选耗尽返回 null（v2.0.0 Low 修复点）无断言；依赖真实 Ping，无注入缝。
  - `MainForm.cs:1418-1434` MarkChip + `:1365-1415` UpdatePlan：H2 缺陷（绿块被收尾刷灰）的守护只有 `:1656` 的实现本身，`chip.State != Found` 判断、found 集合恢复、`_subnetChips` 重建一致性均无测试；v2.0.2 的"绿块 5706px 精确不变"是一次性像素实证，未固化。
  - `MainForm.cs:1249-1309` 日志滚动三件套（IsLogAtBottom/EM_LINESCROLL 回滚视野/UpdateLogScrollBar 滞后）：v2.0.4 备注自述"两次迭代才正确"、曾把 `--layout` 卡死——全项目回归概率最高的代码，守护只有 CHANGELOG 里的一次性程序化实测记录，仓库内无对应可重复脚本。
- 影响：临时 IP 残留（本机副作用最大）、核心可视化（绿块）、核心可读性（日志）三大承诺全部裸奔；这些恰是七轮修复中反复出问题的区域。
- 建议：见 D-3/D-4/D-5/D-6 的具体断言。
- 置信度：确认（覆盖缺失为全文检索事实；Load/Save 吞异常后果为机理推演）。
### F-15【P2｜确认】像素审计零断言零退出码：只打印统计，"可疑"与否靠人眼；容差与判据未与 Theme 令牌联动

- 位置与摘录：`tools/sf_pixel_audit.py:26-27`（`near` 容差 8/6/4/10/12 五种口径混用）、`:37`（`"  <-- 可疑" if len(bad) > len(ys)*0.3`——仅打印）、`:48-50`（主题色存在性只输出 px 数，无下限断言）、全文无 `sys.exit(非0)`。
- 机理：即使强调蓝 0px、右边缘 100% 非背景，脚本仍退出 0。色值硬编码在脚本里（`:24,40-47`），与 `UiKit.cs` Theme 双源维护——v2.0.2 刚把内联色归零到 Theme，测试侧又造了一份内联副本，改令牌时审计目标不会跟着变（会把正确新配色判为缺失，或旧色残留判为达标）。另 `:19/:65` 的 `get_flattened_data` 兼容分支属于对不存在 API 的防御（PIL 无此方法），无害但说明脚本未经严格评审。
- 影响：像素线不构成门禁；CHANGELOG 的像素实证数字无法自动复验。
- 建议：改为断言式：`assert cnt_blue >= 500`、`assert green_found_px in (5706±2%)`（MarkChip 回归基线）、`assert 右边缘非背景占比 < 0.1`、`assert 图像右半非纯黑`（半幅自检），失败退出 1；色值从单一 JSON/由 exe `--dump-theme` 输出，消除双源。
- 置信度：确认。

### F-16【P2｜确认】sf_verify 的"最大化态"是普通窗口摆尺寸，非真实 Maximized；DPI 探测自身失败被静默吞掉

- 位置与摘录：`tools/sf_verify.py:68-70`：`sizes = [(1180,981)] + [(1646,1029),(1024,940)]`——三个都是 `--layout w h` 普通窗体；`CHANGELOG.md:43` 称"1646×1029（最大化）"。`:24-31`：`SetProcessDpiAwareness(2)` 包在 `try/except: pass`，若进程 awareness 已被设置（返回 E_ACCESSDENIED）不检查 HRESULT，`GetDC(0)` 的 DPI 取决于当前感知级别，可能拿到虚拟化 96 → s=1.0 → 全部尺寸按 100% 跑，输出仍标"真实 DPI"。
- 机理：真实最大化走 WM_GETMINMAXINFO/工作区钳制路径，与手摆 Size 不同（MaximizedBounds、任务栏避让、DPI 变更时的最大化重算都不经过）；"最大化态 0 问题"的声明覆盖不了真最大化。DPI 探测无失败信号则整套"真实 DPI 回归"可能悄悄降级成 96 DPI 回归——恰是 v2.0.7 要防的漏检根因。
- 影响：验证声明与实际状态不符（最大化）；DPI 前置条件无守护。
- 建议：加 `--layout-max`（`form.WindowState = Maximized` 后 dump）；dpi_scale 检查 SetProcessDpiAwareness 返回值为 0 或 S_OK 已设，失败即中止并报错；输出中同时打印 exe 侧 `form.DeviceDpi`（dump 已含 dialog 的 deviceDpi，主窗体也应输出）交叉核对两侧一致。
- 置信度：确认（普通窗体摆尺寸为代码事实；DPI 降级路径为机理推演，未实测）。

### F-17【P2｜确认】布局审计 stdin 判活方式脆弱：isatty 为 False 不等于有输入，空管道触发"0 控件 PASS"且无兜底

- 位置与摘录：`sf_layout_audit.py:6-11`：`if not sys.stdin.isatty(): OUT = sys.stdin.buffer.read()...` else 分支硬编码绝对路径回退跑 exe。
- 机理：CI/重定向环境下 stdin 恒非 tty；若上游忘接管道，`read()` 返回 `b""` → 0 节点 → "问题 0 条"退出 0（与 F-01 复合）。else 分支的绝对路径 `C:/Users/KingFei/...` 使脚本在任何他人机器/CI 上不可用。`sf_ui_capture.py:8-9`、`sf_egg_test.py:11-12` 同样硬编码用户目录绝对路径。
- 影响：工具不可移植 + 空输入静默通过；v2.0.1 修"忽略 stdin"时引入的新脆弱点。
- 建议：stdin 空即报错退出 2；回退路径用 `Path(__file__).parents[1]` 相对定位（sf_verify 已示范，`sf_verify.py:19-21` 是干净的）；OUTDIR 用 `tempfile.gettempdir()`。
- 置信度：确认。

### F-18【P3｜确认】审计正则与 dump 格式的隐性契约无版本标记：控件名含空格/单引号即静默丢行

- 位置与摘录：`sf_layout_audit.py:13`：`r"^( *)(\w+) '(.*)' bounds=..."`；`Program.cs:192` 文本未转义单引号。`(.*)` 贪婪匹配可容忍文本内单引号（回溯到最后的 `' bounds=`），但文本若含 `' bounds=(1,2,3,4)` 字样（CHANGELOG 渲染类文本可能出现）会错位解析；depth 用空格数推断父子，文本换行碎片（F-02）会污染栈。
- 影响：格式契约靠巧合维持，任何 dump 文案变化都可能静默改变解析结果而非报错。
- 建议：dump 改为每控件一行 JSON（JSONL），审计按行 json.loads，解析失败即 FAIL；一并解决 F-02/F-03。
- 置信度：确认（脆弱性确认；实际触发案例未构造，属低概率）。

### F-19【P3｜确认】--shot 与 --layout-history 依赖 DoEvents+Sleep 的固定轮询等待，时序脆弱且 Shot 无失败退出码

- 位置与摘录：`Program.cs:137/148-150/166/176`：`for (...) { Application.DoEvents(); Thread.Sleep(30); }`（6/8/12 轮不等）；`Program.cs:177`：HistoryDialog 为 null 时 Shot 静默跳过历史截图仍返回 0。
- 机理：慢机/高负载下布局未收敛即 dump（AutoSize 多轮传递），可能抓到中间态假阳性/假阴性；Shot 的历史窗口缺失不报错，下游拿到不完整证据集。
- 建议：等待改为条件轮询（如 `_flowBoard.Controls.Count>0 && header.PreferredSize 稳定两轮`）+超时上限；Shot 对 HistoryDialog==null 返回非 0。
- 置信度：确认（时序风险为机理推演）。

### F-20【P2｜确认】--layout 传入尺寸语义混乱：sf_verify 喂物理像素，Program 按 Form.Size（PMv2 下物理）设置，但 MinimumSize 钳制后无回读，三状态标签不可复核

- 位置与摘录：`sf_verify.py:74`：`audit(run_layout(int(w*s), int(h*s)))`，注释称"逻辑尺寸→物理像素（这就是用户真实看到的窗口状态）"；`Program.cs:135` 直接 `form.Size = new Size(w,h)`；dump 首行虽含 Form bounds，但 sf_verify 只取审计末行（`:55`），实际尺寸从未被核对。
- 机理：PMv2 进程 Form.Size 确为物理像素，乘法本身自洽；但经 F-04 钳制与 AutoScaleMode.Dpi 的后续缩放调整后，实际 bounds 可能偏离请求值，管线没有任何"requested vs actual"对账。CHANGELOG 的 1180×981 等数字无从复核。
- 建议：与 F-04 合并修复：dump 首行输出 requested/actual/deviceDpi，sf_verify 逐项断言 actual==requested（或明确记录钳制）。
- 置信度：确认（无对账为事实；偏差幅度未实测）。

### F-21【P1｜确认】sf_ui_capture 用 dotnet 启动 --demo 并 MoveWindow 摆 100% 尺寸，在 175% 桌面上产出的三张图全部不是用户真实状态

- 位置与摘录：`sf_ui_capture.py:42`：`Popen(["dotnet",DLL,"--demo"])`；`:52-53`：`[("final",1180,1040),...] u.MoveWindow(h,0,0,W,H,True)`——未按 DPI 换算的物理像素。
- 机理：即便 F-09 成立（dotnet 也是 PMv2），PMv2 窗口被外部 MoveWindow 到 1180×1040 物理像素时，在 175% 屏上内容只有 674×594 逻辑像素——正是 v2.0.7 修复前的"内容挤压"状态；且 MoveWindow 绕过 Form.MinimumSize 的托管钳制（直接 Win32），窗口可小于最小尺寸，dump/截图呈现的是产品从未允许用户进入的非法状态。三个标签尺寸全部按 100% 设计值硬摆，与 sf_verify 的"乘缩放比"口径相反，两工具对"同一尺寸"的定义互相矛盾。
- 影响：capture 产出的截图证据（若被引用）反映的是人为制造的非法窗口状态，不能证明也不能证伪真实用户体验。
- 建议：废弃外部 MoveWindow 流程，改 `--shot` + 进程内设置 Size（走托管钳制）；如需外部摆尺寸，按 GetDpiForWindow 换算并回读校验。
- 置信度：确认（MoveWindow 语义与尺寸口径矛盾为代码事实；dotnet PMv2 判断依据 F-09）。

### F-22【P2｜确认】更新历史窗口审计只测默认尺寸的"打开瞬间"：Resize 后 EM_SETRECT/滚动/字体缩放路径无覆盖

- 位置与摘录：`Program.cs:143-155`：RunHistory 仅默认尺寸 dump 一次；`MainForm.cs:183-185`：dlg Size 900×780（乘 s），MinimumSize 640×420（乘 s）；`MainForm.cs:239-248`：SetTextAreaPadding 挂在 HandleCreated/Resize/Shown。
- 机理：v2.0.7 修的 EM_SETRECT 物理像素换算（`MainForm.cs:130-142`）在 Resize 时重算，但审计从不 resize 历史窗口；RTB 文本重叠不可见（F-11）；`Right = Math.Max(40*s, Width-26*s)` 在窗口被拖到 MinimumSize 640 时的留白正确性无验证。历史窗口的 MinimumSize 未做工作区钳制（主窗体做了），小屏上 640*s 可能超屏——无测试。
- 影响：更新历史窗口——本轮 P0 缺陷的案发地——的守护仍只覆盖一个静态切面。
- 建议：RunHistory 增加多尺寸循环（默认/最小 640×420/拉宽），每档 dump；`--shot` 同步多档截图供像素审计。
- 置信度：确认。
---

## C. 回归风险地图（CHANGELOG 七轮修复 × 现有守护逐条对照）

评级口径：复发概率 = 该区域历史出错频率 × 代码复杂度 × 守护缺失程度；高=无守护且历史上出过错或路径复杂，中=有部分/间接守护，低=有直接断言。

| 版本 | 修复项（CHANGELOG 行号） | 现有自动化守护 | 复发概率 |
|---|---|---|---|
| v2.0.7 | 历史窗口标题撞行→TLP（:23） | `--layout-history`+sf_verify（受 F-01/02/03 削弱；RTB 内部撞行不可测 F-11） | 中 |
| v2.0.7 | 窗口尺寸 DPI 换算+工作区钳制（:24） | sf_verify 按真实 DPI 跑，但无 requested/actual 对账（F-04/20），钳制边界无断言 | 中 |
| v2.0.7 | EM_SETRECT 按 DeviceDpi 换算（:25） | 无任何守护（F-22，resize 路径零覆盖） | 高 |
| v2.0.7 | header Padding/Margin 换算（:26） | --layout-history 默认尺寸间接覆盖 | 中 |
| v2.0.6 | InfoBlock 换行通知卡片重算（:76） | 布局审计可见该 Label（单行文本无 \r，能解析）；但高度自适应回归靠 ±1px 容差 | 中 |
| v2.0.6 | 空状态压 1px→两行+配比（:77） | **零有效守护**：_emptyState 节点被 \r 丢弃（F-02），且有数据态无 dump（F-11） | 高 |
| v2.0.6 | 表格竖线/反引号列错位（:78-79） | SplitTableRow/AppendInline（MainForm.cs:416-472）为纯函数，**无一条 selftest 断言** | 高 |
| v2.0.6 | 标题区嵌套 Flow→TLP（:80） | 布局审计覆盖（空状态） | 中 |
| v2.0.5 | LF→CRLF 规范化（:105） | ParseChangelog（MainForm.cs:279）纯函数，无断言；历史窗口 dump 间接证明"能渲染" | 中 |
| v2.0.4 | 日志上翻不拉回底部（:136） | **零守护**（F-14）；自述两次迭代才修对、曾卡死审计 | 高 |
| v2.0.4 | ok>0‖fail>0 优先级括号（:137） | 无断言（MainForm.cs:1745 仅注释守护）；一行改动即可复发 | 高 |
| v2.0.4 | 撤销失败保留清单（:138） | 无守护（BtnUndo_Click:1711-1728 依赖真实 netsh） | 高 |
| v2.0.4 | 按钮/Chip 焦点指示与键盘可达（:139-140） | 无守护；一次性反射实测未固化（UiKit.cs:266-271/371-376） | 中 |
| v2.0.4 | UpdateLogScrollBar 防重入+滞后（:142） | 零守护；--layout 若卡死会被 sf_verify 90s timeout 捕获为异常（唯一间接信号） | 高 |
| v2.0.3 | 彩蛋 3 击/3 秒窗（:175） | sf_egg_test 无效注入+无退出码（F-08）≈零守护 | 高 |
| v2.0.3 | 审计跳过隐藏控件（:181） | sf_layout_audit.py:50 实现即守护，但无"隐藏按钮出现后布局仍合格"的正向测试 | 中 |
| v2.0.2 | 169.254 三段展开（:220） | **有**：selftest"常见网段均为三段"（Program.cs:121-122），有效 | 低 |
| v2.0.2 | MarkChip 颜色→ChipState（:221） | 无状态机断言；5706px 像素实证未固化（F-14/15） | 高 |
| v2.0.2 | Debug→Trace.WriteLine（:222） | 无守护（一行改动可复发，Release 行为差异难察觉） | 中 |
| v2.0.2 | selftest 7→15（:223） | 断言本身在，但恒真项+条件 SKIP 稀释（F-10） | 低 |
| v2.0.2 | Theme 令牌内联归零（:225） | 无静态检查；pixel_audit 反而自造内联色副本（F-15） | 中 |
| v2.0.2 | CTS 释放/进度代次/关窗同步日志（:226） | 无守护 | 中 |
| v2.0.2 | ReadArpCache 先分配后释放（:227） | 无守护；且 rc≠0 路径本身仍有缺陷（F-13） | 高 |
| v2.0.1 | 审计 stdin 修复（:271） | 修复本身引入 F-03/F-17 新脆弱点 | 中 |
| v2.0.0 | H1 账本+三处回滚（:319） | **零守护**（F-14）；副作用最大的区域 | 高 |
| v2.0.0 | H2 绿块状态恢复（:320） | 同 MarkChip，零守护 | 高 |
| v2.0.0 | H3 netsh 双流+超时（:321） | selftest"netsh 可调用"仅测 show 命令正常路径；死锁/超时路径无注入测试 | 中 |
| v2.0.0 | ParseSubnet 互斥链/首字节（:324-325） | **有**：4 条直接断言（Program.cs:112-116），有效；但非规范化变体漏网（F-12） | 低（已测分支）/高（未测变体） |
| v2.0.0 | PickFreeHost 返回 null（:340） | 零守护 | 高 |
| v2.0.0 | --layout abc 不崩溃（:336） | int.TryParse 实现在（Program.cs:15-16），无负向测试固化 | 中 |
| v2.0.0 | Ui() 构造期同步执行（:369 备注） | 零守护；一旦复发=F-01 场景（构造异常→全绿假象） | 高 |

**结论**：七轮约 40 项修复中，仅 ParseSubnet 已测分支与 CommonSubnets 三段性有**直接、有效**的自动化断言（约 5 条）；其余全部依赖间接布局审计（被 F-01/02/03/04 削弱）、一次性人工实证或零守护。历史出错最频繁的日志滚动、chip 状态机、临时 IP 账本三大区域恰好守护最弱。

---

## D. 测试补强清单（优先级排序，含断言示例）

**D-1（P0，对应 F-01/02/03/17/18）：先修门禁自身，否则一切新增断言都不可信**
- sf_verify：每次 subprocess 断言 `p.returncode == 0`；审计输出解析出 `控件总数 N`，断言 `94 <= N <= 100` 且关键控件在场。
- Dump 改 JSONL（含 type/text/x/y/w/h/visible/font/enabled/requested/actual/deviceDpi），审计逐行 `json.loads`，失败即退出 2；全链 utf-8。
- 断言示例（sf_verify 内）：
  ```python
  assert p.returncode == 0, f"--layout 退出码 {p.returncode}"
  nodes = parse_jsonl(p.stdout)
  assert len(nodes) >= 94, f"控件数 {len(nodes)} 低于基线（疑似构造期回归）"
  assert any(n["type"]=="TextBox" and n["h"]>=130 for n in nodes), "日志控件缺失或高度<130"
  assert any("还没有找到设备" in n["text"] for n in nodes), "空状态控件未进 dump"
  ```

**D-2（P1，对应 F-10/12）：selftest 去恒真、补非规范化断言（纯函数，零成本）**
```csharp
Check("读取ARP缓存", cache.Count > 0 || ArpEngine.LastArpError == null, $"条目={cache.Count} err={ArpEngine.LastArpError}");
Eq("前导零规范化", ArpEngine.ParseSubnet("192.168.01"), "192.168.1");   // 需先改实现返回规范化值
Check("拒符号/空白段", ArpEngine.ParseSubnet("+1.2.3")==null && ArpEngine.ParseSubnet("192. 1.3")==null);
Eq("SplitTableRow 反引号竖线", string.Join("¦", SplitTableRow("| a | `x|y` | b |")), "a¦`x|y`¦b");
Check("ParseChangelog LF/CR", ParseChangelog("## v9 — d\r\n- x\r- y\n").Single().Lines.Count == 2);
```

**D-3（P1，对应 F-14/F-13）：TempIpJournal 与 ReadArpCache 注入缝测试（新增 --selftest-io，仅文件/内存，不动网络）**
- Journal 路径改可注入（测试用临时目录）：Record(scan)→Record(user) 断言用途升级；Forget 后 IsClean==true；RollbackAll(excludeUser:true) 用 fake remover 断言 user 项保留、失败项留账本可重试；Save 抛 IOException 时断言**有告警出口**（先修 catch{} 吞异常）。
- ReadArpCache 抽 `Func<IntPtr,ref int,bool,int>` 委托缝：注入 rc 序列 {122,0}、{5}，断言重试成功/LastArpError 非空且返回空表时监听基线不更新。

**D-4（P1，对应 F-14）：MarkChip/UpdatePlan/日志滚动的进程内 UI 断言（新增 --selftest-ui，构造 MainForm 不联网）**
```csharp
// MarkChip 状态机 + UpdatePlan 重建恢复（H2 回归守护）
form.InjectDemo();                       // 含 AddHit("192.168.1.37",...)
form.UpdatePlanForTest();                // 重建看板
Assert(chips["192.168.1"].State == ChipState.Found && chips["192.168.1"].Text.StartsWith("✓"));
form.MarkChipForTest("192.168.1", ChipState.Idle);   // 收尾误刷模拟
// 断言扫描收尾逻辑不会把 Found 刷掉：直接测 BtnScan 收尾条件 chip.State != Found
// 日志滚动（v2.0.4 M1 固化）
for (int i=0;i<30;i++) form.LogForTest($"line {i}");
int first = GetFirstVisibleLine(); SendMessage(log.Handle, EM_LINESCROLL, 0, -10);
int kept = GetFirstVisibleLine(); form.LogForTest("new");
Assert(GetFirstVisibleLine() == kept);   // 上翻后写新日志视野保持
// 滚动条滞后：灌到边界 ±1 行，断言 100 次 SizeChanged 内切换次数 <= 1（防震荡）
// 彩蛋（固化 v2.0.3 反射验证）
Title_Click×3（间隔<3s）→ Assert(_btnHistory.Visible); 再验 3.1s 间隔重置计数
// 关窗优先级（v2.0.4 M2 固化）：fake rollback 返回 (ok:1,fail:0)，Dispose _log 后调 OnFormClosing 不抛
```

**D-5（P1，对应 F-04/16/20/22）：布局管线可信化**
- dump 首行 `requested=WxH actual=WxH dpi=N`，sf_verify 断言 actual==requested 否则 FAIL/WARN；新增 `--layout-max` 与 `--layout-demo`（Debug）；RunHistory 三档尺寸循环。
- 断言示例：`assert actual == (int(w*s), int(h*s)) or clamped_documented, "尺寸被钳制未声明"`。

**D-6（P1，对应 F-05/06/07/08/21）：截图/交互线收敛到进程内**
- 废弃 sf_ui_capture 的 taskkill+dotnet+MoveWindow+PrintWindow 全流程；pixel_audit 改吃 `--shot` 产物、删 BGR 翻转、加断言与退出码（F-15 示例）；sf_egg_test 由 D-4 进程内断言替代。
- 断言示例：`assert count_near(img, "#0E7A56") >= 5000`（绿块基线，先以当前版本重新标定并入库）；`assert right_edge_bg_ratio > 0.9`；`assert img.crop(right_half).getextrema() != ((0,0),...)*3`（半幅自检）。

**D-7（P2）：焦点/禁用态与可访问性固化**：反射断言 `_lblAdmin.TabStop && CanSelect`；LockConfig(true) 后 6 控件 Enabled==false；`ShowFocusCues` 下焦点按钮截图与无焦点图 diff>阈值。

**D-8（P2，对应 F-09）：DPI 声明实证与文档更正**：exe 与 dotnet 双启动对比 `Application.HighDpiMode/DeviceDpi`（只读），据结果更正 CHANGELOG:33 与三处注释；dotnet 启动时提权路径（ExecutablePath）加已知限制说明。

**D-9（P3）**：工具去绝对路径（F-17）、DoEvents 轮询改条件等待（F-19）、pixel_audit 删除 get_flattened_data 防御分支。

---

## E. 检查过且确认干净的部分

1. **selftest 的 10 条纯函数断言本身有效**（Program.cs:110-122）：.x/.0/24 互斥链、三段 .0、首字节 0/255 拒绝、非数字拒绝、ToSubnet 畸形/正常、CommonSubnets 全三段——断言方向正确、无恒真，直接守护 v2.0.0/v2.0.2 已修分支。
2. **CommonSubnets 数据**（ArpEngine.cs:243-252）：15 项全部合法三段，169.254 已展开，与 selftest 守护闭环。
3. **sf_verify 的路径定位**（:19-21）：`__file__` 相对定位 ROOT/EXE/AUDIT，可移植，是 5 个脚本中唯一干净的定位方式。
4. **LayoutDump 参数解析**（Program.cs:15-16）：`int.TryParse` 守护畸形参数，v2.0.0 修复在位；`--demo`/`--history` 的 `#if DEBUG` 隔离在位（:25-50）。
5. **RunNetsh 双流异步读+超时 Kill**（ArpEngine.cs:195-204）：H3 修复实现在位，无串行读死锁结构（缺的是测试不是实现）。
6. **ReadArpCache 重试的先分配后释放**（ArpEngine.cs:107-111）：v2.0.2 修复在位，无二次释放结构（残留问题是 F-13 的错误码路径，非本项）。
7. **OnFormClosing 括号优先级**（MainForm.cs:1745）与同步 AppendText：v2.0.4 修复实现在位。
8. **Chip.Bold 的 GDI 防泄漏**（UiKit.cs:329-334）：值未变短路+SharedFonts 判断后释放，实现在位；Theme.SharedFonts 清单核对含全部共享字体。
9. **审计的 DGV 内部滚动条豁免与隐藏控件跳过**（sf_layout_audit.py:43-51）：逻辑本身正确（v2.0.1/v2.0.3 修复在位），父子栈构建对规整 dump 正确。
10. **csproj/manifest 版本一致性**：2.0.7 / 2.0.7.0 两处一致；CHANGELOG 内嵌资源 LogicalName 与读取名一致（csproj:25 ↔ MainForm.cs:170）。
11. **--shot 的文件名派生**（Program.cs:179）：`x.png→x_history.png` 规则本身自洽（问题在下游无人消费，见 F-05）。
12. **TempIpJournal 的 Mutex+原子写结构**（ArpEngine.cs:298-311）：tmp+Move(overwrite) 与跨进程 Mutex 实现在位（缺测试与吞异常问题另列 F-14）。

## F. 证据缺口（如实声明）

- 未做任何运行时实测（任务禁改系统/杀进程，且本环境无执行工具）：F-04 的钳制尺寸、F-09 的 dotnet DPI 行为、F-08 的注入无效均为**静态推演/引用项目自述**，建议按 D-5/D-8 只读实测确证。
- 未核验 `审核报告/截图/*.png` 的像素内容与来源管线（无图像工具），F-05/F-07 关于历史截图证据链的判断基于脚本文件名契约，不对具体图片内容下结论。
- TempIpJournal 账本文件 `%LOCALAPPDATA%\SensorFinder\pending_ips.txt` 的当前状态未读取（超出工作区且非必要）。
- "97 控件"基线的精确构成未逐控件复算（F-02 指出其中至少 2 个节点被丢弃，具体总数需按 D-1 修复后重标定）。

—— 评审人：QA/测试架构独立子审（只读）
