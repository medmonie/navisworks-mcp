"""v1.0 core tools: session, tree and properties, selection and visibility, viewpoints, sets, clash read/run."""

from __future__ import annotations

from typing import Annotated, Any, Literal

from pydantic import Field

import catalog
from app import (
    DOC_ADDITIVE, DOC_DESTRUCTIVE, READ_ONLY, RGB, VIEW_STATE, ClashStatus, ConditionGroups, FindOperator, MatchBy,
    PropertyFilter, SearchSetCondition, _dump, _groups, _targets, bridge, mcp,
)


# ======================================================================== session

@mcp.tool(annotations=READ_ONLY)
async def ping() -> dict[str, Any]:
    """Health check. Reports exactly what is wrong if Navisworks is closed, the plugin is not loaded,
    the bridge is stopped, a modal dialog is blocking, or no document is open. Call this first."""
    health = await bridge.health()
    if not health.get("ok"):
        health["status"] = health.get("code", "unreachable").lower()
        return health
    info = health.get("result", {})
    out: dict[str, Any] = {"ok": True, "bridge": info, "mcp_server_version": catalog.BRIDGE_VERSION}
    if info.get("modal_dialog_open"):
        out.update(status="modal_dialog_open",
                   hint="A dialog is open in Navisworks; ask the user to close it before using other tools.")
        return out
    state = await bridge.call("get_document_state", timeout_s=8)
    if not state.get("ok"):
        out.update(status="ui_busy" if state.get("code") in ("UI_THREAD_TIMEOUT", "CLIENT_TIMEOUT", "BRIDGE_BUSY") else state.get("code", "error").lower(),
                   error=state.get("error"), hint=state.get("hint"))
        return out
    doc = state.get("result") or {}
    out["document"] = doc
    if not doc.get("has_document"):
        out.update(status="no_document", hint="Navisworks is running but no model is open. Ask the user to open an .nwd/.nwf.")
    else:
        out["status"] = "ready"
    return out


@mcp.tool(annotations=READ_ONLY)
async def get_session_status() -> dict[str, Any]:
    """Navisworks version, active document title / file path / units, appended models (with ids m0, m1, ...),
    current selection count and number of clash tests."""
    return await bridge.call("get_session_status")


# ======================================================================== tree & properties

@mcp.tool(annotations=READ_ONLY)
async def get_model_hierarchy(
    root_item_id: Annotated[str | None, Field(description="Start below this item id (e.g. 'm0/2'). Omit to start at the appended models.")] = None,
    max_depth: Annotated[int, Field(ge=0, le=12, description="Levels to expand below the start node.")] = 2,
    max_items: Annotated[int, Field(ge=1, le=2000, description="Total node budget for the response.")] = 200,
    max_children_per_node: Annotated[int, Field(ge=1, le=1000)] = 50,
) -> dict[str, Any]:
    """Selection Tree (models > layers/files > items) with child counts. Capped so large federated models never
    overflow context; when 'truncated' is true, drill down with root_item_id."""
    return await bridge.call("get_model_hierarchy", {
        "root_item_id": root_item_id, "max_depth": max_depth,
        "max_items": max_items, "max_children_per_node": max_children_per_node,
    })


@mcp.tool(annotations=READ_ONLY)
async def find_items_by_property(
    category: Annotated[str, Field(description="Property category as shown in the Properties panel, e.g. 'Element'.")],
    property: Annotated[str | None, Field(description="Property name, e.g. 'Category'. Optional for exists/missing.")] = None,
    operator: FindOperator = "equals",
    value: Annotated[str | None, Field(description="Value to compare (not needed for exists/missing).")] = None,
    match_by: MatchBy = "display_name",
    case_sensitive: bool = False,
    geometry_only: Annotated[bool, Field(description="Return geometry items only (the leaves that are drawn).")] = False,
    prune_below_match: Annotated[bool, Field(description="Return the top-most match only (Navisworks default). Ignored with geometry_only.")] = True,
    scope_item_id: Annotated[str | None, Field(description="Restrict the search to this subtree, e.g. 'm1'.")] = None,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=500)] = 50,
    include_paths: bool = True,
) -> dict[str, Any]:
    """Find model items by a property condition. Returns total count plus a page of matches (id, GUID, name,
    class, display path and the matched property value). Use next_offset to page."""
    return await bridge.call("find_items_by_property", {
        "category": category, "property": property, "operator": operator, "value": value,
        "match_by": match_by, "case_sensitive": case_sensitive, "geometry_only": geometry_only,
        "prune_below_match": prune_below_match, "scope_item_id": scope_item_id, "offset": offset, "limit": limit, "include_paths": include_paths,
    })


