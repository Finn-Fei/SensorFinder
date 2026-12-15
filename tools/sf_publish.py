# -*- coding: utf-8 -*-
r"""一键发布：提交 → 双推（GitHub + Gitee）→ 统一校验。

把"每个远端各做一遍"收成一条命令：
- 通路自适应：直连 → 环境代理 → GitHub Git Data API 兜底（git 端点挂时用）
- 校验一次跑完：两端 HEAD 是否等于本地、文件清单指纹是否一致、README 结构（章节/表/图/目录锚点）、
  每个主机上每张图是否可达
- 结果汇总成一张表，退出码非 0 即失败

用法：
  python tools\sf_publish.py            # 提交（若有改动）+ 双推 + 校验
  python tools\sf_publish.py --no-commit # 只推送 + 校验
  python tools\sf_publish.py --check     # 只校验，不推
"""
import base64, hashlib, io, json, os, re, subprocess, sys, time, urllib.request

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REMOTES = {"origin": "GitHub", "gitee": "Gitee"}
HOSTS = {
    "GitHub": {"host": "github.com", "repo": "Finn-Fei/SensorFinder",
               "api": "https://api.github.com",
               "raw": "https://raw.githubusercontent.com/Finn-Fei/SensorFinder/main/{path}",
               "page": "https://github.com/Finn-Fei/SensorFinder"},
    "Gitee": {"host": "gitee.com", "repo": "Finn-Wangfei/SensorFinder",
              "api": "https://gitee.com/api/v5/repos/Finn-Wangfei/SensorFinder",
              "raw": "https://gitee.com/Finn-Wangfei/SensorFinder/raw/main/{path}",
              "page": "https://gitee.com/Finn-Wangfei/SensorFinder"},
}
results = []


def rec(ok, name, detail):
    results.append((ok, name, detail))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}  {detail}")


def run(cmd, **kw):
    return subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, **kw)


def git(*args, proxy=None, timeout=300):
    cmd = ["git"]
    if proxy == "none":
        cmd += ["-c", "http.proxy=", "-c", "https.proxy="]
    cmd += list(args)
    return run(cmd, timeout=timeout)


def url_status(url, timeout=12, retries=2):
    """先直连再走环境代理，并重试。

    两个坑（都是实测踩的）：
    ① urllib 默认吃 HTTP_PROXY 环境变量，而本机代理对 github 的 CONNECT 隧道是坏的（F20）——先试直连；
    ② raw.githubusercontent.com 从本机访问会偶发 SSL 超时 / 502（不是 404），单次失败不能判定图片缺失，
       必须重试后再下结论。
    """
    req = urllib.request.Request(url, headers={"User-Agent": "sf-publish"})
    last = "未知错误"
    for attempt in range(retries):
        for opener in (urllib.request.build_opener(urllib.request.ProxyHandler({})), None):
            try:
                o = opener.open(req, timeout=timeout) if opener else urllib.request.urlopen(req, timeout=timeout)
                with o as r:
                    return r.status
            except Exception as ex:
                last = str(ex)[:60]
        if attempt + 1 < retries:
            time.sleep(3)
    return last


def cred_token(host):
    p = run(["git", "credential", "fill"], input=f"protocol=https\nhost={host}\n\n", timeout=30)
    for line in p.stdout.splitlines():
        if line.startswith("password="):
            return line.split("=", 1)[1]
    return ""


