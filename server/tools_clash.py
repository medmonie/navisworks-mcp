"""Phase 2 tools: AND/OR search, set management, clash test authoring, result triage, grouping, reports."""

from __future__ import annotations

import base64
import shutil
import tempfile
from pathlib import Path
from typing import Annotated, Any, Literal

from pydantic import BaseModel, Field

from paths import check_path
from report import default_report_dir, write_reports
from app import (
    DOC_ADDITIVE, DOC_DESTRUCTIVE, READ_ONLY, ClashStatus, Condition, ConditionGroups, PropertyFilter, PropertyRef, _dump,
    _groups, _targets, bridge, mcp,
)

ClashTestType = Literal["hard", "hard_conservative", "clearance", "duplicate"]


class ClashSide(BaseModel):
    """One side of a clash test: a saved set (preferred, stays live) or explicit targets."""

    set: str | None = Field(None, description="Selection/search set path ('MEP/Ducts'), name or GUID. Preferred: the test follows the set.")
    item_ids: list[str] | None = None
    instance_guids: list[str] | None = None
    filter: PropertyFilter | None = None
    condition_groups: list[list[Condition]] | None = Field(None, description="OR of AND-groups of {category, property, operator, value}.")


class GroupProperty(BaseModel):
    side: Literal["item1", "item2"] = "item1"
    category: str
    property: str
    match_by: Literal["display_name", "internal_name"] = "display_name"


def _side(s: ClashSide | None) -> dict[str, Any] | None:
    return s.model_dump(exclude_none=True) if s else None


def _set_ref(guid: str | None, path: str | None, name: str | None) -> dict[str, Any]:
    return {"guid": guid, "path": path, "name": name}


# ======================================================================== search & sets

REPORT_PAGE = 2000
MAX_REPORT_PAGES = 200


def _load_images(page: dict[str, Any]) -> None:
    """Read snapshot files the plugin wrote to %TEMP%\\NavisworksMcp\\report-* into the rows, then delete them."""
    folder = page.pop("image_folder", None)
    if not isinstance(folder, str):
        return
    root = (Path(tempfile.gettempdir()) / "NavisworksMcp").resolve()
    fdir: Path | None = None
    try:
        fdir = Path(folder).resolve()
        if fdir.parent != root or not fdir.name.startswith("report-"):
            return
        for row in page.get("results") or []:
            f = row.pop("image_file", None)
            if isinstance(f, str):
                fp = Path(f).resolve()
                if fp.parent == fdir:
                    try:
                        row["image_base64"] = base64.b64encode(fp.read_bytes()).decode("ascii")
                    except OSError as exc:
                        page["image_error"] = page.get("image_error") or f"Could not read snapshot file: {exc}"
    finally:
        if fdir is not None and fdir.parent == root and fdir.name.startswith("report-"):
            shutil.rmtree(fdir, ignore_errors=True)


@mcp.tool(annotations=READ_ONLY)
async def find_items(
    condition_groups: ConditionGroups = None,
    conditions: Annotated[list[Condition] | None, Field(description="Shortcut for a single AND-group.")] = None,
    scope_item_id: str | None = None,
    geometry_only: bool = False,
    prune_below_match: Annotated[bool, Field(description="Return the top-most match only (Navisworks default). Ignored with geometry_only.")] = True,
    return_properties: Annotated[list[PropertyRef] | None, Field(max_length=10, description="Property values to include per match.")] = None,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=500)] = 50,
    include_paths: bool = True,
) -> dict[str, Any]:
    """Multi-condition search: OR between groups, AND inside each group. E.g. walls on Level 3 OR
    any element with 'Fire Rating' missing. Paginated."""
    return await bridge.call("find_items", {
        "condition_groups": _groups(condition_groups), "conditions": [c.model_dump(exclude_none=True) for c in conditions] if conditions else None,
        "scope_item_id": scope_item_id,
        "geometry_only": geometry_only, "prune_below_match": prune_below_match,
        "return_properties": [p.model_dump() for p in return_properties] if return_properties else None,
        "offset": offset, "limit": limit, "include_paths": include_paths,
    })


