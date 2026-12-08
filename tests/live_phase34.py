r"""Live test of Phase 3 (write-back & memory) and Phase 4 (TimeLiner 4D QA) inside a running Navisworks.

    python tests\live_phase34.py --write     exercises every Phase 3/4 tool on the open model, then saves a TEST COPY
                                             tests\results\<model>_mcp_test_<time>.nwf (never over the open file)
    python tests\live_phase34.py --verify    run after reopening that .nwf: checks that user properties, links,
                                             comments, the review log, TimeLiner tasks, sets and the clash test survived
                                             save / close / reopen, then imports the exported template and checks that
                                             the recreated clash test finds the same number of clashes

Expectations are passed from --write to --verify in tests\results\persist_expect.json.
Output: PASS / FAIL / SKIP per step and RESULT=OK / RESULT=FAILED.
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from live_bridge import RESULTS, failed, passed, rpc, skip, step, summary  # noqa: E402

STAMP = time.strftime("%H%M%S")
TAG = "MCP P34"
EXPECT = RESULTS / "persist_expect.json"


def check(name: str, cond: bool, detail: str = "") -> bool:
    if cond:
        passed.append(name)
        print(f"PASS {name}" + (f"  {detail}" if detail else ""))
    else:
        failed.append(name)
        print(f"FAIL {name}  {detail}")
    return cond


def sample_elements(n: int = 3) -> list[dict]:
    """Element-level items (top-most items carrying 'Element ID'), else any geometry items."""
    res = step("find element items", "find_items_by_property",
               {"category": "Element ID", "property": "Value", "operator": "exists", "limit": n}, show=0)
    items = (res or {}).get("items", [])
    if len(items) < n:
        res = step("find geometry items", "find_items_by_property",
                   {"category": "Item", "property": "Name", "operator": "exists", "geometry_only": True, "limit": n}, show=0)
        items = (res or {}).get("items", [])
    return items[:n]


def tab_of(res: dict | None, idx: int, tab: str) -> dict:
    try:
        return res["items"][idx]["user_tabs"].get(tab) or {}
    except (TypeError, KeyError, IndexError):
        return {}


# ============================================================================ --write

def write() -> int:
    print("Navisworks MCP Phase 3/4 live test (write)", time.strftime("%Y-%m-%d %H:%M:%S"))
    status = step("get_session_status", "get_session_status", show=0)
    if not status or not status.get("has_document"):
        print("No document open.")
        return 1
    doc = status["document"]
    print(f"     {doc['title']}  units={doc['units']}  file={doc.get('file_path')}")
    probe = step("probe_api", "probe_api", show=0)
    if probe:
        (RESULTS / "probe_api_phase34.json").write_text(json.dumps(probe, indent=2), encoding="utf-8")
        check("probe_api: no missing members", probe["missing_count"] == 0, str(probe["missing"]))

    els = sample_elements(3)
    if len(els) < 2:
        print("Need at least 2 items.")
        return 1
    ids = [e["id"] for e in els]
    print("     targets:", [(e["id"], e["name"]) for e in els])
    expect: dict = {"stamp": STAMP, "item_ids": ids, "item_guids": [e.get("guid") for e in els], "source_title": doc["title"]}

    # ------------------------------------------------------------ user properties (ComApi)
    props = {"Review Status": "Open", "RFI": "RFI-012", "Score": 3, "Checked": True, "Session": STAMP}
    r = step("set_user_properties dry_run", "set_user_properties",
             {"item_ids": ids, "properties": props, "dry_run": True}, show=400)
    if r:
        check("dry_run covers every target", r.get("tabs_created", 0) + r.get("tabs_updated", 0) == len(ids),
              json.dumps(r.get("samples", [])[:1])[:300])
    step("set_user_properties", "set_user_properties", {"item_ids": ids, "properties": props}, show=400)
    got = step("get_user_properties", "get_user_properties", {"item_ids": ids, "tab": "MCP Review"}, show=0)
    t0 = tab_of(got, 0, "MCP Review")
    print("     read back:", t0)
    check("user props: text value", t0.get("Review Status") == "Open")
    check("user props: number stays numeric", isinstance(t0.get("Score"), (int, float)) and float(t0.get("Score")) == 3.0, repr(t0.get("Score")))
    check("user props: boolean stays boolean", t0.get("Checked") is True, repr(t0.get("Checked")))
    step("set_user_properties merge (update + remove one)", "set_user_properties",
         {"item_ids": ids[:1], "properties": {"Review Status": "Closed", "RFI": None}}, show=300)
    t0 = tab_of(step("get_user_properties after merge", "get_user_properties", {"item_ids": ids[:1], "tab": "MCP Review"}, show=0), 0, "MCP Review")
    check("merge: updated value", t0.get("Review Status") == "Closed", str(t0))
    check("merge: removed value", "RFI" not in t0, str(t0))
    check("merge: kept others", t0.get("Session") == STAMP, str(t0))
    ip = step("get_item_properties shows the tab", "get_item_properties", {"item_ids": ids[:1], "max_properties_per_item": 500}, show=0)
    if ip:
        cats = [c["category"] for c in ip["items"][0]["categories"]]
        check("tab visible in .NET properties", "MCP Review" in cats, str(cats))
    step("set_user_properties second tab", "set_user_properties", {"item_ids": ids[:1], "tab": "MCP Temp", "properties": {"x": 1}})
    step("remove_tab guard", "set_user_properties", {"item_ids": ids[:1], "tab": "MCP Temp", "remove_tab": True},
         expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    step("remove_tab", "set_user_properties", {"item_ids": ids[:1], "tab": "MCP Temp", "remove_tab": True, "confirm": True})
    allt = step("get_user_properties (all tabs)", "get_user_properties", {"item_ids": ids[:1]}, show=0)
    if allt:
        tabs = list(allt["items"][0]["user_tabs"].keys())
        check("removed tab gone, review tab kept", "MCP Temp" not in tabs and "MCP Review" in tabs, str(tabs))
    step("set_user_properties bad value", "set_user_properties", {"item_ids": ids[:1], "properties": {"x": {"a": 1}}},
         expect_ok=False, expect_code="INVALID_PARAMS")
    expect["user_props_item0"] = {"Review Status": "Closed", "Score": 3, "Checked": True, "Session": STAMP}

    # ------------------------------------------------------------ hyperlinks (ComApi)
    url = f"https://example.com/rfi/012?t={STAMP}"
    step("attach_link", "attach_link", {"item_ids": ids[:1], "url": url, "name": "RFI-012"}, show=300)
    again = step("attach_link duplicate skipped", "attach_link", {"item_ids": ids[:1], "url": url, "name": "RFI-012"}, show=300)
    if again:
        check("duplicate not added twice", again.get("already_linked") == 1, str(again))
    links = step("list_links", "list_links", {"item_ids": ids[:1], "include_model_links": False}, show=400)
    if links:
        urls = [l["url"] for it in links["items"] for l in it["links"]]
        check("link readable", url in urls, str(urls))
    step("attach_link label", "attach_link", {"item_ids": ids[1:2], "url": "Temp label", "kind": "label"})
    step("remove_all guard", "attach_link", {"item_ids": ids[1:2], "remove_all": True}, expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    step("remove_all", "attach_link", {"item_ids": ids[1:2], "remove_all": True, "confirm": True})
    l2 = step("list_links after remove", "list_links", {"item_ids": ids[1:2], "include_model_links": False}, show=0)
    if l2 is not None:
        check("links removed", len(l2["items"]) == 0, json.dumps(l2)[:200])
    expect["link_url"] = url

    # ------------------------------------------------------------ sets, viewpoint, clash test (subjects for comments/template)
    vp_name = f"VP {STAMP}"
    step("save_viewpoint", "save_viewpoint", {"name": vp_name, "folder": TAG})
    vp_path = f"{TAG}/{vp_name}"
    name0 = els[0]["name"]
    set_a, set_b = f"A {STAMP}", f"B {STAMP}"
    # A = one family of elements (first word(s) of the sample name), B = everything named: A vs B clashes, and a
    # TimeLiner schedule attached to A only leaves the rest of the model unscheduled.
    fam = " ".join(name0.split()[:2]) if len(name0.split()) > 1 else name0
    step("create_search_set A", "create_search_set", {"name": set_a, "folder": TAG,
         "conditions": [{"category": "Item", "property": "Name", "operator": "contains", "value": fam}]}, show=300)
    step("create_search_set B", "create_search_set", {"name": set_b, "folder": TAG,
         "conditions": [{"category": "Item", "property": "Name", "operator": "exists"}]}, show=300)
    a_path, b_path = f"{TAG}/{set_a}", f"{TAG}/{set_b}"
    test = f"{TAG} {STAMP}"
    step("create_clash_test", "create_clash_test", {"name": test, "selection_a": {"set": a_path}, "selection_b": {"set": b_path},
                                                  "test_type": "hard", "tolerance": 0.001}, show=300)
    run = step("run_clash_test", "run_clash_test", {"test_name": test, "confirm": True}, show=300, timeout=900)
    total = (run or {}).get("after", {}).get("total") if run else None
    print("     clash results:", total)
    expect.update({"viewpoint": vp_path, "set_a": a_path, "set_b": b_path, "clash_test": test, "clash_total": total})

    # ------------------------------------------------------------ 1.4: '/' in names (M11), numeric equals (M10), stale ids (H7)
    slash = f"Zone a/b {STAMP}"
    step("create_search_set with '/' in its name", "create_search_set", {"name": slash, "folder": TAG,
         "conditions": [{"category": "Item", "property": "Name", "operator": "contains", "value": fam}]}, show=300)
    esc = f"{TAG}/" + slash.replace("/", "\\/")
    ls14 = step("list_selection_sets (escaped)", "list_selection_sets", {"limit": 1000}, show=0)
    paths14 = [i.get("path") for i in (ls14 or {}).get("items", [])]
    check("a '/' inside a set name is escaped in the path", esc in paths14, str([x for x in paths14 if STAMP in (x or "")]))
    step("rename_set by escaped path", "rename_set", {"path": esc, "new_name": slash + " x"}, show=300)
    step("delete_set by the old unescaped form", "delete_set", {"path": f"{TAG}/{slash} x", "confirm": True}, show=300)
    ls14b = step("list_selection_sets after delete", "list_selection_sets", {"limit": 1000}, show=0)
    check("set with '/' renamed and deleted", not any(STAMP in (x or "") and "a\\/b" in (x or "") for x in
          [i.get("path") for i in (ls14b or {}).get("items", [])]))

    num = None
    props = step("get_item_properties (numeric)", "get_item_properties", {"item_ids": ids[:3], "max_items": 3}, show=0)
    for it in (props or {}).get("items", []):
        for cat in it.get("categories", []):
            for pr in cat.get("properties", []):
                if pr.get("type") in ("DoubleLength", "DoubleArea", "DoubleVolume") and pr.get("value"):
                    num = (it["id"], cat["category"], pr["name"], pr["value"])
                    break
            if num: break
        if num: break
    if num:
        number_only = num[3].split()[0]
        hit = step("find_items_by_property equals number without unit", "find_items_by_property",
                   {"category": num[1], "property": num[2], "operator": "equals", "value": number_only,
                    "scope_item_id": num[0], "limit": 5}, show=300)
        check(f"'{number_only}' equals '{num[3]}' ({num[1]} > {num[2]})", bool(hit and hit.get("total", 0) >= 1), str(hit)[:200])
        other = f"{float(number_only.replace(',', '')) * 1.01 + 1:.3f}"   # clearly different (1 % + 1)
        miss = step("find_items_by_property equals another number", "find_items_by_property",
                    {"category": num[1], "property": num[2], "operator": "equals", "value": other,
                     "scope_item_id": num[0], "limit": 5}, show=0)
        check("a different number does not match", miss is not None and miss.get("total") == 0, str(miss)[:200])
    else:
        skip("numeric equals", "no length/area/volume property on the sample elements")

    env = rpc("get_session_status", {})
    gen = env.get("id_generation")
    check("replies carry the id generation", isinstance(gen, str) and len(gen) > 6, str(gen))
    ok_same = rpc("get_item_properties", {"item_ids": ids[:1], "id_generations": [gen]})
    check("ids of the current generation are accepted", ok_same.get("ok") is True, str(ok_same.get("code")))
    stale = rpc("set_user_properties", {"item_ids": ids[:1], "properties": {"X": "1"}, "id_generations": ["0-old-0"]})
    check("ids of an older generation are refused with STALE_IDS (nothing written)", stale.get("code") == "STALE_IDS", str(stale)[:160])

    # ------------------------------------------------------------ comments
    body = f"MCP comment {STAMP}"
    step("add_comment viewpoint", "add_comment", {"target_kind": "viewpoint", "path": vp_path, "body": body + " vp"}, show=300)
    step("add_comment set", "add_comment", {"target_kind": "set", "path": a_path, "body": body + " set", "status": "active"}, show=300)
    first_result = None
    if total:
        res = step("get_clash_results", "get_clash_results", {"test_name": test, "limit": 1}, show=0)
        first_result = res["results"][0]["name"] if res and res.get("results") else None
    if first_result:
        step("add_comment clash_result", "add_comment", {"target_kind": "clash_result", "test_name": test,
                                                       "result_name": first_result, "body": body + " clash"}, show=300)
    else:
        skip("add_comment clash_result", "the test found no clashes")
    step("add_comment bad status", "add_comment", {"target_kind": "viewpoint", "path": vp_path, "body": "x", "status": "maybe"},
         expect_ok=False, expect_code="INVALID_PARAMS")
    one = step("list_comments viewpoint", "list_comments", {"target_kind": "viewpoint", "path": vp_path}, show=0)
    if one:
        check("viewpoint comment readable", any(c["body"] == body + " vp" for c in one["comments"]), str(one["comments"])[:200])
    scan = step("list_comments whole document", "list_comments", {"text_contains": STAMP}, show=0)
    if scan:
        check("scan finds all comments", scan["total"] == (3 if first_result else 2), f"total={scan['total']}")
    expect.update({"comment_body": body, "clash_result_commented": first_result})

    # ------------------------------------------------------------ review log (document database)
    s = step("log_review session", "log_review", {"kind": "session", "subject": f"Live test session {STAMP}",
                                                  "body": "Phase 3/4 live test"}, show=300)
    i = step("log_review issue", "log_review", {"kind": "issue", "subject": f"Clash needs RFI {STAMP}",
                                               "refs": {"clash_test": test, "clash_results": [first_result], "item_ids": ids[:1]}}, show=300)
    d = None
    if i:
        check("issue defaults to open", i.get("status") == "open")
        d = step("log_review decision closes issue", "log_review", {"kind": "decision", "subject": f"Reroute duct {STAMP}",
                 "relates_to": i["id"], "status": "closed"}, show=300)
    step("log_review bad relates_to", "log_review", {"subject": "x", "relates_to": 999999}, expect_ok=False, expect_code="NOT_FOUND")
    q = step("query_review_log", "query_review_log", {"text_contains": STAMP}, show=0)
    if q:
        check("log has 3 entries for this run", q["total"] == 3, f"total={q['total']}")
        refs = next((e["refs"] for e in q["entries"] if e["kind"] == "issue"), None)
        check("refs round-trip as JSON", isinstance(refs, dict) and refs.get("clash_test") == test, str(refs))
    if i:
        thread = step("query_review_log thread", "query_review_log", {"relates_to": i["id"]}, show=0)
        if thread:
            check("thread = issue + decision", thread["total"] == 2, f"total={thread['total']}")
    expect["log_ids"] = [x["id"] for x in (s, i, d) if x]

    # ------------------------------------------------------------ templates
    ex = step("export_template", "export_template", {"test_names": [test], "include_search_sets": False}, show=0)
    tpl_path = RESULTS / f"template_{STAMP}.json"
    if ex:
        tpl = ex["template"]
        tpl_path.write_text(json.dumps(tpl, indent=2), encoding="utf-8")
        print(f"     template: {ex['set_count']} sets, {ex['clash_test_count']} tests, warnings {ex['warnings']}")
        check("template has the test and both sets", ex["clash_test_count"] == 1 and ex["set_count"] == 2)
        cond = tpl["sets"][0]["conditions"][0] if tpl["sets"] and tpl["sets"][0].get("conditions") else {}
        print("     first condition:", json.dumps(cond)[:300])
        dry = step("import_template dry_run (skip existing)", "import_template", {"template": tpl}, show=0)
        if dry:
            check("dry run skips existing", dry["skipped"] == 3 and dry["clash_tests_created"] == 0, str(dry["actions"])[:300])
        imp = step("import_template rename", "import_template", {"template": tpl, "on_conflict": "rename", "dry_run": False}, show=600)
        if imp:
            check("import created 2 sets + 1 test", imp["sets_created"] == 2 and imp["clash_tests_created"] == 1, str(imp["warnings"]))
            new_test = next((a["name"] for a in imp["actions"] if a["type"] == "clash_test"), None)
            r2 = step("run imported test", "run_clash_test", {"test_name": new_test, "confirm": True}, show=300, timeout=900)
            if r2 is not None:
                check("imported test finds the same clashes", r2["after"]["total"] == total, f"{r2['after']['total']} vs {total}")
            step("delete imported test", "delete_clash_test", {"test_name": new_test, "confirm": True})
            for a in imp["actions"]:
                if a["type"] == "set" and a.get("action") == "create":
                    step(f"delete imported set {a['path']}", "delete_set", {"path": a["path"], "confirm": True})
            left = step("list_selection_sets after deleting imported sets", "list_selection_sets", {"limit": 1000}, show=0)
            gone = {a["path"] for a in imp["actions"] if a["type"] == "set" and a.get("action") == "create"}
            still = [i["path"] for i in (left or {}).get("items", []) if i.get("path") in gone]
            check("deleted sets are really gone (inside a folder)", not still, str(still))
        step("import_template wrong format", "import_template", {"template": {"format": "x"}}, expect_ok=False, expect_code="INVALID_TEMPLATE")
        # Audit: tolerances convert between units (a millimetre template into this document).
        tpl_mm = json.loads(json.dumps(tpl))
        tpl_mm["source_units"] = "Millimeters"
        for c in tpl_mm.get("clash_tests", []):
            c["tolerance"] = 25.4
            c["name"] = c["name"] + " mm"
        imm = step("import_template mm template", "import_template", {"template": tpl_mm, "on_conflict": "skip", "dry_run": False}, show=300)
        if imm:
            tname = next((a["name"] for a in imm["actions"] if a["type"] == "clash_test"), None)
            ts = step("get_clash_tests (mm import)", "get_clash_tests", show=0)
            tt = next((x for x in (ts or {}).get("tests", []) if x["name"] == tname), {})
            want = 25.4 * 0.001 / {"feet": 0.3048, "millimeters": 0.001, "meters": 1.0, "inches": 0.0254}.get(doc["units"].lower(), 0.3048)
            check("25.4 mm tolerance converted to document units", abs((tt.get("tolerance") or 0) - want) < 1e-6,
                  f"{tt.get('tolerance')} {doc['units']} (want {want:.6g})")
            if tname:
                step("delete mm test", "delete_clash_test", {"test_name": tname, "confirm": True})
    expect["template_file"] = str(tpl_path)

    # ------------------------------------------------------------ TimeLiner
    base = step("list_timeliner_tasks", "list_timeliner_tasks", {}, show=300)
    n0 = (base or {}).get("task_total", 0)
    step("list_timeliner_data_sources", "list_timeliner_data_sources", show=300)
    parent = f"MCP 4D {STAMP}"
    rows = [
        {"name": parent, "display_id": f"P{STAMP}", "planned_start": "2027-01-04", "planned_end": "2027-03-31"},
        {"name": "Zone A", "display_id": f"A{STAMP}", "set": a_path, "planned_start": "2027-01-04", "planned_end": "2027-01-29", "parent": f"P{STAMP}"},
        {"name": "Zone B", "display_id": f"B{STAMP}", "set": a_path, "planned_start": "2027-02-01", "planned_end": "2027-04-15", "parent": f"P{STAMP}"},
        {"name": "No link", "display_id": f"N{STAMP}", "planned_start": "2027-02-10", "planned_end": "2027-02-20", "parent": f"P{STAMP}", "task_type": "Temporary"},
    ]
    bad = [dict(rows[1], task_type="Nonsense"), dict(rows[1], planned_start="31/01/2027"),
           dict(rows[1], planned_start="2027-02-10", planned_end="2027-02-01")]
    v = step("create_timeliner_tasks validation", "create_timeliner_tasks", {"tasks": bad, "dry_run": False}, show=400)
    if v:
        # 3 field errors + (1.3.0, audit H5) each row's parent is not in this batch nor an existing task.
        field = [e for e in v["errors"] if "parent" not in e]
        check("invalid rows create nothing", v.get("created") == 0 and len(field) == 3
              and sum(1 for e in v["errors"] if "parent" in e) == 3, str(v["errors"]))
    dr = step("create_timeliner_tasks dry_run", "create_timeliner_tasks", {"tasks": rows}, show=400)
    if dr:
        check("dry run: no errors", not dr["errors"], str(dr["errors"]))
    cr = step("create_timeliner_tasks", "create_timeliner_tasks", {"tasks": rows, "dry_run": False}, show=400)
    if cr:
        check("4 tasks created", cr.get("created") == 4, str(cr))
    lt = step("list_timeliner_tasks after", "list_timeliner_tasks", {"include_counts": True, "name_contains": ""}, show=0)
    if lt:
        mine = [t for t in lt["tasks"] if t["path"].startswith(parent)]
        for t in mine:
            print(f"     {t['path']:<40} {t['task_type']:<10} {t['planned_start']} {t['planned_end']} {t['attached']} {t.get('attached_item_count')}")
        za = next((t for t in mine if t["name"] == "Zone A"), {})
        check("hierarchy built (3 children)", sum(1 for t in mine if t["depth"] == 1) == 3, str([t['path'] for t in mine]))
        check("Zone A linked to its set", za.get("attached") == "sets" and (za.get("attached_item_count") or 0) > 0, str(za))
        check("task count grew by 4", lt["task_total"] == n0 + 4, f"{n0} -> {lt['task_total']}")
    ck = step("check_task_links", "check_task_links", {}, show=0)
    if ck:
        print("     issue counts:", ck["issue_counts"])
        mine = [x for x in ck["issues"] if parent in (x.get("task") or "")]
        codes = {x["issue"] for x in mine}
        for want in ("no_attachment", "outside_parent_dates", "shared_geometry"):
            check(f"check_task_links finds {want}", want in codes, str(sorted(codes)))
    un = step("find_unattached_items", "find_unattached_items", {"limit": 5}, show=0, timeout=600)
    if un:
        print(f"     geometry {un['geometry_items']}, unattached {un['unattached_items']}, attached {un['attached_percent']}%")
        print("     summary:", un["summary"][:5])
        check("part of the model is unscheduled", 0 < un["unattached_items"] < un["geometry_items"],
              f"{un['unattached_items']} of {un['geometry_items']}")
    step("delete_timeliner_tasks guard", "delete_timeliner_tasks", {"tasks": [f"N{STAMP}"]}, expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    dl = step("delete_timeliner_tasks", "delete_timeliner_tasks", {"tasks": [f"N{STAMP}"], "confirm": True}, show=300)
    if dl:
        check("deleted 1 task (verified in the task list)", dl.get("deleted") == 1 and dl.get("tasks_removed_total") == 1 and "warning" not in dl, str(dl)[:200])
    # Audit H5: numeric P6 / MS Project ids in a schedule that already has at least five top-level tasks.
    lt0 = step("list tasks (top level)", "list_timeliner_tasks", {"limit": 1000}, show=0)
    top = sum(1 for t in (lt0 or {}).get("tasks", []) if t["depth"] == 0)
    fill = [{"name": f"MCP top {STAMP} {k}", "planned_start": "2027-05-03", "planned_end": "2027-05-07"} for k in range(max(0, 5 - top))]
    if fill:
        step("create filler top-level tasks", "create_timeliner_tasks", {"tasks": fill, "dry_run": False}, show=0)
    l1, l2, l3 = f"MCP L1 {STAMP}", f"MCP L2 {STAMP}", f"MCP L3 {STAMP}"
    three = [{"name": l1, "display_id": "1", "planned_start": "2027-06-01", "planned_end": "2027-06-30"},
             {"name": l2, "display_id": "2", "parent": "1", "planned_start": "2027-06-01", "planned_end": "2027-06-15"},
             {"name": l3, "display_id": "3", "parent": "2", "planned_start": "2027-06-01", "planned_end": "2027-06-05"}]
    c3 = step("create 3-level numeric-id tasks", "create_timeliner_tasks", {"tasks": three, "dry_run": False}, show=300)
    if c3:
        check("3 numeric-id tasks created", c3.get("created") == 3, str(c3)[:300])
    lt3 = step("list numeric-id tasks", "list_timeliner_tasks", {"name_contains": f"L3 {STAMP}", "limit": 10}, show=0)
    p3 = next((t["path"] for t in (lt3 or {}).get("tasks", []) if t["name"] == l3), None)
    check("numeric parents resolve to rows of the same import", p3 == f"{l1}/{l2}/{l3}", f"{top} top-level tasks before; {p3}")
    dels = [l1] + [f["name"] for f in fill]
    dd = step("delete_timeliner_tasks dry_run", "delete_timeliner_tasks", {"tasks": dels, "dry_run": True}, show=0)
    if dd:
        check("delete dry_run lists without deleting", dd.get("dry_run") is True and dd.get("child_tasks_also_deleted") == 2, str(dd)[:300])
    step("delete numeric-id tasks", "delete_timeliner_tasks", {"tasks": dels, "confirm": True}, show=0)
    expect["tasks"] = {"parent": parent, "children": ["Zone A", "Zone B"], "zone_a_set": a_path}

    # ------------------------------------------------------------ save a test copy
    target = RESULTS / f"{Path(doc['title']).stem}_mcp_test_{STAMP}.nwf"
    step("save_document_as wrong extension", "save_document_as", {"file_path": str(target.with_suffix('.rvt')), "confirm": True},
         expect_ok=False, expect_code="INVALID_PARAMS")
    step("save_document_as guard", "save_document_as", {"file_path": str(target)}, expect_ok=False, expect_code="CONFIRMATION_REQUIRED")
    sv = step("save_document_as", "save_document_as", {"file_path": str(target), "confirm": True}, show=400, timeout=900)
    if sv:
        check("test copy written", sv.get("saved") is True and sv.get("size_bytes", 0) > 0, str(sv))
        step("save_document_as never overwrites", "save_document_as", {"file_path": str(target), "confirm": True},
             expect_ok=False, expect_code="ALREADY_EXISTS")
    expect["saved_file"] = str(target)
    EXPECT.write_text(json.dumps(expect, indent=2), encoding="utf-8")
    print("     expectations written to", EXPECT)
    return summary()


# ============================================================================ --verify

def verify() -> int:
    print("Navisworks MCP Phase 3/4 live test (verify after reopen)", time.strftime("%Y-%m-%d %H:%M:%S"))
    exp = json.loads(EXPECT.read_text(encoding="utf-8"))
    stamp = exp["stamp"]
    status = step("get_session_status", "get_session_status", show=0)
    if not status or not status.get("has_document"):
        print("No document open.")
        return 1
    fp = (status["document"].get("file_path") or "")
    check("the saved test copy is open", Path(fp).name.lower() == Path(exp["saved_file"]).name.lower(), fp)

    got = step("get_user_properties", "get_user_properties", {"item_ids": exp["item_ids"][:1], "tab": "MCP Review"}, show=0)
    t0 = tab_of(got, 0, "MCP Review")
    if not t0 and exp["item_guids"][0]:
        got = step("get_user_properties by guid", "get_user_properties", {"instance_guids": exp["item_guids"][:1], "tab": "MCP Review"}, show=0)
        t0 = tab_of(got, 0, "MCP Review")
    print("     read back:", t0)
    for k, v in exp["user_props_item0"].items():
        check(f"persisted user property {k}", t0.get(k) == v or (isinstance(v, (int, float)) and not isinstance(v, bool)
                                                              and isinstance(t0.get(k), (int, float)) and float(t0[k]) == float(v)), repr(t0.get(k)))
    links = step("list_links", "list_links", {"item_ids": exp["item_ids"][:1], "include_model_links": False}, show=0)
    if links is not None:
        urls = [l["url"] for it in links["items"] for l in it["links"]]
        check("persisted hyperlink", exp["link_url"] in urls, str(urls))
    c = step("list_comments", "list_comments", {"text_contains": stamp}, show=0)
    if c:
        want = 3 if exp.get("clash_result_commented") else 2
        check("persisted comments", c["total"] == want, f"{c['total']} of {want}: {[x['target'] for x in c['comments']]}")
    q = step("query_review_log", "query_review_log", {"text_contains": stamp}, show=0)
    if q:
        check("persisted review log", q["total"] == 3, f"total={q['total']}")
    sets = step("list_selection_sets", "list_selection_sets", {"include_counts": True, "limit": 1000}, show=0)
    if sets:
        paths = {s["path"]: s for s in sets["items"]}
        check("persisted search sets", exp["set_a"] in paths and exp["set_b"] in paths)
    vps = step("list_saved_viewpoints", "list_saved_viewpoints", {"limit": 1000}, show=0)
    if vps:
        check("persisted viewpoint", any(v.get("path") == exp["viewpoint"] for v in vps.get("items", vps.get("viewpoints", []))))
    tests = step("get_clash_tests", "get_clash_tests", show=0)
    if tests:
        t = next((x for x in tests["tests"] if x["name"] == exp["clash_test"]), None)
        check("persisted clash test with results", t is not None and t["total"] == exp["clash_total"], str(t))
    lt = step("list_timeliner_tasks", "list_timeliner_tasks", {"include_counts": True, "name_contains": ""}, show=0)
    if lt:
        mine = [x for x in lt["tasks"] if x["path"].startswith(exp["tasks"]["parent"])]
        print("     tasks:", [(x["path"], x["attached"], x.get("attached_item_count")) for x in mine])
        za = next((x for x in mine if x["name"] == "Zone A"), {})
        check("persisted TimeLiner tasks", len(mine) == 3, str([x["path"] for x in mine]))
        check("persisted task -> set link", za.get("attached") == "sets" and (za.get("attached_item_count") or 0) > 0, str(za))

    # Template recreates the same test (exit gate: setup reusable in another document).
    tpl = json.loads(Path(exp["template_file"]).read_text(encoding="utf-8"))
    imp = step("import_template into reopened file", "import_template", {"template": tpl, "on_conflict": "rename", "dry_run": False}, show=400)
    if imp:
        new_test = next((a["name"] for a in imp["actions"] if a["type"] == "clash_test"), None)
        r2 = step("run imported test", "run_clash_test", {"test_name": new_test, "confirm": True}, show=300, timeout=900)
        if r2 is not None:
            check("template test reproduces clash count", r2["after"]["total"] == exp["clash_total"], f"{r2['after']['total']} vs {exp['clash_total']}")
    return summary()


if __name__ == "__main__":
    sys.exit(verify() if "--verify" in sys.argv else write())