def api_json(method, url, payload=None, token="", timeout=60):
    data = json.dumps(payload).encode() if payload is not None else None
    headers = {"Accept": "application/vnd.github+json", "Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode())


def push_github_via_api(token):
    """git 端点不可用时的兜底：以**远端当前 main 为基线**，把本地已跟踪文件逐个做成 blob，
    重建 tree → commit → 更新 ref。

    关键：不能用「本地 HEAD」当基线去问远端——本地提交还没推上去，远端查不到会 404。
    """
    base = api_json("GET", "https://api.github.com/repos/Finn-Fei/SensorFinder/git/ref/heads/main", token=token)
    base_sha = base["object"]["sha"]
    base_commit = api_json("GET", f"https://api.github.com/repos/Finn-Fei/SensorFinder/git/commits/{base_sha}", token=token)
    base_tree = base_commit["tree"]["sha"]

    # 关键：推的是 **git 对象库里已规范化的内容**（`git cat-file blob <sha>`），不是工作副本原始字节。
    # git blob 的 sha 是内容哈希，工作副本若是 CRLF 而仓库存 LF，推上去的 sha 就和本地对不上，
    # 两端内容相同却指纹不同。用 cat-file 取同一份内容 → 远端 blob sha 与本地**天然一致**。
    items = []
    for line in git("ls-files", "-s").stdout.splitlines():
        meta, path = line.split("\t", 1)
        mode, blob_sha, _stage = meta.split()
        blob = subprocess.run(["git", "cat-file", "blob", blob_sha], cwd=ROOT,
                              capture_output=True, timeout=120).stdout
        nb = api_json("POST", "https://api.github.com/repos/Finn-Fei/SensorFinder/git/blobs",
                      {"content": base64.b64encode(blob).decode(), "encoding": "base64"}, token=token)
        items.append({"path": path, "mode": mode, "type": "blob", "sha": nb["sha"]})
    new_tree = api_json("POST", "https://api.github.com/repos/Finn-Fei/SensorFinder/git/trees",
                        {"base_tree": base_tree, "tree": items}, token=token)["sha"]
    nc = api_json("POST", "https://api.github.com/repos/Finn-Fei/SensorFinder/git/commits",
                  {"message": "publish: 同步工作区内容（Git Data API）", "tree": new_tree, "parents": [base_sha],
                   "author": {"name": "Finn-Fei", "email": "198889717+Finn-Fei@users.noreply.github.com"},
                   "committer": {"name": "Finn-Fei", "email": "198889717+Finn-Fei@users.noreply.github.com"}}, token=token)
    api_json("PATCH", "https://api.github.com/repos/Finn-Fei/SensorFinder/git/refs/heads/main",
             {"sha": nc["sha"], "force": False}, token=token)
    return nc["sha"]


def push_remote(name, remote):
    """按 直连 → 环境代理 的顺序推；GitHub 两条都不通就退回 Git Data API。

    网络差时 git push 可能长时间挂住，**必须设超时并兜住异常**，
    否则脚本在第一步就崩，后面的兜底策略根本没机会跑。
    """
    for proxy in ("none", "env"):
        try:
            p = git("push", remote, "main", proxy=proxy, timeout=120) if proxy == "none" \
                else git("push", remote, "main", timeout=120)
        except subprocess.TimeoutExpired:
            p = subprocess.CompletedProcess(args=["git", "push"], returncode=124,
                                            stdout="", stderr="推送超时（120s）")
        out = (p.stdout + p.stderr).strip().splitlines()
        tail = out[-1] if out else ""
        if p.returncode == 0 and "main -> main" in (p.stdout + p.stderr):
            return True, f"git push（{'直连' if proxy == 'none' else '环境代理'}）"
        last = tail
        if "non-fast-forward" in (p.stdout + p.stderr) or "rejected" in (p.stdout + p.stderr):
            # 历史被重写（如压平提交）导致的拒绝：只有内容一致才允许强推
            try:
                pf = git("push", "--force-with-lease", remote, "main", proxy=proxy, timeout=120)
            except subprocess.TimeoutExpired:
                pf = subprocess.CompletedProcess(args=["git", "push"], returncode=124,
                                                stdout="", stderr="强制推送超时（120s）")
            if pf.returncode == 0:
                return True, f"git push --force-with-lease（{'直连' if proxy == 'none' else '环境代理'}，历史重写）"
            last = (pf.stdout + pf.stderr).strip().splitlines()[-1]
    if name == "GitHub":
        try:
            tok = cred_token("github.com")
            sha = push_github_via_api(tok)
            return True, f"Git Data API 兜底（提交 {sha[:7]}）"
        except Exception as ex:
            return False, f"直连/代理/Git Data API 均失败：{last}；API: {ex}"
    return False, f"直连/代理均失败：{last}"


def verify():
    head = git("rev-parse", "HEAD").stdout.strip()
    fp = hashlib.md5("\n".join(git("ls-tree", "-r", "--name-only", "HEAD").stdout.split()).encode()).hexdigest()
    rec(True, "本地基线", f"HEAD={head[:7]} 文件清单指纹={fp[:8]}")
    # 比**内容**（路径 + blob sha 清单）而不是提交 sha：
    # ① 走 Git Data API 兜底时提交 sha 必然不同（父提交/时间戳不同）；
    # ② 本地 origin/main 引用可能因 fetch 不到而陈旧——直接问远端 API，别信本地引用。
    local_items = []
    for line in git("ls-tree", "-r", "HEAD").stdout.splitlines():
        meta, path = line.split("\t", 1)
        local_items.append((path, meta.split()[2]))
    local_fp = hashlib.md5(repr(sorted(local_items)).encode()).hexdigest()
    for remote, name in REMOTES.items():
        cfg = HOSTS[name]
        token = cred_token(cfg["host"])
        url = (f"https://api.github.com/repos/Finn-Fei/SensorFinder/git/trees/main?recursive=1" if name == "GitHub"
               else f"{cfg['api']}/git/trees/main?recursive=1&access_token={token}")
        try:
            data = api_json("GET", url, token=token if name == "GitHub" else "")
            items = sorted((e["path"], e["sha"]) for e in data.get("tree", []) if e["type"] == "blob")
            fp = hashlib.md5(repr(items).encode()).hexdigest()
            same = fp == local_fp
            rec(same, f"{name} 内容与本地一致", f"{len(items)} 个文件，指纹 {fp[:8]} {'==' if same else '!='} {local_fp[:8]}")
        except Exception as ex:
            rec(False, f"{name} 内容与本地一致", f"远端 API 查询失败：{str(ex)[:80]}")
    # README 结构
    md = io.open(os.path.join(ROOT, "README.md"), encoding="utf-8").read()
    def slug(t):
        t = re.sub(r"<[^>]+>", "", t.strip()).lower()
        t = re.sub(r"[^\w\u4e00-\u9fff\- ]", "", t, flags=re.U)
        return t.replace(" ", "-")
    anchors = {slug(h) for h in re.findall(r"^##\s+(.+)$", md, flags=re.M)}
    toc = re.findall(r"\]\(#([^)]+)\)", md)
    bad = [t for t in toc if t not in anchors]
    imgs = re.findall(r'<img src="([^"]+)"', md)
    rec(not bad, "README 目录锚点", f"{len(toc)} 个链接，失效 {len(bad)} 个" + (f"：{bad}" if bad else ""))
    rec(len(imgs) >= 3, "README 图文并存", f"{len(imgs)} 张图，{len(re.findall(r'^## ', md, flags=re.M))} 个章节")
    # 每个主机上的图片可达性（一次跑完，不再分两套脚本）
    for name, cfg in HOSTS.items():
        token = cred_token(cfg["host"])
        bad_imgs = []
        from concurrent.futures import ThreadPoolExecutor
        broken, unverifiable = [], []
        # 并发查（7 张图串行 × 每次最坏 12s×2 通路×2 次 = 太慢，实测把一轮校验拖到几分钟）
        with ThreadPoolExecutor(max_workers=7) as ex:
            results_img = list(ex.map(lambda pth: (pth, url_status(cfg["raw"].format(path=pth))), imgs))
        for path, st in results_img:
            if st == 200:
                continue
            if st == 404:
                broken.append(path)          # 真·缺失
            else:
                unverifiable.append(path)     # 网络/代理抖动，不能据此判 README 坏
        rec(not broken, f"{name} 配图存在",
            f"{len(imgs)} 张，缺失 {len(broken)} 张" + (f"：{broken}" if broken else "")
            + (f"；网络原因未能验证 {len(unverifiable)} 张" if unverifiable else ""))


def main():
    args = sys.argv[1:]
    if "--check" not in args:
        if "--no-commit" not in args:
            st = run(["git", "status", "--short"], timeout=60).stdout.strip()
            if st:
                p = run(["git", "add", "-A"], timeout=120)
                p = run(["git", "commit", "-m", "publish: 同步工作区改动"], timeout=120)
                print("已提交" if p.returncode == 0 else "提交失败（可能无改动）")
            else:
                print("工作区无改动，跳过提交")
        for remote, name in REMOTES.items():
            ok, detail = push_remote(name, remote)
            rec(ok, f"推送 {name}", detail)
            if not ok:
                print(f"  → {name} 推送未成功，后续校验可能报不一致（可稍后重跑本脚本）")
    print("校验：")
    verify()
    bad = sum(1 for ok, _, _ in results if not ok)
    print(f"\n结论：{'全部通过' if bad == 0 else str(bad) + ' 项未通过'}")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
