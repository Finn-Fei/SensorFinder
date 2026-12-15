# -*- coding: utf-8 -*-
"""真实 DPI 下的布局回归（一条命令跑完），并对「验证本身是否可信」做硬断言。

为什么仍约定用 exe 而不是 `dotnet run`：
  两者都走 ApplicationHighDpiMode=PerMonitorV2（实测 deviceDpi 均为 168），
  但 exe 带图标与正确的 Application.ExecutablePath（提权重启用），
  且外部抓图工具对 dotnet 宿主窗口处理更不稳定。约定用 exe 启动。

门禁原则：任一环节 returncode 非 0 即判失败，绝不因「末行看起来是 0 问题」放行。

用法：
  python tools/sf_verify.py            # 全部场景
  python tools/sf_verify.py --quick    # 只跑默认尺寸 + 更新历史窗口
"""
import ctypes
import os
import re
import subprocess
import sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "Debug", "net9.0-windows", "SensorFinder.exe")
AUDIT = os.path.join(ROOT, "tools", "sf_layout_audit.py")

results = []


def dpi_scale():
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        pass
    dc = ctypes.windll.user32.GetDC(0)
    dpi = ctypes.windll.gdi32.GetDeviceCaps(dc, 88)
    ctypes.windll.user32.ReleaseDC(0, dc)
    return dpi / 96.0, dpi


def audit(raw, timeout=90):
    """返回 (退出码, 摘要文本)。2 = 输入无效，1 = 布局问题，0 = 通过。"""
    p = subprocess.run([sys.executable, AUDIT], input=raw, capture_output=True, timeout=timeout)
    out = (p.stdout + p.stderr).decode("utf-8", errors="replace").strip()
    lines = [l for l in out.splitlines() if l.strip()]
    return p.returncode, (lines[-1] if lines else "(无输出)")


def run_exe(*args, timeout=180):
    return subprocess.run([EXE, *[str(a) for a in args]], capture_output=True, timeout=timeout)


def verdict_line(text):
    """取「结论:/失败」那一行做摘要。

    不能取 stdout+stderr 的末行：任何警告或 traceback 的尾行（常常就是一行源码）会被当成
    结果展示，误导读日志的人（审核 V16）。判定本身用退出码，不会因此假绿。
    """
    lines = [l.strip() for l in text.splitlines() if l.strip()]
    for l in reversed(lines):
        if "结论:" in l or "失败" in l:
            return l
    return lines[-1] if lines else "(无输出)"


def check(label, ok, detail):
    results.append(ok)
    print(f"  {label}: {detail}  {'OK' if ok else 'FAIL'}")


def build(cfg):
    """编译并返回 (退出码, 输出)。门禁必须测刚编译的二进制：原来直接跑 bin 下的 exe，
    编译失败或没重编时旧 exe 仍能全绿（审核 Q03）。"""
    p = subprocess.run(["dotnet", "build", "-c", cfg, "--nologo", "-v", "q"],
                       cwd=ROOT, capture_output=True, timeout=300)
    return p.returncode, (p.stdout + p.stderr).decode("utf-8", errors="replace")


