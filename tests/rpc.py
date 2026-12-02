r"""Run a list of bridge calls from tests\rpc_calls.json and write every reply to tests\results\rpc_out.json.

    rpc_calls.json: [{"method": "get_model_hierarchy", "params": {"max_depth": 3}}, ...]

A development aid for checking the live plugin step by step (images are saved as tests\results\rpc_<n>.jpg|png).
"""
import base64
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent
CFG = Path(os.environ.get("NAVISWORKS_MCP_CONFIG") or Path(os.environ["LOCALAPPDATA"]) / "NavisworksMcp" / "config.json")


def rpc(method, params, timeout=900):
    cfg = json.loads(CFG.read_text(encoding="utf-8-sig"))
    req = urllib.request.Request(f"http://127.0.0.1:{cfg['port']}/rpc", method="POST",
                                 data=json.dumps({"id": 1, "method": method, "params": params or {}}).encode(),
                                 headers={"Content-Type": "application/json", "X-Navisworks-Mcp-Token": cfg["token"]})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read())
    except urllib.error.HTTPError as e:
        return json.loads(e.read() or b"{}")


def main():
    calls = json.loads((ROOT / "rpc_calls.json").read_text(encoding="utf-8-sig"))
    out = []
    (ROOT / "results").mkdir(exist_ok=True)
    for n, c in enumerate(calls):
        try:
            res = rpc(c["method"], c.get("params"))
        except Exception as exc:  # noqa: BLE001
            res = {"ok": False, "code": "CLIENT", "error": f"{type(exc).__name__}: {exc}"}
        r = res.get("result")
        if isinstance(r, dict) and r.get("data_base64"):
            ext = "png" if r.get("mime_type") == "image/png" else "jpg"
            (ROOT / "results" / f"rpc_{n}.{ext}").write_bytes(base64.b64decode(r.pop("data_base64")))
            r["saved"] = f"rpc_{n}.{ext}"
        if isinstance(r, dict) and isinstance(r.get("results"), list):
            for i, row in enumerate(r["results"]):
                if isinstance(row, dict) and row.get("image_base64"):
                    (ROOT / "results" / f"rpc_{n}_{i}.jpg").write_bytes(base64.b64decode(row.pop("image_base64")))
                    row["saved"] = f"rpc_{n}_{i}.jpg"
        out.append({"call": c, "response": res})
    (ROOT / "results" / "rpc_out.json").write_text(json.dumps(out, indent=1, default=str), encoding="utf-8")


if __name__ == "__main__":
    sys.exit(main())
