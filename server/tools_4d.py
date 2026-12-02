"""Phase 4 tools: TimeLiner 4D QA - read tasks, find unscheduled geometry, check task links and dates,
create tasks from sets or a schedule CSV, and write a 4D QA report."""

from __future__ import annotations

import csv
import io
from pathlib import Path
from typing import Annotated, Any

from pydantic import BaseModel, Field

from app import DOC_ADDITIVE, DOC_DESTRUCTIVE, READ_ONLY, bridge, mcp
from report import default_report_dir, write_4d_report


class TaskRow(BaseModel):
    """One TimeLiner task to create."""

    name: str
    display_id: str | None = None
    planned_start: Annotated[str | None, Field(description="yyyy-MM-dd unless date_format is given.")] = None
    planned_end: str | None = None
    actual_start: str | None = None
    actual_end: str | None = None
    task_type: Annotated[str | None, Field(description="Construct, Demolish, Temporary or a custom type.")] = None
    set: Annotated[str | None, Field(description="Selection/search set path, name or GUID to attach.")] = None
    parent: Annotated[str | None, Field(description="Parent task: existing task path/index path/GUID/id, or the display_id or name of an earlier row.")] = None


@mcp.tool(annotations=READ_ONLY)
async def list_timeliner_tasks(
    include_counts: Annotated[bool, Field(description="Count attached items per task (slower on big schedules).")] = False,
    leaves_only: bool = False,
    name_contains: str | None = None,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=1000)] = 100,
) -> dict[str, Any]:
    """List TimeLiner tasks (tree order): planned/actual dates, task type, progress, what each task is attached to."""
    return await bridge.call("list_timeliner_tasks", {
        "include_counts": include_counts, "leaves_only": leaves_only, "name_contains": name_contains,
        "offset": offset, "limit": limit,
    }, long_running=True)


@mcp.tool(annotations=READ_ONLY)
async def find_unattached_items(
    scope_item_id: Annotated[str | None, Field(description="Only check under this item (e.g. one model 'm0').")] = None,
    include_disabled_tasks: bool = False,
    summary_depth: Annotated[int, Field(ge=1, le=6, description="Group the summary by this many Selection Tree levels below the file (2 = level > category for Revit).")] = 2,
    summary_limit: Annotated[int, Field(ge=1, le=500)] = 50,
    select_in_navisworks: Annotated[bool, Field(description="Also select the unattached items in Navisworks.")] = False,
    exclude_categories: Annotated[list[str] | None, Field(
        description="Selection Tree branch names to skip (non-physical). Default: MEP centre lines, boundaries, rooms/spaces, lines, levels, grids. Pass [] to count everything.")] = None,
    include_paths: bool = True,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=500)] = 50,
) -> dict[str, Any]:
    """4D completeness: geometry that no (active) TimeLiner task covers, with a summary by level/category and
    the attached percentage. Facts only; whether an item must be scheduled is the planner's decision."""
    return await bridge.call("find_unattached_items", {
        "scope_item_id": scope_item_id, "include_disabled_tasks": include_disabled_tasks,
        "summary_depth": summary_depth, "summary_limit": summary_limit,
        "select_in_navisworks": select_in_navisworks, "include_paths": include_paths, "offset": offset, "limit": limit,
        "exclude_categories": exclude_categories,
    }, long_running=True)


@mcp.tool(annotations=READ_ONLY)
async def check_task_links(
    check_overlaps: Annotated[bool, Field(description="Report geometry attached to more than one leaf task.")] = True,
    report_disabled: bool = True,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=2000)] = 200,
) -> dict[str, Any]:
    """TimeLiner task QA: leaf tasks with nothing attached, attachments that resolve to 0 items (deleted sets),
    missing/unknown task types, missing or reversed dates, children outside their parent's dates, and
    geometry shared by several tasks."""
    return await bridge.call("check_task_links", {
        "check_overlaps": check_overlaps, "report_disabled": report_disabled, "offset": offset, "limit": limit,
    }, long_running=True)


