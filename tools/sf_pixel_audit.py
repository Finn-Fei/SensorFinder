# -*- coding: utf-8 -*-
"""像素级界面审计：验证配色落地、右侧留白、文字与卡片存在。

两点历史教训：
1. 原脚本读的是 PrintWindow 抓的图，还要手动交换 R/B（那条通道本身就会撕裂/半幅）——现在只读
   进程内 `--shot`（DrawToBitmap）产出的 PNG，不再做 BGR 交换（审核 C09）。
2. 原脚本只打印不判定、退出码恒 0，等于没有门禁（审核 C40）。现在每项都有阈值，失败 exit 1。

依赖：优先用 Pillow；没有 Pillow 时自动退回内置的纯标准库 PNG 解码器（只支持 8 位 RGB/RGBA、
非隔行），因此这个门禁在任何 Python 上都能跑，不引入新依赖。

用法：
  python tools/sf_pixel_audit.py [png路径]
"""
import hashlib
import os
import struct
import subprocess
import sys
import tempfile
import time
import zlib
from collections import Counter

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "Debug", "net9.0-windows", "SensorFinder.exe")
# 不设固定默认路径：原实现固定 final.png，文件存在时直接复用来路不明的旧图，
# 「像素门禁通过」可能对应很久以前的截图（审核 Q02）。无参数时每次都现拍一张新图。

BG = (0xED, 0xF1, 0xF7)
THEME = {
    "强调蓝 #2563EB": (0x25, 0x63, 0xEB),
    "成功绿底 #DEF5E7": (0xDE, 0xF5, 0xE7),
    "卡片白 #FFFFFF": (0xFF, 0xFF, 0xFF),
    "强调浅底 #EBF1FF": (0xEB, 0xF1, 0xFF),
}

results = []


def check(name, ok, detail):
    results.append(ok)
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}: {detail}")


def near(c, t, tol=8):
    return all(abs(c[i] - t[i]) <= tol for i in range(3))


def decode_png_stdlib(path):
    """纯标准库 PNG 解码：8 位、颜色类型 2/6、非隔行。返回 ((w,h), [rgb...], 通道说明)。"""
    data = open(path, "rb").read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("不是 PNG 文件")
    pos, idat, w, h, ct = 8, b"", 0, 0, 0
    while pos < len(data):
        ln = struct.unpack(">I", data[pos:pos + 4])[0]
        typ = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + ln]
        pos += 12 + ln
        if typ == b"IHDR":
            w, h, depth, ct, _comp, _filt, inter = struct.unpack(">IIBBBBB", chunk)
            if depth != 8 or ct not in (2, 6) or inter != 0:
                raise ValueError(f"不支持的 PNG 格式 depth={depth} colorType={ct} interlace={inter}")
        elif typ == b"IDAT":
            idat += chunk
        elif typ == b"IEND":
            break
    raw = zlib.decompress(idat)
    bpp = 3 if ct == 2 else 4
    stride = w * bpp
    pixels = []
    prev = bytearray(stride)
    p = 0
    for _y in range(h):
        f = raw[p]
        p += 1
        line = bytearray(raw[p:p + stride])
        p += stride
        if f == 1:                      # Sub
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 255
        elif f == 2:                    # Up
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 255
        elif f == 3:                    # Average
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((a + prev[i]) >> 1)) & 255
        elif f == 4:                    # Paeth
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 255
        prev = line
        for x in range(w):
            o = x * bpp
            pixels.append((line[o], line[o + 1], line[o + 2]))
    return (w, h), pixels, f"标准库解码（colorType={ct}）"


def load_pixels(path):
    try:
        from PIL import Image
    except ImportError:
        return decode_png_stdlib(path)
    im = Image.open(path).convert("RGB")
    # Pillow 14 起 getdata 弃用；用它会在 stderr 打 DeprecationWarning，
    # 而门禁摘要取的是 stdout+stderr 末行——警告里的源码行会被当成"结果"展示（审核 V16）
    flat = im.get_flattened_data() if hasattr(im, "get_flattened_data") else im.getdata()
    return im.size, list(flat), "Pillow"


def fresh_shot():
    """每次调用都新拍一张到唯一临时路径（审核 Q02）：不复用旧图，防止把过期截图当本轮证据。"""
    d = tempfile.mkdtemp(prefix="sf_pixel_")
    path = os.path.join(d, "shot_%d.png" % int(time.time() * 1000))
    p = subprocess.run([EXE, "--shot", path], capture_output=True, timeout=120)
    if p.returncode != 0 or not os.path.exists(path):
        return None, p.stderr.decode("utf-8", "replace")[:200]
    return path, ""


def main():
    explicit = sys.argv[1] if len(sys.argv) > 1 else None
    if explicit:
        path = explicit
        if not os.path.exists(path):
            print("[门禁失败] 指定的图不存在：" + path)
            return 2
        fresh = False
    else:
        path, err = fresh_shot()
        if path is None:
            print("[门禁失败] 无法通过 --shot 产出截图：" + err)
            return 2
        fresh = True

    try:
        (W, H), data, how = load_pixels(path)
    except Exception as ex:
        print(f"[门禁失败] 读图失败：{ex}")
        return 2

    sha = hashlib.sha256(open(path, "rb").read()).hexdigest()[:12]
    age = time.time() - os.path.getmtime(path)
    print(f"图 {path}  尺寸 {W}x{H}  通道：{how}  sha256={sha}  {'[本次新拍]' if fresh and age < 120 else '[外部指定]'}")
    if fresh and age > 120:
        print("[门禁失败] 声称本次新拍的图修改时间异常（%ds 前）" % int(age))
        return 2
    cnt = Counter(data)

    def px(x, y):
        return data[y * W + x]

    # 1) 主题色必须真的落地（配色改了但没同步主题 → 这里会红）
    for name, target in THEME.items():
        n = sum(v for c, v in cnt.items() if near(c, target, 6))
        check(f"主题色存在 {name}", n > 200, f"{n} px")

    # 2) 内容不得贴到右边框：距右边缘 24px 处必须是背景色。
    #    注意不能采 W-6：DrawToBitmap 会连窗口边框一起画进来，那一圈是深灰边框（实测 (77,77,77)），
    #    采在那里会把"窗口有边框"误判成"内容溢出"。
    ys = list(range(60, H - 60, 9))
    bad = [y for y in ys if not near(px(W - 24, y), BG, 12)]
    check("右侧留白为背景色（距右边缘 24px）", len(bad) <= len(ys) * 0.1, f"非背景 {len(bad)}/{len(ys)} 行")

    # 3) 必须有文字（整屏空白 = 渲染失败）
    dark = sum(1 for c in data if sum(c) < 300)
    check("存在深色文字像素", dark > 2000, f"{dark} px")

    # 4) 卡片区存在：白色占比高的行应当存在
    white_rows = 0
    for y in range(0, H, 8):
        row = [px(x, y) for x in range(20, W - 20, 6)]
        if row and sum(1 for c in row if near(c, (255, 255, 255), 4)) / len(row) > 0.5:
            white_rows += 1
    check("存在卡片（白色横带）", white_rows >= 5, f"{white_rows} 行")

    bad_cnt = results.count(False)
    print("结论:", "全部通过" if bad_cnt == 0 else f"{bad_cnt} 项失败")
    return 1 if bad_cnt else 0


if __name__ == "__main__":
    sys.exit(main())