@mcp.tool(annotations=READ_ONLY)
async def get_selected_items_properties(
    max_items: Annotated[int, Field(ge=1, le=100)] = 10,
    categories: Annotated[list[str] | None, Field(description="Only these property categories (display or internal names).")] = None,
    max_properties_per_item: Annotated[int, Field(ge=1, le=5000)] = 300,
    include_internal_names: bool = False,
    max_value_chars: Annotated[int, Field(ge=20, le=20000, description="Longer property values are cut to this length.")] = 500,
) -> dict[str, Any]:
    """All property categories and values of the items currently selected in Navisworks (capped)."""
    return await bridge.call("get_selected_items_properties", {
        "max_items": max_items, "categories": categories,
        "max_properties_per_item": max_properties_per_item, "include_internal_names": include_internal_names,
        "max_value_chars": max_value_chars,
    })


@mcp.tool(annotations=READ_ONLY)
async def get_item_properties(
    item_ids: Annotated[list[str], Field(min_length=1, max_length=100, description="Item ids such as clash item1/item2 ids.")],
    categories: list[str] | None = None,
    max_properties_per_item: Annotated[int, Field(ge=1, le=5000)] = 300,
    include_internal_names: bool = False,
    max_value_chars: Annotated[int, Field(ge=20, le=20000, description="Longer property values are cut to this length.")] = 500,
) -> dict[str, Any]:
    """Properties of specific items by id, without changing the user's selection."""
    return await bridge.call("get_item_properties", {
        "item_ids": item_ids, "max_items": len(item_ids), "categories": categories,
        "max_properties_per_item": max_properties_per_item, "include_internal_names": include_internal_names,
        "max_value_chars": max_value_chars,
    })


# ======================================================================== selection & visibility

@mcp.tool(annotations=VIEW_STATE)
async def select_items(
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: Annotated[PropertyFilter | None, Field(description="Select everything matching this property filter.")] = None,
    condition_groups: ConditionGroups = None,
    mode: Literal["replace", "add", "remove", "clear"] = "replace",
    zoom_to: Annotated[bool, Field(description="Zoom the current view to the targets.")] = False,
    max_targets: Annotated[int | None, Field(ge=1, le=5_000_000, description="Override the target count cap (default 100,000).")] = None,
) -> dict[str, Any]:
    """Change the current selection in Navisworks by item ids, InstanceGuids and/or a property filter."""
    return await bridge.call("select_items", {
        "item_ids": item_ids, "instance_guids": instance_guids, "filter": _dump(filter),
        "condition_groups": _groups(condition_groups), "mode": mode, "zoom_to": zoom_to,
        "max_targets": max_targets,
    })


@mcp.tool(annotations=VIEW_STATE)
async def set_visibility_and_override(
    action: Annotated[
        Literal["hide", "unhide", "isolate", "unhide_all", "override_color", "override_transparency",
                "reset_appearance", "reset_all_appearance"],
        Field(description="unhide_all and reset_all_appearance need no targets."),
    ],
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    color_hex: Annotated[str | None, Field(pattern=r"^#?[0-9A-Fa-f]{6}$", description="For override_color, e.g. '#FF0000'.")] = None,
    color: Annotated[RGB | None, Field(description="Alternative to color_hex.")] = None,
    transparency: Annotated[float | None, Field(ge=0, le=100, description="Percent, for override_transparency.")] = None,
    max_targets: Annotated[int | None, Field(ge=1, le=5_000_000, description="Override the target count cap (default 200,000).")] = None,
) -> dict[str, Any]:
    """Hide, unhide, isolate, or apply colour/transparency overrides to target items (view state only;
    persists in the file only if the user saves). isolate replaces the user's current hidden items (it hides
    everything else and unhides the targets); unhide_all clears all hiding. Tell the user before isolating if they
    may have hidden items on purpose."""
    return await bridge.call("set_visibility_and_override", {
        "action": action, **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "color_hex": color_hex, "color": _dump(color), "transparency": transparency, "max_targets": max_targets,
    })


# ======================================================================== viewpoints

@mcp.tool(annotations=READ_ONLY)
async def list_saved_viewpoints(
    folder: Annotated[str | None, Field(description="Only items under this folder path, e.g. 'Coordination/Level 2'.")] = None,
    viewpoints_only: bool = False,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=1000)] = 200,
) -> dict[str, Any]:
    """Saved viewpoints, folders and animations with paths and GUIDs; marks the current one."""
    return await bridge.call("list_saved_viewpoints", {
        "folder": folder, "viewpoints_only": viewpoints_only, "offset": offset, "limit": limit,
    })