@mcp.tool(annotations=DOC_ADDITIVE)
async def create_selection_set(
    name: str,
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    folder: str | None = None,
    create_folder: bool = True,
    dry_run: bool = False,
    max_targets: Annotated[int | None, Field(ge=1, le=5_000_000, description="Override the target count cap (default 200,000).")] = None,
) -> dict[str, Any]:
    """Save a static selection set (fixed list of items) in the Sets window. Never overwrites."""
    return await bridge.call("create_selection_set", {
        "name": name, **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "folder": folder, "create_folder": create_folder, "dry_run": dry_run, "max_targets": max_targets,
    })


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def rename_set(
    new_name: str,
    guid: str | None = None,
    path: str | None = None,
    name: str | None = None,
) -> dict[str, Any]:
    """Rename a selection set, search set or folder in the Sets window."""
    return await bridge.call("rename_set", {**_set_ref(guid, path, name), "new_name": new_name})


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def move_set(
    target_folder: Annotated[str | None, Field(description="Destination folder path; omit for the top level.")] = None,
    guid: str | None = None,
    path: str | None = None,
    name: str | None = None,
    create_folder: bool = True,
) -> dict[str, Any]:
    """Move a set or folder into another folder of the Sets window."""
    return await bridge.call("move_set", {**_set_ref(guid, path, name), "target_folder": target_folder,
                                          "create_folder": create_folder})


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def delete_set(
    guid: str | None = None,
    path: str | None = None,
    name: str | None = None,
    confirm: Annotated[bool, Field(description="True only after the user explicitly agreed.")] = False,
) -> dict[str, Any]:
    """Delete a set or a folder (with everything inside). Requires confirm=true after user approval."""
    return await bridge.call("delete_set", {**_set_ref(guid, path, name), "confirm": confirm})


# ======================================================================== clash tests