@mcp.tool(annotations=DOC_ADDITIVE)
async def create_tasks_from_sets(
    sets: Annotated[list[str] | None, Field(description="Set paths/names/GUIDs; one task per set, named after the set.")] = None,
    set_folder: Annotated[str | None, Field(description="Or: every set in this Sets-window folder (in order).")] = None,
    task_type: str = "Construct",
    planned_start: Annotated[str | None, Field(description="yyyy-MM-dd; applied to every new task.")] = None,
    planned_end: str | None = None,
    parent_task: Annotated[str | None, Field(description="Existing task to put the new tasks under.")] = None,
    link_sets: Annotated[bool, Field(description="Attach the set itself (follows set changes) instead of a copy of its items.")] = True,
    dry_run: bool = True,
) -> dict[str, Any]:
    """Create one TimeLiner task per selection/search set (e.g. a folder of per-level, per-zone sets).
    Defaults to dry_run; dates can be filled later or with create_tasks_from_csv."""
    names: list[str] = list(sets or [])
    if set_folder:
        res = await bridge.call("list_selection_sets", {"limit": 1000})
        if not res.get("ok"):
            return res
        folder = set_folder.strip("/").lower()
        names += [i["path"] for i in res["result"]["items"]
                  if i.get("kind") in ("search_set", "selection_set") and i["path"].lower().startswith(folder + "/")]
    if not names:
        return {"ok": False, "code": "INVALID_PARAMS", "error": "No sets given or found.",
                "hint": "Pass sets or a set_folder that contains sets (see list_selection_sets)."}
    rows = [{"name": n.rsplit("/", 1)[-1], "set": n, "task_type": task_type,
             "planned_start": planned_start, "planned_end": planned_end} for n in names]
    return await bridge.call("create_timeliner_tasks", {
        "tasks": rows, "parent_task": parent_task, "link_sets": link_sets, "dry_run": dry_run,
        "default_task_type": task_type,
    }, long_running=True)


_CSV_ALIASES = {
    "name": ["name", "task name", "task", "activity name", "description"],
    "display_id": ["display_id", "id", "activity id", "task id", "wbs"],
    "planned_start": ["planned_start", "start", "planned start", "start date"],
    "planned_end": ["planned_end", "end", "finish", "planned end", "planned finish", "end date", "finish date"],
    "actual_start": ["actual_start", "actual start"],
    "actual_end": ["actual_end", "actual end", "actual finish"],
    "task_type": ["task_type", "task type", "type"],
    "set": ["set", "selection set", "search set", "attached"],
    "parent": ["parent", "parent id", "parent_display_id", "parent task"],
}


def _parse_csv(text: str, mapping: dict[str, str] | None) -> tuple[list[dict[str, Any]], dict[str, str], list[str]]:
    sample = text[:4096]
    try:
        dialect = csv.Sniffer().sniff(sample, delimiters=",;\t|")
    except csv.Error:
        dialect = csv.excel
    reader = csv.DictReader(io.StringIO(text), dialect=dialect)
    headers = [h.strip() for h in (reader.fieldnames or [])]
    lower = {h.lower(): h for h in headers}
    used: dict[str, str] = {}
    for field, aliases in _CSV_ALIASES.items():
        if mapping and field in mapping:
            if mapping[field] not in headers:
                raise ValueError(f"column '{mapping[field]}' (for {field}) is not in the CSV header {headers}")
            used[field] = mapping[field]
            continue
        for a in aliases:
            if a in lower:
                used[field] = lower[a]
                break
    if "set" not in used:
        hit = next((h for h in headers if h.lower().endswith(" set") or h.lower().endswith("_set")), None)
        if hit:
            used["set"] = hit
    if "name" not in used:
        raise ValueError(f"no task name column found in {headers}; pass column_map={{'name': '<column>'}}")
    rows, problems = [], []
    for n, raw in enumerate(reader, start=2):
        row = {k.strip() if k else k: (v.strip() if isinstance(v, str) else v) for k, v in raw.items()}
        task = {field: row.get(col) or None for field, col in used.items()}
        if not task.get("name"):
            problems.append(f"line {n}: empty name, skipped")
            continue
        rows.append(task)
    return rows, used, problems


