# Navisworks MCP bridge

Lets Claude (Desktop / Code), ChatGPT desktop / Codex and Gemini (Gemini CLI / Antigravity) inspect and control a
**live Autodesk Navisworks Manage** session over the Model Context Protocol: model tree and properties, search,
selection, visibility, snapshots, section boxes, viewpoints, sets, model QA, and the full Clash Detective loop (author
tests, run, group, triage, report).

Same layout and tooling as the Revit and Civil 3D MCPs: a plugin inside the host application, a one-file server exe,
`*.bat` scripts that log to `*_result.txt`, and an installer zip in `dist\`.

```
MCP client ──stdio──► navisworks-mcp-server.exe (Python, FastMCP, 53 tools)
                         │ HTTP JSON-RPC 127.0.0.1:48027 + token (%LOCALAPPDATA%\NavisworksMcp\config.json)
                         ▼
                      NavisworksMcpPlugin.dll (inside Roamer.exe) ──UI-thread marshalling──► Navisworks .NET API
```

## Install (end users)

Unzip `NavisworksMcp.zip`, run `install.bat` (no admin rights). See `INSTALL.txt`.

## Build from source

| Step | Script | Log |
|---|---|---|
| One-time: Python venv with the pinned MCP SDK, dev client snippets | `setup_server.bat` | `setup_result.txt` |
| Build the plugin for each installed Navisworks Manage (2027/2026/2025/2024) and deploy it as a per-user bundle; copies the API DLLs to `refs\<year>\` | `build.bat` | `build_result.txt` |
| Offline test of the server against a fake bridge | `tests\run_smoke_test.bat` | `tests\results\smoke_test.txt` |
| Live test against Navisworks with a model open (read + view state) | `tests\run_live_bridge.bat` | `tests\results\live_bridge.txt` |
| Live test including document writes (unsaved test sets / viewpoint / clash test) | `tests\run_live_write.bat` | `tests\results\live_write.txt` |
| Installer + source zips, exe probed before promotion | `build_package.bat` | `package_build.txt` |
| Push to GitHub / publish release | `publish_to_github.bat`, `publish_release.bat` | `publish_result.txt`, `release_result.txt` |

Needs: .NET SDK 8+ (the build targets .NET Framework 4.8 via the `Microsoft.NETFramework.ReferenceAssemblies`
package), Python 3.10+, Navisworks Manage. The version lives in `server\catalog.py` (`BRIDGE_VERSION`) and must match
`<Version>` in `plugin\NavisworksMcpPlugin.csproj`.

## Layout

```
plugin/                 C# plugin (net48, x64). Directory.Build.props: obj per year. local.props.example.
  src/Plugins.cs        AddInPlugin "MCP Bridge" (start/stop/status) + EventWatcherPlugin (auto-start)
  src/BridgeServer.cs   loopback HTTP/1.1 on TcpListener (no HTTP.sys / admin), token, Origin/Host checks
  src/UiDispatcher.cs   UI-thread marshalling, timeouts, modal-dialog guard, abandon-on-timeout
  src/Late.cs           late binding for version-sensitive API members (UNSUPPORTED instead of load failure)
  src/Handlers/*.cs     session, tree/properties, selection, view, audits, sets, clash read + authoring, probe
server/                 MCP server (flat modules for PyInstaller): server.py (entry), app.py, tools_core.py,
                        tools_see.py, tools_clash.py, bridge_client.py, report.py, client_config.py, catalog.py
package/                install.bat, uninstall.bat, INSTALL.txt, check_user.ps1
tools/                  deploy_plugin.ps1 (bundle + PackageContents.xml), probe_exe.py, write_client_configs.py,
                        publish_release.ps1
tests/                  fake_bridge.py, live_bridge.py, run_*.bat → tests/results/
```

Plugin deployment: Navisworks has no `.addin` manifest. The plugin ships as an Autodesk bundle,
`%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle\PackageContents.xml` + `Contents\v24\NavisworksMcpPlugin.dll`
(series Nw24 = 2027, Nw23 = 2026, Nw22 = 2025, Nw21 = 2024), per user, no admin rights. One bundle holds every
built version side by side; each Navisworks loads its own. Run one Navisworks at a time: the first one opened owns the
bridge port (48027), a second instance logs that the port is taken and stays without the bridge.

**Navisworks 2024** (verified live on 21.4, the same suites as 2027: read 28/28, write 53/53, Phase 3/4 109/109, 4D):
all 53 tools work. API differences are isolated in `plugin/src/Handlers/Compat.cs` (built with `NAVISWORKS2024`):
clash Assigned To / Approved By and comment authors are plain text in 2024, status edits carry no user, and there is no
clash-test priority or 64-bit property type (templates from 2025+ convert such values to Int32/Double). Models saved by
a newer Navisworks do not open in 2024.

## Tools

| Tool | Effect | Notes |
|---|---|---|
| `ping` | read | diagnoses: not running / plugin not loaded / bridge stopped / modal dialog / UI busy / no document / ready |
| `get_session_status` | read | version, title, file path, units, models (`m0`, `m1` …), selection count, clash test count |
| `get_model_hierarchy` | read | `max_depth`, `max_items`, `max_children_per_node`, drill down with `root_item_id` |
| `find_items_by_property` | read | equals / not_equals / contains / exists / missing / greater_than / less_than, paginated |
| `get_selected_items_properties` | read | capped items × properties, optional category filter |
| `get_item_properties` | read | same, by item id (e.g. clash Item 1/2) without touching the selection |
| `select_items` | view | by ids / InstanceGuids / filter; replace / add / remove / clear; optional zoom |
| `set_visibility_and_override` | view | hide, unhide (incl. ancestors), isolate, colour, transparency, resets |
| `list_saved_viewpoints` / `activate_saved_viewpoint` | read / view | by guid, path `Folder/Sub/Name` or unique name |
| `list_selection_sets` / `create_search_set` | read / document | native live search set, `dry_run`, folders, never overwrites |
| `get_clash_tests` / `get_clash_results` | read | counts per status; results with distance, centre, grid, Item 1/2 |
| `run_clash_test` | document | `confirm=true` required on both the MCP and plugin side |

### Added in v1.1 (roadmap Phases 0–2)

| Tool | Phase | Effect | Notes |
|---|---|---|---|
| `probe_api` | 0 | read | which version-sensitive API members exist in this Navisworks, with signatures |
| `capture_view_image` | 1 | read | PNG/JPEG of the live view returned as MCP image content (the AI can see it) |
| `get_item_bounding_box` | 1 | read | min/max/centre/size per item + combined box + grid/level location |
| `zoom_to_items` | 1 | view | fit view to targets, optional select |
| `set_section_box` | 1 | view | around items / explicit box / clear / get / raw clipping JSON |
| `save_viewpoint` | 1 | document | saves current camera + section into a folder, never overwrites |
| `audit_model_freshness` | 1 | read | loaded vs source file dates, `stale`, `cache_older_than_source`, unit mismatches |
| `check_property_completeness` | 1 | read | missing/empty required properties by model or category, with samples |
| `find_items` | 2 | read | AND/OR condition groups, optional property values per match |
| `create_selection_set` | 2 | document | static set from ids / GUIDs / filter / groups / current selection |
| `rename_set` / `move_set` / `delete_set` | 2 | document | delete needs `confirm=true` |
| `create_search_set` | 2 | document | now also OR `condition_groups` |
| `create_clash_test` | 2 | document | A/B from sets (linked) or explicit items, type, tolerance, `dry_run` |
| `update_clash_test` / `delete_clash_test` | 2 | document | rename, type, tolerance, selections; delete needs `confirm=true` |
| `update_clash_results` | 2 | document | bulk status / assignee / description / comment; `dry_run` by default |
| `group_clash_results` | 2 | document | by level, grid, level+grid, model pair, property, status, assignee; `dry_run` by default |
| `export_clash_report` | 2 | files | HTML with per-clash snapshots (Item 1 red, Item 2 green) + CSV, view restored after |

`select_items`, `set_visibility_and_override`, `get_item_bounding_box`, `zoom_to_items` and `set_section_box`
accept `condition_groups` as a target. Reports go to `Documents\NavisworksMcp\reports` unless `output_dir`
or `NAVISWORKS_MCP_REPORT_DIR` is set.

### Added in v1.2 (roadmap Phases 3–4)

| Tool | Phase | Effect | Notes |
|---|---|---|---|
| `set_user_properties` / `get_user_properties` | 3 | document | custom property tab (default "MCP Review") on items via the COM API; numbers/booleans keep their type; merge/replace; `remove_tab` needs `confirm=true` |
| `attach_link` / `list_links` | 3 | document | hyperlinks or labels on items (e.g. the RFI for a clash); no duplicates; `remove_all` needs `confirm=true` |
| `add_comment` / `list_comments` | 3 | document | Navisworks comments on viewpoints, sets and clash results; whole-document scan with filters |
| `log_review` / `query_review_log` | 3 | document | append-only review log (notes, decisions, issues, actions) in the file's own database: travels inside the NWF/NWD |
| `export_template` / `import_template` | 3 | files / document | search sets (exact native conditions) + clash tests (type, tolerance, A/B set links) as portable JSON; import defaults to `dry_run` |
| `save_document_as` | 3 | files | Save As a **new** .nwf/.nwd; never overwrites any file or the open file; needs `confirm=true` |
| `list_timeliner_tasks` | 4 | read | task tree with dates, type, progress and what each task is attached to |
| `find_unattached_items` | 4 | read / view | geometry no active task schedules, summary by level > category, attached %; optional `select_in_navisworks` |
| `check_task_links` | 4 | read | no / empty attachments, unknown task types, missing dates, children outside parent dates, geometry shared by tasks |
| `create_tasks_from_sets` / `create_tasks_from_csv` | 4 | document | one task per set, or schedule rows from P6/MSP/Excel CSV (headers auto-detected, any date format); `dry_run` by default; any invalid row → nothing created |
| `delete_timeliner_tasks` | 4 | document | with child tasks; needs `confirm=true` |
| `list_timeliner_data_sources` | 4 | read | provider, project, last sync, field mapping |
| `export_4d_qa_report` | 4 | files | HTML + CSVs: task issues and unscheduled geometry |

Write-back data is stored when the user saves the NWF/NWD; source models are never changed. Verified on 2027
(tests\live_phase34.py): everything above survives Save As → close → reopen, and an imported template reproduces the
original clash test's results.

Clash results, reports and 4D rows also give the **element** behind each geometry item (Revit Element ID, category,
source NWC), because clash items are the geometry children (e.g. "Solid") that carry no element properties.

**Item ids** are Selection-Tree index paths (`m0/3/1`). They are fast and exact, and stay valid until models are
appended, removed or reloaded. InstanceGuids are returned too where the source app provides them.


## Engineering notes

- **UI thread.** All API calls run through `UiDispatcher.Invoke` (`BeginInvoke` + wait with timeout).
  A request that times out before it starts is cancelled and never runs later. One that started reports
  `OPERATION_STILL_RUNNING` so the AI does not repeat it.
- **Modal dialogs.** A modal dialog's message loop still pumps posted callbacks, so running API calls there would
  re-enter Navisworks. Each work item checks whether the main window is disabled (Win32 `IsWindowEnabled`) and
  returns `MODAL_DIALOG_OPEN` instead. `/health` reports the same flag without touching the UI thread.
- **Security.** The bridge binds to loopback only, needs a 192-bit token from `config.json`, rejects requests with
  an `Origin` header (browser CSRF) and requests whose `Host` header is not loopback (DNS rebinding).
- **Limits.** Every list is paginated or capped (`limit` ≤ 500 for finds, ≤ 200 for clash results,
  tree ≤ 2000 nodes, property values truncated to 500 characters by default).
- **Search semantics.** `equals` in `find_items_by_property` compares display text in managed code, because native
  equality is type-sensitive. `greater_than` / `less_than` use the first number in the display text (display units).
  Search sets store native conditions; for numeric/length values `contains` is the reliable choice.
- **TimeLiner edits run inside a document transaction.** Without one, `DocumentTimeliner.TaskAddCopy` updates the
  data the API reads but the TimeLiner window keeps its own cached task tree, writes it back on the next UI edit and
  saves that copy, so API-created tasks vanished. Wrapped in `Document.BeginTransaction` they appear in the window at
  once and persist. Navisworks also silently clamps a planned start after the end, so such rows are refused.
- **Optional assemblies.** ComApi and TimeLiner code live in their own handler classes and are JIT-bound on first use;
  if one is missing only those tools return `COMAPI_UNAVAILABLE` / `TIMELINER_UNAVAILABLE`.
- **Version-sensitive API members** are late-bound (`plugin/src/Late.cs`): view image generation, clipping planes, grids,
  saved-item insert/rename/move/remove, clash test add/edit/remove, result status/assignee/description/comments,
  set-linked clash selections and OR search groups. If 2027 lacks or renamed one, only that tool returns
  `UNSUPPORTED` naming the member; `probe_api` lists them all with the real signatures so the fix is one round trip.


## Troubleshooting

| Symptom | Fix |
|---|---|
| No *MCP Bridge* button | bundle not loaded: check `%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle\PackageContents.xml` and re-run install.bat / build.bat |
| `PLUGIN_NOT_LOADED` | `config.json` never created → plugin never loaded |
| `BRIDGE_STOPPED` | press *MCP Bridge*, or port taken by a 2nd Navisworks instance → change `port` |
| `UNAUTHORIZED` | token changed → nothing to do, the server re-reads `config.json` on every call |
| `UI_THREAD_TIMEOUT` | Navisworks busy (loading/rendering/clash run). Retry or raise `uiTimeoutMs` |
| `UNSUPPORTED` from a tool | that API member differs in this release: run `probe_api` (or `tests\run_live_bridge.bat`) and report `tests\results\probe_api.json` |

## MCP clients (1.5.0)

`install.bat` adds the server to every client it finds, keeps the other servers and settings in each file, and backs
the file up first; `uninstall.bat` removes the entry again.

| Client | File | Notes |
|---|---|---|
| Claude Desktop | `claude_desktop_config.json` (every copy the installed app reads) | |
| Codex / ChatGPT desktop | `~/.codex/config.toml` | `tool_timeout_sec = 3600` (their default is 60 s) |
| Gemini CLI | `~/.gemini/settings.json` (`%GEMINI_CLI_HOME%\.gemini\` when set) | `"timeout": 3600000` ms (default 10 min); a timeout you set is kept |
| Google Antigravity | `~/.gemini/config/mcp_config.json`, and `~/.gemini/antigravity/mcp_config.json` of earlier releases | |

By hand: copy "navisworks" from the snippet next to the installed server (`%LOCALAPPDATA%\NavisworksMcpBridge\`), or
for Gemini CLI run `gemini mcp add navisworks "<path of navisworks-mcp-server.exe>"`.

## Item ids, names and approvals (1.4.0)

- **Item ids** (`m0/3/1`) are positions in the Selection Tree. If the model changes (append, remove, reload, refresh,
  another file) after ids were returned, calls that pass them are refused with `STALE_IDS`: re-run the query.
- **Names containing '/'** are written with `\/` in paths (`Zones/Ducts\/Supply` is the set "Ducts/Supply" in folder
  "Zones"). The unescaped form is still accepted when it is unambiguous.
- **equals on numbers:** `value: "300"` matches a length shown as `300 mm`; search sets saved with
  `create_search_set` keep Navisworks' own comparison (use `contains` there for numbers with units).
- **Approvals:** clients that support MCP elicitation ask you before every change made with `confirm=true`. From
  1.5.0 this is decided on the arguments as the tool receives them, so `"true"`, `1` or a stray `dry_run` cannot skip
  the question.
- **Release builds** install the exact, hash-checked dependency set in `server\requirements-lock.txt`.

## File folders (1.3.0)

Tools that read or write files (`create_tasks_from_csv`, `import_template`, `export_template`, `export_clash_report`,
`export_4d_qa_report`, `save_document_as`) only use:

- `Documents\NavisworksMcp` (relative names are created there; reports default to `Documents\NavisworksMcp\reports`),
- the folder of the document open in Navisworks,
- folders you add to `%LOCALAPPDATA%\NavisworksMcp\config.json`:

```json
{ "allowedFolders": ["D:\\Projects\\Tower A\\Coordination", "\\\\fileserver\\bim\\exports"] }
```

Network (UNC) paths are refused unless listed there. Anything else returns `PATH_NOT_ALLOWED` with the allowed list.
`attach_link` hyperlinks must be `http(s)` addresses or existing local files/folders; from 1.5.0 a local target must
lie in the folders above, and programs and scripts (.exe, .bat, .cmd, .ps1, .vbs, .js, .msi, .lnk ...) are never linked.
The plugin keeps `allowedFolders` and any other key of your own when it rewrites config.json.

## Licence

PolyForm Noncommercial 1.0.0 (see LICENSE.md). Commercial use requires a separate licence from the copyright holder.
