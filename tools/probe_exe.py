r"""Probe the MCP server before build_package.bat promotes it (or test the sources offline).

  python tools/probe_exe.py <path-to-navisworks-mcp-server.exe>
  python tools/probe_exe.py --source            (runs server\server.py with this Python: the offline smoke test)

Starts tests/fake_bridge.py (no Navisworks needed), runs the server over stdio as Claude does, and checks: the MCP
handshake, server version == server/catalog.py BRIDGE_VERSION, the full tool list, ping through the bridge, image
content from capture_view_image, the confirm guard, argument validation, report files, and a clean exit at end of
input. Prints RESULT=OK or RESULT=FAILED (exit code 0 / 1).
"""
from __future__ import annotations

import asyncio
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "server"))
import catalog  # noqa: E402

EXPECTED_TOOLS = {
    "ping", "get_session_status", "get_model_hierarchy", "find_items_by_property", "get_selected_items_properties",
    "get_item_properties", "select_items", "set_visibility_and_override", "list_saved_viewpoints",
    "activate_saved_viewpoint", "list_selection_sets", "create_search_set", "get_clash_tests", "get_clash_results",
    "run_clash_test", "probe_api", "capture_view_image", "get_item_bounding_box", "zoom_to_items", "set_section_box",
    "save_viewpoint", "audit_model_freshness", "check_property_completeness", "find_items", "create_selection_set",
    "rename_set", "move_set", "delete_set", "create_clash_test", "update_clash_test", "delete_clash_test",
    "update_clash_results", "group_clash_results", "export_clash_report",
    # Phase 3
    "set_user_properties", "get_user_properties", "attach_link", "list_links", "add_comment", "list_comments",
    "log_review", "query_review_log", "save_document_as", "export_template", "import_template",
    # Phase 4
    "list_timeliner_tasks", "find_unattached_items", "check_task_links", "create_tasks_from_sets",
    "create_tasks_from_csv", "delete_timeliner_tasks", "list_timeliner_data_sources", "export_4d_qa_report",
}


