"""
goal_translator.py - 自然語言 → PDDL Goal（LLM+P 的 Task Modeling 部分）

流程：
  1. 用 l2p 的 ProblemBuilder.formalize_component(GoalState) 呼叫 LLM，
     LLM 只輸出 <goal>{"conditions": [...]} </goal>，不碰 domain 也不碰 init。
  2. 白名單檢核：謂詞名稱、參數數量、參數型別、物件是否存在。
  3. 檢核失敗 → 把錯誤訊息回饋給 LLM 重試（最多 max_attempts 次）。
LLM 使用 OpenAI 相容 API（Ollama / LM Studio / OpenAI 皆可，於 config.json 設定）。
"""
import json
import re
import tempfile
import time
import urllib.request
from pathlib import Path

from l2p.llm.openai import OPENAI
from l2p.problem_builder import ProblemBuilder
from l2p.utils.pddl_types import GoalState

# 允許出現在 goal 的謂詞與參數型別（白名單）
GOAL_PREDICATES = {
    "stored":     ["cargo", "node"],
    "cargo-at":   ["cargo", "node"],
    "at":         ["agv", "node"],
    "hand-empty": ["agv"],
    "battery-ok": ["agv"],
}

PROMPT_TEMPLATE = """You translate a warehouse operator's instruction into a PDDL GOAL for a classical planner.
The domain and initial state are fixed and handled elsewhere. You ONLY write goal conditions.

## Allowed goal predicates (use nothing else)
- (stored ?c - cargo ?n - node)      : cargo ?c is placed in storage slot ?n
- (cargo-at ?c - cargo ?n - node)    : cargo ?c lies on node ?n (use for "bring/move cargo to a non-slot node")
- (at ?r - agv ?n - node)            : AGV ?r ends at node ?n
- (hand-empty ?r - agv)              : AGV ?r carries nothing
- (battery-ok ?r - agv)              : AGV ?r is charged

## Objects that exist right now (use ONLY these exact lowercase names)
<<OBJECTS>>

## Current situation (for reference)
<<FACTS>>

## Rules
1. Output each condition as a PDDL atom string, e.g. "(stored box1 s3)". Lowercase only.
2. Storage slots are the nodes whose type is slot. "放到/存到/入庫" means (stored ...).
3. Never invent objects. If the instruction refers to an unknown object or is not a warehouse task,
   return an empty "conditions" list and explain in "desc" starting with "REJECT:".
4. Do not add conditions the user did not ask for.
5. Do not think out loud. Answer immediately.

## Output format (exactly one block, JSON inside the tag)
<goal>
{"conditions": ["(stored box1 s3)", "(at heavy01 c)"], "desc": "short English summary"}
</goal>

## Examples
Instruction: 把 box2 放到 s4
<goal>
{"conditions": ["(stored box2 s4)"], "desc": "store box2 in slot s4"}
</goal>
Instruction: heavy01 去充電，然後停在充電站
<goal>
{"conditions": ["(battery-ok heavy01)", "(at heavy01 c)"], "desc": "heavy01 charged and parked at charger"}
</goal>
Instruction: 幫我泡咖啡
<goal>
{"conditions": [], "desc": "REJECT: not a warehouse task"}
</goal>

## Instruction
{description}

/no_think
"""

ATOM_RE = re.compile(r"^\(\s*([a-z][a-z0-9_-]*)((?:\s+[a-z0-9_-]+)*)\s*\)$")


class LLMUnavailable(Exception):
    pass


class _OllamaLLM(OPENAI):
    """l2p OPENAI 包裝：
    1. 關閉 Qwen3 等模型的思考模式（大幅縮短回應時間）
    2. 取代 l2p 內建「失敗後等 60 秒重試」的連線方法
    3. 移除回覆中殘留的 <think>...</think> 區塊
    """
    _no_think_supported = True

    def connect_openai(self, client, model, messages, **kwargs):
        if _OllamaLLM._no_think_supported:
            try:
                return client.chat.completions.create(
                    model=model, messages=messages,
                    reasoning_effort="none",              # OpenAI 相容參數（Ollama 新版支援）
                    extra_body={"think": False},          # Ollama 參數
                    **kwargs)
            except Exception as e:                        # 舊版 Ollama 不認得 → 改用一般呼叫
                print(f"[goal] no-think params rejected ({e}); falling back")
                _OllamaLLM._no_think_supported = False
        return client.chat.completions.create(model=model, messages=messages, **kwargs)

    def query(self, prompt: str, *args, **kwargs) -> str:
        out = super().query(prompt, *args, **kwargs) or ""
        return re.sub(r"<think>.*?</think>", "", out, flags=re.S).strip()


