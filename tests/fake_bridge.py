"""Stand-in for the Navisworks plugin bridge, with canned data, so the MCP server can be tested without Navisworks.

    python fake_bridge.py <folder>

Writes <folder>/config.json (port + token, like the real plugin) and serves GET /health and POST /rpc on 127.0.0.1.
Point the server at it with NAVISWORKS_MCP_CONFIG=<folder>/config.json. Unknown methods echo their params, so a test
can check what the server sent.
"""
from __future__ import annotations

import json
import secrets
import socket
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

PNG = ("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==")
TOKEN = secrets.token_hex(24)


def handle(method: str, p: dict) -> dict:
    if method == "get_document_state":
        return {"ok": True, "result": {"has_document": True, "title": "Fake.nwf", "model_count": 2}}
    if method == "get_session_status":
        return {"ok": True, "result": {"has_document": True, "document": {"title": "Fake.nwf", "units": "Meters", "model_count": 2}}}
    if method == "probe_api":
        return {"ok": True, "result": {"missing_count": 0, "missing": []}}
    if method == "capture_view_image":
        return {"ok": True, "result": {"mime_type": "image/png", "width": 1, "height": 1, "bytes": 70, "data_base64": PNG}}
    if method == "run_clash_test" and not p.get("confirm"):
        return {"ok": False, "code": "CONFIRMATION_REQUIRED", "error": "needs confirm", "hint": "confirm=true"}
    if method == "get_clash_report_data":
        # Like the plugin since 1.4: 3 rows, paged by offset/limit; image_output="files" writes the snapshot to
        # %TEMP%\\NavisworksMcp\\report-*\\ and returns its path instead of base64.
        total, off, lim = 3, int(p.get("offset") or 0), int(p.get("limit") or 20000)
        rows = [{"name": f"Clash{i + 1}", "status": "new", "distance": -0.05, "grid_location": "C-4 : Level 03",
                 "item1": {"name": "Duct", "path": "m0 > Duct"}, "item2": {"name": "Beam", "path": "m1 > Beam"}}
                for i in range(total)][off:off + lim]
        folder = None
        if p.get("include_images", True) and rows and off == 0:
            if p.get("image_output") == "files":
                import base64, tempfile, uuid
                folder = Path(tempfile.gettempdir()) / "NavisworksMcp" / f"report-{uuid.uuid4().hex}"
                folder.mkdir(parents=True)
                (folder / "clash_0000.png").write_bytes(base64.b64decode(PNG))
                rows[0]["image_file"] = str(folder / "clash_0000.png")
            else:
                rows[0]["image_base64"] = PNG
            rows[0]["image_mime"] = "image/png"
        return {"ok": True, "result": {
            "test": {"name": p.get("test_name") or "Fake test", "total": total, "new": total, "test_type": "Hard", "tolerance": 0.01},
            "document": "Fake.nwf", "document_units": "Meters", "generated": "now", "result_count": len(rows), "truncated": False,
            "total_results": total, "offset": off, "has_more": off + len(rows) < total,
            "image_folder": str(folder) if folder else None,
            "images_captured": 1 if folder or (rows and off == 0) else 0, "image_legend": "Item 1 red, Item 2 green",
            "results": rows}}
    if method == "list_timeliner_tasks":
        return {"ok": True, "result": {"task_total": 2, "has_more": False, "tasks": [
            {"name": "Phase 1", "depth": 0, "task_type": "Construct", "planned_start": "2027-01-04", "planned_end": "2027-02-01"},
            {"name": "Slab L1", "depth": 1, "task_type": "Construct", "attached": "sets", "attached_to": "Zones/L1", "attached_item_count": 12}]}}
    if method == "check_task_links":
        return {"ok": True, "result": {"issue_counts": {"no_attachment": 1}, "issues": [
            {"issue": "no_attachment", "task": "Phase 1/Slab L2", "detail": "Leaf task has no model items attached."}]}}
    if method == "find_unattached_items":
        return {"ok": True, "result": {"geometry_items": 10, "unattached_items": 2, "attached_percent": 80.0, "has_more": False,
                                       "summary": [{"group": "Level 2 > Walls", "count": 2}],
                                       "items": [{"name": "Wall", "path": "m0 > Level 2 > Walls > Wall", "id": "m0/1/0/0"}]}}
    if method == "export_template":
        return {"ok": True, "result": {"set_count": 1, "clash_test_count": 0, "warnings": [], "template": {
            "format": "navisworks-mcp-template", "version": 1, "sets": [{"path": "A", "kind": "search", "conditions": []}], "clash_tests": []}}}
    return {"ok": True, "result": {"echo": method, "params": p}}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):  # keep stdout/stderr quiet
        pass

    def _send(self, status: int, body: dict) -> None:
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == "/health":
            self._send(200, {"ok": True, "result": {"bridge": "running", "plugin_version": "fake", "modal_dialog_open": False}})
        else:
            self._send(404, {"ok": False, "code": "NOT_FOUND"})

    def do_POST(self):
        if self.headers.get("X-Navisworks-Mcp-Token") != TOKEN:
            self._send(401, {"ok": False, "code": "UNAUTHORIZED", "error": "bad token"})
            return
        req = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        res = handle(req.get("method", ""), req.get("params") or {})
        res["id"] = req.get("id")
        self._send(200, res)


def main() -> None:
    folder = Path(sys.argv[1])
    folder.mkdir(parents=True, exist_ok=True)
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    tmp = folder / "config.json.tmp"
    tmp.write_text(json.dumps({"port": port, "token": TOKEN, "uiTimeoutMs": 5000, "longOperationTimeoutMs": 10000}))
    tmp.replace(folder / "config.json")
    server.serve_forever()


if __name__ == "__main__":
    main()
