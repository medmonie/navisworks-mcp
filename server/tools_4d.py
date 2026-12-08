"""Phase 4 tools: TimeLiner 4D QA - read tasks, find unscheduled geometry, check task links and dates,
create tasks from sets or a schedule CSV, and write a 4D QA report."""

from __future__ import annotations

import csv
import io
import locale
from pathlib import Path
from typing import Annotated, Any

from pydantic import Field

from app import DOC_ADDITIVE, DOC_DESTRUCTIVE, READ_ONLY, VIEW_STATE, bridge, mcp
from paths import check_path
from report import default_report_dir, write_4d_report


MAX_CSV_FILE_BYTES = 16 * 1024 * 1024
MAX_TASKS_PER_CALL = 2000          # the plugin's limit in create_timeliner_tasks
SET_PAGE = 1000                    # list_selection_sets page size (the plugin's maximum)
MAX_PAGES = 200                    # upper bound on any server-side pagination loop


def _read_schedule_file(path: Path, encoding: str | None) -> tuple[str, str]:
    """Text of a schedule CSV and the encoding that read it.

    Excel's "CSV (Comma delimited)" is written in the PC's ANSI code page (cp1256 on Arabic Windows, cp1252 on
    Western), "CSV UTF-8" has a BOM, and "Unicode Text" is UTF-16. A wrong guess does not fail, it silently turns
    task names into mojibake, so: a BOM decides; else strict UTF-8; else this PC's ANSI code page; cp1252 last.
    Raises OSError (cannot read) or ValueError (too big / undecodable).
    """
    if path.stat().st_size > MAX_CSV_FILE_BYTES:
        raise ValueError(f"the file is larger than {MAX_CSV_FILE_BYTES // (1024 * 1024)} MB")
    raw = path.read_bytes()
    if encoding:
        try:
            return raw.decode(encoding), encoding
        except LookupError:
            raise ValueError(f"unknown encoding '{encoding}'") from None
        except UnicodeDecodeError as exc:
            raise ValueError(f"the file is not valid {encoding} ({exc.reason} at byte {exc.start})") from None
    if raw.startswith(b"\xef\xbb\xbf"):
        candidates = ["utf-8-sig"]
    elif raw.startswith((b"\xff\xfe", b"\xfe\xff")):
        candidates = ["utf-16"]
    else:
        candidates = ["utf-8"]
        ansi = locale.getpreferredencoding(False)
        if ansi and ansi.lower().replace("-", "") not in ("utf8", "cp65001"):
            candidates.append(ansi)
        candidates.append("cp1252")
    for name in candidates:
        try:
            return raw.decode(name), name
        except (UnicodeDecodeError, LookupError):
            continue
    raise ValueError("could not decode the file as " + ", ".join(candidates) + "; pass encoding (e.g. 'cp1256')")


def _split_path(path: str) -> list[str]:
    """Segments of a set/task path; '\\/' is a '/' inside a name (audit M11), '\\\\' a backslash."""
    parts, cur, i = [], [], 0
    while i < len(path):
        c = path[i]
        if c == "\\" and i + 1 < len(path):
            cur.append(path[i + 1]); i += 2; continue
        if c == "/":
            parts.append("".join(cur).strip()); cur = []
        else:
            cur.append(c)
        i += 1
    parts.append("".join(cur).strip())
    return [p for p in parts if p]


def _escape(name: str) -> str:
    return name.replace("\\", "\\\\").replace("/", "\\/")


def _last_segment(path: str) -> str:
    parts = _split_path(path)
    return parts[-1] if parts else path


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


