# Changelog

## 1.5.0 - 2026-12-08
Gemini CLI and Google Antigravity as clients, and the fixes taken from a second independent audit (Gemini, 2026-12-08;
every finding was checked against the code and the MCP SDK before it was merged). Server contract suite 77/77; the
plugin compiles without warnings for Navisworks 2024 and 2027.
- **Gemini CLI and Antigravity:** `install.bat` adds "navisworks" to Gemini CLI (`~/.gemini/settings.json`, with a
  one-hour `timeout`; Gemini CLI's default is 10 minutes) and to Antigravity (`~/.gemini/config/mcp_config.json`, and
  `~/.gemini/antigravity/mcp_config.json` of earlier releases), next to Claude Desktop and Codex / ChatGPT desktop;
  `uninstall.bat` removes it. A `gemini_config_snippet.json` is written beside the other snippets. Codex: the entry is
  also added when `~/.codex` exists without a `config.toml` yet, and a '[' line inside another server's multi-line
  array or string is no longer read as a table header.
- **Approval could be skipped (security):** the user was only asked when `confirm` arrived as the JSON value `true`.
  The SDK also accepts "true", 1 or "yes" and turns them into true, so those ran a confirmed change without the
  question; so did `confirm=true` with `dry_run=true` on a tool that has no dry run (the unknown argument is dropped
  and the change is real). The question is now decided on the arguments as the tool receives them. A dry run that is
  the tool's default (`update_clash_results`) is no longer put to the user.
- **Files:** a refused path is refused before anything is looked up, so the answer no longer tells whether a file
  outside the allowed folders exists (`export_template`, `import_template`); relative template paths are taken under
  Documents\NavisworksMcp; drive-relative paths ("C:x.json") are refused; a network path is refused without contacting
  the server it names; '..' is collapsed on every code path. **`attach_link`:** a link to a local file must lie in the
  allowed folders, and links to programs and scripts (.exe, .bat, .ps1, .lnk ...) are refused in the server and the plugin.
- **config.json keeps your settings:** when the plugin rewrote config.json (new token, repaired file) it dropped
  every key it does not manage, including `allowedFolders`. They are kept now.
- **Reports:** text that a spreadsheet would run as a formula (cells starting with = + - @) is written with a leading
  apostrophe in the CSV files, numbers excepted; all values in the 4D report are HTML-escaped; two reports written in
  the same second no longer overwrite each other.
- **Plugin:** deleting TimeLiner tasks commits its transaction after a failure too (`PARTIAL_WRITE`), and a task
  passed together with its parent is counted once; a template with two clash tests of the same name no longer creates
  duplicates; a folder moved into itself is refused before any folder is created; a failed section box no longer moves
  the camera; negative tolerances and padding are refused; duplicate property names in a user tab no longer fail the
  call; 64-bit unsigned values compare as numbers; paging cannot overflow; Host / Content-Length may appear once and
  chunked requests are refused; COM objects are released per item in the property and link tools; the item cache and
  event handlers are released when the document changes or the plugin unloads.
- **Schema:** `max_targets` is exposed on the tools whose errors say "raise max_targets"; `find_unattached_items` is
  no longer annotated read-only (it can change the selection); an unknown `column_map` key is an error.
- Not taken from that audit: requiring a `version` in templates (hand-written templates without one keep working) and
  a nullable `formats` default on `export_clash_report` (the default stays visible in the schema).

## 1.4.0 - 2026-12-03
The remaining items of the 2026-12-02 audit. Verified live on Navisworks Manage 2024 (21.4) and 2027 (24.0): read 28/28,
write 53/53, Phase 3/4 126/126, 4D report, save / close / reopen 25/25 in each; server contract suite 34/34.
- **Stale item ids (H7):** every reply carries an id generation; the server remembers the generation each item id was
  returned under and sends it back with that id. After a model is appended, removed, reloaded or refreshed, or another
  file is opened, calls with old ids are refused with `STALE_IDS` and change nothing. Nothing changes for callers.
- **Saved-item delete fixed:** deleting a set inside a folder reported success but left it in place (the API's
  Remove(item) only removes top-level items and returns false otherwise). Removal now uses Remove(folder, item) /
  RemoveAt and checks the item is gone (`NOT_REMOVED` otherwise); TimeLiner deletes report the tasks really removed.
- **Numeric equals (M10):** `equals` / `not_equals` compare numbers when the value is a number and the property is
  numeric: '300' matches '300 mm'; a unit in the value must match the property's. Text properties are unchanged.
