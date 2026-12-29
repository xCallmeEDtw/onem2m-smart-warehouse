"""
run_devices.py - 虛擬倉儲設備（oneM2M Field Domain AEs）

啟動流程：
  1. 開啟通知接收伺服器（FastAPI, 預設 port 9000）
  2. 在 MN-CSE 建立 ACP、拓撲容器與語意描述
  3. 註冊設備 AE：AGV x2、攝影機、進貨區，並建立各自的 cnt / smd / sub
  4. 建立 grp_all_status 群組（orchestrator 可用 /fopt/la 一次取得全場狀態）
  5. 持續運作：
       - AGV：收到 cnt_command 通知 → 在 World 中執行 → 寫回 cnt_status
       - 攝影機 / 進貨區：狀態有變就發布新的 <cin>

用法（在 python 資料夾、已啟用 venv）：
    python devices\\run_devices.py
測試用網址：
    http://127.0.0.1:9000/world              目前世界狀態
    http://127.0.0.1:9000/docs               API 說明頁（可直接點按測試）
    POST /admin/block?node=a3  /admin/unblock?node=a3  /admin/reset
"""
import argparse
import json
import os
import queue
import socket
import sys
import threading
import time
from collections import deque
from pathlib import Path

import uvicorn
from fastapi import FastAPI, HTTPException, Request, Response

sys.path.insert(0, str(Path(__file__).parent))
from onem2m import Client, OneM2MError                     # noqa: E402
from semantics import agv_turtle, camera_turtle, dock_turtle, topology_turtle  # noqa: E402
from world import World, WorldError                          # noqa: E402

ROOT = Path(__file__).resolve().parent.parent
CFG = json.loads((ROOT / "warehouse_config.json").read_text(encoding="utf-8"))
OM = CFG["onem2m"]
ADMIN = OM["admin"]
SRV = CFG["device_server"]
NOTIFY_BASE = f"http://{SRV['host']}:{SRV['port']}/notify"

cse = Client(OM["mn_url"], OM["mn_cse_name"], OM["rvi"])
world = World(CFG)
agv_by_ae = {a["ae"]: a for a in CFG["agvs"]}
cmd_queues: dict[str, queue.Queue] = {a["id"]: queue.Queue() for a in CFG["agvs"]}
acpi: list[str] = []            # 由 setup 填入 acp_warehouse 的 ri
SIM_LOG: deque = deque(maxlen=200)   # 給模擬器視窗顯示的指令紀錄


def log(*a):
    print(time.strftime("[%H:%M:%S]"), *a, flush=True)


def sim_log(who: str, msg: str):
    SIM_LOG.append((time.strftime("%H:%M:%S"), who, msg))


# ======================================================================
# 1. 通知接收伺服器
# ======================================================================
app = FastAPI(title="Warehouse virtual devices")


def _ok() -> Response:
    return Response(status_code=200, headers={"X-M2M-RSC": "2000"})


@app.post("/notify/{ae}")
async def notify(ae: str, request: Request):
    body = await request.json()
    sgn = body.get("m2m:sgn", {})
    if sgn.get("vrq"):                       # subscription verification request
        log(f"verify subscription -> {ae}")
        return _ok()
    if sgn.get("sud"):                       # subscription deleted
        return _ok()
    rep = sgn.get("nev", {}).get("rep", {})
    cin = rep.get("m2m:cin")
    if cin and ae in agv_by_ae:
        try:
            cmd = json.loads(cin["con"]) if isinstance(cin["con"], str) else cin["con"]
        except ValueError:
            log(f"{ae}: bad command payload {cin['con']!r}")
            return _ok()
        cmd_queues[agv_by_ae[ae]["id"]].put(cmd)
    return _ok()


@app.get("/world")
def get_world():
    return world.snapshot()


@app.post("/admin/block")
def block(node: str):
    try:
        world.set_blocked(node, True)
        sim_log("camera", f"obstacle set @ {node}")
    except WorldError as e:
        raise HTTPException(400, str(e))
    log(f"!! obstacle placed at {node}")
    return {"blocked": sorted(world.blocked)}


@app.post("/admin/unblock")
def unblock(node: str):
    try:
        world.set_blocked(node, False)
    except WorldError as e:
        raise HTTPException(400, str(e))
    log(f"obstacle removed at {node}")
    return {"blocked": sorted(world.blocked)}


@app.post("/admin/reset")
def reset():
    clear_queues()
    world.reset()
    for a in CFG["agvs"]:
        publish_agv_status(a)
    log("world reset")
    sim_log("system", "reset to default scenario")
    return world.snapshot()


@app.post("/admin/scenario")
async def scenario(request: Request):
    body = await request.json()
    try:
        clear_queues()
        world.load_scenario(body)
    except WorldError as e:
        raise HTTPException(400, str(e))
    for a in CFG["agvs"]:
        publish_agv_status(a)
    log("scenario applied")
    sim_log("system", "scenario applied from MVC")
    return world.snapshot()