@mcp.tool(annotations=DOC_ADDITIVE)
async def create_clash_test(
    name: str,
    selection_a: ClashSide,
    selection_b: ClashSide,
    test_type: ClashTestType = "hard",
    tolerance: Annotated[float | None, Field(ge=0, description="Same units as get_clash_tests reports for existing tests.")] = None,
    link_sets: Annotated[bool, Field(description="Keep the test linked to the sets (updates when sets change).")] = True,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Create a Clash Detective test from saved sets or explicit targets. Does not run it."""
    return await bridge.call("create_clash_test", {
        "name": name, "selection_a": _side(selection_a), "selection_b": _side(selection_b),
        "test_type": test_type, "tolerance": tolerance, "link_sets": link_sets, "dry_run": dry_run,
    })


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def update_clash_test(
    test_name: str | None = None,
    test_guid: str | None = None,
    new_name: str | None = None,
    test_type: ClashTestType | None = None,
    tolerance: Annotated[float | None, Field(ge=0)] = None,
    selection_a: ClashSide | None = None,
    selection_b: ClashSide | None = None,
    link_sets: bool = True,
) -> dict[str, Any]:
    """Rename a test or change its type, tolerance or selections. Existing results become out of date."""
    return await bridge.call("update_clash_test", {
        "test_name": test_name, "test_guid": test_guid, "new_name": new_name, "test_type": test_type,
        "tolerance": tolerance, "selection_a": _side(selection_a), "selection_b": _side(selection_b),
        "link_sets": link_sets,
    })


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def delete_clash_test(
    test_name: str | None = None,
    test_guid: str | None = None,
    confirm: Annotated[bool, Field(description="True only after the user explicitly agreed.")] = False,
) -> dict[str, Any]:
    """Delete a clash test and all its results. Requires confirm=true after user approval."""
    return await bridge.call("delete_clash_test", {"test_name": test_name, "test_guid": test_guid, "confirm": confirm})


# ======================================================================== results

@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def update_clash_results(
    test_name: str | None = None,
    test_guid: str | None = None,
    result_guids: list[str] | None = None,
    result_names: Annotated[list[str] | None, Field(description="e.g. ['Clash1', 'Clash7'].")] = None,
    statuses: Annotated[list[ClashStatus] | None, Field(description="Select results currently in these statuses.")] = None,
    group: Annotated[str | None, Field(description="Select results inside this result group.")] = None,
    all_results: bool = False,
    set_status: ClashStatus | None = None,
    assigned_to: str | None = None,
    description: str | None = None,
    comment: Annotated[str | None, Field(description="Appended as a new comment.")] = None,
    max_results: Annotated[int, Field(ge=1, le=20000)] = 1000,
    dry_run: bool = True,
    confirm: bool = False,
) -> dict[str, Any]:
    """Bulk triage: set status, assignee, description and/or add a comment on selected clash results.
    Defaults to dry_run; to apply, call with dry_run=false and confirm=true after the user approves."""
    return await bridge.call("update_clash_results", {
        "test_name": test_name, "test_guid": test_guid, "result_guids": result_guids, "result_names": result_names,
        "statuses": statuses, "group": group, "all_results": all_results or None, "set_status": set_status,
        "assigned_to": assigned_to, "description": description, "comment": comment, "max_results": max_results,
        "dry_run": dry_run, "confirm": confirm,
    }, long_running=True)


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def group_clash_results(
    by: Annotated[Literal["level", "grid", "level_grid", "model_pair", "item1_model", "item2_model",
                          "property", "status", "assigned_to", "none"],
                  Field(description="'none' removes all groups.")] = "level",
    test_name: str | None = None,
    test_guid: str | None = None,
    property: Annotated[GroupProperty | None, Field(description="For by='property', e.g. item1 Element > System Type.")] = None,
    prefix: Annotated[str | None, Field(description="Prefix for group names, e.g. 'L-'.")] = None,
    unassigned_group: Annotated[str | None, Field(description="Group name for results without a key; omit to leave them ungrouped.")] = None,
    dry_run: bool = True,
    confirm: bool = False,
) -> dict[str, Any]:
    """Regroup a test's results by level, grid, model pair, property, status or assignee (replaces existing
    groups; statuses, assignees and comments are kept). Defaults to dry_run."""
    return await bridge.call("group_clash_results", {
        "test_name": test_name, "test_guid": test_guid, "by": by, "property": _dump(property),
        "prefix": prefix, "unassigned_group": unassigned_group, "dry_run": dry_run, "confirm": confirm,
    }, long_running=True)


@mcp.tool(annotations=DOC_ADDITIVE)
async def export_clash_report(
    test_name: str | None = None,
    test_guid: str | None = None,
    statuses: list[ClashStatus] | None = None,
    formats: Annotated[list[Literal["html", "csv"]], Field(min_length=1)] = ["html", "csv"],  # noqa: B006
    include_images: Annotated[bool, Field(description="Snapshot per result.")] = True,
    image_mode: Annotated[Literal["framed", "native"], Field(
        description="framed: section box + zoom on the two items, Item 1 red / Item 2 green (default). native: Clash Detective's own result image.")] = "framed",
    max_images: Annotated[int, Field(ge=0, le=200)] = 30,
    image_width: Annotated[int, Field(ge=200, le=1600, description="Snapshot width in pixels.")] = 800,
    image_height: Annotated[int, Field(ge=150, le=1200, description="Snapshot height in pixels.")] = 500,
    max_results: Annotated[int, Field(ge=1, le=20000)] = 2000,
    output_dir: Annotated[str | None, Field(description="Folder for the files; default Documents\\NavisworksMcp\\reports.")] = None,
) -> dict[str, Any]:
    """Write an HTML report (with snapshots) and/or CSV for one clash test to disk and return the file paths.
    Each clash names the Revit/IFC element behind its geometry (type, category, element ID, source file).
    The user's view, sectioning and colours are restored afterwards; temporary colour/transparency overrides the user
    had put on the clashing items themselves are reset (Navisworks cannot read them back to restore)."""
    # Rows come in pages and snapshots as temp files, so no single reply carries thousands of rows and
    # hundreds of base64 images (audit M14). Only the first page captures images (max_images <= 200).
    data: dict[str, Any] | None = None
    offset = 0
    for _ in range(MAX_REPORT_PAGES):
        res = await bridge.call("get_clash_report_data", {
            "test_name": test_name, "test_guid": test_guid, "statuses": statuses,
            "include_images": include_images and offset == 0, "max_images": max_images, "max_results": max_results,
            "image_width": image_width, "image_height": image_height,
            "image_mode": image_mode, "image_output": "files", "offset": offset, "limit": REPORT_PAGE,
        }, long_running=True)
        if not res.get("ok"):
            return res
        page = res.get("result") or {}
        _load_images(page)
        page_rows = page.get("results") or []
        if data is None:
            data = page
            data["results"] = list(page_rows)
        else:
            data["results"].extend(page_rows)
        offset += len(page_rows)
        if not page.get("has_more") or not page_rows or offset >= max_results:
            break
    if data is None:
        return {"ok": False, "code": "BRIDGE_ERROR", "error": "The bridge returned no report data."}
    data["result_count"] = len(data.get("results") or [])
    if output_dir:
        out, denied = await check_path(bridge, output_dir, "export_clash_report output_dir")
        if denied:
            return denied
    else:
        out = default_report_dir()
    try:
        paths = write_reports(data, list(formats), out)
    except OSError as exc:
        return {"ok": False, "code": "WRITE_FAILED", "error": f"Could not write the report: {exc}",
                "hint": "Pass an output_dir you can write to."}
    return {
        "ok": True,
        "files": paths,
        "test": data.get("test"),
        "result_count": data.get("result_count"),
        "truncated": data.get("truncated"),
        "images_captured": data.get("images_captured"),
        "image_error": data.get("image_error"),
    }
