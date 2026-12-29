"""
onem2m.py - 極簡 oneM2M HTTP 客戶端（TS-0009 HTTP binding, JSON 序列化）

封裝 CREATE / RETRIEVE / DELETE 與常用資源類型：
  ACP(1) AE(2) CNT(3) CIN(4) GRP(9) SUB(23) SMD(24)
"""
import base64
import itertools
import json
import requests

# oneM2M resource type codes
TY_ACP, TY_AE, TY_CNT, TY_CIN, TY_GRP, TY_SUB, TY_SMD = 1, 2, 3, 4, 9, 23, 24

_rid = itertools.count(1)


class OneM2MError(Exception):
    def __init__(self, status, rsc, body):
        super().__init__(f"HTTP {status} / RSC {rsc}: {body}")
        self.status, self.rsc, self.body = status, rsc, body


class Client:
    def __init__(self, base_url: str, cse_name: str, rvi: str = "3", timeout: float = 5.0):
        self.base = base_url.rstrip("/")
        self.cse = cse_name          # e.g. "cse-mn"
        self.rvi = rvi
        self.timeout = timeout

    # ---------- low level ----------
    def _headers(self, origin: str, ty: int | None = None) -> dict:
        h = {
            "X-M2M-Origin": origin,
            "X-M2M-RI": f"req{next(_rid)}",
            "X-M2M-RVI": self.rvi,
            "Accept": "application/json",
        }
        if ty is not None:
            h["Content-Type"] = f"application/json;ty={ty}"
        return h

    def _url(self, path: str) -> str:
        # path 可為 "cse-mn/AE_x/cnt" 或 "AE_x/cnt"（自動補 CSE 名稱）
        path = path.strip("/")
        if not path.startswith(self.cse):
            path = f"{self.cse}/{path}" if path else self.cse
        return f"{self.base}/{path}"

    @staticmethod
    def _check(r: requests.Response) -> dict:
        rsc = r.headers.get("X-M2M-RSC", "")
        try:
            body = r.json() if r.content else {}
        except ValueError:
            body = {"raw": r.text}
        if r.status_code >= 300:
            raise OneM2MError(r.status_code, rsc, body)
        return body

    def create(self, parent: str, ty: int, payload: dict, origin: str) -> dict:
        r = requests.post(self._url(parent), headers=self._headers(origin, ty),
                          data=json.dumps(payload), timeout=self.timeout)
        return self._check(r)

    def retrieve(self, path: str, origin: str, params: dict | None = None) -> dict:
        r = requests.get(self._url(path), headers=self._headers(origin),
                         params=params, timeout=self.timeout)
        return self._check(r)

    def delete(self, path: str, origin: str) -> dict:
        r = requests.delete(self._url(path), headers=self._headers(origin), timeout=self.timeout)
        return self._check(r)

    def exists(self, path: str, origin: str) -> bool:
        try:
            self.retrieve(path, origin)
            return True
        except OneM2MError as e:
            if e.status == 404:
                return False
            raise

    # ---------- helpers per resource type ----------
    def create_acp(self, parent, rn, acor_all_ops, admin, origin):
        body = {"m2m:acp": {
            "rn": rn,
            "pv": {"acr": [{"acor": acor_all_ops, "acop": 63}]},
            "pvs": {"acr": [{"acor": [admin], "acop": 63}]},
        }}
        return self.create(parent, TY_ACP, body, origin)["m2m:acp"]

    def create_ae(self, rn, api, poa, lbl, origin, acpi=None):
        ae = {"rn": rn, "api": api, "rr": True, "srv": [self.rvi], "poa": poa, "lbl": lbl}
        if acpi:
            ae["acpi"] = acpi
        return self.create("", TY_AE, {"m2m:ae": ae}, origin)["m2m:ae"]

    def create_cnt(self, parent, rn, origin, mni=20, lbl=None, acpi=None):
        cnt = {"rn": rn, "mni": mni}
        if lbl:
            cnt["lbl"] = lbl
        if acpi:
            cnt["acpi"] = acpi
        return self.create(parent, TY_CNT, {"m2m:cnt": cnt}, origin)["m2m:cnt"]

    def create_cin(self, parent, content: dict, origin):
        cin = {"cnf": "application/json:0", "con": json.dumps(content, ensure_ascii=False)}
        return self.create(parent, TY_CIN, {"m2m:cin": cin}, origin)["m2m:cin"]

    def create_smd(self, parent, rn, turtle: str, origin, acpi=None):
        smd = {"rn": rn, "dcrp": 5,  # 5 = RDF/Turtle
               "dsp": base64.b64encode(turtle.encode("utf-8")).decode("ascii")}
        if acpi:
            smd["acpi"] = acpi
        return self.create(parent, TY_SMD, {"m2m:smd": smd}, origin)["m2m:smd"]

    def create_sub(self, parent, rn, nu: list, origin, net=(3,), acpi=None):
        sub = {"rn": rn, "nu": nu, "nct": 1, "enc": {"net": list(net)}}
        if acpi:
            sub["acpi"] = acpi
        return self.create(parent, TY_SUB, {"m2m:sub": sub}, origin)["m2m:sub"]

    def create_grp(self, parent, rn, mid: list, origin, mt=3, acpi=None):
        grp = {"rn": rn, "mt": mt, "mid": mid, "mnm": max(len(mid), 1) + 10}
        if acpi:
            grp["acpi"] = acpi
        return self.create(parent, TY_GRP, {"m2m:grp": grp}, origin)["m2m:grp"]

    def latest(self, cnt_path, origin):
        return self.retrieve(f"{cnt_path.strip('/')}/la", origin)["m2m:cin"]
