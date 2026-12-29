"""
test_goal.py - 測試 /goal（自然語言 -> PDDL goal）
用法：python planner\\test_goal.py
"""
import time

import requests

OBJECTS = {
    "agv": ["heavy01", "light02"],
    "node": ["d", "h1", "a1", "a2", "a3", "a4", "h2", "c", "s1", "s2", "s3", "s4"],
    "cargo": ["box1", "box2", "pallet9", "crate0"],
    "slot": ["s1", "s2", "s3", "s4"],
}
FACTS = ["(cargo-at box1 d)", "(cargo-at box2 d)", "(cargo-at pallet9 d)", "(stored crate0 s1)",
         "(at heavy01 a2)", "(at light02 h1)"]

CASES = [
    "把 box1 放到 s3",
    "box1 放 s3，重棧板 pallet9 放 s4",
    "heavy01 去充電，然後停在充電站",
    "把 box7 放到 s2",          # 不存在的貨物 -> 應拒絕
    "幫我泡一杯咖啡",            # 非倉儲任務 -> 應拒絕
]

for text in CASES:
    t = time.time()
    try:
        r = requests.post("http://127.0.0.1:8000/goal",
                          json={"instruction": text, "objects": OBJECTS, "facts": FACTS}, timeout=180)
        d = r.json()
    except Exception as e:
        print(f"\n=== {text}\n    ERROR {e}")
        continue
    sec = time.time() - t
    print(f"\n=== {text}   ({sec:.1f} s)")
    if r.status_code != 200:
        print(f"    HTTP {r.status_code}: {d}")
        continue
    print(f"    ok={d['ok']}  rejected={d.get('rejected')}  attempts={d['attempts']}")
    print(f"    goal: {d['goal_pddl']}")
    print(f"    desc: {d['desc']}")
    for h in d.get("history", []):
        if h["errors"]:
            print(f"    attempt {h['attempt']} errors: {h['errors']}")
