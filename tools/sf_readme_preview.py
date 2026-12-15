# -*- coding: utf-8 -*-
r"""本地预览 README 在 GitHub 上的渲染效果（排版自查用）。

流程：调 GitHub markdown API 拿**真实**渲染产物 → 套一层 GitHub markdown-body 近似样式
→ Edge headless 截图 → 输出到 docs/_preview/ 下。

用法：
  python tools\sf_readme_preview.py            # 需要 GitHub 凭据（走 git credential）
  python tools\sf_readme_preview.py --offline  # 不联网：用本地 markdown 近似渲染（表格/标题/图片占位）

产物：docs/_preview/readme_preview.png、docs/_preview/preview.html（不入库，见 .gitignore）
"""
import io, os, re, subprocess, sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
README = os.path.join(ROOT, "README.md")
OUTDIR = os.path.join(ROOT, "docs", "_preview")
EDGE_CANDIDATES = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Google\Chrome\Application\chrome.exe",
]

CSS = """
 body{margin:0;background:#0d1117;font-family:-apple-system,"Segoe UI","Microsoft YaHei",sans-serif}
 .wrap{max-width:1012px;margin:0 auto;padding:32px 32px 60px;color:#e6edf3}
 .markdown-body{font-size:16px;line-height:1.6;word-wrap:break-word}
 .markdown-body h1{border-bottom:1px solid #30363d;padding-bottom:.3em;margin-top:24px;margin-bottom:16px;font-size:2em}
 .markdown-body h2{border-bottom:1px solid #21262d;padding-bottom:.3em;margin-top:24px;margin-bottom:16px;font-size:1.5em}
 .markdown-body table{border-collapse:collapse;margin:16px 0;display:block;width:max-content;max-width:100%;overflow:auto}
 .markdown-body th,.markdown-body td{border:1px solid #30363d;padding:6px 13px}
 .markdown-body th{background:#151b23;font-weight:600}
 .markdown-body tr:nth-child(2n){background:#151b23}
 .markdown-body img{max-width:100%;box-sizing:content-box;background-color:#fff}
 .markdown-body code{padding:.2em .4em;margin:0;font-size:85%;background:#151b23;border-radius:6px;font-family:"Cascadia Mono",Consolas,monospace}
 .markdown-body pre{background:#151b23;padding:16px;border-radius:6px;overflow:auto}
 .markdown-body pre code{padding:0;background:none}
 .markdown-body blockquote{border-left:.25em solid #30363d;padding:0 1em;color:#9198a1;margin:0 0 16px 0}
 .markdown-body a{color:#4493f8;text-decoration:none}
 .markdown-body ul{padding-left:2em}
 .markdown-body hr{height:.25em;background:#30363d;border:0;margin:24px 0}
"""


def github_render(md_text):
    """调 GitHub markdown API，拿真实渲染产物"""
    import json
    cred = subprocess.run(["git", "credential", "fill"], input="protocol=https\nhost=github.com\n\n",
                          capture_output=True, text=True, timeout=30).stdout
    token = ""
    for line in cred.splitlines():
        if line.startswith("password="):
            token = line.split("=", 1)[1]
    if not token:
        raise RuntimeError("取不到 GitHub 凭据")
    body = json.dumps({"text": md_text, "mode": "gfm", "context": "Finn-Fei/SensorFinder"})
    p = subprocess.run(["curl", "-s", "--max-time", "60", "-X", "POST",
                        "https://api.github.com/markdown",
                        "-H", f"Authorization: Bearer {token}",
                        "-H", "Accept: application/vnd.github+json",
                        "-d", body], capture_output=True, timeout=90)
    return p.stdout.decode("utf-8", "replace")


def offline_render(md_text):
    """离线近似：只处理标题/表格/图片占位（够看排版结构）"""
    out = []
    for block in re.split(r'\n\s*\n', md_text):
        b = block.strip()
        if not b:
            continue
        if b.startswith("<") and "img" in b[:40]:
            m = re.search(r'src="([^"]+)"', b)
            w = re.search(r'width="(\d+)"', b)
            out.append(f'<p><img src="file:///{(m.group(1) if m else "")}" width="{w.group(1) if w else 900}"></p>')
        elif b.startswith("|"):
            rows = [r for r in b.splitlines() if r.strip().startswith("|")]
            cells = lambda r: [c.strip() for c in r.strip().strip("|").split("|")]
            out.append("<table><thead><tr>" + "".join(f"<th>{c}</th>" for c in cells(rows[0])) + "</tr></thead><tbody>")
            for r in rows[2:]:
                out.append("<tr>" + "".join(f"<td>{c}</td>" for c in cells(r)) + "</tr>")
            out.append("</tbody></table>")
        elif b.startswith("## "):
            out.append(f"<h2>{b[3:]}</h2>")
        elif b.startswith("# "):
            out.append(f"<h1>{b[2:]}</h1>")
        elif b.startswith("```"):
            continue
        else:
            out.append(f"<p>{re.sub(r'\\[(.+?)\\]\\((.+?)\\)', r'<a href=\"\2\">\1</a>', b)}</p>")
    return "\n".join(out)


def main():
    md_text = io.open(README, encoding="utf-8").read()
    try:
        body = github_render(md_text) if "--offline" not in sys.argv else offline_render(md_text)
        src = "GitHub 真实渲染" if "--offline" not in sys.argv else "离线近似"
    except Exception as ex:
        print("GitHub 渲染失败，改用离线近似：", ex)
        body, src = offline_render(md_text), "离线近似"

    # 图片改成绝对路径，否则本地预览全是断链图标
    body = re.sub(r'src="(docs/images/[^"]+)"',
                  lambda m: 'src="file:///' + ROOT.replace("\\", "/") + "/" + m.group(1) + '"', body)

    os.makedirs(OUTDIR, exist_ok=True)
    html_path = os.path.join(OUTDIR, "preview.html")
    io.open(html_path, "w", encoding="utf-8").write(
        f'<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8"><style>{CSS}</style></head>'
        f'<body><div class="wrap"><div class="markdown-body">{body}</div></div></body></html>')

    edge = next((e for e in EDGE_CANDIDATES if os.path.exists(e)), None)
    if not edge:
        print("未找到 Edge/Chrome，只生成了 HTML：", html_path)
        return 0
    png = os.path.join(OUTDIR, "readme_preview.png")
    subprocess.run([edge, "--headless=new", "--disable-gpu", "--hide-scrollbars",
                    "--window-size=1200,4000", f"--screenshot={png}",
                    f"--user-data-dir={os.path.join(os.environ.get('TEMP', 'C:/temp'), 'edge_prev')}",
                    "file:///" + html_path.replace("\\", "/")], capture_output=True, timeout=240)
    print(f"预览（{src}）：{png}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