@mcp.tool(annotations=DOC_ADDITIVE)
async def create_tasks_from_csv(
    file_path: Annotated[str | None, Field(description="CSV exported from P6/MS Project/Excel.")] = None,
    csv_text: Annotated[str | None, Field(description="Or the CSV content itself.")] = None,
    column_map: Annotated[dict[str, str] | None, Field(
        description="Our field -> your column, e.g. {'name': 'Activity Name', 'planned_start': 'Start', 'set': 'Zone Set'}. Common headers are detected automatically.")] = None,
    date_format: Annotated[str | None, Field(description=".NET date format if not yyyy-MM-dd, e.g. 'dd/MM/yyyy' or 'dd-MMM-yy'.")] = None,
    default_task_type: str = "Construct",
    parent_task: str | None = None,
    link_sets: bool = True,
    dry_run: bool = True,
) -> dict[str, Any]:
    """Create TimeLiner tasks from schedule rows (name, id, planned/actual dates, task type, the set to attach,
    parent for hierarchy). Defaults to dry_run: validates every row (dates, task types, set names) and creates
    nothing if any row has an error. For live sync with P6/MSP use TimeLiner Data Sources instead."""
    if (file_path is None) == (csv_text is None):
        return {"ok": False, "code": "INVALID_PARAMS", "error": "Pass exactly one of file_path or csv_text."}
    if file_path:
        try:
            csv_text = Path(file_path).read_text(encoding="utf-8-sig")
        except UnicodeDecodeError:
            csv_text = Path(file_path).read_text(encoding="cp1252")
        except OSError as exc:
            return {"ok": False, "code": "NOT_FOUND", "error": f"Could not read {file_path}: {exc}"}
    try:
        rows, used, problems = _parse_csv(csv_text or "", column_map)
    except ValueError as exc:
        return {"ok": False, "code": "INVALID_CSV", "error": str(exc)}
    if not rows:
        return {"ok": False, "code": "INVALID_CSV", "error": "The CSV has no task rows.", "hint": "; ".join(problems[:5])}
    res = await bridge.call("create_timeliner_tasks", {
        "tasks": rows, "date_format": date_format, "default_task_type": default_task_type,
        "parent_task": parent_task, "link_sets": link_sets, "dry_run": dry_run,
    }, long_running=True)
    if res.get("ok"):
        res["result"]["csv_columns_used"] = used
        res["result"]["csv_rows"] = len(rows)
        if problems:
            res["result"]["csv_skipped"] = problems[:50]
    return res


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def delete_timeliner_tasks(
    tasks: Annotated[list[str], Field(description="Task paths ('Phase 1/Slab L2'), index paths ('0/3'), GUIDs or display ids.")],
    confirm: Annotated[bool, Field(description="True only after the user explicitly agreed.")] = False,
) -> dict[str, Any]:
    """Delete TimeLiner tasks (and their child tasks). Requires confirm=true after user approval."""
    return await bridge.call("delete_timeliner_tasks", {"tasks": tasks, "confirm": confirm})


@mcp.tool(annotations=READ_ONLY)
async def list_timeliner_data_sources() -> dict[str, Any]:
    """TimeLiner data sources (P6, MS Project, CSV...): provider, project, last sync, field mapping, linked task count."""
    return await bridge.call("list_timeliner_data_sources")


@mcp.tool(annotations=DOC_ADDITIVE)
async def export_4d_qa_report(
    output_dir: Annotated[str | None, Field(description="Folder for the files; default Documents\\NavisworksMcp\\reports.")] = None,
    summary_depth: Annotated[int, Field(ge=1, le=6)] = 2,
    max_unattached_rows: Annotated[int, Field(ge=0, le=20000)] = 2000,
) -> dict[str, Any]:
    """Write a 4D QA report (HTML + CSV): task link/date issues and model geometry that no task schedules.
    Reads only; the model and schedule are not changed."""
    tasks = await bridge.call("list_timeliner_tasks", {"limit": 1000, "include_counts": True}, long_running=True)
    if not tasks.get("ok"):
        return tasks
    links = await bridge.call("check_task_links", {"limit": 2000}, long_running=True)
    if not links.get("ok"):
        return links
    unattached_rows: list[dict[str, Any]] = []
    first = None
    offset = 0
    while True:
        page = await bridge.call("find_unattached_items", {
            "summary_depth": summary_depth, "offset": offset, "limit": 500, "summary_limit": 200,
        }, long_running=True)
        if not page.get("ok"):
            return page
        res = page["result"]
        first = first or res
        unattached_rows += res.get("items", [])
        offset += 500
        if not res.get("has_more") or len(unattached_rows) >= max_unattached_rows:
            break
    status = await bridge.call("get_session_status")
    title = (status.get("result") or {}).get("document", {}).get("title") if status.get("ok") else None
    out = Path(output_dir) if output_dir else default_report_dir()
    try:
        paths = write_4d_report(Path(title).stem if title else "model", tasks["result"], links["result"], first, unattached_rows[:max_unattached_rows], out)
    except OSError as exc:
        return {"ok": False, "code": "WRITE_FAILED", "error": f"Could not write the report: {exc}"}
    return {
        "ok": True, "files": paths,
        "task_count": tasks["result"].get("task_total"),
        "issue_counts": links["result"].get("issue_counts"),
        "geometry_items": first.get("geometry_items"), "unattached_items": first.get("unattached_items"),
        "attached_percent": first.get("attached_percent"),
    }
