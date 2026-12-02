"""Shared objects for the Navisworks MCP server: the FastMCP app, the bridge client, annotations and models.

Every tool forwards to the in-process NavisworksMcpPlugin over 127.0.0.1 and returns its JSON envelope:
    success: {"ok": true, "result": {...}, "elapsed_ms": n}
    failure: {"ok": false, "code": "...", "error": "...", "hint": "..."}
"""

from __future__ import annotations

import logging
import sys
from typing import Annotated, Any, Literal

from mcp.server.fastmcp import FastMCP
from mcp.types import ToolAnnotations
from pydantic import BaseModel, Field

import catalog
from bridge_client import BridgeClient

logging.basicConfig(stream=sys.stderr, level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")

INSTRUCTIONS = """\
Controls a live Autodesk Navisworks Manage 2027 session on the user's PC.
Workflow: call ping first (probe_api if a tool reports UNSUPPORTED). Item ids look like 'm0/3/1' (model index / child index path in the Selection Tree)
and are valid until models are appended, removed or reloaded. Large models: page with offset/limit and drill
down with root_item_id / scope_item_id rather than raising limits. Property category/property names must match
the Properties panel exactly; inspect a sample item with get_selected_items_properties or get_item_properties
before building filters. Use capture_view_image to look at the model after zooming or sectioning.
Changes to clash results, groups, tests and sets: always dry_run first, show the user the preview, then confirm=true.
run_clash_test needs the user's explicit confirmation. Visibility/colour/selection tools
change the user's view but not saved data; create_search_set and run_clash_test change the document (unsaved
until the user saves). Never assume success: always read 'ok'.
Review memory: at the start of a review session call query_review_log (decisions, open issues and actions stored
inside the NWF/NWD); record decisions with log_review, item-level status with set_user_properties, discussion with
add_comment. These persist only when the document is saved (save_document_as writes a new .nwf/.nwd, never over a file).
TimeLiner: check_task_links and find_unattached_items report facts about the schedule; sequencing decisions stay
with the planner. create_tasks_* default to dry_run."""

mcp = FastMCP(catalog.SERVER_NAME, instructions=INSTRUCTIONS)
mcp._mcp_server.version = catalog.BRIDGE_VERSION  # serverInfo.version: this server's release, not the SDK's
bridge = BridgeClient()

READ_ONLY = ToolAnnotations(readOnlyHint=True, destructiveHint=False, idempotentHint=True, openWorldHint=False)
VIEW_STATE = ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=True, openWorldHint=False)
DOC_ADDITIVE = ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=False, openWorldHint=False)
DOC_DESTRUCTIVE = ToolAnnotations(readOnlyHint=False, destructiveHint=True, idempotentHint=False, openWorldHint=False)

FindOperator = Literal["equals", "not_equals", "contains", "exists", "missing", "greater_than", "less_than"]
SetOperator = Literal["equals", "not_equals", "contains", "exists", "missing"]
MatchBy = Literal["display_name", "internal_name"]
ClashStatus = Literal["new", "active", "reviewed", "approved", "resolved"]


class PropertyFilter(BaseModel):
    """One property condition, evaluated against Navisworks model items."""

    category: str = Field(description="Property tab/category, exactly as in the Properties panel, e.g. 'Element', 'Item', 'IFC', 'Revit Type'.")
    property: str | None = Field(None, description="Property name, e.g. 'Category', 'Level', 'System Type'. Omit only with exists/missing to test for the whole category.")
    operator: FindOperator = Field("equals", description="equals / not_equals compare the display text (trimmed); greater_than / less_than compare the first number in the display text, in display units; exists / missing test presence.")
    value: str | None = Field(None, description="Comparison value (required except for exists/missing).")
    match_by: MatchBy = Field("display_name", description="Use 'internal_name' to match internal names such as 'LcOaNode'.")
    case_sensitive: bool = False
    scope_item_id: str | None = Field(None, description="Only search under this item id (e.g. one model 'm1').")
    geometry_only: bool = Field(False, description="Return only items with geometry (recommended with 'missing').")
    prune_below_match: bool = Field(True, description="Navisworks 'prune below result': return the top-most matching item (e.g. the Revit element, not its geometry). Ignored with geometry_only.")


class SearchSetCondition(BaseModel):
    """Condition stored natively in a Navisworks search set (re-evaluated live by Navisworks)."""

    category: str
    property: str | None = None
    operator: SetOperator = Field("equals", description="Native search-set operators only. Native 'equals' is type-sensitive: for numeric/length values prefer 'contains'.")
    value: str | None = None
    match_by: MatchBy = "display_name"
    case_sensitive: bool = False


class Condition(BaseModel):
    """One property condition inside an AND-group."""

    category: str = Field(description="Property tab/category as shown in the Properties panel.")
    property: str | None = Field(None, description="Property name. Optional only for exists/missing on a whole category.")
    operator: FindOperator = "equals"
    value: str | None = None
    match_by: MatchBy = "display_name"
    case_sensitive: bool = False


ConditionGroups = Annotated[
    list[list[Condition]] | None,
    Field(description="OR of AND-groups: [[A, B], [C]] means (A and B) or C. Up to 10 groups x 20 conditions."),
]


class RGB(BaseModel):
    r: Annotated[int, Field(ge=0, le=255)]
    g: Annotated[int, Field(ge=0, le=255)]
    b: Annotated[int, Field(ge=0, le=255)]


def _dump(model: BaseModel | None) -> dict[str, Any] | None:
    return model.model_dump(exclude_none=True) if model is not None else None


def _groups(groups: list[list[BaseModel]] | None) -> list[list[dict[str, Any]]] | None:
    if not groups:
        return None
    return [[c.model_dump(exclude_none=True) for c in g] for g in groups if g]
