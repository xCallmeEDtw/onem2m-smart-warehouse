"""
simulator.py - 倉儲視覺化模擬器（pygame）

顯示 World 的即時狀態：AGV 平滑移動、搬運中的貨物、儲位、障礙、電量與指令紀錄。
滑鼠操作方式（現場人員視角）：
  左鍵點 AGV        選取該車
  左鍵點相鄰節點    選取的車開過去
  右鍵點走道        放置 / 移除障礙物
  P 取貨  D 放貨  C 充電  B 電量 -30  R 重置場景  Esc 取消選取
本視窗與虛擬設備在同一個程序，看到的就是 AGV 實際回報給 oneM2M 的狀態。
"""
import math
import time
from collections import deque

import pygame

# ---------------- 版面設定 ----------------
W, H = 1420, 680
MAP_X, MAP_Y = 40, 150          # 地圖左上角
CELL_X, CELL_Y = 125, 210       # 節點間距
PANEL_X = 1040                  # 右側資訊欄
AGV_SPEED = 190                 # 動畫速度（px/s）

C_BG = (32, 36, 44)
C_FLOOR = (52, 58, 70)
C_LANE = (92, 98, 110)
C_LANE_EDGE = (230, 190, 40)
C_TEXT = (235, 238, 242)
C_MUTED = (150, 158, 170)
C_PANEL = (24, 27, 33)
C_SLOT = (120, 84, 50)
C_SLOT_TOP = (160, 116, 72)
C_DOCK = (40, 90, 160)
C_CHARGER = (40, 140, 80)
C_HUB = (75, 82, 96)
C_BLOCK = (220, 53, 69)
AGV_COLORS = [(255, 150, 40), (60, 170, 255), (170, 110, 255), (80, 210, 150)]
CARGO_COLORS = {"light": (222, 184, 135), "heavy": (150, 60, 50)}


def _font(size, bold=False):
    for name in ("microsoftjhenghei", "microsoftyahei", "mingliu", "notosanscjktc", "notosanscjk", "simhei"):
        path = pygame.font.match_font(name, bold=bold)
        if path:
            return pygame.font.Font(path, size)
    return pygame.font.Font(None, size + 6)


