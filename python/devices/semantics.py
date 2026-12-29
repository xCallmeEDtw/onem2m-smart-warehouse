"""
semantics.py - 產生各設備 <semanticDescriptor> 的 RDF/Turtle 內容

以 oneM2M TS-0012 Base Ontology 的 Device / Operation 為骨架，
並在自訂命名空間 wh: 擴充 proposal 中提出的四個屬性：
  wh:hasPrecondition / wh:hasEffect / wh:mapsToContainer / wh:commandPayload
讓 orchestrator 能「確定性地」從 <smd> 合成 PDDL domain，而不是交給 LLM 生成。
"""

PREFIXES = """@prefix m2m: <https://git.onem2m.org/MAS/BaseOntology/raw/master/base_ontology.owl#> .
@prefix wh:  <http://p76154024.example.org/warehouse#> .
@prefix xsd: <http://www.w3.org/2001/XMLSchema#> .
"""

# PDDL 動作模板：與 planner/pddl/domain.pddl 保持一致
AGV_ACTIONS = {
    "move": {
        "params": "?r - agv ?from - node ?to - node",
        "pre": "(and (at ?r ?from) (connected ?from ?to) (free ?to) (battery-ok ?r))",
        "eff": "(and (at ?r ?to) (not (at ?r ?from)) (free ?from) (not (free ?to)))",
        "payload": '{"action":"move","to":"?to"}',
    },
    "move-low": {
        "params": "?r - agv ?from - node ?to - node",
        "pre": "(and (at ?r ?from) (connected ?from ?to) (free ?to) (battery-low ?r))",
        "eff": "(and (at ?r ?to) (not (at ?r ?from)) (free ?from) (not (free ?to)))",
        "payload": '{"action":"move","to":"?to"}',
    },
    "charge": {
        "params": "?r - agv ?n - node",
        "pre": "(and (at ?r ?n) (charger ?n) (battery-low ?r))",
        "eff": "(and (battery-ok ?r) (not (battery-low ?r)))",
        "payload": '{"action":"charge"}',
    },
    "pick": {
        "params": "?r - agv ?c - cargo ?n - node",
        "pre": "(and (at ?r ?n) (is-dock ?n) (cargo-at ?c ?n) (hand-empty ?r) (can-carry ?r ?c) (battery-ok ?r))",
        "eff": "(and (holding ?r ?c) (not (cargo-at ?c ?n)) (not (hand-empty ?r)))",
        "payload": '{"action":"pick","cargo":"?c"}',
    },
    "pick-from-slot": {
        "params": "?r - agv ?c - cargo ?n - node",
        "pre": "(and (at ?r ?n) (is-slot ?n) (cargo-at ?c ?n) (hand-empty ?r) (can-carry ?r ?c) (battery-ok ?r))",
        "eff": "(and (holding ?r ?c) (not (cargo-at ?c ?n)) (not (hand-empty ?r)) (slot-empty ?n) (not (stored ?c ?n)))",
        "payload": '{"action":"pick","cargo":"?c"}',
    },
    "drop": {
        "params": "?r - agv ?c - cargo ?n - node",
        "pre": "(and (at ?r ?n) (holding ?r ?c) (is-slot ?n) (slot-empty ?n))",
        "eff": "(and (cargo-at ?c ?n) (stored ?c ?n) (hand-empty ?r) (not (holding ?r ?c)) (not (slot-empty ?n)))",
        "payload": '{"action":"drop","cargo":"?c"}',
    },
}


def _lit(s: str) -> str:
    """Turtle string literal (escape backslash and quotes)."""
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


def agv_turtle(agv: dict, mn_cse_id: str, mn_cse_name: str) -> str:
    d = f"wh:{agv['id']}"
    cmd_path = f"{mn_cse_id}/{mn_cse_name}/{agv['ae']}/cnt_command"
    status_path = f"{mn_cse_id}/{mn_cse_name}/{agv['ae']}/cnt_status"
    can_carry = ["light", "heavy"] if agv["capability"] == "heavy" else ["light"]
    lines = [PREFIXES,
             f"{d} a m2m:Device , wh:AGV ;",
             f"    wh:deviceId {_lit(agv['id'])} ;",
             f"    wh:capability {_lit(agv['capability'])} ;",
             "    wh:canCarryWeight " + " , ".join(_lit(w) for w in can_carry) + " ;",
             f"    wh:statusContainer {_lit(status_path)} ;",
             "    m2m:hasOperation " + " , ".join(f"wh:{agv['id']}_op_{n.replace('-', '_')}" for n in AGV_ACTIONS) + " ."]
    for name, a in AGV_ACTIONS.items():
        op = f"wh:{agv['id']}_op_{name.replace('-', '_')}"
        lines += [
            f"{op} a m2m:Operation ;",
            f"    wh:pddlAction {_lit(name)} ;",
            f"    wh:pddlParameters {_lit(a['params'])} ;",
            f"    wh:hasPrecondition {_lit(a['pre'])} ;",
            f"    wh:hasEffect {_lit(a['eff'])} ;",
            f"    wh:mapsToContainer {_lit(cmd_path)} ;",
            f"    wh:commandPayload {_lit(a['payload'])} .",
        ]
    return "\n".join(lines) + "\n"


def topology_turtle(cfg: dict) -> str:
    lines = [PREFIXES, "wh:warehouse a wh:Topology ."]
    for n in cfg["nodes"]:
        lines.append(f"wh:node_{n['id']} a wh:Node ; wh:nodeId {_lit(n['id'])} ; wh:nodeType {_lit(n['type'])} ; "
                     f"wh:x {n['x']} ; wh:y {n['y']} .")
    for a, b in cfg["edges"]:
        lines.append(f"wh:node_{a} wh:connected wh:node_{b} .")
        lines.append(f"wh:node_{b} wh:connected wh:node_{a} .")
    return "\n".join(lines) + "\n"


def camera_turtle(cfg: dict) -> str:
    cam = cfg["camera"]
    watched = [n["id"] for n in cfg["nodes"] if n["type"] in ("slot", "aisle")]
    return PREFIXES + "\n".join([
        f"wh:camera_{cam['zone']} a m2m:Device , wh:Camera ;",
        f"    wh:zone {_lit(cam['zone'])} ;",
        "    wh:monitors " + " , ".join(f"wh:node_{n}" for n in watched) + " ;",
        f"    wh:shelfStatusContainer {_lit('cnt_shelf_status')} ;",
        f"    wh:aisleStatusContainer {_lit('cnt_aisle_status')} .",
    ]) + "\n"


def dock_turtle(cfg: dict) -> str:
    dock = cfg["dock"]
    return PREFIXES + "\n".join([
        "wh:cargo_dock a m2m:Device , wh:Dock ;",
        f"    wh:atNode wh:node_{dock['node']} ;",
        f"    wh:queueContainer {_lit('cnt_cargo_queue')} .",
    ] + [
        f"wh:cargo_{c['id']} a wh:Cargo ; wh:cargoId {_lit(c['id'])} ; wh:weight {_lit(c['weight'])} ."
        for c in cfg["cargo"]
    ]) + "\n"