@mcp.tool(annotations=VIEW_STATE)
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
        folder = "/".join(_escape(x) for x in _split_path(set_folder)).lower()
        offset = 0
        for _ in range(MAX_PAGES):
            res = await bridge.call("list_selection_sets", {"limit": SET_PAGE, "offset": offset})
            if not res.get("ok"):
                return res
            page = res.get("result") or {}
            items = page.get("items") or []
            names += [i["path"] for i in items
                      if i.get("kind") in ("search_set", "selection_set")
                      and isinstance(i.get("path"), str) and i["path"].lower().startswith(folder + "/")]
            offset += SET_PAGE
            if not page.get("has_more") or not items:
                break
    if not names:
        return {"ok": False, "code": "INVALID_PARAMS", "error": "No sets given or found.",
                "hint": "Pass sets or a set_folder that contains sets (see list_selection_sets)."}
    if len(names) > MAX_TASKS_PER_CALL:
        return {"ok": False, "code": "TOO_MANY_TASKS",
                "error": f"{len(names)} sets would create {len(names)} tasks; the limit is {MAX_TASKS_PER_CALL} per call.",
                "hint": "Use a narrower set_folder or pass sets in batches."}
    rows = [{"name": _last_segment(n), "set": n, "task_type": task_type,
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
    if mapping:
        unknown = sorted(set(mapping) - set(_CSV_ALIASES))
        if unknown:
            raise ValueError(f"unknown column_map field(s) {unknown}; valid fields are {sorted(_CSV_ALIASES)}")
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
    encoding: Annotated[str | None, Field(
        description="Encoding of file_path, e.g. 'cp1256' or 'utf-16'. Default: detected (BOM, UTF-8, then this PC's ANSI code page).")] = None,
) -> dict[str, Any]:
    """Create TimeLiner tasks from schedule rows (name, id, planned/actual dates, task type, the set to attach,
    parent for hierarchy). Defaults to dry_run: validates every row (dates, task types, set names) and creates
    nothing if any row has an error. For live sync with P6/MSP use TimeLiner Data Sources instead."""
    if file_path is not None and not file_path.strip():
        file_path = None
    if (file_path is None) == (csv_text is None):
        return {"ok": False, "code": "INVALID_PARAMS", "error": "Pass exactly one of file_path or csv_text."}
    used_encoding: str | None = None
    if file_path is not None:
        try:
            src, denied = await check_path(bridge, file_path, "create_tasks_from_csv file_path")
            if denied:
                return denied
            csv_text, used_encoding = _read_schedule_file(src, encoding)
        except OSError as exc:
            return {"ok": False, "code": "NOT_FOUND", "error": f"Could not read {file_path}: {exc}"}
        except ValueError as exc:
            return {"ok": False, "code": "INVALID_CSV", "error": f"Could not read {file_path}: {exc}."}
    try:
        rows, used, problems = _parse_csv((csv_text or "").lstrip("\ufeff"), column_map)
    except (ValueError, csv.Error) as exc:
        return {"ok": False, "code": "INVALID_CSV", "error": str(exc)}
    if not rows:
        return {"ok": False, "code": "INVALID_CSV", "error": "The CSV has no task rows.", "hint": "; ".join(problems[:5])}
    if len(rows) > MAX_TASKS_PER_CALL:
        return {"ok": False, "code": "TOO_MANY_TASKS",
                "error": f"The CSV has {len(rows)} task rows; the limit is {MAX_TASKS_PER_CALL} per call.",
                "hint": "Split the schedule (e.g. by WBS or phase) and import the parts in order, parents first; "
                        "or link the schedule with a TimeLiner Data Source."}
    res = await bridge.call("create_timeliner_tasks", {
        "tasks": rows, "date_format": date_format, "default_task_type": default_task_type,
        "parent_task": parent_task, "link_sets": link_sets, "dry_run": dry_run,
    }, long_running=True)
    if res.get("ok"):
        res["result"]["csv_columns_used"] = used
        res["result"]["csv_rows"] = len(rows)
        if used_encoding:
            res["result"]["csv_encoding"] = used_encoding
        if problems:
            res["result"]["csv_skipped"] = problems[:50]
    return res


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def delete_timeliner_tasks(
    tasks: Annotated[list[str], Field(description="Task paths ('Phase 1/Slab L2'), index paths ('0/3'), GUIDs or display ids.")],
    dry_run: Annotated[bool, Field(description="Only list what would be deleted (tasks, child tasks, not found).")] = False,
    confirm: Annotated[bool, Field(description="True only after the user explicitly agreed.")] = False,
) -> dict[str, Any]:
    """Delete TimeLiner tasks (and their child tasks). Run with dry_run=true first and show the user the list;
    deleting requires confirm=true after user approval."""
    return await bridge.call("delete_timeliner_tasks", {"tasks": tasks, "dry_run": dry_run, "confirm": confirm})


@mcp.tool(annotations=READ_ONLY)
async def list_timeliner_data_sources() -> dict[str, Any]:
    """TimeLiner data sources (P6, MS Project, CSV...): provider, project, last sync, field mapping, linked task count."""
    return await bridge.call("list_timeliner_data_sources")


async def _all_pages(method: str, params: dict[str, Any], list_key: str, page_size: int,
                     max_pages: int = MAX_PAGES) -> dict[str, Any]:
    """Calls a paged bridge method until has_more is false; returns the first reply with the full list."""
    first: dict[str, Any] | None = None
    rows: list[Any] = []
    for page_no in range(max(1, max_pages)):
        page = await bridge.call(method, {**params, "limit": page_size, "offset": page_no * page_size}, long_running=True)
        if not page.get("ok"):
            return page
        res = page.get("result") or {}
        first = first or page
        got = res.get(list_key) or []
        rows += got
        if not res.get("has_more") or not got:
            break
    if first is None or not isinstance(first.get("result"), dict):
        return {"ok": False, "code": "BRIDGE_ERROR", "error": f"No valid page returned from '{method}'."}
    first["result"][list_key] = rows
    return first


@mcp.tool(annotations=DOC_ADDITIVE)
async def export_4d_qa_report(
    output_dir: Annotated[str | None, Field(description="Folder for the files; default Documents\\NavisworksMcp\\reports.")] = None,
    summary_depth: Annotated[int, Field(ge=1, le=6)] = 2,
    max_unattached_rows: Annotated[int, Field(ge=0, le=20000)] = 2000,
) -> dict[str, Any]:
    """Write a 4D QA report (HTML + CSV): task link/date issues and model geometry that no task schedules.
    Reads only; the model and schedule are not changed."""
    tasks = await _all_pages("list_timeliner_tasks", {"include_counts": True}, "tasks", 1000)
    if not tasks.get("ok"):
        return tasks
    links = await _all_pages("check_task_links", {}, "issues", 2000)
    if not links.get("ok"):
        return links
    unattached_rows: list[dict[str, Any]] = []
    first: dict[str, Any] | None = None
    offset = 0
    for _ in range(MAX_PAGES):
        page = await bridge.call("find_unattached_items", {
            "summary_depth": summary_depth, "offset": offset, "limit": 500, "summary_limit": 200,
        }, long_running=True)
        if not page.get("ok"):
            return page
        res = page.get("result") or {}
        first = first or res
        items = res.get("items") or []
        unattached_rows += items
        offset += 500
        if not res.get("has_more") or not items or len(unattached_rows) >= max_unattached_rows:
            break
    first = first or {}
    status = await bridge.call("get_session_status")
    title = (status.get("result") or {}).get("document", {}).get("title") if status.get("ok") else None
    if output_dir:
        out, denied = await check_path(bridge, output_dir, "export_4d_qa_report output_dir")
        if denied:
            return denied
    else:
        out = default_report_dir()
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
        "unscheduled_rows_written": min(len(unattached_rows), max_unattached_rows),
        "unscheduled_rows_truncated": (first.get("unattached_items") or 0) > max_unattached_rows,
    }