class Simulator:
    def __init__(self, world, cfg: dict, log_buffer: deque, submit=None, reset=None, battery=None):
        self.world = world
        self.submit, self.reset_fn, self.battery_fn = submit, reset, battery
        self.selected = None
        self.cfg = cfg
        self.logs = log_buffer
        pygame.init()
        pygame.display.set_caption("Warehouse Simulator - oneM2M Field Domain (MN-CSE)")
        self.screen = pygame.display.set_mode((W, H))
        self.clock = pygame.time.Clock()
        self.f_title = _font(26, True)
        self.f_big = _font(18, True)
        self.f = _font(15)
        self.f_small = _font(13)
        self.nodes = {n["id"]: n for n in cfg["nodes"]}
        self.agv_color = {a["id"]: AGV_COLORS[i % len(AGV_COLORS)] for i, a in enumerate(cfg["agvs"])}
        self.disp = {}            # AGV 目前畫面座標（做平滑動畫）
        self.heading = {}         # 車頭方向（弧度）
        self.toast, self.toast_until = "", 0.0

    # ---------- 座標 ----------
    def pos(self, node_id):
        n = self.nodes[node_id]
        return (MAP_X + 60 + n["x"] * CELL_X, MAP_Y + 70 + n["y"] * CELL_Y)

    def node_at(self, mx, my):
        for nid in self.nodes:
            x, y = self.pos(nid)
            if abs(mx - x) < 45 and abs(my - y) < 45:
                return nid
        return None

    # ---------- 主迴圈 ----------
    def run(self):
        running = True
        while running:
            dt = self.clock.tick(60) / 1000.0
            for ev in pygame.event.get():
                if ev.type == pygame.QUIT:
                    running = False
                elif ev.type == pygame.MOUSEBUTTONDOWN and ev.button == 1:
                    self.on_left(*ev.pos)
                elif ev.type == pygame.MOUSEBUTTONDOWN and ev.button == 3:
                    self.on_click(*ev.pos)
                elif ev.type == pygame.KEYDOWN:
                    self.on_key(ev.key)
            snap = self.world.snapshot()
            self.update_anim(snap, dt)
            self.draw(snap)
            pygame.display.flip()
        pygame.quit()

    def on_click(self, mx, my):
        nid = self.node_at(mx, my)
        if not nid:
            return
        if self.nodes[nid]["type"] not in ("aisle", "hub"):
            self.flash(f"{nid} 不是走道，只能在走道 / 轉運點放置障礙（右鍵）")
            return
        snap = self.world.snapshot()
        if nid in snap["blocked"]:
            self.world.set_blocked(nid, False)
            self.flash(f"已移除 {nid} 的障礙")
        else:
            if any(a["node"] == nid for a in snap["agvs"].values()):
                self.flash(f"{nid} 上有 AGV，不能放障礙")
                return
            self.world.set_blocked(nid, True)
            self.flash(f"已在 {nid} 放置障礙！攝影機將回報 oneM2M")
        self.logs.append((time.strftime("%H:%M:%S"), "camera", f"obstacle {'set' if nid in self.world.blocked else 'cleared'} @ {nid}"))

    def agv_at(self, mx, my):
        for aid, (x, y) in self.disp.items():
            if abs(mx - x) < 36 and abs(my - y) < 30:
                return aid
        return None

    def on_left(self, mx, my):
        aid = self.agv_at(mx, my)
        if aid:
            self.selected = None if self.selected == aid else aid
            if self.selected:
                self.flash(f"已選取 {aid}：點相鄰節點移動，P 取貨 / D 放貨 / C 充電 / B 電量-30")
            return
        nid = self.node_at(mx, my)
        if not nid or not self.selected:
            if nid:
                self.flash("先左鍵點一台 AGV 選取；右鍵點走道可放置障礙")
            return
        a = self.world.snapshot()["agvs"][self.selected]
        if nid not in self.world.adj[a["node"]]:
            self.flash(f"{nid} 與 {a['node']} 不相鄰，一次只能移動一格")
            return
        self.send({"action": "move", "to": nid})

    def on_key(self, key):
        if key == pygame.K_ESCAPE:
            self.selected = None
            return
        if key == pygame.K_r and self.reset_fn:
            self.selected = None
            self.reset_fn()
            self.disp.clear()
            self.flash("已重置為預設場景")
            return
        if not self.selected:
            if key in (pygame.K_p, pygame.K_d, pygame.K_c, pygame.K_b):
                self.flash("請先左鍵點選一台 AGV")
            return
        snap = self.world.snapshot()
        a = snap["agvs"][self.selected]
        if key == pygame.K_p:
            here = [c for c in snap["cargo"].values() if c["at"] == a["node"]]
            if not here:
                self.flash(f"{a['node']} 沒有貨物可以取")
                return
            self.send({"action": "pick", "cargo": here[0]["id"]})
        elif key == pygame.K_d:
            if not a["holding"]:
                self.flash(f"{self.selected} 沒有載貨")
                return
            self.send({"action": "drop", "cargo": a["holding"]})
        elif key == pygame.K_c:
            self.send({"action": "charge"})
        elif key == pygame.K_b and self.battery_fn:
            self.battery_fn(self.selected, -30)
            self.flash(f"{self.selected} 電量 -30（模擬耗電）")

    def send(self, cmd):
        if self.submit:
            self.submit(self.selected, cmd)
            self.logs.append((time.strftime("%H:%M:%S"), "manual", f"{self.selected} {cmd['action']} {cmd.get('to') or cmd.get('cargo') or ''}"))

    def flash(self, msg):
        self.toast, self.toast_until = msg, time.time() + 3

    def update_anim(self, snap, dt):
        for aid, a in snap["agvs"].items():
            tx, ty = self.pos(a["node"])
            if aid not in self.disp:
                self.disp[aid] = [tx, ty]
                self.heading[aid] = 0.0
            x, y = self.disp[aid]
            dx, dy = tx - x, ty - y
            dist = math.hypot(dx, dy)
            if dist > 0.5:
                self.heading[aid] = math.atan2(dy, dx)
                step = min(dist, AGV_SPEED * dt)
                self.disp[aid] = [x + dx / dist * step, y + dy / dist * step]
            else:
                self.disp[aid] = [tx, ty]

    # ---------- 繪圖 ----------
    def draw(self, snap):
        s = self.screen
        s.fill(C_BG)
        # 標題
        s.blit(self.f_title.render("智慧倉儲模擬器  Warehouse Simulator", True, C_TEXT), (40, 22))
        s.blit(self.f.render("oneM2M Field Domain → MN-CSE (/id-mn)   ·   左鍵選車→點相鄰節點移動   右鍵走道：障礙   P取貨 D放貨 C充電 B耗電 R重置",
                             True, C_MUTED), (42, 60))
        # 地板
        pygame.draw.rect(s, C_FLOOR, (MAP_X - 10, MAP_Y - 40, PANEL_X - MAP_X - 20, 430), border_radius=14)

        # 通道（邊）
        for a, b in self.cfg["edges"]:
            p1, p2 = self.pos(a), self.pos(b)
            pygame.draw.line(s, C_LANE, p1, p2, 46)
        for a, b in self.cfg["edges"]:
            p1, p2 = self.pos(a), self.pos(b)
            self._dashed(p1, p2, C_LANE_EDGE)

        slots = snap["slots"]
        for nid, n in self.nodes.items():
            self.draw_node(nid, n, nid in snap["blocked"], slots.get(nid))

        # 地上的貨物（進貨區 / 儲位）
        dock_items = {}
        for cid, c in snap["cargo"].items():
            if c["at"]:
                dock_items.setdefault(c["at"], []).append(c)
        for nid, items in dock_items.items():
            x, y = self.pos(nid)
            for i, c in enumerate(items):
                ox = (i - (len(items) - 1) / 2) * 42
                self.draw_cargo(x + ox, y + (0 if self.nodes[nid]["type"] == "slot" else 40), c)

        # AGV
        for aid, a in snap["agvs"].items():
            self.draw_agv(aid, a, snap["cargo"])

        self.draw_panel(snap)
        if time.time() < self.toast_until:
            t = self.f_big.render(self.toast, True, (255, 255, 255))
            r = t.get_rect(center=(PANEL_X // 2 + 10, H - 50))
            pygame.draw.rect(s, (200, 60, 60) if "障礙" in self.toast else (60, 90, 140), r.inflate(30, 16), border_radius=10)
            s.blit(t, r)

    def _dashed(self, p1, p2, color):
        x1, y1 = p1
        x2, y2 = p2
        length = math.hypot(x2 - x1, y2 - y1)
        n = int(length // 16)
        for i in range(0, n, 2):
            a, b = i / n, min((i + 1) / n, 1)
            pygame.draw.line(self.screen, color, (x1 + (x2 - x1) * a, y1 + (y2 - y1) * a),
                             (x1 + (x2 - x1) * b, y1 + (y2 - y1) * b), 2)

    def draw_node(self, nid, n, blocked, slot_info):
        s = self.screen
        x, y = self.pos(nid)
        t = n["type"]
        if t == "slot":
            r = pygame.Rect(0, 0, 96, 84)
            r.center = (x, y)
            pygame.draw.rect(s, C_SLOT, r, border_radius=6)
            for k in range(3):                      # 貨架層板
                pygame.draw.line(s, C_SLOT_TOP, (r.left + 6, r.top + 14 + k * 26), (r.right - 6, r.top + 14 + k * 26), 3)
            pygame.draw.rect(s, (90, 60, 35), r, 3, border_radius=6)
            full = slot_info and slot_info["full"]
            tag = self.f_small.render("FULL" if full else "EMPTY", True, (255, 220, 220) if full else (200, 255, 200))
            s.blit(tag, tag.get_rect(center=(x, r.top - 12)))
        elif t == "dock":
            r = pygame.Rect(0, 0, 110, 110)
            r.center = (x, y + 20)
            pygame.draw.rect(s, C_DOCK, r, border_radius=8)
            s.set_clip(r)
            for k in range(-110, 110, 18):          # 斜線
                pygame.draw.line(s, (60, 115, 190), (r.left + k, r.bottom), (r.left + k + 110, r.top), 4)
            s.set_clip(None)
            pygame.draw.rect(s, (120, 170, 240), r, 3, border_radius=8)
        elif t == "charger":
            pygame.draw.circle(s, C_CHARGER, (x, y), 38)
            pygame.draw.polygon(s, (255, 230, 80), [(x + 4, y - 24), (x - 12, y + 4), (x, y + 4),
                                                    (x - 6, y + 24), (x + 12, y - 4), (x, y - 4)])
        elif t == "hub":
            pygame.draw.circle(s, C_HUB, (x, y), 34)
            pygame.draw.circle(s, (130, 138, 152), (x, y), 34, 3)
        else:  # aisle
            pygame.draw.circle(s, (110, 116, 128), (x, y), 8)

        label = self.f_small.render(f"{nid}  {n.get('label', '')}", True, C_MUTED)
        ly = y + (60 if t != "slot" else -76)
        if t == "dock":
            ly = y + 84
        s.blit(label, label.get_rect(center=(x, ly)))

        if blocked:                                  # 障礙物：三角錐 + 紅框
            pygame.draw.circle(s, C_BLOCK, (x, y), 40, 4)
            pygame.draw.polygon(s, (255, 120, 30), [(x, y - 26), (x - 18, y + 20), (x + 18, y + 20)])
            pygame.draw.line(s, (255, 255, 255), (x - 11, y + 4), (x + 11, y + 4), 4)
            pygame.draw.line(s, (255, 255, 255), (x - 6, y - 8), (x + 6, y - 8), 3)

    def draw_cargo(self, x, y, c, size=24, label=True):
        r = pygame.Rect(0, 0, size, size)
        r.center = (int(x), int(y))
        pygame.draw.rect(self.screen, CARGO_COLORS.get(c["weight"], (200, 200, 200)), r, border_radius=3)
        pygame.draw.rect(self.screen, (60, 40, 20), r, 2, border_radius=3)
        pygame.draw.line(self.screen, (60, 40, 20), (r.centerx, r.top), (r.centerx, r.bottom), 1)
        if label:
            t = self.f_small.render(c["id"], True, C_TEXT)
            self.screen.blit(t, t.get_rect(center=(r.centerx, r.bottom + 9)))

    def draw_agv(self, aid, a, cargo):
        s = self.screen
        x, y = self.disp.get(aid, self.pos(a["node"]))
        col = self.agv_color[aid]
        heavy = a["capability"] == "heavy"
        w, h = (64, 46) if heavy else (54, 38)
        # 車身（依行進方向旋轉）
        body = pygame.Surface((w, h), pygame.SRCALPHA)
        pygame.draw.rect(body, col, (0, 0, w, h), border_radius=9)
        pygame.draw.rect(body, (20, 20, 20), (0, 0, w, h), 3, border_radius=9)
        pygame.draw.rect(body, (255, 255, 200), (w - 8, 6, 5, 8), border_radius=2)          # 車燈
        pygame.draw.rect(body, (255, 255, 200), (w - 8, h - 14, 5, 8), border_radius=2)
        if self.selected == aid:
            pygame.draw.circle(s, (255, 255, 255), (int(x), int(y)), 42, 3)
        ang = -math.degrees(self.heading.get(aid, 0.0))
        rot = pygame.transform.rotate(body, ang)
        s.blit(rot, rot.get_rect(center=(int(x), int(y))))
        # 載貨
        if a["holding"] and a["holding"] in cargo:
            self.draw_cargo(x, y - 2, cargo[a["holding"]], size=22, label=False)
            ht = self.f_small.render(f"載 {a['holding']}", True, C_TEXT)
            s.blit(ht, ht.get_rect(center=(int(x), int(y) - 64)))
        # 名稱與電量
        name = self.f_big.render(aid, True, col)
        s.blit(name, name.get_rect(center=(int(x), int(y) - 44)))
        bw = 56
        bx, by = int(x) - bw // 2, int(y) + 32
        pygame.draw.rect(s, (60, 60, 60), (bx, by, bw, 8), border_radius=3)
        b = max(0, min(100, a["battery"]))
        bc = (220, 60, 60) if b < self.cfg["rules"]["battery_low_threshold"] else (80, 200, 100)
        pygame.draw.rect(s, bc, (bx, by, int(bw * b / 100), 8), border_radius=3)
        if a["state"] == "busy":
            pygame.draw.circle(s, (255, 220, 60), (int(x) + w // 2, int(y) - h // 2), 6)

    def draw_panel(self, snap):
        s = self.screen
        pygame.draw.rect(s, C_PANEL, (PANEL_X, 0, W - PANEL_X, H))
        x = PANEL_X + 18
        s.blit(self.f_big.render("AGV 狀態（cnt_status）", True, C_TEXT), (x, 22))
        y = 54
        for aid, a in snap["agvs"].items():
            col = self.agv_color[aid]
            pygame.draw.rect(s, col, (x, y + 4, 10, 10), border_radius=2)
            s.blit(self.f.render(f"{aid}  [{a['capability']}]", True, C_TEXT), (x + 18, y))
            line2 = f"位置 {a['node']} · 電量 {a['battery']}% · {a['state']}"
            s.blit(self.f_small.render(line2, True, C_MUTED), (x + 18, y + 20))
            hold = a["holding"] or "—"
            res = a["result"] + (f" ({a['error'][:34]})" if a["error"] else "")
            s.blit(self.f_small.render(f"載貨 {hold} · 上一指令 {res}", True,
                                       (255, 140, 140) if a["result"] == "error" else C_MUTED), (x + 18, y + 38))
            y += 66

        y += 6
        s.blit(self.f_big.render("場域事件", True, C_TEXT), (x, y))
        y += 28
        blocked = ", ".join(snap["blocked"]) or "無"
        s.blit(self.f_small.render(f"障礙物：{blocked}", True, (255, 140, 140) if snap["blocked"] else C_MUTED), (x, y))
        y += 20
        dock = ", ".join(c["id"] for c in snap["dock"]) or "無"
        s.blit(self.f_small.render(f"進貨區待入庫：{dock}", True, C_MUTED), (x, y))
        y += 30

        s.blit(self.f_big.render("oneM2M 指令紀錄（cnt_command）", True, C_TEXT), (x, y))
        y += 28
        for ts, who, msg in list(self.logs)[-16:]:
            col = (255, 140, 140) if "ERR" in msg or "obstacle" in msg else C_MUTED
            s.blit(self.f_small.render(f"{ts} {who:>8} {msg}"[:52], True, col), (x, y))
            y += 18