class GoalTranslator:
    def __init__(self, llm_cfg: dict):
        self.cfg = llm_cfg
        self._llm = None

    # ------------------------------------------------------------------
    def _yaml_config(self) -> str:
        """產生 l2p 需要的模型設定 YAML（純 ASCII，避免 Windows cp950 問題）。"""
        c = self.cfg
        y = (
            "ollama:\n"
            f"  base_url: {c['base_url']}\n"
            f"  \"{c['model']}\":\n"
            f"    model_alias: \"{c['model']}\"\n"
            f"    model_context_length: {c['context_length']}\n"
            "    model_params:\n"
            f"      max_tokens: {c['max_tokens']}\n"
            f"      temperature: {c['temperature']}\n"
        )
        p = Path(tempfile.gettempdir()) / "l2p_ollama_models.yaml"
        p.write_text(y, encoding="ascii")
        return str(p)

    def llm_reachable(self, timeout=2.0) -> tuple[bool, str]:
        url = self.cfg["base_url"].rstrip("/") + "/models"
        try:
            req = urllib.request.Request(url, headers={"Authorization": f"Bearer {self.cfg['api_key']}"})
            with urllib.request.urlopen(req, timeout=timeout) as r:
                data = json.loads(r.read().decode("utf-8"))
            ids = [m.get("id") for m in data.get("data", [])]
            if self.cfg["model"] not in ids:
                return False, f"model '{self.cfg['model']}' not found (available: {ids})"
            return True, "ok"
        except Exception as e:
            return False, f"cannot reach {url}: {e}"

    def _get_llm(self):
        if self._llm is None:
            self._llm = _OllamaLLM(model=self.cfg["model"], config_path=self._yaml_config(),
                                   provider="ollama", api_key=self.cfg["api_key"],
                                   base_url=self.cfg["base_url"])
        return self._llm

    # ------------------------------------------------------------------
    @staticmethod
    def validate(conditions: list, objects: dict) -> list[str]:
        """白名單檢核，回傳錯誤訊息清單（空清單 = 通過）。"""
        errors = []
        typed = {name: t for t, names in objects.items() if t in ("agv", "node", "cargo") for name in names}
        for cond in conditions:
            if not isinstance(cond, str):
                errors.append(f"condition must be a string atom, got {cond!r}")
                continue
            m = ATOM_RE.match(cond.strip().lower())
            if not m:
                errors.append(f"malformed atom {cond!r}")
                continue
            pred, args = m.group(1), m.group(2).split()
            if pred not in GOAL_PREDICATES:
                errors.append(f"predicate '{pred}' is not allowed in goals")
                continue
            sig = GOAL_PREDICATES[pred]
            if len(args) != len(sig):
                errors.append(f"'{pred}' expects {len(sig)} args, got {len(args)} in {cond}")
                continue
            for a, t in zip(args, sig):
                if a not in typed:
                    errors.append(f"unknown object '{a}' in {cond}")
                elif typed[a] != t:
                    errors.append(f"'{a}' is a {typed[a]}, expected {t} in {cond}")
            if pred == "stored" and len(args) == 2 and args[1] in typed and args[1] not in objects.get("slot", []):
                if objects.get("slot"):
                    errors.append(f"'{args[1]}' is not a storage slot in {cond}")
        return errors

    def translate(self, instruction: str, objects: dict, facts: list[str] | None = None) -> dict:
        """
        objects: {"agv": [...], "node": [...], "cargo": [...], "slot": [...](optional subset of node)}
        回傳 {ok, goal_pddl, conditions, desc, attempts, errors, raw, llm_ms}
        """
        ok, msg = self.llm_reachable()
        if not ok:
            raise LLMUnavailable(msg)

        obj_txt = "\n".join(f"- {t}: {', '.join(v)}" for t, v in objects.items() if v)
        fact_txt = "\n".join(f"- {f}" for f in (facts or [])) or "- (not provided)"
        template = PROMPT_TEMPLATE.replace("<<OBJECTS>>", obj_txt).replace("<<FACTS>>", fact_txt)
        typed_objects = {k: v for k, v in objects.items() if k in ("agv", "node", "cargo")}
        typed_objects_slot = dict(typed_objects, slot=objects.get("slot", []))

        builder = ProblemBuilder(name="nl-goal", domain_name="warehouse")
        llm = self._get_llm()
        history, desc_in = [], instruction
        t0 = time.time()
        for attempt in range(1, self.cfg.get("max_attempts", 3) + 1):
            try:
                results, raw = builder.formalize_component(
                    model=llm, component_class=GoalState, prompt_template=template,
                    description=desc_in, max_retries=1)
            except Exception as e:  # l2p 解析失敗（沒有 <goal> 或 JSON 壞掉）
                history.append({"attempt": attempt, "errors": [f"format error: {e}"], "raw": None})
                desc_in = instruction + "\n(Previous answer was not valid. Output exactly one <goal> JSON block.)"
                continue

            goal = results[GoalState][0]
            conds = [c.strip().lower() for c in goal.conditions if isinstance(c, str)]
            gdesc = goal.desc or ""
            if not conds:
                return {"ok": False, "rejected": True, "goal_pddl": None, "conditions": [],
                        "desc": gdesc or "REJECT: empty goal", "attempts": attempt,
                        "history": history + [{"attempt": attempt, "errors": [], "raw": raw}],
                        "llm_ms": int((time.time() - t0) * 1000)}
            errs = self.validate(conds, typed_objects_slot)
            history.append({"attempt": attempt, "errors": errs, "raw": raw})
            if not errs:
                goal_pddl = "(and " + " ".join(conds) + ")" if len(conds) > 1 else conds[0]
                return {"ok": True, "rejected": False, "goal_pddl": goal_pddl, "conditions": conds,
                        "desc": gdesc, "attempts": attempt, "history": history,
                        "llm_ms": int((time.time() - t0) * 1000)}
            desc_in = (instruction + "\n\nYour previous goal was invalid:\n- " + "\n- ".join(errs)
                       + "\nFix it using only the allowed predicates and existing objects.")

        return {"ok": False, "rejected": False, "goal_pddl": None, "conditions": [],
                "desc": "LLM failed to produce a valid goal", "attempts": len(history),
                "history": history, "llm_ms": int((time.time() - t0) * 1000)}
