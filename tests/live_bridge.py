r"""Live test against the plugin inside a running Navisworks with a model open (talks to the bridge directly).

    python tests\live_bridge.py            read-only tools + view-state tools (all reset afterwards)
    python tests\live_bridge.py --write    also creates, edits and deletes test sets / viewpoint / clash test
                                           (names start with "MCP live test"; the document is NOT saved)

Output: one line per step (PASS / FAIL / SKIP), details for failures, and RESULT=OK / RESULT=FAILED at the end.
Writes tests\results\probe_api.json and tests\results\live_snapshot*.jpg.
"""
from __future__ import annotations

import base64
import json
import os
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent
RESULTS = ROOT / "results"
RESULTS.mkdir(exist_ok=True)
CFG = Path(os.environ.get("NAVISWORKS_MCP_CONFIG") or Path(os.environ["LOCALAPPDATA"]) / "NavisworksMcp" / "config.json")
WRITE = "--write" in sys.argv
STAMP = time.strftime("%H%M%S")
TAG = "MCP live test"

passed, failed, skipped = [], [], []


def rpc(method: str, params: dict | None = None, timeout: float = 120) -> dict:
    cfg = json.loads(CFG.read_text(encoding="utf-8-sig"))
    body = json.dumps({"id": 1, "method": method, "params": params or {}}).encode()
    req = urllib.request.Request(f"http://127.0.0.1:{cfg['port']}/rpc", data=body, method="POST",
                                 headers={"Content-Type": "application/json", "X-Navisworks-Mcp-Token": cfg["token"]})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read())
    except urllib.error.HTTPError as e:
        return json.loads(e.read() or b"{}")


def step(name: str, method: str, params: dict | None = None, expect_ok: bool = True, expect_code: str | None = None,
         show: int = 600, timeout: float = 120) -> dict | None:
    t = time.time()
    try:
        res = rpc(method, params, timeout)
    except Exception as exc:  # noqa: BLE001
        failed.append(name)
        print(f"FAIL {name}: {type(exc).__name__}: {exc}")
        return None
    ms = int((time.time() - t) * 1000)
    ok = res.get("ok")
    good = (ok if expect_ok else (not ok and (expect_code is None or res.get("code") == expect_code)))
    if good:
        passed.append(name)
        print(f"PASS {name}  ({ms} ms)")
    else:
        failed.append(name)
        print(f"FAIL {name}  ({ms} ms)  code={res.get('code')} error={res.get('error')} hint={res.get('hint')}")
    if show and (not good or os.environ.get("VERBOSE")):
        print("     " + json.dumps(res.get("result", res), default=str)[:show])
    return res.get("result") if ok else None


def skip(name: str, why: str) -> None:
    skipped.append(name)
    print(f"SKIP {name}: {why}")


def save_image(result: dict | None, name: str) -> None:
    if result and result.get("data_base64"):
        (RESULTS / name).write_bytes(base64.b64decode(result["data_base64"]))
        print(f"     saved tests\\results\\{name} ({result.get('width')}x{result.get('height')})")