async def probe(command: list[str], env: dict, out_dir: Path) -> list[str]:
    problems: list[str] = []
    params = StdioServerParameters(command=command[0], args=command[1:], env=env)
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            init = await session.initialize()
            print("server:", init.serverInfo.name, init.serverInfo.version, "protocol", init.protocolVersion)
            if init.serverInfo.version != catalog.BRIDGE_VERSION:
                problems.append(f"server reports {init.serverInfo.version}, sources are {catalog.BRIDGE_VERSION}")
            # One release number for server and plugin (cleanup: it lives in catalog.py and the .csproj).
            import re as _re
            csproj = (ROOT / "plugin" / "NavisworksMcpPlugin.csproj").read_text(encoding="utf-8")
            m = _re.search(r"<Version>([^<]+)</Version>", csproj)
            if not m or m.group(1).strip() != catalog.BRIDGE_VERSION:
                problems.append(f"plugin .csproj Version {m.group(1) if m else '?'} differs from catalog.py {catalog.BRIDGE_VERSION}")
            tools = {t.name for t in (await session.list_tools()).tools}
            print("tools:", len(tools))
            if tools != EXPECTED_TOOLS:
                problems.append(f"tool list differs: missing {sorted(EXPECTED_TOOLS - tools)}, extra {sorted(tools - EXPECTED_TOOLS)}")

            r = await session.call_tool("ping", {})
            print("ping:", r.content[0].text[:120].replace("\n", " "))
            if '"status": "ready"' not in r.content[0].text:
                problems.append("ping did not report status ready through the fake bridge")

            r = await session.call_tool("capture_view_image", {"width": 640})
            kinds = [c.type for c in r.content]
            print("capture_view_image:", kinds)
            if "image" not in kinds:
                problems.append("capture_view_image returned no image content")

            r = await session.call_tool("run_clash_test", {"test_name": "A"})
            if "CONFIRMATION_REQUIRED" not in r.content[0].text:
                problems.append("run_clash_test without confirm was not refused")

            r = await session.call_tool("find_items", {"condition_groups": [[{"category": "Element", "property": "Category", "value": "Walls"}]]})
            if '"echo": "find_items"' not in r.content[0].text or "Walls" not in r.content[0].text:
                problems.append("find_items did not forward condition_groups")

            r = await session.call_tool("set_visibility_and_override", {"action": "override_color", "color_hex": "#zz0000"})
            if not r.isError:
                problems.append("an invalid color_hex was not refused")

            r = await session.call_tool("export_clash_report", {"test_name": "Probe", "output_dir": str(out_dir)})
            text = r.content[0].text
            print("export_clash_report:", text[:160].replace("\n", " "))
            if not list(out_dir.glob("*.html")) or not list(out_dir.glob("*.csv")):
                problems.append("export_clash_report wrote no HTML/CSV")
            else:
                html = sorted(out_dir.glob("*.html"))[-1].read_text(encoding="utf-8")
                if "data:image/png;base64," not in html:
                    problems.append("export_clash_report: the snapshot file was not embedded in the HTML")
                if html.count("Clash3") < 1:
                    problems.append("export_clash_report: not every row reached the report")
            leftovers = list((Path(tempfile.gettempdir()) / "NavisworksMcp").glob("report-*"))
            if leftovers:
                problems.append(f"export_clash_report left temporary snapshot folders: {leftovers[:2]}")

            csv_text = "Activity ID,Activity Name,Start,Finish,Zone Set\nA100,Slab L1,04/01/2027,15/01/2027,Zones/L1\n"
            r = await session.call_tool("create_tasks_from_csv", {"csv_text": csv_text, "date_format": "dd/MM/yyyy"})
            text = r.content[0].text
            if '"echo": "create_timeliner_tasks"' not in text or "Zones/L1" not in text or '"dry_run": true' not in text:
                problems.append("create_tasks_from_csv did not map the CSV columns to task rows (dry run)")

            r = await session.call_tool("export_4d_qa_report", {"output_dir": str(out_dir / "4d")})
            print("export_4d_qa_report:", r.content[0].text[:120].replace("\n", " "))
            if not list((out_dir / "4d").glob("*_4D_QA_*.html")):
                problems.append("export_4d_qa_report wrote no HTML")

            tpl = out_dir / "template.json"
            r = await session.call_tool("export_template", {"file_path": str(tpl)})
            if not tpl.is_file() or "navisworks-mcp-template" not in tpl.read_text(encoding="utf-8"):
                problems.append("export_template did not write the template file")
            r = await session.call_tool("import_template", {"file_path": str(tpl)})
            if '"echo": "import_template"' not in r.content[0].text or '"dry_run": true' not in r.content[0].text:
                problems.append("import_template did not forward the template as a dry run")

            r = await session.call_tool("set_user_properties", {"properties": {"Status": "Open", "Score": 3}, "item_ids": ["m0/1"]})
            if '"Score": 3' not in r.content[0].text:
                problems.append("set_user_properties did not forward typed values")
    return problems


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__)
        return 2
    if sys.argv[1] == "--source":
        command = [sys.executable, str(ROOT / "server" / "server.py")]
    else:
        exe = Path(sys.argv[1]).resolve()
        if not exe.is_file():
            print(f"RESULT=FAILED no exe at {exe}")
            return 1
        command = [str(exe)]
    with tempfile.TemporaryDirectory() as tmp:
        cfg_dir = Path(tmp) / "cfg"
        out_dir = Path(tmp) / "reports"
        fake = subprocess.Popen([sys.executable, str(ROOT / "tests" / "fake_bridge.py"), str(cfg_dir)],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        env = {**os.environ, "NAVISWORKS_MCP_CONFIG": str(cfg_dir / "config.json"), "NAVISWORKS_MCP_ALLOWED_DIRS": tmp}
        try:
            for _ in range(100):
                if (cfg_dir / "config.json").exists():
                    break
                time.sleep(0.1)
            else:
                raise RuntimeError("The fake bridge did not start.")
            problems = asyncio.run(asyncio.wait_for(probe(command, env, out_dir), timeout=120))
            run = subprocess.run(command, input=b"", capture_output=True, timeout=60, env=env)
            err = run.stderr.decode("utf-8", "replace")
            print("exit at end of input:", run.returncode)
            if run.returncode != 0 or "Traceback" in err:
                problems.append(f"exit at end of input: code {run.returncode}; stderr {err.strip()[-300:]}")
        except Exception as exc:  # noqa: BLE001 - any failure fails the probe
            problems = [f"{type(exc).__name__}: {exc}"]
        finally:
            fake.terminate()
            fake.wait(10)
    for p in problems:
        print("PROBLEM:", p)
    print("RESULT=OK" if not problems else "RESULT=FAILED")
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())