@mcp.tool(annotations=VIEW_STATE)
async def activate_saved_viewpoint(
    guid: str | None = None,
    path: Annotated[str | None, Field(description="Full path, e.g. 'Coordination/Level 2/Corridor'.")] = None,
    name: Annotated[str | None, Field(description="Viewpoint name; must be unique.")] = None,
) -> dict[str, Any]:
    """Switch the active camera to a saved viewpoint (also applies hide/override states saved with it)."""
    return await bridge.call("activate_saved_viewpoint", {"guid": guid, "path": path, "name": name})


# ======================================================================== sets

@mcp.tool(annotations=READ_ONLY)
async def list_selection_sets(
    include_counts: Annotated[bool, Field(description="Evaluate each set's item count (slower on big models).")] = False,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=1000)] = 200,
) -> dict[str, Any]:
    """Selection sets, search sets and folders from the Sets window."""
    return await bridge.call("list_selection_sets", {"include_counts": include_counts, "offset": offset, "limit": limit})


@mcp.tool(annotations=DOC_ADDITIVE)
async def create_search_set(
    name: str,
    conditions: Annotated[list[SearchSetCondition] | None, Field(max_length=20, description="Combined with AND.")] = None,
    condition_groups: Annotated[list[list[SearchSetCondition]] | None, Field(description="OR of AND-groups, e.g. [[Ducts], [Pipes]]. Needs OR support in the installed API (see probe_api).")] = None,
    folder: Annotated[str | None, Field(description="Target folder path in the Sets window, e.g. 'MCP/Clash Sets'.")] = None,
    create_folder: bool = True,
    scope_item_id: Annotated[str | None, Field(description="Limit the search to this subtree, e.g. one model 'm2'.")] = None,
    dry_run: Annotated[bool, Field(description="Only report how many items would match; save nothing.")] = False,
    prune_below_match: Annotated[bool, Field(description="Navisworks 'prune below result' for the saved search.")] = True,
) -> dict[str, Any]:
    """Create a live Navisworks search set (DocumentSelectionSets) from AND conditions or OR condition_groups.
    Never overwrites an existing set. Tip: run with dry_run=true first and confirm match_count is sensible."""
    return await bridge.call("create_search_set", {
        "name": name, "conditions": [c.model_dump(exclude_none=True) for c in conditions] if conditions else None,
        "condition_groups": _groups(condition_groups),
        "folder": folder, "create_folder": create_folder, "scope_item_id": scope_item_id, "dry_run": dry_run,
        "prune_below_match": prune_below_match,
    })


# ======================================================================== clash detective

@mcp.tool(annotations=READ_ONLY)
async def get_clash_tests() -> dict[str, Any]:
    """All Clash Detective tests: status, type, tolerance and result counts (total/new/active/reviewed/approved/resolved)."""
    return await bridge.call("get_clash_tests")


@mcp.tool(annotations=READ_ONLY)
async def get_clash_results(
    test_name: str | None = None,
    test_guid: str | None = None,
    statuses: Annotated[list[ClashStatus] | None, Field(description="Filter, e.g. ['new','active'].")] = None,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=200)] = 50,
    include_item_paths: bool = True,
    include_grid: Annotated[bool, Field(description="Closest grid intersection and level, when grids exist.")] = True,
) -> dict[str, Any]:
    """Paginated clash results of one test: name, status, distance (document units, negative = penetration),
    centre point, grid location, group, and Item 1 / Item 2 ids, GUIDs and paths."""
    return await bridge.call("get_clash_results", {
        "test_name": test_name, "test_guid": test_guid, "statuses": statuses, "offset": offset,
        "limit": limit, "include_item_paths": include_item_paths, "include_grid": include_grid,
    })


@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def run_clash_test(
    test_name: str | None = None,
    test_guid: str | None = None,
    confirm: Annotated[bool, Field(description="Must be true, and only after the user explicitly agreed to (re)run this test.")] = False,
) -> dict[str, Any]:
    """Run (re-run) one Clash Detective test. Recomputes results, updates statuses and may take minutes;
    Navisworks is unresponsive while it runs. Requires confirm=true after explicit user approval."""
    if not confirm:
        return {"ok": False, "code": "CONFIRMATION_REQUIRED",
                "error": "run_clash_test was called without confirm=true.",
                "hint": "Ask the user to confirm running the clash test, then call again with confirm=true."}
    return await bridge.call("run_clash_test", {"test_name": test_name, "test_guid": test_guid, "confirm": True},
                             long_running=True)
