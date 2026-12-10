# -*- coding: utf-8 -*-
"""验证彩蛋：给标题 Label 连发 3 次点击消息，确认「更新历史」按钮出现。"""
import ctypes, ctypes.wintypes as wt, subprocess, time, sys

ctypes.windll.shcore.SetProcessDpiAwareness(2)
u = ctypes.windll.user32
g = ctypes.windll.gdi32
P = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
TITLE = "传感器 IP 查找器"
# 与 sf_verify / sf_ui_capture 统一：走 exe（带 manifest 与正确 DPI）、路径相对脚本推导，
# 不再硬编码绝对路径 + dotnet 启动（审核 V15）
import os
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "Debug", "net9.0-windows", "SensorFinder.exe")

proc = subprocess.Popen([EXE], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def find_window(title_part, pid=None):
    """pid 给定时只认该进程的窗口。原来用 taskkill /IM /F 全杀再找窗口，
    会把用户正在用的实例强杀、还会绕过关窗回滚留下临时 IP（审核 C43）。"""
    found = [0]

    def cb(h, l):
        if not u.IsWindowVisible(h):
            return True
        if pid is not None:
            p = wt.DWORD()
            u.GetWindowThreadProcessId(h, ctypes.byref(p))
            if p.value != pid:
                return True
        n = u.GetWindowTextLengthW(h)
        if n <= 0:
            return True
        b = ctypes.create_unicode_buffer(n + 1)
        u.GetWindowTextW(h, b, n + 1)
        if title_part in b.value:
            found[0] = h
            return False
        return True

    u.EnumWindows(P(cb), 0)
    return found[0]


h = 0
for _ in range(100):
    h = find_window(TITLE, proc.pid)      # 只找自己启动的那个进程
    if h:
        break
    time.sleep(0.1)
if not h:
    print("NO WINDOW")
    proc.terminate()
    sys.exit(1)

u.ShowWindow(h, 9)
u.SetForegroundWindow(h)
time.sleep(0.8)
# 枚举子窗口，找到文本为「传感器 IP 查找器」的 Label 句柄
label_hwnd = [0]


def child_cb(ch, l):
    n = u.GetWindowTextLengthW(ch)
    if n > 0:
        b = ctypes.create_unicode_buffer(n + 1)
        u.GetWindowTextW(ch, b, n + 1)
        if b.value == "传感器 IP 查找器":
            label_hwnd[0] = ch
            return False
    return True


u.EnumChildWindows(h, P(child_cb), 0)
print("标题 Label HWND:", label_hwnd[0])
if not label_hwnd[0]:
    print("未找到 Label 句柄")
    proc.terminate()
    sys.exit(1)

# 直接向 Label 窗口发 WM_LBUTTONDOWN/UP，而不是 mouse_event 打屏幕坐标。
# mouse_event 依赖「窗口在最前且未被遮挡」，一旦被任何窗口压住，点击就落到别人身上——
# 这正是这个脚本长期「注入无效」的原因（审核 C44）。消息直投不受遮挡影响。
r = wt.RECT()
u.GetWindowRect(label_hwnd[0], ctypes.byref(r))
cx, cy = (r.right - r.left) // 2, (r.bottom - r.top) // 2
print(f"Label 位置: ({r.left},{r.top})-({r.right},{r.bottom}) 客户区中心 ({cx},{cy})")
u.SetForegroundWindow(h)
time.sleep(0.2)
lp = (cy << 16) | (cx & 0xFFFF)
for _ in range(3):
    u.SendMessageW(label_hwnd[0], 0x0201, 1, lp)   # WM_LBUTTONDOWN, MK_LBUTTON
    time.sleep(0.05)
    u.SendMessageW(label_hwnd[0], 0x0202, 0, lp)   # WM_LBUTTONUP
    time.sleep(0.25)
time.sleep(0.4)

# 判定只看子窗口枚举（不依赖像素）：PrintWindow 在高 DPI 下会撕裂/半幅，
# 拿它做证据等于拿一张可能画错的图当裁判（审核 C09）。截图请用进程内 `--shot`。
# 找「更新历史」子窗口是否出现
hist = [0]


def hist_cb(ch, l):
    n = u.GetWindowTextLengthW(ch)
    if n > 0:
        b = ctypes.create_unicode_buffer(n + 1)
        u.GetWindowTextW(ch, b, n + 1)
        if b.value == "更新历史":
            hist[0] = ch
            return False
    return True


u.EnumChildWindows(h, P(hist_cb), 0)
ok = bool(hist[0])
print("更新历史按钮:", "已出现 ✓" if ok else "未出现 ✗")

proc.terminate()
try:
    proc.wait(timeout=5)
except Exception:
    proc.kill()
# 退出码必须反映结果：原来无论成败都 exit 0，等于没有门禁（审核 C44）
sys.exit(0 if ok else 1)
