"""
test_plan.py - 規劃服務冒煙測試
從 warehouse_config.json 的初始狀態組出 problem，呼叫 /plan 三種情境：
  1. 正常入庫（應有解）
  2. 目標儲位已滿（應判定無解 → 攔截）
  3. 唯一走道 a3 被擋，又要去 s4（應判定無解）
用法：python planner\\test_plan.py
"""
import json
from pathlib import Path

import requests

ROOT = Path(__file__).resolve().parent.parent
cfg = json.loads((ROOT / "warehouse_config.json").read_text(encoding="utf-8"))


def build_problem(goal: str, blocked: set[str] = frozenset()) -> str:
    agvs, cargo = cfg["agvs"], cfg["cargo"]
    init = []
    for a, b in cfg["edges"]:
        init += [f"(connected {a} {b})", f"(connected {b} {a})"]
    occ = {a["start"] for a in agvs}
    for n in cfg["nodes"]:
        if n["type"] == "slot":
            init.append(f"(is-slot {n['id']})")
            if not any(c["at"] == n["id"] for c in cargo):
                init.append(f"(slot-empty {n['id']})")
        if n["type"] == "dock":
            init.append(f"(is-dock {n['id']})")
        if n["type"] == "charger":
            init.append(f"(charger {n['id']})")
        if n["id"] not in occ and n["id"] not in blocked:
            init.append(f"(free {n['id']})")
    low = cfg["rules"]["battery_low_threshold"]
    for a in agvs:
        init += [f"(at {a['id']} {a['start']})", f"(hand-empty {a['id']})",
                 f"(battery-ok {a['id']})" if a["battery"] >= low else f"(battery-low {a['id']})"]
        for c in cargo:
            if c["weight"] == "light" or a["capability"] == "heavy":
                init.append(f"(can-carry {a['id']} {c['id']})")
    slots = {n["id"] for n in cfg["nodes"] if n["type"] == "slot"}
    for c in cargo:
        init.append(f"(cargo-at {c['id']} {c['at']})")
        if c["at"] in slots:
            init.append(f"(stored {c['id']} {c['at']})")
    objs = (" ".join(a["id"] for a in agvs) + " - agv " + " ".join(n["id"] for n in cfg["nodes"]) + " - node "
            + " ".join(c["id"] for c in cargo) + " - cargo")
    return (f"(define (problem test) (:domain warehouse)\n (:objects {objs})\n"
            f" (:init {' '.join(init)})\n (:goal {goal}))")


cases = [
    ("1. box1->s3, pallet9->s4", "(and (stored box1 s3) (stored pallet9 s4))", set()),
    ("2. box1->s1 (slot full)", "(stored box1 s1)", set()),
    ("3. box1->s4, a3 blocked", "(stored box1 s4)", {"a3"}),
]
for title, goal, blocked in cases:
    r = requests.post("http://127.0.0.1:8000/plan",
                      json={"problem": build_problem(goal, blocked)}, timeout=60).json()
    print(f"\n=== {title}\n    {r['status']}  {r['timeMs']} ms  {r['length']} steps")
    for i, s in enumerate(r["steps"], 1):
        print(f"    {i:>2}. {s['action']}({', '.join(s['args'])})")
