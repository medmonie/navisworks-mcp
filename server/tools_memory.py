"""Phase 3 tools: write-back & memory - user properties, hyperlinks, comments, the in-file review log,
clash/search-set templates and Save As a copy."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Annotated, Any, Literal
from urllib.parse import urlsplit
from urllib.request import url2pathname

from pydantic import Field

from paths import check_path
from app import DOC_ADDITIVE, DOC_DESTRUCTIVE, READ_ONLY, ConditionGroups, PropertyFilter, _targets, bridge, mcp

MAX_TEMPLATE_FILE_BYTES = 8 * 1024 * 1024
_BLOCKED_LINK_EXTS = frozenset({
    ".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".js", ".jse",
    ".wsf", ".wsh", ".msi", ".scr", ".hta", ".lnk", ".pif", ".reg",
})

CommentStatus = Literal["new", "active", "approved", "resolved"]
CommentTarget = Literal["viewpoint", "set", "clash_result"]
LogKind = Literal["note", "decision", "issue", "action", "question", "session"]
LogStatus = Literal["open", "closed", "info"]
PropertyValue = str | float | int | bool | None


def _comment_ref(target_kind, guid, path, name, test_name, test_guid, result_guid, result_name) -> dict[str, Any]:
    return {
        "target_kind": target_kind, "guid": guid, "path": path, "name": name, "test_name": test_name,
        "test_guid": test_guid, "result_guid": result_guid, "result_name": result_name,
    }


# ======================================================================== user properties

@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def set_user_properties(
    properties: Annotated[dict[str, PropertyValue] | None, Field(
        description="{name: value}. Numbers and booleans keep their type; null removes that property. Max 50.")] = None,
    tab: Annotated[str, Field(description="User-defined tab shown in the Properties panel.")] = "MCP Review",
    mode: Annotated[Literal["merge", "replace"], Field(description="merge keeps other properties already on the tab; replace rewrites the tab.")] = "merge",
    remove_tab: Annotated[bool, Field(description="Remove the whole tab (needs confirm=true).")] = False,
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    max_targets: Annotated[int, Field(ge=1, le=20000)] = 2000,
    dry_run: bool = False,
    confirm: bool = False,
) -> dict[str, Any]:
    """Write review data onto model items as a custom property tab (e.g. Review Status = 'Open', RFI = 'RFI-012').
    Saved in the NWF/NWD; source models are never changed. Run with dry_run=true first for many items.
    Tip: target Revit elements (prune_below_match) rather than their geometry children."""
    return await bridge.call("set_user_properties", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "properties": properties, "tab": tab, "mode": mode, "remove_tab": remove_tab,
        "max_targets": max_targets, "dry_run": dry_run, "confirm": confirm,
    }, long_running=True)


@mcp.tool(annotations=READ_ONLY)
async def get_user_properties(
    tab: Annotated[str | None, Field(description="Only this tab; omit for all user-defined tabs.")] = None,
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    max_targets: Annotated[int, Field(ge=1, le=5000)] = 500,
) -> dict[str, Any]:
    """Read user-defined property tabs (written here or by hand in Navisworks) from items."""
    return await bridge.call("get_user_properties", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "tab": tab, "max_targets": max_targets,
    })


# ======================================================================== hyperlinks

@mcp.tool(annotations=DOC_DESTRUCTIVE)
async def attach_link(
    url: Annotated[str | None, Field(description="Web link or file path, e.g. an RFI, submittal or document URL.")] = None,
    name: Annotated[str | None, Field(description="Link name shown in Navisworks (default: the URL).")] = None,
    kind: Literal["hyperlink", "label"] = "hyperlink",
    remove_all: Annotated[bool, Field(description="Remove the links added in Navisworks from the targets (needs confirm=true). Links from the source model stay.")] = False,
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    max_targets: Annotated[int, Field(ge=1, le=5000)] = 500,
    dry_run: bool = False,
    confirm: bool = False,
) -> dict[str, Any]:
    """Attach a hyperlink or label to model items (Navisworks Links), e.g. the RFI that resolves a clash.
    Existing links are kept; the same URL is not added twice."""
    if not remove_all and kind == "hyperlink" and url is not None and url.strip():
        raw_url = url.strip()
        parsed = urlsplit(raw_url)
        scheme = (parsed.scheme or "").lower()
        if scheme not in ("http", "https"):
            if scheme == "file":
                local_target = f"\\\\{parsed.netloc}{url2pathname(parsed.path)}" if parsed.netloc and parsed.netloc.lower() != "localhost" else url2pathname(parsed.path)
            elif scheme == "" or len(scheme) == 1:
                local_target = raw_url
            else:
                return {"ok": False, "code": "INVALID_PARAMS",
                        "error": "Hyperlinks must be http(s) web addresses or allowed local files/folders.",
                        "hint": "Use kind='label' for other text."}
            checked, denied = await check_path(bridge, local_target, "attach_link url")
            if denied:
                return denied
            if checked.suffix.lower() in _BLOCKED_LINK_EXTS:
                return {"ok": False, "code": "INVALID_PARAMS",
                        "error": f"Executable/script file links ({checked.suffix}) are not allowed.",
                        "hint": "Link to a document (PDF, image, spreadsheet, web page) instead."}
            url = str(checked)
    return await bridge.call("attach_link", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "url": url, "name": name, "kind": kind, "remove_all": remove_all, "max_targets": max_targets,
        "dry_run": dry_run, "confirm": confirm,
    }, long_running=True)


@mcp.tool(annotations=READ_ONLY)
async def list_links(
    item_ids: list[str] | None = None,
    instance_guids: list[str] | None = None,
    filter: PropertyFilter | None = None,
    condition_groups: ConditionGroups = None,
    use_current_selection: bool = False,
    include_model_links: bool = True,
    only_with_links: bool = True,
    max_targets: Annotated[int, Field(ge=1, le=5000)] = 500,
) -> dict[str, Any]:
    """List hyperlinks and labels on items (added in Navisworks and, optionally, from the source model)."""
    return await bridge.call("list_links", {
        **_targets(item_ids, instance_guids, filter, condition_groups, use_current_selection),
        "include_model_links": include_model_links, "only_with_links": only_with_links, "max_targets": max_targets,
    })


# ======================================================================== comments

@mcp.tool(annotations=DOC_ADDITIVE)
async def add_comment(
    target_kind: CommentTarget,
    body: Annotated[str, Field(max_length=4000)],
    status: CommentStatus = "new",
    guid: Annotated[str | None, Field(description="Viewpoint or set GUID.")] = None,
    path: Annotated[str | None, Field(description="Viewpoint or set path, e.g. 'Coordination/L3 clashes'.")] = None,
    name: str | None = None,
    test_name: Annotated[str | None, Field(description="For clash_result: the clash test.")] = None,
    test_guid: str | None = None,
    result_guid: str | None = None,
    result_name: Annotated[str | None, Field(description="For clash_result, e.g. 'Clash12'.")] = None,
    author: Annotated[str | None, Field(description="Default: the Windows user name.")] = None,
) -> dict[str, Any]:
    """Add a comment (Navisworks Comments window) to a saved viewpoint, a selection/search set or a clash result."""
    return await bridge.call("add_comment", {
        **_comment_ref(target_kind, guid, path, name, test_name, test_guid, result_guid, result_name),
        "body": body, "status": status, "author": author,
    })


@mcp.tool(annotations=READ_ONLY)
async def list_comments(
    target_kind: Annotated[CommentTarget | None, Field(description="With a reference: one item's comments. Omit to scan the whole document.")] = None,
    guid: str | None = None,
    path: str | None = None,
    name: str | None = None,
    test_name: str | None = None,
    test_guid: str | None = None,
    result_guid: str | None = None,
    result_name: str | None = None,
    kinds: Annotated[list[CommentTarget] | None, Field(description="For a whole-document scan: which kinds to include.")] = None,
    status: CommentStatus | None = None,
    text_contains: str | None = None,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=1000)] = 100,
) -> dict[str, Any]:
    """List comments on one viewpoint/set/clash result, or every comment in the document (paged, filterable)."""
    return await bridge.call("list_comments", {
        **_comment_ref(target_kind, guid, path, name, test_name, test_guid, result_guid, result_name),
        "kinds": kinds, "status": status, "text_contains": text_contains, "offset": offset, "limit": limit,
    }, long_running=True)


# ======================================================================== review log (memory inside the file)

@mcp.tool(annotations=DOC_ADDITIVE)
async def log_review(
    subject: Annotated[str, Field(max_length=300)],
    kind: LogKind = "note",
    body: Annotated[str | None, Field(max_length=20000)] = None,
    status: Annotated[LogStatus | None, Field(description="Default: open for issue/action/question, info otherwise.")] = None,
    refs: Annotated[dict[str, Any] | None, Field(
        description="Links to model data, e.g. {'clash_test': 'MEP vs STR', 'clash_results': ['Clash3'], 'item_ids': ['m0/2/5'], 'viewpoint': 'L3/Riser'}.")] = None,
    relates_to: Annotated[int | None, Field(ge=1, description="Id of an earlier entry this one answers, supersedes or closes.")] = None,
    author: str | None = None,
) -> dict[str, Any]:
    """Append an entry to the review log stored INSIDE the NWF/NWD (document database), so decisions and open
    questions travel with the file and the next session can read them. Entries are never edited; add a new
    entry with relates_to (e.g. status='closed') to close or supersede one."""
    return await bridge.call("log_review", {
        "subject": subject, "kind": kind, "body": body, "status": status, "refs": refs,
        "relates_to": relates_to, "author": author,
    })


@mcp.tool(annotations=READ_ONLY)
async def query_review_log(
    kinds: list[LogKind] | None = None,
    status: LogStatus | None = None,
    text_contains: str | None = None,
    since: Annotated[str | None, Field(description="ISO date/time (UTC), e.g. '2026-12-01'.")] = None,
    relates_to: Annotated[int | None, Field(ge=1, description="An entry and everything that references it.")] = None,
    author: str | None = None,
    order: Literal["newest_first", "oldest_first"] = "newest_first",
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=500)] = 50,
) -> dict[str, Any]:
    """Read the review log stored in this NWF/NWD. Call it at the start of a review session to pick up open
    issues, actions and earlier decisions."""
    return await bridge.call("query_review_log", {
        "kinds": kinds, "status": status, "text_contains": text_contains, "since": since, "relates_to": relates_to,
        "author": author, "order": order, "offset": offset, "limit": limit,
    })


@mcp.tool(annotations=DOC_ADDITIVE)
async def save_document_as(
    file_path: Annotated[str, Field(description="New .nwf (links the source models) or .nwd (self-contained) path.")],
    dry_run: bool = False,
    confirm: Annotated[bool, Field(description="True only after the user agreed to save.")] = False,
) -> dict[str, Any]:
    """Save the open document as a NEW .nwf/.nwd file (Save As) so properties, comments, links and the review log
    are kept. Never overwrites an existing file or the open file. Navisworks continues on the new file.
    Allowed folders: Documents\\NavisworksMcp, the open document's folder, and config.json allowedFolders."""
    target, denied = await check_path(bridge, file_path, "save_document_as")
    if denied:
        return denied
    return await bridge.call("save_document_as", {"file_path": str(target), "dry_run": dry_run, "confirm": confirm},
                             long_running=True)


