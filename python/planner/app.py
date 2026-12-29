"""
app.py - 規劃服務（LLM+P）

    POST /goal      自然語言 → PDDL goal（l2p + LLM，白名單檢核 + 重試）
    POST /plan      PDDL problem → 計畫（Unified Planning + Fast Downward，經 l2p 的 UnifiedPlanning 後端）
    POST /validate  只解析 PDDL，不求解
    GET  /domain    取得固定的 domain.pddl
    GET  /health    服務與 LLM 狀態

用法（在 python 資料夾、已啟用 venv）：
    python planner\\app.py
API 測試頁：http://127.0.0.1:8000/docs
"""
import json
import os
import re
import sys
import tempfile
import time
from pathlib import Path

import uvicorn
from fastapi import FastAPI, HTTPException
from pydantic import BaseModel, Field

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
CFG = json.loads((HERE / "config.json").read_text(encoding="utf-8"))
DOMAIN_PATH = HERE / "pddl" / "domain.pddl"

import unified_planning.shortcuts as up_shortcuts                 # noqa: E402
from unified_planning.io import PDDLReader                         # noqa: E402
from l2p.planner_builder import UnifiedPlanning                    # noqa: E402
from goal_translator import GoalTranslator, LLMUnavailable          # noqa: E402

up_shortcuts.get_environment().credits_stream = None               # 關掉 UP 每次求解的 credits 輸出

app = FastAPI(title="Warehouse LLM+P planner service")
planner = UnifiedPlanning()
translator = GoalTranslator(CFG["llm"])

STEP_RE = re.compile(r"^\s*\(?\s*([a-z0-9_-]+)\s*\(?\s*([^)]*)\)?\s*\)?\s*$", re.I)


# ----------------------------------------------------------------------
class GoalRequest(BaseModel):
    instruction: str = Field(..., examples=["把 box1 放到 s3，pallet9 放到 s4"])
    objects: dict[str, list[str]] = Field(..., examples=[{
        "agv": ["heavy01", "light02"],
        "node": ["d", "h1", "a1", "a2", "a3", "a4", "h2", "c", "s1", "s2", "s3", "s4"],
        "cargo": ["box1", "box2", "pallet9", "crate0"],
        "slot": ["s1", "s2", "s3", "s4"]}])
    facts: list[str] | None = Field(None, examples=[["(cargo-at box1 d)", "(stored crate0 s1)"]])


class PlanRequest(BaseModel):
    problem: str
    domain: str | None = None          # 省略 = 使用內建 domain.pddl
    engine: str | None = None          # fast-downward | pyperplan
    timeout: int | None = None


class ValidateRequest(BaseModel):
    problem: str
    domain: str | None = None


# ----------------------------------------------------------------------
def _write_tmp(text: str, suffix: str) -> str:
    fd, path = tempfile.mkstemp(suffix=suffix, text=True)
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(text)
    return path


def _parse_step(s: str) -> dict:
    # UP 格式: "move(heavy01, a2, s2)"
    m = re.match(r"^\s*([a-z0-9_-]+)\s*\((.*)\)\s*$", s.strip(), re.I)
    if m:
        args = [a.strip().lower() for a in m.group(2).split(",") if a.strip()]
        return {"action": m.group(1).lower(), "args": args}
    parts = s.strip("() ").split()
    return {"action": parts[0].lower(), "args": [p.lower() for p in parts[1:]]}


def _domain_text(custom: str | None) -> str:
    return custom if custom else DOMAIN_PATH.read_text(encoding="utf-8")


# ----------------------------------------------------------------------
@app.get("/health")
def health():
    ok, msg = translator.llm_reachable()
    return {"planner": "ok", "engine": CFG["planner"]["engine"],
            "llm": {"reachable": ok, "detail": msg, "model": CFG["llm"]["model"],
                    "base_url": CFG["llm"]["base_url"]}}


@app.get("/domain")
def domain():
    return {"domain": DOMAIN_PATH.read_text(encoding="utf-8")}


@app.post("/validate")
def validate(req: ValidateRequest):
    d = _write_tmp(_domain_text(req.domain), ".pddl")
    p = _write_tmp(req.problem, ".pddl")
    try:
        prob = PDDLReader().parse_problem(d, p)
        return {"ok": True, "objects": len(list(prob.all_objects)), "goals": [str(g) for g in prob.goals]}
    except Exception as e:
        return {"ok": False, "error": str(e)}
    finally:
        for f in (d, p):
            os.remove(f)


@app.post("/plan")
def plan(req: PlanRequest):
    engine = req.engine or CFG["planner"]["engine"]
    timeout = req.timeout or CFG["planner"]["timeout_sec"]
    d = _write_tmp(_domain_text(req.domain), ".pddl")
    p = _write_tmp(req.problem, ".pddl")
    t0 = time.time()
    try:
        r = planner.run_planner(d, p, engine=engine, timeout=timeout)
    except Exception as e:
        raise HTTPException(500, f"planner crashed: {e}")
    finally:
        for f in (d, p):
            os.remove(f)
    ms = int((time.time() - t0) * 1000)
    if r.is_successful:
        steps = [_parse_step(s) for s in (r.plan or [])]
        return {"solvable": True, "status": "SOLVED", "engine": engine, "timeMs": ms,
                "length": len(steps), "steps": steps, "raw": r.plan}
    err = r.error_message or ""
    status = "UNSOLVABLE" if "UNSOLVABLE" in err.upper() else "ERROR"
    return {"solvable": False, "status": status, "engine": engine, "timeMs": ms,
            "length": 0, "steps": [], "error": err}


@app.post("/goal")
def goal(req: GoalRequest):
    try:
        return translator.translate(req.instruction, req.objects, req.facts)
    except LLMUnavailable as e:
        raise HTTPException(503, f"LLM unavailable: {e}")


if __name__ == "__main__":
    s = CFG["server"]
    print(f"planner service  http://{s['host']}:{s['port']}  (docs: /docs)")
    uvicorn.run(app, host=s["host"], port=s["port"], log_level="info")