def clear_queues():
    for q in cmd_queues.values():
        while not q.empty():
            try:
                q.get_nowait()
            except queue.Empty:
                break


def submit_local(agv_id: str, cmd: dict):
    """模擬器視窗內的手動操作：與 oneM2M 指令走同一個執行佇列"""
    cmd.setdefault("cmdId", f"local-{int(time.time() * 1000) % 1000000}")
    cmd_queues[agv_id].put(cmd)


def local_reset():
    reset()


def local_battery(agv_id: str, delta: int):
    world.set_battery(agv_id, world.agvs[agv_id]["battery"] + delta)
    for a in CFG["agvs"]:
        if a["id"] == agv_id:
            publish_agv_status(a)
    sim_log(agv_id, f"battery {delta:+d}")


def start_server():
    cfg = uvicorn.Config(app, host=SRV["host"], port=SRV["port"], log_level="warning")
    threading.Thread(target=uvicorn.Server(cfg).run, daemon=True).start()
    for _ in range(50):                      # 等 port 開好，訂閱驗證才收得到
        with socket.socket() as s:
            if s.connect_ex((SRV["host"], SRV["port"])) == 0:
                return
        time.sleep(0.1)
    raise RuntimeError("notification server failed to start")


# ======================================================================
# 2~4. 在 MN-CSE 建立資源樹
# ======================================================================
def remove_if_exists(path: str):
    try:
        cse.delete(path, ADMIN)
        log(f"removed old {path}")
    except OneM2MError as e:
        if e.status != 404:
            raise


def setup_resources():
    names = ["acp_warehouse", "cnt_warehouse_topology", "grp_all_status",
             *[a["ae"] for a in CFG["agvs"]], CFG["camera"]["ae"], CFG["dock"]["ae"]]
    for rn in names:                         # 重新啟動時先清掉上次的資源
        remove_if_exists(rn)

    # ACP（第一版：允許所有 originator，之後再細分 acp_orchestrator / acp_field_device）
    acp = cse.create_acp("", "acp_warehouse", ["all"], ADMIN, ADMIN)
    acpi.append(acp["ri"])
    log("ACP   acp_warehouse")

    # 倉儲拓撲
    cse.create_cnt("", "cnt_warehouse_topology", ADMIN, mni=5, lbl=["type:topology"], acpi=acpi)
    try_smd("cnt_warehouse_topology", "smd_topology", topology_turtle(CFG), ADMIN)
    cse.create_cin("cnt_warehouse_topology",
                   {"nodes": CFG["nodes"], "edges": CFG["edges"]}, ADMIN)
    log("CNT   cnt_warehouse_topology (+smd_topology)")

    status_ris = []

    # AGV
    for a in CFG["agvs"]:
        org = a["originator"]
        cse.create_ae(a["ae"], "Nwarehouse.agv", [f"{NOTIFY_BASE}/{a['ae']}"],
                      ["role:agv", f"cap:{a['capability']}", f"agv:{a['id']}"], org, acpi=acpi)
        try_smd(a["ae"], f"smd_agv_{a['id']}", agv_turtle(a, OM["mn_cse_id"], OM["mn_cse_name"]), org)
        st = cse.create_cnt(a["ae"], "cnt_status", org, mni=50, lbl=["type:status"], acpi=acpi)
        cse.create_cnt(a["ae"], "cnt_command", org, mni=20, lbl=["type:command"], acpi=acpi)
        cse.create_sub(f"{a['ae']}/cnt_command", "sub_cmd_exec", [f"{NOTIFY_BASE}/{a['ae']}"], org, acpi=acpi)
        status_ris.append(st["ri"])
        log(f"AE    {a['ae']}  (cnt_status, cnt_command, sub_cmd_exec)")

    # 攝影機
    cam = CFG["camera"]
    cse.create_ae(cam["ae"], "Nwarehouse.camera", [f"{NOTIFY_BASE}/{cam['ae']}"],
                  ["role:camera", f"zone:{cam['zone']}"], cam["originator"], acpi=acpi)
    try_smd(cam["ae"], f"smd_cam_zone{cam['zone']}", camera_turtle(CFG), cam["originator"])
    s1 = cse.create_cnt(cam["ae"], "cnt_shelf_status", cam["originator"], mni=20, lbl=["type:status"], acpi=acpi)
    s2 = cse.create_cnt(cam["ae"], "cnt_aisle_status", cam["originator"], mni=20, lbl=["type:status"], acpi=acpi)
    status_ris += [s1["ri"], s2["ri"]]
    log(f"AE    {cam['ae']}  (cnt_shelf_status, cnt_aisle_status)")

    # 進貨區
    dock = CFG["dock"]
    cse.create_ae(dock["ae"], "Nwarehouse.dock", [f"{NOTIFY_BASE}/{dock['ae']}"],
                  ["role:dock"], dock["originator"], acpi=acpi)
    try_smd(dock["ae"], "smd_cargo_dock", dock_turtle(CFG), dock["originator"])
    q = cse.create_cnt(dock["ae"], "cnt_cargo_queue", dock["originator"], mni=20, lbl=["type:status"], acpi=acpi)
    status_ris.append(q["ri"])
    log(f"AE    {dock['ae']}  (cnt_cargo_queue)")

    # 全場狀態群組
    try:
        cse.create_grp("", "grp_all_status", status_ris, ADMIN, mt=3, acpi=acpi)
        log(f"GRP   grp_all_status ({len(status_ris)} members)")
    except OneM2MError as e:
        log(f"WARN  grp_all_status not created: {e}")


