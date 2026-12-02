"""Phase 0 (API probe) and Phase 1 (see & locate) tools."""

from __future__ import annotations

import base64
import json
from typing import Annotated, Any, Literal

from mcp.server.fastmcp import Image
from mcp.types import TextContent
from pydantic import BaseModel, Field

from app import (
    DOC_ADDITIVE, READ_ONLY, VIEW_STATE, ConditionGroups, PropertyFilter, _dump, _groups, bridge, mcp,
)


class XYZ(BaseModel):
    x: float
    y: float
    z: float


class PropertyRef(BaseModel):
    category: str
    property: str
    match_by: Literal["display_name", "internal_name"] = "display_name"


def _targets(item_ids, instance_guids, filter, condition_groups, use_current_selection) -> dict[str, Any]:
    return {
        "item_ids": item_ids, "instance_guids": instance_guids, "filter": _dump(filter),
        "condition_groups": _groups(condition_groups), "use_current_selection": use_current_selection or None,
    }


# ======================================================================== phase 0

@mcp.tool(annotations=READ_ONLY)
async def probe_api() -> dict[str, Any]:
    """Report which version-sensitive Navisworks API members exist in this installation (with real signatures),
    plus assembly versions and enum values. Run once after installing or upgrading Navisworks, and whenever a
    tool returns UNSUPPORTED."""
    return await bridge.call("probe_api")


# ======================================================================== phase 1

@mcp.tool(annotations=READ_ONLY)
async def capture_view_image(
    width: Annotated[int, Field(ge=64, le=2048)] = 1024,
    height: Annotated[int | None, Field(ge=64, le=2048, description="Omit to keep the live view's aspect ratio.")] = None,
    format: Literal["jpeg", "png"] = "jpeg",
    quality: Annotated[int, Field(ge=30, le=95, description="JPEG quality.")] = 80,
    include_overlay: Annotated[bool, Field(description="Include redlines/overlays if the API supports it.")] = False,
) -> list:
    """Snapshot of the current Navisworks 3D view, returned as an image you can look at. Use it after
    zoom_to_items / set_section_box / activate_saved_viewpoint to check what the user sees."""
    res = await bridge.call("capture_view_image", {
        "width": width, "height": height, "format": format, "quality": quality, "include_overlay": include_overlay,
    })
    if not res.get("ok"):
        return [TextContent(type="text", text=json.dumps(res, indent=2))]
    r = res["result"]
    data = base64.b64decode(r.pop("data_base64"))
    meta = {"ok": True, **r, "elapsed_ms": res.get("elapsed_ms")}
    return [Image(data=data, format="png" if r["mime_type"] == "image/png" else "jpeg"),
            TextContent(type="text", text=json.dumps(meta))]


@mcp.tool(annotations=READ_ONLY)
async def get_item_bounding_box(
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    include_grid: Annotated[bool, Field(description="Closest grid intersection + level of each item's centre.")] = True,
    include_paths: bool = False,
    max_items: Annotated[int, Field(ge=1, le=1000)] = 100,
) -> dict[str, Any]:
    """Bounding box (min/max/centre/size, document units) and grid/level location ("C-4 : Level 03") per item,
    plus the combined box of all targets."""
    return await bridge.call("get_item_bounding_box", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "include_grid": include_grid, "include_paths": include_paths, "max_items": max_items,
    })


@mcp.tool(annotations=VIEW_STATE)
async def zoom_to_items(
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    padding_percent: Annotated[float, Field(ge=0, le=500)] = 10,
    select: Annotated[bool, Field(description="Also make the targets the current selection.")] = False,
) -> dict[str, Any]:
    """Zoom the current view to fit the targets."""
    return await bridge.call("zoom_to_items", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "padding_percent": padding_percent, "select": select,
    })


@mcp.tool(annotations=VIEW_STATE)
async def set_section_box(
    action: Annotated[Literal["around_items", "box", "clear", "get", "raw"],
                      Field(description="around_items: box around targets; box: explicit min/max; clear: switch sectioning off; get: read the current definition; raw: send clip_json as is.")] = "around_items",
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    padding_percent: Annotated[float, Field(ge=0, le=500)] = 10,
    min_padding: Annotated[float | None, Field(ge=0, description="Minimum padding in document units.")] = None,
    zoom: Annotated[bool, Field(description="Zoom to the box after sectioning (around_items).")] = True,
    min: Annotated[XYZ | None, Field(description="For action='box' (document units).")] = None,
    max: Annotated[XYZ | None, Field(description="For action='box' (document units).")] = None,
    clip_json: Annotated[str | None, Field(description="For action='raw': a clipping definition as returned by action='get'.")] = None,
) -> dict[str, Any]:
    """Section box around items, an explicit box, clear sectioning, or read the current clipping definition."""
    return await bridge.call("set_section_box", {
        "action": action, **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "padding_percent": padding_percent, "min_padding": min_padding, "zoom": zoom,
        "min": _dump(min), "max": _dump(max), "clip_json": clip_json,
    })


@mcp.tool(annotations=DOC_ADDITIVE)
async def save_viewpoint(
    name: str,
    folder: Annotated[str | None, Field(description="Folder path in Saved Viewpoints, e.g. 'MCP/Level 03'.")] = None,
    create_folder: bool = True,
    allow_duplicate: bool = False,
) -> dict[str, Any]:
    """Save the current view (camera, section box) as a named viewpoint. Never overwrites."""
    return await bridge.call("save_viewpoint", {
        "name": name, "folder": folder, "create_folder": create_folder, "allow_duplicate": allow_duplicate,
    })


@mcp.tool(annotations=READ_ONLY)
async def audit_model_freshness(
    stale_days: Annotated[int, Field(ge=0, le=3650, description="Flag loaded files older than this.")] = 7,
) -> dict[str, Any]:
    """For each appended model: loaded file and source file dates, age, units, and flags such as
    'stale' or 'cache_older_than_source' (source saved after the NWC was written: re-export needed)."""
    return await bridge.call("audit_model_freshness", {"stale_days": stale_days})


@mcp.tool(annotations=READ_ONLY)
async def check_property_completeness(
    properties: Annotated[list[PropertyRef], Field(min_length=1, max_length=30, description="Properties every item should carry.")],
    scope_item_id: Annotated[str | None, Field(description="Limit to a subtree, e.g. 'm2' for one discipline model.")] = None,
    filter: Annotated[PropertyFilter | None, Field(description="Limit to items matching this filter.")] = None,
    condition_groups: ConditionGroups = None,
    geometry_only: bool = True,
    group_by: Literal["model", "property", "none"] = "model",
    group_property: Annotated[PropertyRef | None, Field(description="For group_by='property', e.g. Element > Category.")] = None,
    treat_empty_as_missing: bool = True,
    max_items_scanned: Annotated[int, Field(ge=1, le=5_000_000)] = 300_000,
    sample_size: Annotated[int, Field(ge=0, le=100)] = 10,
) -> dict[str, Any]:
    """Data-quality check: how many items lack (or have empty) each required property, broken down by model
    or by a property such as category, with sample item ids. Reports facts only."""
    return await bridge.call("check_property_completeness", {
        "properties": [p.model_dump() for p in properties], "scope_item_id": scope_item_id,
        "filter": _dump(filter), "condition_groups": _groups(condition_groups), "geometry_only": geometry_only,
        "group_by": group_by, "group_property": _dump(group_property),
        "treat_empty_as_missing": treat_empty_as_missing, "max_items_scanned": max_items_scanned,
        "sample_size": sample_size,
    }, long_running=True)