# ======================================================================== templates

@mcp.tool(annotations=DOC_ADDITIVE)
async def export_template(
    file_path: Annotated[str | None, Field(description="Write the template to this .json file. Omit to return it inline.")] = None,
    include_search_sets: bool = True,
    include_selection_sets: Annotated[bool, Field(description="Also static sets (as instance GUIDs; only portable to the same models).")] = False,
    include_clash_tests: bool = True,
    set_folder: Annotated[str | None, Field(description="Only sets in this folder (sets used by exported tests are always included).")] = None,
    test_names: list[str] | None = None,
) -> dict[str, Any]:
    """Export search sets and clash tests (type, tolerance, A/B set links) as a portable JSON template, to reuse
    a coordination setup in another project with import_template."""
    out: Path | None = None
    if file_path is not None:
        if not file_path.strip():
            return {"ok": False, "code": "INVALID_PARAMS", "error": "file_path is empty."}
        # Authorize and resolve the path BEFORE checking suffix or existence (prevents path-existence oracle
        # and ensures relative paths are checked under Documents\NavisworksMcp, not CWD).
        out, denied = await check_path(bridge, file_path, "export_template file_path")
        if denied:
            return denied
        assert out is not None
        if out.suffix.lower() != ".json":
            return {"ok": False, "code": "INVALID_PARAMS", "error": "file_path must end with .json."}
        if out.exists():
            return {"ok": False, "code": "ALREADY_EXISTS", "error": f"{out} already exists; templates are never overwritten.",
                    "hint": "Choose a new file name."}
    res = await bridge.call("export_template", {
        "include_search_sets": include_search_sets, "include_selection_sets": include_selection_sets,
        "include_clash_tests": include_clash_tests, "set_folder": set_folder, "test_names": test_names,
    }, long_running=True)
    if not res.get("ok") or out is None:
        return res
    res_data = res.get("result")
    if not isinstance(res_data, dict) or "template" not in res_data:
        return {"ok": False, "code": "BRIDGE_ERROR", "error": "The bridge returned no template payload."}
    try:
        out.parent.mkdir(parents=True, exist_ok=True)
        with out.open("x", encoding="utf-8") as f:   # "x": fails if the file appeared in the meantime
            f.write(json.dumps(res_data["template"], indent=2, ensure_ascii=False))
    except FileExistsError:
        return {"ok": False, "code": "ALREADY_EXISTS", "error": f"{out} already exists; templates are never overwritten.",
                "hint": "Choose a new file name."}
    except OSError as exc:
        return {"ok": False, "code": "WRITE_FAILED", "error": f"Could not write {out}: {exc}"}
    result = dict(res_data)
    result.pop("template", None)
    result["file"] = str(out)
    return {"ok": True, "result": result}