def main() -> int:
    print("Navisworks MCP live test", time.strftime("%Y-%m-%d %H:%M:%S"), "write" if WRITE else "read/view")
    print("config:", CFG)
    cfg = json.loads(CFG.read_text(encoding="utf-8-sig"))
    with urllib.request.urlopen(f"http://127.0.0.1:{cfg['port']}/health", timeout=5) as r:
        print("health:", r.read().decode()[:400])

    # ---------------------------------------------------------------- phase 0
    probe = step("probe_api", "probe_api", show=0)
    if probe:
        (RESULTS / "probe_api.json").write_text(json.dumps(probe, indent=2), encoding="utf-8")
        print(f"     missing members ({probe['missing_count']}): {probe['missing']}")
        print(f"     enums: {json.dumps(probe.get('enums'))[:600]}")
        print(f"     assemblies: {probe.get('assemblies')}")

    # ---------------------------------------------------------------- v1.0 reads
    status = step("get_session_status", "get_session_status", show=0)
    if not status or not status.get("has_document"):
        print("No document open: open a model in Navisworks and run again.")
        return 1
    doc = status["document"]
    print(f"     {doc['title']}  units={doc['units']}  models={doc['model_count']}  clash tests={doc.get('clash_test_count')}")
    step("get_model_hierarchy", "get_model_hierarchy", {"max_depth": 2, "max_items": 60}, show=0)
    geo = step("find geometry items (Item > Name exists)", "find_items_by_property",
               {"category": "Item", "property": "Name", "operator": "exists", "geometry_only": True, "limit": 20}, show=0)
    items = (geo or {}).get("items", [])
    print(f"     {(geo or {}).get('total')} geometry items; first: {items[0]['path'] if items else None}")
    ids = [i["id"] for i in items[:5]]
    if not ids:
        print("No geometry items found; cannot continue.")
        return 1
    props = step("get_item_properties", "get_item_properties", {"item_ids": ids[:1], "max_properties_per_item": 400}, show=0)
    cat_name, prop_name, value = None, None, None
    if props:
        cats = props["items"][0]["categories"]
        print("     categories:", [c["category"] for c in cats][:15])
        for c in cats:  # pick a text property to filter on
            for pr in c["properties"]:
                if pr.get("type") in ("DisplayString", "IdentifierString") and pr.get("value") and c["category"] not in ("Item",):
                    cat_name, prop_name, value = c["category"], pr["name"], pr["value"]
                    break
            if cat_name:
                break
        print(f"     filter sample: {cat_name} > {prop_name} = {value!r}")
    step("get_selected_items_properties", "get_selected_items_properties", {"max_items": 2}, show=0)
    step("list_saved_viewpoints", "list_saved_viewpoints", {"limit": 20}, show=0)
    step("list_selection_sets", "list_selection_sets", {"include_counts": True, "limit": 20}, show=0)
    tests = step("get_clash_tests", "get_clash_tests", show=0)
    if tests and tests["tests"]:
        t0 = tests["tests"][0]
        print(f"     first test: {t0['name']} total={t0['total']} tolerance={t0['tolerance']}")
        step("get_clash_results", "get_clash_results", {"test_name": t0["name"], "limit": 5}, show=0)

    # ---------------------------------------------------------------- phase 1
    bb = step("get_item_bounding_box", "get_item_bounding_box", {"item_ids": ids, "include_grid": True}, show=0)
    if bb:
        print("     combined:", json.dumps(bb.get("combined_bounding_box"))[:300], "grid:", bb.get("combined_grid_location"), bb.get("grid_note"))
    fr = step("audit_model_freshness", "audit_model_freshness", {"stale_days": 7}, show=0)
    if fr:
        for m in fr["models"]:
            print(f"     {m['id']} {m['name']}: {m['status']} {m['flags']}")
    step("check_property_completeness", "check_property_completeness",
         {"properties": [{"category": "Item", "property": "Name"}, {"category": "Item", "property": "Layer"}],
          "max_items_scanned": 50000}, show=0, timeout=600)
    if cat_name:
        fi = step("find_items AND/OR", "find_items", {
            "condition_groups": [[{"category": cat_name, "property": prop_name, "value": value}],
                                 [{"category": "Item", "property": "Name", "operator": "contains", "value": "a"}]],
            "limit": 5, "return_properties": [{"category": "Item", "property": "Name"}]}, show=0)
        if fi:
            print(f"     {fi['total']} matches ({fi['logic']})")
    else:
        skip("find_items AND/OR", "no text property found on the sample item")
    step("zoom_to_items", "zoom_to_items", {"item_ids": ids[:3], "padding_percent": 30})
    save_image(step("capture_view_image (jpeg)", "capture_view_image", {"width": 1024, "format": "jpeg"}, show=0), "live_snapshot.jpg")
    sec = step("set_section_box around items", "set_section_box", {"action": "around_items", "item_ids": ids[:3], "padding_percent": 20}, show=0)
    if sec:
        print("     applied:", sec.get("applied_json", "")[:200])
        print("     read back:", (sec.get("clipping_json") or "")[:300])
    save_image(step("capture_view_image (sectioned png)", "capture_view_image", {"width": 800, "format": "png"}, show=0), "live_snapshot_section.png")
    step("set_section_box get", "set_section_box", {"action": "get"}, show=300)
    step("set_section_box clear", "set_section_box", {"action": "clear"})

    # view-state writes (reset afterwards)
    step("select_items replace", "select_items", {"item_ids": ids[:3], "mode": "replace", "zoom_to": True})
    step("select_items clear", "select_items", {"mode": "clear"})
    step("override_color", "set_visibility_and_override", {"action": "override_color", "item_ids": ids[:3], "color_hex": "#FF0000"})
    step("isolate", "set_visibility_and_override", {"action": "isolate", "item_ids": ids[:3]})
    save_image(step("capture_view_image (isolated red)", "capture_view_image", {"width": 800}, show=0), "live_snapshot_isolated.jpg")
    step("unhide_all", "set_visibility_and_override", {"action": "unhide_all"})
    step("reset_all_appearance", "set_visibility_and_override", {"action": "reset_all_appearance"})
    step("guard: run_clash_test without confirm", "run_clash_test", {"test_name": "x"}, expect_ok=False)

    if not WRITE:
        return summary()

    # ---------------------------------------------------------------- phase 1-2 document writes (unsaved)
    vp = f"{TAG}/VP {STAMP}"
    step("save_viewpoint", "save_viewpoint", {"name": f"VP {STAMP}", "folder": TAG})
    step("activate_saved_viewpoint (new)", "activate_saved_viewpoint", {"path": vp})

    a_name, b_name = f"A {STAMP}", f"B {STAMP}"
    step("create_selection_set dry_run", "create_selection_set", {"name": a_name, "item_ids": ids[:3], "folder": TAG, "dry_run": True})
    step("create_selection_set", "create_selection_set", {"name": a_name, "item_ids": ids[:3], "folder": TAG})
    search_cond = [{"category": "Item", "property": "Name", "operator": "exists"}]
    step("create_search_set dry_run", "create_search_set", {"name": b_name, "conditions": search_cond, "folder": TAG, "dry_run": True})
    step("create_search_set", "create_search_set", {"name": b_name, "conditions": search_cond, "folder": TAG})
    step("create_search_set OR groups", "create_search_set", {"name": f"OR {STAMP}", "folder": TAG, "condition_groups": [
        [{"category": "Item", "property": "Name", "operator": "contains", "value": "a"}],
        [{"category": "Item", "property": "Name", "operator": "contains", "value": "e"}]]})
    step("rename_set", "rename_set", {"path": f"{TAG}/{a_name}", "new_name": a_name + " renamed"})
    a_name += " renamed"
    step("move_set", "move_set", {"path": f"{TAG}/{a_name}", "target_folder": f"{TAG}/moved"})
    a_path = f"{TAG}/moved/{a_name}"
    step("list_selection_sets (after)", "list_selection_sets", {"include_counts": True}, show=0)

    test = f"{TAG} {STAMP}"
    step("create_clash_test dry_run", "create_clash_test", {"name": test, "selection_a": {"set": a_path},
                                                          "selection_b": {"set": f"{TAG}/{b_name}"}, "dry_run": True})
    step("create_clash_test", "create_clash_test", {"name": test, "selection_a": {"set": a_path},
                                                  "selection_b": {"set": f"{TAG}/{b_name}"}, "test_type": "hard", "tolerance": 0.0})
    step("update_clash_test (tolerance)", "update_clash_test", {"test_name": test, "tolerance": 0.001})
    run = step("run_clash_test", "run_clash_test", {"test_name": test, "confirm": True}, show=400, timeout=900)
    if run:
        print("     after:", run.get("after"))
    res = step("get_clash_results (new test)", "get_clash_results", {"test_name": test, "limit": 5}, show=0)
    if res and res.get("results"):
        r0 = res["results"][0]
        print(f"     {res['total']} results; first {r0['name']} {r0['status']} d={r0['distance']} grid={r0.get('grid_location')}")
        step("group_clash_results dry_run", "group_clash_results", {"test_name": test, "by": "model_pair", "dry_run": True}, show=300)
        step("group_clash_results", "group_clash_results", {"test_name": test, "by": "model_pair", "confirm": True}, show=300)
        step("group_clash_results by level dry_run", "group_clash_results", {"test_name": test, "by": "level", "dry_run": True}, show=300)
        step("update_clash_results dry_run", "update_clash_results",
             {"test_name": test, "result_names": [r0["name"]], "set_status": "active", "assigned_to": "MCP", "dry_run": True})
        step("update_clash_results", "update_clash_results",
             {"test_name": test, "result_names": [r0["name"]], "set_status": "active", "assigned_to": "MCP",
              "description": "live test", "comment": "added by live test", "confirm": True}, show=500)
        rep = step("get_clash_report_data (2 images)", "get_clash_report_data", {"test_name": test, "max_images": 2}, show=0, timeout=600)
        if rep:
            print(f"     {rep['result_count']} rows, images {rep['images_captured']}, error {rep.get('image_error')}")
            for i, row in enumerate(rep["results"][:2]):
                if row.get("image_base64"):
                    (RESULTS / f"live_clash_{i}.jpg").write_bytes(base64.b64decode(row["image_base64"]))
    else:
        skip("clash result steps", "the new test found no clashes")
    step("delete_clash_test guard", "delete_clash_test", {"test_name": test}, expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    step("delete_clash_test", "delete_clash_test", {"test_name": test, "confirm": True})
    step("delete_set (folder) guard", "delete_set", {"path": TAG}, expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    step("delete_set (folder)", "delete_set", {"path": TAG, "confirm": True})
    return summary()


def summary() -> int:
    print()
    print(f"PASSED {len(passed)}  FAILED {len(failed)}  SKIPPED {len(skipped)}")
    for f in failed:
        print("  failed:", f)
    print("RESULT=OK" if not failed else "RESULT=FAILED")
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
