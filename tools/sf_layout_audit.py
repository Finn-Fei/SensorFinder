# -*- coding: utf-8 -*-
"""解析 --layout 的 JSONL 输出，检查布局缺陷，并对「输入本身是否有效」做硬断言。

设计原则：宁可报错退出，不可静默通过。
  空输入 / 非 JSON / 缺 meta / 节点数不足 / 关键控件缺席 → 一律失败（非 0 退出）
  这条规则是补 v2.0.7 的门禁空洞：旧版对空 stdin 也输出「问题 0 条」并 exit 0，
  导致主窗口完全打不开时整套验证仍显示「全部通过」。

退出码：0=通过 / 1=存在布局问题 / 2=输入无效（基础设施或程序构造故障）
"""
import json
import sys

try:                        # Windows 重定向时默认走 cp936，显式统一 UTF-8
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass

MIN_NODES = 90          # 当前真实基线 99（含空状态 Label 与日志 TextBox）；低于此说明大面积丢失
REQUIRED_CONTENT_H = 940   # 96-DPI 下的内容需求高度（与 MainForm 的常量同源）

issues = []


def fatal(msg):
    print(f"[门禁失败] {msg}")
    sys.exit(2)


raw = sys.stdin.buffer.read()
if not raw.strip():
    fatal("stdin 为空：没有拿到任何布局数据（窗口可能构造崩溃或程序未启动）")

try:
    out = raw.decode("utf-8")
except UnicodeDecodeError as e:
    fatal(f"输出不是有效 UTF-8（编码错配，检查 LayoutDump 是否设置 OutputEncoding）: {e}")

meta = None
nodes = []
for i, line in enumerate(out.splitlines(), 1):
    if not line.strip():
        continue
    try:
        obj = json.loads(line)
    except json.JSONDecodeError as e:
        fatal(f"第 {i} 行不是合法 JSON: {line[:90]}... ({e})")

    kind = obj.get("kind")
    if kind == "meta":
        meta = obj
    elif kind == "node":
        nodes.append(obj)
    else:
        fatal(f"第 {i} 行 kind 未知: {kind!r}")

if meta is None:
    fatal("缺少 meta 行：无法确认实际尺寸 / DPI / 滚动策略")

# ---------- 建立父子关系 ----------
stack = []
for n in nodes:
    while stack and stack[-1]["depth"] >= n["depth"]:
        stack.pop()
    n["parent"] = stack[-1] if stack else None
    n["children"] = []
    if n["parent"] is not None:
        n["parent"]["children"].append(n)
    stack.append(n)

is_main_window = any(n["type"] == "MainForm" for n in nodes)
scale = meta.get("scale") or 1.0

# 节点数下限按窗口区分：主窗口 99 个控件，历史对话框只有 6 个，不能一刀切
min_nodes = MIN_NODES if is_main_window else 5
if len(nodes) < min_nodes:
    fatal(f"节点数 {len(nodes)} < 基线 {min_nodes}：dump 可能大面积丢失")

# ---------- 断言一：关键控件必须在场（此前两个历史高发控件长期漏审）----------
if is_main_window:
    present = [
        ("空状态提示 Label", any(n["type"] == "Label" and "还没有找到设备" in n["text"] for n in nodes)),
        ("过程说明日志控件", any(n["type"] in ("TextBox", "RichTextBox") and n["h"] > 0 for n in nodes)),
        ("结果表格 DataGridView", any(n["type"] == "DataGridView" for n in nodes)),
    ]
    for name, ok in present:
        if not ok:
            issues.append(f"[关键控件缺失] {name}（dump 里找不到，说明该控件未被检查或已消失）")

# ---------- 断言二：内容未被压缩（小屏 MinimumSize 钳穿的直接症状）----------
if is_main_window:
    root = next((n for n in nodes if n["depth"] == 1 and n["type"] == "TableLayoutPanel"), None)
    need = int(REQUIRED_CONTENT_H * scale)
    if root is not None and root["h"] < need - 2:
        issues.append(
            f"[内容被压缩] 根容器高 {root['h']} < 需求 {need}（scale={scale}）："
            f"窗口小于内容需求时应当出现滚动条，而不是压缩内容"
        )

