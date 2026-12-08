r"""Live test of the server-side Phase 4 tools against the running Navisworks (uses the server sources, not the exe):
create_tasks_from_csv (dry run + create), create_tasks_from_sets (dry run on a set folder) and export_4d_qa_report.

    python tests\live_4d_report.py        -> tests\results\live_4d.txt, report files in tests\results\4d
The created CSV tasks are deleted again; nothing is saved.
"""
from __future__ import annotations

import asyncio
import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parent / "server"))
import tools_4d  # noqa: E402

OUT = ROOT / "results" / "4d"
# 1.3.0 restricts file tools to allowed folders; the test results folder is allowed for this run only.
import os  # noqa: E402
os.environ["NAVISWORKS_MCP_ALLOWED_DIRS"] = str(ROOT / "results")
STAMP = time.strftime("%H%M%S")
ok = True


def show(name: str, res: dict, cond: bool) -> None:
    global ok
    ok &= cond
    print(("PASS " if cond else "FAIL ") + name)
    print("     " + json.dumps(res.get("result", res), default=str)[:700])


async def main() -> int:
    sets = await tools_4d.bridge.call("list_selection_sets", {"limit": 1000})
    folder = next((i["path"].rsplit("/", 1)[0] for i in sets["result"]["items"]
                   if i.get("kind") == "search_set" and "/" in i["path"]), None)
    a_set = next((i["path"] for i in sets["result"]["items"] if i.get("kind") == "search_set" and i["path"].startswith(folder or "")), None)
    print("set folder:", folder, "| set:", a_set)

    csv_text = ("Activity ID;Activity Name;Start;Finish;Zone Set;Parent\n"
                f"C{STAMP};CSV phase {STAMP};04/01/2027;26/03/2027;;\n"
                f"C{STAMP}-1;CSV slab;04/01/2027;29/01/2027;{a_set};C{STAMP}\n"
                f"C{STAMP}-2;CSV walls;01/02/2027;26/02/2027;;C{STAMP}\n")
    r = await tools_4d.create_tasks_from_csv(csv_text=csv_text, date_format="dd/MM/yyyy")
    show("create_tasks_from_csv dry run (semicolon CSV, dd/MM/yyyy)",
         r, r.get("ok") and not r["result"]["errors"] and r["result"]["csv_rows"] == 3 and r["result"]["dry_run"])
    r = await tools_4d.create_tasks_from_csv(csv_text=csv_text, date_format="dd/MM/yyyy", dry_run=False)
    show("create_tasks_from_csv create", r, r.get("ok") and r["result"].get("created") == 3)
    r = await tools_4d.create_tasks_from_csv(csv_text="Name,Start\nX,2027-13-45\n")
    show("create_tasks_from_csv bad date refused", r, r.get("ok") and r["result"]["errors"] and r["result"].get("created") == 0)

    if folder:
        r = await tools_4d.create_tasks_from_sets(set_folder=folder, planned_start="2027-05-03", planned_end="2027-05-28")
        show("create_tasks_from_sets dry run (folder)", r, r.get("ok") and r["result"]["task_count"] > 0 and not r["result"]["errors"])

    r = await tools_4d.export_4d_qa_report(output_dir=str(OUT))
    print("     files:", r.get("files"))
    show("export_4d_qa_report", r, r.get("ok") and Path(r["files"]["html"]).is_file())

    r = await tools_4d.bridge.call("delete_timeliner_tasks", {"tasks": [f"C{STAMP}"], "confirm": True})
    show("cleanup CSV tasks", r, r.get("ok") and r["result"]["child_tasks_also_deleted"] == 2)
    print("RESULT=OK" if ok else "RESULT=FAILED")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