def try_smd(parent, rn, turtle, origin):
    """建立 <smd>；若 CSE 不接受，退回 proposal 備案：存到 lbl=type:smd 的 <cnt>。"""
    try:
        cse.create_smd(parent, rn, turtle, origin, acpi=acpi)
    except OneM2MError as e:
        log(f"WARN  <smd> {parent}/{rn} rejected ({e.rsc}), fallback to <cnt lbl=type:smd>")
        cse.create_cnt(parent, rn, origin, mni=1, lbl=["type:smd"], acpi=acpi)
        cse.create_cin(f"{parent}/{rn}", {"format": "text/turtle", "rdf": turtle}, origin)


# ======================================================================
# 5. 執行期：AGV 指令處理 + 狀態發布
# ======================================================================
def publish_agv_status(a: dict):
    try:
        cse.create_cin(f"{a['ae']}/cnt_status", world.agv_status(a["id"]), a["originator"])
    except OneM2MError as e:
        log(f"ERR   publish {a['ae']} status: {e}")


def agv_worker(a: dict):
    q = cmd_queues[a["id"]]
    delay = CFG["rules"]["step_delay_sec"]
    while True:
        cmd = q.get()
        log(f"{a['id']:>8} <- {cmd}")
        target = cmd.get("to") or cmd.get("cargo") or ""
        sim_log(a["id"], f"<- {cmd.get('action')} {target}")
        with world.lock:
            world.agvs[a["id"]]["state"] = "busy"
        time.sleep(delay)                    # 模擬實際移動 / 動作時間
        st = world.execute(a["id"], cmd)
        flag = "OK " if st["result"] == "ok" else "ERR"
        log(f"{a['id']:>8} {flag} node={st['node']} batt={st['battery']} hold={st['holding']}"
            + (f"  ({st['error']})" if st["error"] else ""))
        sim_log(a["id"], f"{flag.strip()} {st['node']}" + (f" ERR {st['error']}" if st["error"] else ""))
        publish_agv_status(a)


def environment_publisher():
    """攝影機與進貨區：世界狀態有變就發布新的 <cin>。"""
    cam, dock = CFG["camera"], CFG["dock"]
    last = -1
    while True:
        snap = world.snapshot()
        if snap["version"] != last:
            last = snap["version"]
            try:
                cse.create_cin(f"{cam['ae']}/cnt_shelf_status",
                               {"zone": cam["zone"], "slots": snap["slots"],
                                "ts": time.strftime("%Y-%m-%dT%H:%M:%S")}, cam["originator"])
                occ = {v["node"]: k for k, v in snap["agvs"].items()}
                cse.create_cin(f"{cam['ae']}/cnt_aisle_status",
                               {"zone": cam["zone"], "blocked": snap["blocked"], "occupied": occ,
                                "ts": time.strftime("%Y-%m-%dT%H:%M:%S")}, cam["originator"])
                cse.create_cin(f"{dock['ae']}/cnt_cargo_queue",
                               {"node": dock["node"], "queue": snap["dock"],
                                "ts": time.strftime("%Y-%m-%dT%H:%M:%S")}, dock["originator"])
            except OneM2MError as e:
                log(f"ERR   environment publish: {e}")
        time.sleep(0.5)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--headless", action="store_true", help="不開模擬器視窗")
    args = ap.parse_args()

    log(f"notification server  http://{SRV['host']}:{SRV['port']}  (docs: /docs)")
    start_server()
    log(f"setting up resources on MN-CSE  {OM['mn_url']}/{OM['mn_cse_name']}")
    try:
        setup_resources()
    except OneM2MError as e:
        log(f"FATAL {e}")
        sys.exit(1)
    except Exception as e:  # requests ConnectionError etc.
        log(f"FATAL cannot reach MN-CSE: {e}")
        sys.exit(1)
    for a in CFG["agvs"]:
        publish_agv_status(a)
        threading.Thread(target=agv_worker, args=(a,), daemon=True).start()
    threading.Thread(target=environment_publisher, daemon=True).start()
    sim_log("system", "devices registered on MN-CSE")
    log("devices running. Ctrl+C (or close the simulator window) to stop.")

    if args.headless:
        try:
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            pass
    else:
        from simulator import Simulator        # pygame 視窗必須在主執行緒
        Simulator(world, CFG, SIM_LOG, submit=submit_local, reset=local_reset, battery=local_battery).run()
    log("bye")
    os._exit(0)


if __name__ == "__main__":
    main()
