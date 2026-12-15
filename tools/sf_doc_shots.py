# -*- coding: utf-8 -*-
"""生成 README 用的全部配图（docs/images/）。

界面图走**进程内 --shot / --shot-demo**（DrawToBitmap）：不受屏幕遮挡、不受前台窗口影响，
是唯一可信通道（外部 PrintWindow 会撕裂/半幅，见 tools/sf_screen_probe.py）。
示意图用 HTML 源 + Edge headless 渲染成 PNG，HTML 源保留在 docs/diagrams/，可随时改版重渲。

用法：python tools/sf_doc_shots.py
产出：docs/images/{01-main,02-results,03-history,04-small,flow,methods,06-gate}.png
"""
import html, io, os, re, subprocess, sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "Debug", "net9.0-windows", "SensorFinder.exe")
OUT = os.path.join(ROOT, "docs", "images")
DIAG = os.path.join(ROOT, "docs", "diagrams")
TMP = os.environ.get("TEMP", "C:/temp")
EDGE_CANDIDATES = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Google\Chrome\Application\chrome.exe",
]


def shot(name, args, note):
    """跑一次 exe 的 --shot / --shot-demo；历史窗口副产物单独改成 03-history.png"""
    tmp = os.path.join(OUT, name + ".png")
    p = subprocess.run([EXE] + args, capture_output=True, timeout=240)
    if p.returncode != 0 or not os.path.exists(tmp):
        print(f"  [跳过] {name}：{p.stderr.decode('utf-8', 'replace')[:120]}")
        return False
    extra = tmp[:-4] + "_history.png"
    if name == "01-main" and os.path.exists(extra):
        os.replace(extra, os.path.join(OUT, "03-history.png"))
        print("  03-history.png 已生成")
    if os.path.exists(extra):
        os.remove(extra)
    print(f"  {name}.png 已生成（{note}）")
    return True


def render_diagram(html_name, png_name, size):
    edge = next((e for e in EDGE_CANDIDATES if os.path.exists(e)), None)
    if not edge:
        print(f"  [跳过] {png_name}：未找到 Edge/Chrome")
        return False
    src = os.path.join(DIAG, html_name)
    dst = os.path.join(OUT, png_name)
    profile = os.path.join(TMP, "edge_docshot")
    subprocess.run([
        edge, "--headless=new", "--disable-gpu", "--hide-scrollbars",
        f"--window-size={size}", f"--screenshot={dst}", f"--user-data-dir={profile}",
        "file:///" + src.replace("\\", "/"),
    ], capture_output=True, timeout=180)
    ok = os.path.exists(dst)
    print(f"  {png_name} {'已生成' if ok else '[失败]'}")
    return ok


def build_gate_html():
    """把门禁的真实输出渲染成终端样式图（内容是实跑结果，不编造）"""
    out = os.path.join(TMP, "sf_gate_out.txt")
    with open(out, "w", encoding="utf-8") as f:
        subprocess.run([sys.executable, os.path.join(ROOT, "tools", "sf_verify.py")],
                       stdout=f, stderr=subprocess.STDOUT, timeout=1800)
    raw = io.open(out, encoding="utf-8", errors="replace").read().strip()
    lines = [re.sub(r"\x1b\[[0-9;]*m", "", l) for l in raw.splitlines()]
    body = "\n".join(html.escape(l) for l in lines)
    page = """<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8"><style>
 body{margin:0;width:1400px;background:#0F172A;font-family:"Cascadia Mono","Consolas",monospace}
 .win{padding:18px 22px 20px}
 .bar{display:flex;align-items:center;gap:8px;margin-bottom:14px}
 .dot{width:12px;height:12px;border-radius:50%}
 .t{margin-left:10px;color:#94A3B8;font-size:14px;font-family:"Microsoft YaHei",sans-serif}
 pre{margin:0;color:#E2E8F0;font-size:14.5px;line-height:1.62;white-space:pre-wrap}
</style></head><body><div class="win">
 <div class="bar"><div class="dot" style="background:#FF5F57"></div><div class="dot" style="background:#FEBC2E"></div>
 <div class="dot" style="background:#28C840"></div><div class="t">python tools\\sf_verify.py &nbsp;&mdash;&nbsp; 门禁运行实录（真实输出）</div></div>
 <pre>__BODY__</pre></div></body></html>"""
    io.open(os.path.join(DIAG, "gate.html"), "w", encoding="utf-8").write(page.replace("__BODY__", body))


def main():
    if not os.path.exists(EXE):
        print("先构建：dotnet build -c Debug")
        return 2
    os.makedirs(OUT, exist_ok=True)
    print("① 界面图（进程内 --shot，可信通道）")
    shot("01-main", ["--shot", os.path.join(OUT, "01-main.png")], "主界面")
    shot("02-results", ["--shot-demo", os.path.join(OUT, "02-results.png")], "结果界面（演示数据）")
    shot("04-small", ["--shot", os.path.join(OUT, "04-small.png"), "1575", "1050"], "900x600 小屏")

    print("② 示意图（HTML 源 → Edge headless 渲染）")
    render_diagram("flow.html", "flow.png", "1400,500")
    render_diagram("methods.html", "methods.png", "1400,860")

    print("③ 门禁实录（真实输出 → 终端样式图）")
    build_gate_html()
    render_diagram("gate.html", "06-gate.png", "1400,620")
    return 0


if __name__ == "__main__":
    sys.exit(main())
