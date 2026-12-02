# Changelog

## 1.2.1 - 2026-12-02
Fixes from the first review on a real federated model (Snowdon Towers NWD, 5 discipline NWCs, 40k geometry items).
- Clash results name the element behind each geometry item (`element1` / `element2`: type, category, Revit Element ID,
  source NWC). Nested families resolve to the host element (a pipe bend, not its inner sub-component).
- `group_clash_results` by property reads the element's properties (Element > Id grouped 5/5 results; was 0);
  `model_pair` uses the discipline files inside an NWD/NWF instead of the single appended root.
- Grid locations no longer repeat the level ("C-3 : Level 2", was "C-3 : Level 2 : Level 2").
- `find_unattached_items` skips non-physical branches by default (MEP centre lines, load/room/space boundaries,
  lines, rooms, levels, grids; `exclude_categories` overrides) and reports them separately: 9,219 of 25,661 "unscheduled"
  items on Snowdon were centre lines. One top-down pass: 1.4 s instead of 24 s on 40k items. Rows include the element.
- Clash report snapshots are framed on each clash (section box + zoom around the two items, Item 1 red, Item 2 green),
  then the user's view and sectioning are restored; `image_mode="native"` keeps Clash Detective's own image. Reports
  list element type, category, Element ID and source file per side.
- Templates carry clash-test ignore rules (name, enabled). On import the rule is copied from a test in the target
  document (the API cannot create rules); a named warning is returned when none exists.
- Regression on the real model: read 28/28, write 53/53, Phase 3/4 96/96.

## 1.2.0 - 2026-12-02
- Phase 3 write-back & memory: `set_user_properties`, `get_user_properties`, `attach_link`, `list_links`,
  `add_comment`, `list_comments`, `log_review`, `query_review_log` (review log inside the NWF/NWD database),
  `export_template` / `import_template` (portable JSON: search sets with exact native conditions, clash tests with
  set links), `save_document_as` (new file only, never overwrites).
- Phase 4 TimeLiner 4D QA: `list_timeliner_tasks`, `find_unattached_items`, `check_task_links`,
  `create_tasks_from_sets`, `create_tasks_from_csv`, `delete_timeliner_tasks`, `list_timeliner_data_sources`,
  `export_4d_qa_report` (HTML + CSV).
- Verified live on Navisworks Manage 2027: Phase 3/4 write pass 96/96; after Save As, close and reopen 25/25 (user
  properties, links, comments, review log, sets, viewpoint, clash test, TimeLiner tasks and set links persist; the
  imported template's test finds the same 29 clashes); server-side CSV import and 4D report pass live.
- Fixed during live test: TimeLiner tasks created through the API did not show in the TimeLiner window and were lost
  on save; edits now run in a document transaction. Planned/actual end before start is refused (Navisworks silently
  clamps it).
- probe_api checks the Phase 3/4 members (missing 0 on 2027). 53 tools.

## 1.1.0 - 2026-12-01
- Restructured to the Revit / Civil 3D MCP layout: build.bat, setup_server.bat, build_package.bat (installer zip with a
  one-file server exe, probed against a fake bridge before promotion), install.bat / uninstall.bat with
  `--configure-clients` for Claude Desktop and Codex / ChatGPT desktop, publish scripts, tests\run_*.bat.
- Plugin deployed as a per-user Autodesk bundle (no admin rights); built per Navisworks year, refs\<year> copies.
- Phase 0: `probe_api` (version-sensitive API members with real signatures), live test script.
- Phase 1: `capture_view_image` (image content), `get_item_bounding_box` (+ grid/level), `zoom_to_items`,
  `set_section_box`, `save_viewpoint`, `audit_model_freshness`, `check_property_completeness`.
- Phase 2: `find_items` (AND/OR), `create_selection_set`, `rename_set`, `move_set`, `delete_set`, OR groups in
  `create_search_set`, `create_clash_test`, `update_clash_test`, `delete_clash_test`, `update_clash_results`,
  `group_clash_results`, `export_clash_report` (HTML with snapshots + CSV).
- Verified live on Navisworks Manage 2027 (24.0.1453.24): 27/27 read/view and 52/52 write steps pass.
- Fixed: property searches returned only the file node (Navisworks prunes below a match by default) - new
  `prune_below_match` option, forced off for `geometry_only`; property values shown as "Double:1" now formatted by type
  with units; `run_clash_test` read the test after Navisworks disposed it; frozen exe printed a closed-stream traceback
  at end of input.

## 1.0.0 - 2026-12-01
- First version: 15 tools (session, tree, properties, search, selection, visibility, viewpoints, search sets, clash
  tests / results / run), loopback bridge with token, UI-thread marshalling with modal-dialog guard.
