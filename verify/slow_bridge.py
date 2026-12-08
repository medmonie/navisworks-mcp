"""Test bridge: records the order calls arrive in and can sleep, to test ordering, busy and progress handling."""
import json, sys, time, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

TOKEN = "t" * 48
ORDER = []
ACTIVE = [0, 0]  # current, max concurrent
LOCK = threading.Lock()
GEN = ["g1"]          # current id generation (audit H7); "bump_generation" simulates appending a model
LAST = {}             # last params per method

class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def _send(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
    def do_GET(self):
        self._send(200, {"ok": True, "result": {"bridge": "running", "modal_dialog_open": False}})
    def do_POST(self):
        req = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        m, p = req.get("method"), req.get("params") or {}
        with LOCK:
            ORDER.append(m); ACTIVE[0] += 1; ACTIVE[1] = max(ACTIVE[1], ACTIVE[0])
        try:
            if m == "run_clash_test": time.sleep(float(p.get("test_name") or 1))
            if m == "zoom_to_items": time.sleep(0.3)
            if m == "get_order": return self._send(200, {"ok": True, "result": {"order": list(ORDER), "max_concurrent": ACTIVE[1]}})
            if m == "capture_view_image": return self._send(200, {"ok": False, "code": "CAPTURE_FAILED", "error": "no view"})
            if m == "get_clash_tests": return self._send(401, ["not", "a", "dict"])
            LAST[m] = p
            if m == "last_params": return self._send(200, {"ok": True, "result": LAST.get(p.get("of"), {})})
            if m == "bump_generation":
                GEN[0] = "g" + str(int(GEN[0][1:]) + 1)
                return self._send(200, {"ok": True, "result": {"generation": GEN[0]}, "id_generation": GEN[0]})
            if any(g != GEN[0] for g in p.get("id_generations", [])):
                return self._send(200, {"ok": False, "code": "STALE_IDS", "error": "model changed"})
            if m == "get_clash_report_data":
                sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tests"))
                import fake_bridge
                r = fake_bridge.handle(m, p); r["id_generation"] = GEN[0]
                return self._send(200, r)
            if m == "find_items":
                return self._send(200, {"ok": True, "result": {"items": [{"id": "m0/1/2", "name": "Wall"}, {"id": "m0/1/3"}]},
                                        "id_generation": GEN[0]})
            self._send(200, {"ok": True, "result": {"echo": m, "n": len(json.dumps(p))}, "id_generation": GEN[0]})
        finally:
            with LOCK: ACTIVE[0] -= 1

folder = Path(sys.argv[1]); folder.mkdir(parents=True, exist_ok=True)
srv = ThreadingHTTPServer(("127.0.0.1", 0), H)
(folder / "config.json").write_text(json.dumps({"port": srv.server_address[1], "token": TOKEN, "uiTimeoutMs": 1000, "longOperationTimeoutMs": 10000, "maxRequestBytes": 4096}))
srv.serve_forever()