- **'/' in names (M11):** a '/' inside a set, folder, viewpoint or task name is written '\/' in paths, so such items can
  be addressed and templates split them correctly. Names without '/' keep their paths; the old form is still accepted.
- **User approval (H4):** with an MCP client that supports elicitation, every `confirm=true` change is put to the user
  first (`DECLINED_BY_USER` when declined); other clients keep the confirm flag.
- **Large reports (M14):** clash report rows are fetched in pages of 2,000 and snapshots travel as temporary files
  (removed after the HTML is written) instead of base64 inside one reply. `image_width` / `image_height` exposed.
- **No UI stalls (M12):** `audit_model_freshness` checks source files off the UI thread with an 8 s overall limit
  (unreachable shares are reported as timed out); the instance-GUID lookup is built once per id generation.
- **Plumbing (L8-L10, L13, L16):** hash-locked release dependencies (`server\requirements-lock.txt`, pip
  `--require-hashes`); late-bound calls keep stack traces; accept-loop back-off and a connection cap; wait handles
  disposed; isolate / snapshot side effects stated in the tool descriptions; unit labels read per call.
- **Cleanup:** shared condition models (`conditions` and clash-side `condition_groups` are now typed), one set lookup,
  one status parser, one box/clipping helper; dead code removed (unused late-binding helpers, the untested TimeLiner
  write strategies); `Nw.cs` split by topic; the probe fails a build whose plugin and server versions differ.
  `max_value_chars` exposed on the property tools.

## 1.3.0 - 2026-12-03
Hardening from an independent audit (protocol, security, concurrency, data integrity), and Navisworks Manage 2024 support.
- **Navisworks Manage 2024** (series Nw21): built, packaged and installed alongside 2027 from the same source. The 2024
  API differences (text assignees and comment authors, no status user, no test priority, no 64-bit property values)
  are handled in `Compat.cs`; found by diffing the full public API of both releases. Live on Navisworks 2024 (21.4) with a Snowdon
  model: read 28/28, write 53/53, Phase 3/4 109/109, 4D report OK; probe_api reports no missing members.
- **Errors are errors:** a tool reply with `ok:false` is returned to the client as an MCP error (`isError`), with the
  envelope kept; long calls send a progress heartbeat every 15 s so clients do not time out.
- **One call at a time:** the server serialises bridge calls; the plugin refuses re-entrant calls with
  `NAVISWORKS_BUSY` instead of running two on the UI thread. Oversized requests fail locally with `PAYLOAD_TOO_LARGE`
  (plugin answers 413).
- **File folders:** file tools are limited to Documents\NavisworksMcp, the open document's folder and
  `allowedFolders` in config.json; UNC paths only when listed (`PATH_NOT_ALLOWED`). Hyperlinks must be http(s) or an
  existing local file. Model text, comments and the review log are declared data, not instructions, in the server
  instructions. The bridge URL override only accepts this PC unless `NAVISWORKS_MCP_ALLOW_REMOTE=1`.
- **TimeLiner CSV/sets:** parents resolve to earlier rows of the same import first (numeric P6/MS Project IDs no longer
  hit an existing task's index); an unknown parent is a dry-run error; a failure mid-write is reported as
  `PARTIAL_WRITE` and the transaction is always committed. CSV encoding is detected (BOM, UTF-8, ANSI code page;
  `encoding=` to force, e.g. cp1256). Large schedules are paged; more than 2,000 rows is refused before upload.
  `delete_timeliner_tasks` has `dry_run`; the all-zero GUID never matches a task.
- **Clash edits:** `update_clash_results` runs in one document transaction (one undo step) and reports
  `partial_write`; plugin `dry_run` defaults now match the tools.
- **Search:** `find_items_by_property` with managed filters (numeric, regex, Source File) no longer misses items
  below pruned branches; `match_by` is honoured in `return_properties` and audit grouping; "1,200" parses as 1200.
- **Templates:** import runs a full dry run before writing; tolerances convert between document units (ft ↔ mm);
  only enum names are accepted (not numbers).
- **Other:** config saved atomically; review-log `since` accepts any date and `text_contains` treats % and _ literally;
  `audit_model_freshness` is long-running; COM objects released per item in user-property and link tools; report
  file names include seconds; set rename by case only works.
- Not changed yet (interface decisions pending): addressing by id generation, escaping "/" in names, numeric
  `equals` on unit values, image paging in very large reports.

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
