# -*- coding: utf-8 -*-
"""真实屏幕抓图（BitBlt 桌面 DC）：静息 / 悬停 / 移开三张对比图。

为什么需要它：**DrawToBitmap 每次都是全新重渲染，永远看不到屏幕残留**。
2026-12-04「清空结果」按钮出现文字重影、鼠标移开后悬停灰底不消失，
用 --shot（DrawToBitmap）反复截图全部干净，只有抓真实屏幕才复现——
根因是 Ghost 样式不画自己的底色，擦除依赖父容器，屏幕缓冲区里上一帧内容残留。
修法见 UiKit.RoundedButton.OnPaint 里的"擦除"注释。

这是人工诊断工具（要占用真实屏幕与鼠标），不属于自动化门禁。
用法：python tools/sf_screen_probe.py   → 输出到 C:/temp/screen/
"""
import ctypes, ctypes.wintypes as wt, struct, subprocess, sys, time, zlib, os
sys.path.insert(0, r"C:/Users/KingFei/WorkBuddy/开发任务/SensorFinder/tools")
from sf_pixel_audit import decode_png_stdlib

u = ctypes.windll.user32; g = ctypes.windll.gdi32
ctypes.windll.shcore.SetProcessDpiAwareness(2)
P = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
TITLE = "传感器 IP 查找器"
EXE = r"C:/Users/KingFei/WorkBuddy/开发任务/SensorFinder/bin/Debug/net9.0-windows/SensorFinder.exe"
OUT = r"C:/temp/screen"
os.makedirs(OUT, exist_ok=True)

class BIH(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]

def find():
    hit = [0]
    def cb(h, l):
        if not u.IsWindowVisible(h): return True
        n = u.GetWindowTextLengthW(h)
        if n <= 0: return True
        b = ctypes.create_unicode_buffer(n+1); u.GetWindowTextW(h, b, n+1)
        if TITLE in b.value: hit[0] = h; return False
        return True
    u.EnumWindows(P(cb), 0); return hit[0]

def grab(x, y, w, h, path):
    dc = u.GetDC(0); mdc = g.CreateCompatibleDC(dc); bm = g.CreateCompatibleBitmap(dc, w, h)
    g.SelectObject(mdc, bm)
    g.BitBlt(mdc, 0, 0, w, h, dc, x, y, 0x00CC0020)
    bi = BIH(); bi.biSize = ctypes.sizeof(BIH); bi.biWidth = w; bi.biHeight = -h
    bi.biPlanes = 1; bi.biBitCount = 32; bi.biCompression = 0
    buf = ctypes.create_string_buffer(w*h*4)
    g.GetDIBits(mdc, bm, 0, h, buf, ctypes.byref(bi), 0)
    g.DeleteObject(bm); g.DeleteDC(mdc); u.ReleaseDC(0, dc)
    rows = []
    raw = buf.raw
    for yy in range(h):
        row = bytearray()
        base = yy*w*4
        for xx in range(w):
            o = base + xx*4
            row += bytes((raw[o+2], raw[o+1], raw[o]))   # BGRA → RGB
        rows.append(bytes(row))
    def ch(t, d): return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t+d) & 0xffffffff)
    with open(path, 'wb') as f:
        f.write(b'\x89PNG\r\n\x1a\n' + ch(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0))
                + ch(b'IDAT', zlib.compress(b''.join(b'\x00'+r for r in rows), 6)) + ch(b'IEND', b''))
    return path

def rect(h):
    r = wt.RECT(); u.GetWindowRect(h, ctypes.byref(r)); return r

proc = subprocess.Popen([EXE], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
h = 0
for _ in range(100):
    h = find()
    if h: break
    time.sleep(0.1)
if not h:
    print("NO WINDOW"); proc.terminate(); sys.exit(1)

r = rect(h)
print(f"窗口 rect=({r.left},{r.top})-({r.right},{r.bottom})")
u.SetForegroundWindow(h); time.sleep(1.0)

# 按钮在窗体内的位置（探针测得：整窗坐标约 x=1873..2005, y=726..770）
bx, by = r.left + 1935, r.top + 745
X0, Y0, W, H = r.left + 1700, r.top + 690, 400, 130

grab(X0, Y0, W, H, OUT + "/a_rest.png")
print("a_rest 已抓")

u.SetCursorPos(bx, by); time.sleep(1.2)          # 悬停，等 ToolTip 出现
grab(X0, Y0, W, H, OUT + "/b_hover.png")
print("b_hover 已抓")

u.SetCursorPos(r.left + 300, r.top + 300); time.sleep(0.8)   # 移开
grab(X0, Y0, W, H, OUT + "/c_leave.png")
print("c_leave 已抓")

proc.terminate()
try: proc.wait(timeout=5)
except Exception: proc.kill()
print("done")
