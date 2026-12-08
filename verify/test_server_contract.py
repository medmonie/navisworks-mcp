"""Behaviour checks for the Navisworks MCP server (audit 2026-12-02). No Navisworks needed.

    python test_server_contract.py <path of the server folder> <empty work folder>

Starts slow_bridge.py (a stand-in for the plugin that records call order and can sleep), loads the server in this
process and talks to it with the MCP SDK's in-memory client. Prints PASS/FAIL per check; "FAILED: none" at the end
means every check passed. Run it against the original server to see which checks the patch changes.
"""
import asyncio, tempfile, json, os, subprocess, sys, time
from pathlib import Path

server_dir, work = Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()
work.mkdir(parents=True, exist_ok=True)
cfg = work / "cfg2"
if (cfg / "config.json").exists(): (cfg / "config.json").unlink()
sb = subprocess.Popen([sys.executable, "-I", str(Path(__file__).with_name("slow_bridge.py")), str(cfg)])
for _ in range(50):
    if (cfg / "config.json").exists(): break
    time.sleep(0.1)
os.environ["NAVISWORKS_MCP_CONFIG"] = str(cfg / "config.json")
os.environ["NAVISWORKS_MCP_REPORT_DIR"] = str(work / "reports")
# The work folder holds the test files, so it has to be an allowed folder wherever the suite is run from.
os.environ["NAVISWORKS_MCP_ALLOWED_DIRS"] = str(work)
sys.path.insert(0, str(server_dir))
import app, tools_core, tools_see, tools_clash, tools_memory, tools_4d  # noqa
from mcp.shared.memory import create_connected_server_and_client_session as connect

FAILS = []
def check(label, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + label + (f"  [{detail}]" if detail else ""))
    if not cond: FAILS.append(label)

