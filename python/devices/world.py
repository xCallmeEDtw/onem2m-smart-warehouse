"""
world.py - 倉儲「物理世界」模擬

這裡代表真實場域：AGV 實際在哪、貨物在哪、哪條走道被擋。
AGV 收到 oneM2M 指令時，在這裡檢查「物理上能不能做」，
所以就算上層下錯指令，也不會出現兩台車重疊、放到已滿儲位等狀況。
"""
import copy
import threading
import time


class WorldError(Exception):
    pass


class World:
    def __init__(self, cfg: dict):
        self.cfg = cfg
        self.lock = threading.RLock()
        self.reset()

    # ------------------------------------------------------------------
    def reset(self):
        cfg = self.cfg
        with self.lock:
            self.nodes = {n["id"]: n for n in cfg["nodes"]}
            self.adj = {n: set() for n in self.nodes}
            for a, b in cfg["edges"]:
                self.adj[a].add(b)
                self.adj[b].add(a)
            self.blocked: set[str] = set()
            self.agvs = {
                a["id"]: {
                    "id": a["id"], "ae": a["ae"], "capability": a["capability"],
                    "node": a["start"], "battery": a["battery"], "holding": None,
                    "state": "idle", "lastCmdId": None, "result": "init", "error": None,
                }
                for a in cfg["agvs"]
            }
            self.cargo = {c["id"]: {"id": c["id"], "weight": c["weight"], "at": c["at"], "heldBy": None}
                          for c in cfg["cargo"]}
            self.version = 0          # 每次狀態變動 +1，攝影機用來判斷要不要重新發布

    def _touch(self):
        self.version += 1

    # ------------------------------------------------------------------
    # 查詢
    def occupied(self) -> dict:
        return {a["node"]: a["id"] for a in self.agvs.values()}

    def slot_status(self) -> dict:
        slots = [n for n, v in self.nodes.items() if v["type"] == "slot"]
        res = {}
        for s in slots:
            items = [c["id"] for c in self.cargo.values() if c["at"] == s]
            res[s] = {"full": bool(items), "cargo": items[0] if items else None}
        return res

    def dock_queue(self) -> list:
        dock = self.cfg["dock"]["node"]
        return [{"id": c["id"], "weight": c["weight"]} for c in self.cargo.values() if c["at"] == dock]

    def battery_low(self, agv) -> bool:
        return agv["battery"] < self.cfg["rules"]["battery_low_threshold"]

    def agv_status(self, agv_id) -> dict:
        a = self.agvs[agv_id]
        s = {k: a[k] for k in ("id", "node", "battery", "holding", "state", "lastCmdId", "result", "error",
                               "capability")}
        s["batteryLow"] = self.battery_low(a)
        s["ts"] = time.strftime("%Y-%m-%dT%H:%M:%S")
        return s

    def snapshot(self) -> dict:
        with self.lock:
            return {
                "version": self.version,
                "agvs": copy.deepcopy(self.agvs),
                "cargo": copy.deepcopy(self.cargo),
                "blocked": sorted(self.blocked),
                "slots": self.slot_status(),
                "dock": self.dock_queue(),
            }

    # ------------------------------------------------------------------
    # 場域事件（Demo 用）
    def set_blocked(self, node: str, blocked: bool):
        with self.lock:
            if node not in self.nodes:
                raise WorldError(f"unknown node {node}")
            (self.blocked.add if blocked else self.blocked.discard)(node)
            self._touch()

    # ------------------------------------------------------------------
    # 場景設定（由 MVC「套用場景」呼叫）
    def load_scenario(self, sc: dict):
        """sc = {"agvs": {id: {"node", "battery"}}, "cargo": [{"id","weight","at"}], "blocked": [...]}
        先完整檢查，全部合法才套用；不合法丟 WorldError。"""
        with self.lock:
            agvs = sc.get("agvs", {})
            blocked = set(sc.get("blocked", []))
            cargo = sc.get("cargo")
            for n in blocked:
                if n not in self.nodes:
                    raise WorldError(f"unknown node {n}")
            used = {}
            for aid, v in agvs.items():
                if aid not in self.agvs:
                    raise WorldError(f"unknown agv {aid}")
                node = v.get("node", self.agvs[aid]["node"])
                if node not in self.nodes:
                    raise WorldError(f"unknown node {node}")
                if node in blocked:
                    raise WorldError(f"{aid} cannot start on blocked node {node}")
                if node in used:
                    raise WorldError(f"{aid} and {used[node]} on the same node {node}")
                used[node] = aid
                b = int(v.get("battery", self.agvs[aid]["battery"]))
                if not 0 <= b <= 100:
                    raise WorldError(f"battery of {aid} must be 0-100")
            if cargo is not None:
                slot_used = {}
                for c in cargo:
                    at = c.get("at")
                    if at not in self.nodes or self.nodes[at]["type"] not in ("dock", "slot"):
                        raise WorldError(f"cargo {c.get('id')} must be at dock or slot (got {at})")
                    if c.get("weight") not in ("light", "heavy"):
                        raise WorldError(f"cargo {c.get('id')} weight must be light/heavy")
                    if self.nodes[at]["type"] == "slot":
                        if at in slot_used:
                            raise WorldError(f"slot {at} has both {slot_used[at]} and {c['id']}")
                        slot_used[at] = c["id"]
            # ---- 全部合法，套用 ----
            for aid, v in agvs.items():
                a = self.agvs[aid]
                a.update({"node": v.get("node", a["node"]), "battery": int(v.get("battery", a["battery"])),
                          "holding": None, "state": "idle", "result": "scenario", "error": None})
            if cargo is not None:
                self.cargo = {c["id"]: {"id": c["id"], "weight": c["weight"], "at": c["at"], "heldBy": None}
                              for c in cargo}
            else:
                for c in self.cargo.values():
                    if c["heldBy"]:
                        c.update({"heldBy": None, "at": self.agvs[c["heldBy"]]["node"]})
            self.blocked = blocked
            self._touch()

    def set_battery(self, agv_id: str, battery: int):
        with self.lock:
            self.agvs[agv_id]["battery"] = max(0, min(100, battery))
            self._touch()

    # ------------------------------------------------------------------
    # AGV 指令執行（物理層檢查）
    def execute(self, agv_id: str, cmd: dict) -> dict:
        """cmd = {"cmdId": "...", "action": "move|pick|drop|charge", ...}"""
        with self.lock:
            if agv_id not in self.agvs:
                raise WorldError(f"unknown agv {agv_id}")
            a = self.agvs[agv_id]
            action = cmd.get("action")
            try:
                if action == "move":
                    self._move(a, cmd["to"])
                elif action == "pick":
                    self._pick(a, cmd["cargo"])
                elif action == "drop":
                    self._drop(a, cmd["cargo"])
                elif action == "charge":
                    self._charge(a)
                else:
                    raise WorldError(f"unknown action {action}")
                a["result"], a["error"] = "ok", None
            except (WorldError, KeyError) as e:
                a["result"], a["error"] = "error", str(e)
            a["lastCmdId"] = cmd.get("cmdId")
            a["state"] = "idle"
            self._touch()
            return self.agv_status(agv_id)

    def _move(self, a, to):
        rules = self.cfg["rules"]
        if to not in self.nodes:
            raise WorldError(f"unknown node {to}")
        if to not in self.adj[a["node"]]:
            raise WorldError(f"{a['node']} -> {to} not connected")
        if to in self.blocked:
            raise WorldError(f"node {to} is blocked")
        occ = self.occupied()
        if to in occ:
            raise WorldError(f"collision: node {to} occupied by {occ[to]}")
        cost = rules["move_cost_loaded"] if a["holding"] else rules["move_cost_empty"]
        if a["battery"] < cost:
            raise WorldError("battery empty")
        a["node"] = to
        a["battery"] -= cost
        if a["holding"]:
            self.cargo[a["holding"]]["at"] = None

    def _pick(self, a, cargo_id):
        c = self.cargo.get(cargo_id)
        if c is None:
            raise WorldError(f"unknown cargo {cargo_id}")
        if a["holding"]:
            raise WorldError(f"already holding {a['holding']}")
        if c["at"] != a["node"]:
            raise WorldError(f"{cargo_id} not at {a['node']}")
        if c["weight"] == "heavy" and a["capability"] != "heavy":
            raise WorldError(f"overweight: {a['id']} cannot carry heavy {cargo_id}")
        if self.battery_low(a):
            raise WorldError("battery low: cannot pick")
        a["holding"] = cargo_id
        c["at"], c["heldBy"] = None, a["id"]

    def _drop(self, a, cargo_id):
        if a["holding"] != cargo_id:
            raise WorldError(f"not holding {cargo_id}")
        node = a["node"]
        if self.nodes[node]["type"] != "slot":
            raise WorldError(f"{node} is not a storage slot")
        if self.slot_status()[node]["full"]:
            raise WorldError(f"slot {node} already full")
        a["holding"] = None
        self.cargo[cargo_id].update({"at": node, "heldBy": None})

    def _charge(self, a):
        if self.nodes[a["node"]]["type"] != "charger":
            raise WorldError(f"{a['node']} is not a charger")
        a["battery"] = 100