# ---------- 断言三：请求尺寸是否真的生效（防止「多尺寸回归」其实测了同一个尺寸）----------
req_w, req_h = meta.get("requestedW", 0), meta.get("requestedH", 0)
if req_w > 0 and req_h > 0:
    if meta["actualW"] != req_w or meta["actualH"] != req_h:
        below_min = req_w < meta.get("minW", 0) or req_h < meta.get("minH", 0)
        note = "（请求低于 MinimumSize，属预期钳制）" if below_min else "（非预期：尺寸未生效）"
        print(f"[提示] 请求 {req_w}x{req_h} 实际 {meta['actualW']}x{meta['actualH']}{note}")
        if not below_min:
            issues.append(f"[请求尺寸未生效] 请求 {req_w}x{req_h} 实际 {meta['actualW']}x{meta['actualH']}")

# ---------- 布局规则 ----------
def inside(n, p):
    return (n["x"] >= -1 and n["y"] >= -1 and
            n["x"] + n["w"] <= p["w"] + 1 and n["y"] + n["h"] <= p["h"] + 1)


def is_dgv_internal(n):
    p = n["parent"]
    return n["type"] in ("HScrollBar", "VScrollBar") and p is not None and p["type"] == "DataGridView"


for n in nodes:
    p = n["parent"]
    if p is None or not n["visible"]:
        continue
    # 自动滚动时根容器会高于客户区，这是滚动条的正当结果，不算越界
    if meta.get("autoScroll") and n["depth"] == 1:
        continue
    if is_dgv_internal(n):
        continue
    if n["w"] <= 0 or n["h"] <= 0:
        issues.append(f"[零尺寸] {n['type']} '{n['text'][:22]}' {n['w']}x{n['h']}（父 {p['type']}）")
        continue
    if not inside(n, p):
        issues.append(
            f"[越界] {n['type']} '{n['text'][:22]}' at({n['x']},{n['y']}) {n['w']}x{n['h']} "
            f"超出父 {p['type']} {p['w']}x{p['h']}"
        )

def fully_coincident(a, b):
    """两控件四边完全重合：这是「覆盖层」模式（空状态 Label 铺在表格上，用 Visible 切换），
    不是意外重叠。仅当尺寸也一致时才豁免，避免掩盖「大控件盖住小控件」这类真缺陷。"""
    return (abs(a["x"] - b["x"]) <= 1 and abs(a["y"] - b["y"]) <= 1 and
            abs(a["w"] - b["w"]) <= 1 and abs(a["h"] - b["h"]) <= 1)


overlay = 0
for p in nodes:
    ch = [c for c in p["children"] if c["w"] > 2 and c["h"] > 2 and c["visible"]]
    for i in range(len(ch)):
        for j in range(i + 1, len(ch)):
            a, b = ch[i], ch[j]
            if fully_coincident(a, b):
                overlay += 1
                continue
            ox = min(a["x"] + a["w"], b["x"] + b["w"]) - max(a["x"], b["x"])
            oy = min(a["y"] + a["h"], b["y"] + b["h"]) - max(a["y"], b["y"])
            if ox > 2 and oy > 2:
                issues.append(
                    f"[重叠] 父={p['type']} A={a['type']}'{a['text'][:16]}'({a['x']},{a['y']},{a['w']}x{a['h']}) "
                    f"B={b['type']}'{b['text'][:16]}'({b['x']},{b['y']},{b['w']}x{b['h']}) 重叠 {ox}x{oy}"
                )

for n in nodes:
    if n["type"] in ("Label", "RoundedButton", "Button") and n["text"]:
        if "\n" in n["text"] or "\r" in n["text"]:
            continue   # 多行文本按容器换行，不适用单行截断估算
        est = sum(2 if ord(c) > 127 else 1 for c in n["text"]) * 7
        if n["w"] < est * 0.55:
            issues.append(f"[疑似截断] {n['type']} '{n['text'][:24]}' w={n['w']} est={est}")

# ---------- 输出 ----------
print(f"控件总数 {len(nodes)}，问题 {len(issues)} 条（dpi={meta.get('dpi')} scale={scale} "
      f"actual={meta['actualW']}x{meta['actualH']} autoScroll={meta.get('autoScroll')} 叠放层={overlay}）")
for i in issues:
    print("  " + i)

sys.exit(0 if not issues else 1)
