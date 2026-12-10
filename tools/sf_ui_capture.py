# -*- coding: utf-8 -*-
"""按尺寸批量截主界面图。

历史教训（审核 C09）：本脚本原先自己用 PrintWindow 抓图，高 DPI 下会撕裂 / 半幅 / BGR 反色，
并且 MoveWindow 收物理像素、被 MinimumSize 钳住，导致「1180 / 1024」两张其实是同一张。
现在只做一件事：调用进程内 `--shot`（DrawToBitmap），抓图与尺寸都由被测进程自己负责，
外部不再碰窗口、不再抓图、不再 taskkill（那会杀掉用户正在用的实例）。
"""
import ctypes
import os
import subprocess
import sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "Debug", "net9.0-windows", "SensorFinder.exe")
OUTDIR = r"C:/Users/KingFei/AppData/Local/Temp/sf_ui"
os.makedirs(OUTDIR, exist_ok=True)


def dpi_scale():
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        pass
    dc = ctypes.windll.user32.GetDC(0)
    dpi = ctypes.windll.gdi32.GetDeviceCaps(dc, 88)   # LOGPIXELSX
    ctypes.windll.user32.ReleaseDC(0, dc)
    return dpi / 96.0, dpi


def main():
    scale, dpi = dpi_scale()
    print(f"真实 DPI = {dpi}（缩放 {scale:.2f}）")

    # (标签, 逻辑宽, 逻辑高)。传物理像素给 --shot；低于 MinimumSize 会被钳住，输出里会如实打印实际尺寸。
    scenarios = [("final", 1180, 981), ("final_min", 1024, 686), ("final_max", 1646, 1029)]
    bad = 0
    for label, lw, lh in scenarios:
        out = os.path.join(OUTDIR, f"{label}.png")
        p = subprocess.run(
            [EXE, "--shot", out, str(int(lw * scale)), str(int(lh * scale))],
            capture_output=True, timeout=120)
        text = (p.stdout + p.stderr).decode("utf-8", errors="replace").strip()
        line = next((l for l in text.splitlines() if l.startswith("shot:")), text.splitlines()[-1] if text else "(无输出)")
        ok = p.returncode == 0 and os.path.exists(out)
        if not ok:
            bad += 1
        print(f"  {'OK  ' if ok else 'FAIL'} {label}: 请求逻辑 {lw}x{lh} → {line}")

    print("结论:", "全部成功" if bad == 0 else f"{bad} 张失败")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