@mcp.tool(annotations=DOC_ADDITIVE)
async def import_template(
    file_path: Annotated[str | None, Field(description="A .json template written by export_template.")] = None,
    template: Annotated[dict[str, Any] | None, Field(description="Or the template object itself.")] = None,
    on_conflict: Annotated[Literal["skip", "rename", "fail"], Field(
        description="Existing set/test with the same name: skip (reuse existing sets), rename ('Name (2)') or fail.")] = "skip",
    target_folder: Annotated[str | None, Field(description="Create the sets under this Sets-window folder.")] = None,
    dry_run: bool = True,
) -> dict[str, Any]:
    """Recreate a template's search sets and clash tests in the open document. Defaults to dry_run: shows what
    will be created and how many items each search set matches here. Does not run the tests."""
    if file_path is not None and not file_path.strip():
        file_path = None
    if (file_path is None) == (template is None):
        return {"ok": False, "code": "INVALID_PARAMS", "error": "Pass exactly one of file_path or template."}
    if file_path is not None:
        source, denied = await check_path(bridge, file_path, "import_template file_path")
        if denied:
            return denied
        assert source is not None
        if source.suffix.lower() != ".json":
            return {"ok": False, "code": "INVALID_PARAMS", "error": "file_path must be a .json template written by export_template."}
        try:
            if source.stat().st_size > MAX_TEMPLATE_FILE_BYTES:
                return {"ok": False, "code": "INVALID_TEMPLATE",
                        "error": f"{source} is larger than {MAX_TEMPLATE_FILE_BYTES // (1024 * 1024)} MB; not a template."}
            template = json.loads(source.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError) as exc:
            return {"ok": False, "code": "INVALID_TEMPLATE", "error": f"Could not read {source}: {exc}"}
        if not isinstance(template, dict):
            return {"ok": False, "code": "INVALID_TEMPLATE", "error": f"{source} does not contain a JSON object."}
    return await bridge.call("import_template", {
        "template": template, "on_conflict": on_conflict, "target_folder": target_folder, "dry_run": dry_run,
    }, long_running=True)