def main():
    quick = "--quick" in sys.argv
    scale, dpi = dpi_scale()

    print("【构建：确保测的是刚编译出来的二进制】")
    brc, bout = build("Debug")
    check("Debug 构建", brc == 0, "0 错误" if brc == 0 else (bout.strip().splitlines() or ["(无输出)"])[-1][:120])
    if brc != 0:
        print("结论: 构建失败，后续验证无意义（未运行旧 exe）")
        return 1

    print("【版本一致性】")
    csproj = open(os.path.join(ROOT, "SensorFinder.csproj"), encoding="utf-8").read()
    mver = re.search(r"<Version>([^<]+)</Version>", csproj)
    man = open(os.path.join(ROOT, "app.manifest"), encoding="utf-8").read()
    # 必须锚定 assemblyIdentity：原来匹配 version="..." 会先命中 manifestVersion="1.0"
    mv = re.search(r'assemblyIdentity\s+version="([^"]+)"', man)
    ver = mver.group(1).strip() if mver else "(缺失)"
    mstr = mv.group(1).strip() if mv else "(缺失)"
    check("csproj 与 app.manifest 版本一致", mstr == ver + ".0", f"csproj={ver} manifest={mstr}")

    print(f"真实 DPI = {dpi}（缩放 {scale:.2f}）  exe = {os.path.basename(EXE)}")
    print("【主窗口：用户真实可见的窗口状态】")

    # (标签, 逻辑宽, 逻辑高)。后两项专门验证「客户区小于内容需求时不许压缩」
    scenarios = [
        ("默认 1180x981", 1180, 981),
        ("最大化 1646x1029", 1646, 1029),
    ]
    if not quick:
        scenarios += [
            ("小屏 1024x686", 1024, 686),      # 高度 < 940 内容需求 → 必须滚动而不是压缩
            ("最小 900x600", 900, 600),        # MinimumSize 下限
        ]

    for label, lw, lh in scenarios:
        p = run_exe("--layout", int(lw * scale), int(lh * scale))
        if p.returncode != 0:
            check(label, False, f"dump 退出码 {p.returncode}（程序可能构造崩溃）")
            continue
        rc, summary = audit(p.stdout)
        check(label, rc == 0, f"无效输入 → {summary}" if rc == 2 else summary)

    print("【更新历史窗口】")
    p = run_exe("--layout-history")
    if p.returncode != 0:
        check("更新历史", False, f"dump 退出码 {p.returncode}")
    else:
        rc, summary = audit(p.stdout)
        check("更新历史", rc == 0, f"无效输入 → {summary}" if rc == 2 else summary)

    print("【门禁自检：空输入必须变红】")
    rc, summary = audit(b"")
    check("空输入应被拒", rc == 2, f"退出码 {rc}：{summary}")

    print("【自检】")
    p = run_exe("--selftest")
    txt = p.stdout.decode("utf-8", errors="replace").strip().splitlines()
    last = txt[-1] if txt else "(无输出)"
    check("selftest", p.returncode == 0 and "失败 0 项" in last, last)

    if not quick:
        # 控件释放（C24）：数 USER 对象。判据不靠推理——退化为 Controls.Clear() 时同场景实测 +769。
        print("【控件释放：重建 100 轮网段方块】")
        p = run_exe("--audit-gdi", 100, timeout=300)
        lines = (p.stdout + p.stderr).decode("utf-8", errors="replace").strip().splitlines()
        usr = next((l.strip() for l in lines if l.strip().startswith("USER")), "(无 USER 行)")
        check("释放审计", p.returncode == 0, f"退出码 {p.returncode}；{usr}")

        # UI 行为（C13）：轮次守卫 / 日志上限 / 清空结果。每条断言都做过突变验证（退回实现即变红）。
        print("【UI 行为：轮次守卫 / 日志上限 / 清空结果】")
        p = run_exe("--audit-ui", timeout=300)
        last = verdict_line((p.stdout + p.stderr).decode("utf-8", errors="replace"))
        check("UI 行为审计", p.returncode == 0 and "失败 0 项" in last, last)

        # 启动清理与提权交接（V08 / V01）：窗口先出、清理期锁入口、交接时关窗不回滚
        print("【启动清理与提权交接】")
        p = run_exe("--audit-startup", timeout=300)
        last = verdict_line((p.stdout + p.stderr).decode("utf-8", errors="replace"))
        check("启动/交接审计", p.returncode == 0 and "失败 0 项" in last, last)

        # 像素审计（C09/C40）：只读进程内 --shot 的 PNG，带阈值与退出码
        print("【像素：主题色落地 / 右侧留白 / 文字与卡片】")
        px = os.path.join(ROOT, "tools", "sf_pixel_audit.py")
        p = subprocess.run([sys.executable, px], capture_output=True, timeout=300)
        last = verdict_line((p.stdout + p.stderr).decode("utf-8", errors="replace"))
        check("像素审计", p.returncode == 0 and "全部通过" in last, f"退出码 {p.returncode}；{last}")

    # Release（审核 Q03）：直接发布的是 Release，至少构建 + 自检冒烟
    print("【Release：构建 + 自检冒烟】")
    rrc, rout = build("Release")
    check("Release 构建", rrc == 0, "0 错误" if rrc == 0 else (rout.strip().splitlines() or ["(无输出)"])[-1][:120])
    if rrc == 0:
        rexe = os.path.join(ROOT, "bin", "Release", "net9.0-windows", "SensorFinder.exe")
        p = subprocess.run([rexe, "--selftest"], capture_output=True, timeout=300)
        rtxt = (p.stdout + p.stderr).decode("utf-8", errors="replace").strip().splitlines()
        rlast = rtxt[-1] if rtxt else "(无输出)"
        check("Release selftest", p.returncode == 0 and "失败 0 项" in rlast, rlast)

    bad = results.count(False)
    print("结论:", "全部通过" if bad == 0 else f"{bad} 项失败")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