async def main():
    is_patched = hasattr(app, "NavisworksMCP")
    if is_patched: app.HEARTBEAT_S = 0.25
    async with connect(app.mcp._mcp_server) as s:
        tools = {t.name: t for t in (await s.list_tools()).tools}
        check("53 tools listed", len(tools) == 53, str(len(tools)))
        # error envelope -> isError
        r = await s.call_tool("run_clash_test", {"test_name": "x"})
        check("ok:false envelope is isError=true and keeps the envelope", r.isError is True and (r.structuredContent or {}).get("code") == "CONFIRMATION_REQUIRED", f"isError={r.isError}")
        r = await s.call_tool("capture_view_image", {})
        check("capture_view_image bridge failure is isError=true", r.isError is True, f"isError={r.isError}")
        r = await s.call_tool("get_session_status", {})
        check("success stays isError=false with structured content", r.isError is False and (r.structuredContent or {}).get("ok") is True)
        r = await s.call_tool("get_clash_tests", {})
        check("401 with a non-object body becomes BRIDGE_ERROR, not a crash", (r.structuredContent or {}).get("code") == "BRIDGE_ERROR", r.content[0].text[:90].replace("\n", " "))
        # progress heartbeat
        seen = []
        async def on_progress(progress, total, message): seen.append(message)
        t0 = time.monotonic()
        r = await s.call_tool("run_clash_test", {"test_name": "1.2", "confirm": True}, progress_callback=on_progress)
        check("progress notifications while a long call runs", len(seen) >= 2 and r.isError is False, f"{len(seen)} in {time.monotonic()-t0:.1f}s: {seen[:1]}")
        # ordering: parallel tool calls reach the bridge one at a time, in call order
        before = (await s.call_tool("save_viewpoint", {"name": "marker"})).isError
        res = await asyncio.gather(s.call_tool("zoom_to_items", {"item_ids": ["m0"]}), s.call_tool("list_saved_viewpoints", {}), s.call_tool("list_selection_sets", {}))
        from bridge_client import BridgeClient
        order = (await app.bridge.call("get_order"))["result"]
        tail = order["order"][order["order"].index("save_viewpoint") + 1:-1]
        check("parallel calls arrive in call order", tail == ["zoom_to_items", "list_saved_viewpoints", "list_selection_sets"], str(tail))
        check("never more than one call in flight", order["max_concurrent"] == 1, f"max_concurrent={order['max_concurrent']}")
        # busy: a short call behind a long one gets BRIDGE_BUSY instead of piling up
        long_call = asyncio.create_task(s.call_tool("run_clash_test", {"test_name": "9.5", "confirm": True}))
        await asyncio.sleep(0.3)
        r = await s.call_tool("ping", {})
        check("ping during a long call reports ui_busy quickly", (r.structuredContent or {}).get("status") in ("ui_busy",), json.dumps(r.structuredContent)[:140])
        await long_call
        # payload cap (config says 4096 bytes)
        r = await s.call_tool("select_items", {"item_ids": ["m0/%d" % i for i in range(2000)]})
        check("oversized request is refused locally with PAYLOAD_TOO_LARGE", (r.structuredContent or {}).get("code") == "PAYLOAD_TOO_LARGE", (r.content[0].text[:80]).replace("\n", " "))
        # import_template
        r = await s.call_tool("import_template", {"file_path": ""})
        check("import_template file_path='' is INVALID_PARAMS", (r.structuredContent or {}).get("code") == "INVALID_PARAMS", r.content[0].text[:80].replace("\n", " "))
        (work / "list.json").write_text("[1,2]")
        r = await s.call_tool("import_template", {"file_path": str(work / "list.json")})
        check("import_template non-object JSON is INVALID_TEMPLATE", (r.structuredContent or {}).get("code") == "INVALID_TEMPLATE")
        # export_template: path checked before the bridge call, never overwrites
        n_before = len((await app.bridge.call("get_order"))["result"]["order"])
        r = await s.call_tool("export_template", {"file_path": str(work / "list.json")})
        n_after = len((await app.bridge.call("get_order"))["result"]["order"])
        check("export_template refuses an existing file before calling the bridge", (r.structuredContent or {}).get("code") == "ALREADY_EXISTS" and n_after == n_before + 1, f"bridge calls made: {n_after - n_before - 1}")
        check("export_template is no longer annotated read-only", tools["export_template"].annotations.readOnlyHint is False)
        # CSV decoding
        import locale
        ar = "صب خرسانة الأساسات"
        (work / "ar1256.csv").write_bytes(f"name,start\n{ar},2027-01-01\n".encode("cp1256"))
        r = await s.call_tool("create_tasks_from_csv", {"file_path": str(work / "ar1256.csv"), "encoding": "cp1256"})
        check("cp1256 CSV with encoding='cp1256' is read", r.isError is False and ((r.structuredContent or {}).get("result") or {}).get("csv_encoding") == "cp1256", str(r.structuredContent)[:100])
        (work / "ar16.csv").write_bytes(f"name\tstart\n{ar}\t2027-01-01\n".encode("utf-16"))
        r = await s.call_tool("create_tasks_from_csv", {"file_path": str(work / "ar16.csv")})
        check("UTF-16 'Unicode Text' export is detected by BOM", r.isError is False and ((r.structuredContent or {}).get("result") or {}).get("csv_encoding") == "utf-16", str(r.structuredContent)[:120])
        (work / "bad.csv").write_bytes(b"name,start\n\x81\x8d\xff task,2027-01-01\n")
        r = await s.call_tool("create_tasks_from_csv", {"file_path": str(work / "bad.csv"), "encoding": "utf-8"})
        check("undecodable CSV is a clean INVALID_CSV", (r.structuredContent or {}).get("code") == "INVALID_CSV", r.content[0].text[:110].replace("\n", " "))
        big = "name\n" + "\n".join(f"Task {i}" for i in range(2001))
        r = await s.call_tool("create_tasks_from_csv", {"csv_text": big})
        check("more than 2000 rows is refused with TOO_MANY_TASKS before the bridge", (r.structuredContent or {}).get("code") in ("TOO_MANY_TASKS",), r.content[0].text[:70].replace("\n", " "))
        # Audit H7: ids carry the generation they were issued under; a changed model refuses them.
        await app.bridge.call("find_items", {"conditions": []})
        r = await s.call_tool("select_items", {"item_ids": ["m0/1/2"]})
        lp = (await app.bridge.call("last_params", {"of": "select_items"}))["result"]
        check("known ids are sent with their generation", lp.get("id_generations") == ["g1"] and not r.isError, str(lp)[:120])
        r = await s.call_tool("select_items", {"item_ids": ["m7/9"]})
        lp = (await app.bridge.call("last_params", {"of": "select_items"}))["result"]
        check("ids the server never returned are sent without a generation", "id_generations" not in lp, str(lp)[:120])
        await app.bridge.call("bump_generation", {})
        r = await s.call_tool("select_items", {"item_ids": ["m0/1/2"]})
        check("ids from before a model change are refused with STALE_IDS",
              r.isError and (r.structuredContent or {}).get("code") == "STALE_IDS", r.content[0].text[:90].replace("\n", " "))
        await app.bridge.call("find_items", {"conditions": []})
        r = await s.call_tool("select_items", {"item_ids": ["m0/1/2"]})
        check("re-querying refreshes the ids' generation", not r.isError, r.content[0].text[:90].replace("\n", " "))
        r = await s.call_tool("set_user_properties", {"item_ids": ["m0/1/3"], "properties": {"A": "1"}, "dry_run": True})
        lp = (await app.bridge.call("last_params", {"of": "set_user_properties"}))["result"]
        check("write tools carry the generation too", lp.get("id_generations") == ["g2"], str(lp)[:120])
        # Audit M14: report rows arrive in pages and snapshots as temp files, removed afterwards.
        tools_clash.REPORT_PAGE = 2
        r = await s.call_tool("export_clash_report", {"test_name": "Paged", "output_dir": str(work / "rep")})
        html = sorted((work / "rep").glob("*.html"))
        body = html[-1].read_text(encoding="utf-8") if html else ""
        check("report pages through all rows (3 rows in pages of 2)", "Clash3" in body and (r.structuredContent or {}).get("result_count") == 3,
              str((r.structuredContent or {}).get("result_count")))
        check("report snapshot read from file and embedded", "data:image/png;base64," in body)
        import tempfile as _tf
        check("temporary snapshot folder removed", not list((Path(_tf.gettempdir()) / "NavisworksMcp").glob("report-*")))
        tools_clash.REPORT_PAGE = 2000
        # Audit H4: file tools only use the allowed folders.
        outside = Path(tempfile.mkdtemp(prefix="nwmcp_outside_"))
        (outside / "t.csv").write_text("name\nA\n", encoding="utf-8")
        r = await s.call_tool("create_tasks_from_csv", {"file_path": str(outside / "t.csv")})
        check("CSV outside the allowed folders is PATH_NOT_ALLOWED", (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED", r.content[0].text[:90].replace("\n", " "))
        r = await s.call_tool("export_template", {"file_path": str(outside / "x.json")})
        check("export_template outside the allowed folders is PATH_NOT_ALLOWED", (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED")
        r = await s.call_tool("save_document_as", {"file_path": "\\\\server\\share\\x.nwd", "dry_run": True})
        check("UNC save target is PATH_NOT_ALLOWED", (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED", r.content[0].text[:90].replace("\n", " "))
        r = await s.call_tool("export_clash_report", {"test_name": "x", "output_dir": str(outside)})
        check("report output_dir outside the allowed folders is PATH_NOT_ALLOWED", (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED")
        # 1.5.0: the folder check comes before any look at the file, so a refusal does not say whether a file exists.
        (outside / "exists.json").write_text("{}", encoding="utf-8")
        r = await s.call_tool("export_template", {"file_path": str(outside / "exists.json")})
        check("export_template on an existing file outside the allowed folders is PATH_NOT_ALLOWED, not ALREADY_EXISTS",
              (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED", str(r.structuredContent)[:100])
        r = await s.call_tool("export_template", {"file_path": "C:nwmcp_drive_relative.json"})
        check("drive-relative path is refused", (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED", str(r.structuredContent)[:100])
        # 1.5.0: hyperlinks to local files follow the same folders; programs and scripts are never linked.
        async def links_sent(): return (await app.bridge.call("get_order"))["result"]["order"].count("attach_link")
        n_before = await links_sent()
        r = await s.call_tool("attach_link", {"url": str(outside / "exists.json"), "item_ids": ["m0/1/2"]})
        check("attach_link to a local file outside the allowed folders is PATH_NOT_ALLOWED",
              (r.structuredContent or {}).get("code") == "PATH_NOT_ALLOWED", str(r.structuredContent)[:100])
        (work / "evil.bat").write_text("@echo hi\n", encoding="utf-8")
        r = await s.call_tool("attach_link", {"url": str(work / "evil.bat"), "item_ids": ["m0/1/2"]})
        check("attach_link to a script is INVALID_PARAMS", (r.structuredContent or {}).get("code") == "INVALID_PARAMS", str(r.structuredContent)[:100])
        r = await s.call_tool("attach_link", {"url": "javascript:alert(1)", "item_ids": ["m0/1/2"]})
        check("attach_link with another URI scheme is INVALID_PARAMS", (r.structuredContent or {}).get("code") == "INVALID_PARAMS", str(r.structuredContent)[:100])
        check("refused links never reach the plugin", await links_sent() == n_before)
        r = await s.call_tool("attach_link", {"url": "https://example.com/rfi/12", "item_ids": ["m0/1/2"]})
        lp = (await app.bridge.call("last_params", {"of": "attach_link"}))["result"]
        check("attach_link https URL is passed on unchanged", not r.isError and lp.get("url") == "https://example.com/rfi/12", str(lp)[:100])
        (work / "rfi.pdf").write_bytes(b"%PDF-1.4")
        r = await s.call_tool("attach_link", {"url": str(work / "rfi.pdf"), "item_ids": ["m0/1/2"]})
        lp = (await app.bridge.call("last_params", {"of": "attach_link"}))["result"]
        check("attach_link to a document in an allowed folder is passed on", not r.isError and lp.get("url") == str(work / "rfi.pdf"), str(lp)[:100])
        r = await s.call_tool("attach_link", {"url": "RFI 12 - answered", "kind": "label", "item_ids": ["m0/1/2"]})
        check("labels are not treated as paths", not r.isError, str(r.structuredContent)[:100])
        # 1.5.0: annotations, schema and input checks
        check("find_unattached_items is not annotated read-only (it can change the selection)",
              tools["find_unattached_items"].annotations.readOnlyHint is False)
        check("max_targets is in the schema of the tools whose errors mention it",
              all("max_targets" in tools[t].inputSchema["properties"] for t in
                  ("select_items", "set_visibility_and_override", "zoom_to_items", "set_section_box", "get_item_bounding_box", "create_selection_set")))
        r = await s.call_tool("create_tasks_from_csv", {"csv_text": "name,start\nA,2027-01-01\n", "column_map": {"bad_field": "start"}})
        check("unknown column_map key is INVALID_CSV", (r.structuredContent or {}).get("code") == "INVALID_CSV", str(r.structuredContent)[:100])
        # 1.5.0: report files
        import report
        check("CSV cell that a spreadsheet would run as a formula is neutralised", report._csv_cell("=cmd|' /C calc'!A0") == "'=cmd|' /C calc'!A0"
              and report._csv_cell("@SUM(A1)") == "'@SUM(A1)" and report._csv_cell("-2+3") == "'-2+3")
        check("CSV numbers and ordinary text are unchanged", report._csv_cell("-0.05") == "-0.05" and report._csv_cell("+3.50") == "+3.50"
              and report._csv_cell(-0.05) == -0.05 and report._csv_cell("Wall = 200") == "Wall = 200" and report._csv_cell(None) is None)
        d1 = report.write_reports({"test": {"name": "Same"}, "results": []}, ["csv"], work / "rep2")
        d2 = report.write_reports({"test": {"name": "Same"}, "results": []}, ["csv"], work / "rep2")
        check("two reports in the same second get different file names", d1["csv"] != d2["csv"] and Path(d1["csv"]).exists() and Path(d2["csv"]).exists())
        # 1.5.0: paths
        import paths
        check("a network path is never inside a local folder", paths._inside(Path("//server/share/x"), work) is False)
async def elicitation():
    """Audit H4: with a client that can ask the user, confirm=true is put to the user before anything is sent."""
    from mcp.types import ElicitResult
    asked = []
    async def decline(context, params):
        asked.append(params.message); return ElicitResult(action="decline")
    async def approve(context, params):
        asked.append(params.message); return ElicitResult(action="accept", content={"approve": True})
    async with connect(app.mcp._mcp_server, elicitation_callback=decline) as s:
        async def sent(): return (await app.bridge.call("get_order", {}))["result"]["order"].count("delete_clash_test")
        before = await sent()
        r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": True})
        after = await sent()
        check("user declines: DECLINED_BY_USER and nothing sent", r.isError and (r.structuredContent or {}).get("code") == "DECLINED_BY_USER"
              and after == before and asked and "delete_clash_test" in asked[-1], r.content[0].text[:80].replace("\n", " "))
        r = await s.call_tool("delete_timeliner_tasks", {"tasks": ["A"], "dry_run": True, "confirm": True})
        check("dry runs are not put to the user", len(asked) == 1 and not r.isError)
        # 1.5.0: FastMCP coerces "true" / 1 / "yes" to True; such a confirm used to run without the question.
        before = await sent()
        for value in ("true", 1, "1", "yes"):
            n = len(asked)
            r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": value})
            check(f"confirm={value!r} is put to the user like confirm=true", r.isError and len(asked) == n + 1
                  and (r.structuredContent or {}).get("code") == "DECLINED_BY_USER" and await sent() == before,
                  r.content[0].text[:80].replace("\n", " "))
        # delete_clash_test has no dry_run parameter: FastMCP drops the unknown argument and the delete is real.
        n = len(asked)
        r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": True, "dry_run": True})
        check("dry_run on a tool that has no dry run does not skip the question", len(asked) == n + 1 and await sent() == before
              and (r.structuredContent or {}).get("code") == "DECLINED_BY_USER")
        n = len(asked)
        r = await s.call_tool("update_clash_results", {"test_name": "T1", "all_results": True, "set_status": "reviewed", "confirm": True})
        check("a tool whose dry_run defaults to true is not put to the user while it is a dry run", len(asked) == n and not r.isError,
              f"asked {len(asked) - n} time(s)")
        r = await s.call_tool("update_clash_results", {"test_name": "T1", "all_results": True, "set_status": "reviewed", "confirm": True, "dry_run": "true"})
        check("dry_run='true' is a dry run: not put to the user", len(asked) == n and not r.isError)
        r = await s.call_tool("update_clash_results", {"test_name": "T1", "all_results": True, "set_status": "reviewed", "confirm": True, "dry_run": False})
        check("the same tool with dry_run=false is put to the user", len(asked) == n + 1 and (r.structuredContent or {}).get("code") == "DECLINED_BY_USER")
        n = len(asked)
        r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": "perhaps"})
        check("an invalid confirm is rejected without asking and without a bridge call", r.isError and len(asked) == n and await sent() == before)
        shown = asked[1]
        check("the question lists what was sent, not every default", '"test_name": "T1"' in shown and "max_targets" not in shown, shown[:120])
        # If an SDK update breaks the argument check, the question must still be asked (never skipped).
        manager = app.mcp._tool_manager
        original = manager.get_tool
        manager.get_tool = lambda name: (_ for _ in ()).throw(RuntimeError("simulated SDK change"))
        try:
            n = len(asked)
            effective = app.mcp._effective_arguments("delete_clash_test", {"test_name": "T1", "confirm": "true"})
        finally:
            manager.get_tool = original
        check("argument check unavailable: a truthy confirm still counts as confirm", effective is not None and effective.get("confirm") is True)
    declined_total = len(asked)
    async with connect(app.mcp._mcp_server, elicitation_callback=approve) as s:
        after = (await app.bridge.call("get_order", {}))["result"]["order"].count("delete_clash_test")
        r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": True})
        after2 = (await app.bridge.call("get_order", {}))["result"]["order"].count("delete_clash_test")
        check("user approves: the change is sent", not r.isError and after2 == after + 1 and len(asked) == declined_total + 1, r.content[0].text[:80].replace("\n", " "))
    async with connect(app.mcp._mcp_server) as s:
        r = await s.call_tool("delete_clash_test", {"test_name": "T1", "confirm": True})
        check("client without elicitation: confirm flag works as before", not r.isError and len(asked) == declined_total + 1)


def client_configs():
    """1.5.0: --configure-clients / --remove-clients for Claude Desktop, Codex / ChatGPT, Gemini CLI and Antigravity,
    on a made-up user profile (nothing of the real user is read or written)."""
    import client_config
    try:
        import tomllib
    except ModuleNotFoundError:
        tomllib = None
    root = Path(tempfile.mkdtemp(prefix="nwmcp_clients_"))
    home, appdata, local = root / "home", root / "appdata", root / "local"
    (appdata / "Claude").mkdir(parents=True)
    (home / ".codex").mkdir(parents=True)
    (home / ".gemini" / "config").mkdir(parents=True)
    (home / ".gemini" / "antigravity").mkdir(parents=True)
    codex = home / ".codex" / "config.toml"
    codex.write_text('model = "x"  # [not.a.table]\n\n[mcp_servers.other]\ncommand = "other.exe"\nargs = [\n  "--x",\n  ["nested"],\n]\n'
                     'note = """\n[mcp_servers.navisworks]\n"""\n\n[mcp_servers."navisworks"]\ncommand = "old.exe"\nargs = [\n  "a",\n]\n\n'
                     '[mcp_servers.navisworks.env]\nA = "1"\n\n[mcp_servers.last]\ncommand = "last.exe"\n', encoding="utf-8")
    gemini = home / ".gemini" / "settings.json"
    gemini.write_text(json.dumps({"ui": {"theme": "x"}, "mcpServers": {"revit": {"command": "revit.exe"},
                                  "navisworks": {"command": "python.exe", "args": ["server.py"], "timeout": 120000, "env": {"A": "1"}}}}), encoding="utf-8")
    exe = r"C:\Users\test\AppData\Local\NavisworksMcpBridge\navisworks-mcp-server.exe"
    names = ("USERPROFILE", "APPDATA", "LOCALAPPDATA", "CODEX_HOME", "GEMINI_CLI_HOME", "PATH")
    saved = {k: os.environ.get(k) for k in names}
    try:
        os.environ.update(USERPROFILE=str(home), APPDATA=str(appdata), LOCALAPPDATA=str(local), PATH="")
        os.environ.pop("CODEX_HOME", None); os.environ.pop("GEMINI_CLI_HOME", None)
        check("configure-clients exits 0", client_config.run(exe) == 0)
        claude = json.loads((appdata / "Claude" / "claude_desktop_config.json").read_text(encoding="utf-8"))
        check("Claude Desktop entry written", claude["mcpServers"]["navisworks"] == {"command": exe})
        g = json.loads(gemini.read_text(encoding="utf-8"))
        check("Gemini CLI: entry points at the exe; the user's timeout, env and other settings are kept",
              g["mcpServers"]["navisworks"] == {"command": exe, "timeout": 120000, "env": {"A": "1"}}
              and g["mcpServers"]["revit"] == {"command": "revit.exe"} and g["ui"] == {"theme": "x"}, str(g)[:160])
        check("Gemini CLI: the file was backed up before the change", len(list(gemini.parent.glob("settings.json.bak-*"))) == 1)
        for sub in ("config", "antigravity"):
            a = json.loads((home / ".gemini" / sub / "mcp_config.json").read_text(encoding="utf-8"))
            check(f"Antigravity ({sub}/mcp_config.json) entry written", a["mcpServers"]["navisworks"] == {"command": exe}, str(a))
        text = codex.read_text(encoding="utf-8")
        if tomllib is not None:
            t = tomllib.loads(text)
            check("Codex: one navisworks table with the exe; the other servers, a nested array and a multi-line string are intact",
                  t["mcp_servers"]["navisworks"] == {"command": exe, "startup_timeout_sec": 30, "tool_timeout_sec": 3600}
                  and t["mcp_servers"]["other"]["args"] == ["--x", ["nested"]] and "[mcp_servers.navisworks]" in t["mcp_servers"]["other"]["note"]
                  and t["mcp_servers"]["last"] == {"command": "last.exe"} and t["model"] == "x", str(t)[:200])
        check("no temporary files left behind", not list(root.rglob("*.tmp")))
        backups = len(list(root.rglob("*.bak-*")))
        check("a second run changes nothing", client_config.run(exe) == 0 and len(list(root.rglob("*.bak-*"))) == backups
              and codex.read_text(encoding="utf-8") == text)
        (home / ".gemini" / "antigravity" / "mcp_config.json").write_text("{ not json", encoding="utf-8")
        check("a client file that is not valid JSON is reported (exit 1) and left as it was",
              client_config.run(exe) == 1 and (home / ".gemini" / "antigravity" / "mcp_config.json").read_text(encoding="utf-8") == "{ not json")
        (home / ".gemini" / "antigravity" / "mcp_config.json").unlink()
        check("remove-clients exits 0", client_config.run(None) == 0)
        g = json.loads(gemini.read_text(encoding="utf-8"))
        check("Gemini CLI: navisworks removed, the rest kept", "navisworks" not in g["mcpServers"] and "revit" in g["mcpServers"] and g["ui"] == {"theme": "x"})
        a = json.loads((home / ".gemini" / "config" / "mcp_config.json").read_text(encoding="utf-8"))
        check("Antigravity: navisworks removed", "navisworks" not in a.get("mcpServers", {}))
        check("removal does not create files for clients that had none", not (home / ".gemini" / "antigravity" / "mcp_config.json").exists())
        text = codex.read_text(encoding="utf-8")
        if tomllib is not None:
            t = tomllib.loads(text)
            check("Codex: navisworks removed, the other servers intact", "navisworks" not in t["mcp_servers"]
                  and t["mcp_servers"]["other"]["args"] == ["--x", ["nested"]] and t["mcp_servers"]["last"] == {"command": "last.exe"}, str(t)[:200])
        # a profile with no Gemini / Codex folders: nothing is created for them
        empty = root / "empty"; (empty / "appdata" / "Claude").mkdir(parents=True)
        os.environ.update(USERPROFILE=str(empty / "home"), APPDATA=str(empty / "appdata"), LOCALAPPDATA=str(empty / "local"))
        check("clients that are not installed get no files", client_config.run(exe) == 0
              and not (empty / "home" / ".gemini").exists() and not (empty / "home" / ".codex").exists())
    finally:
        for k, v in saved.items():
            if v is None: os.environ.pop(k, None)
            else: os.environ[k] = v
        import shutil
        shutil.rmtree(root, ignore_errors=True)

try:
    asyncio.run(asyncio.wait_for(main(), 90))
    asyncio.run(asyncio.wait_for(elicitation(), 60))
    client_configs()
finally:
    sb.kill()
print("FAILED:", FAILS if FAILS else "none")
sys.exit(1 if FAILS else 0)   # so a build script can stop on a failed check
