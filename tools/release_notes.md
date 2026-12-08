Navisworks MCP bridge 1.5.0

Connects Claude Desktop, Codex / ChatGPT desktop, Gemini CLI and Google Antigravity to a live **Autodesk Navisworks
Manage 2024 or 2027** session.

**Install:** download `NavisworksMcp.zip`, unzip, close Navisworks and Claude Desktop, run `install.bat` (no admin
rights), restart your MCP client, open a model in Navisworks, then ask: "Ping Navisworks and tell me which model is open."

**53 tools**
- See & locate: model tree, properties, AND/OR search, selection and visibility, snapshots the AI can look at, bounding
  boxes with grid/level, section boxes, viewpoints, model freshness and property-completeness QA.
- Clash loop: selection/search sets, create/update/run/delete clash tests, group (level, grid, discipline, element
  property), bulk triage, HTML/CSV reports with a framed snapshot per clash. Each clash names its Revit element
  (type, category, Element ID, source NWC).
- Write-back & memory: custom property tabs, hyperlinks, comments, a review log stored inside the NWF/NWD, portable
  JSON templates for search sets and clash tests (with ignore rules), Save As to a new file (never overwrites).
- TimeLiner 4D QA: task list, geometry no task schedules (non-physical categories excluded), task-link and date checks,
  tasks from sets or a P6/MSP/Excel CSV, 4D QA report.

Changes to the document are dry runs first and need confirmation; source models are never modified.

**What's new in 1.5.0**
- **Gemini CLI and Google Antigravity** are set up by the installer, next to Claude Desktop and Codex / ChatGPT desktop.
- **Security fix:** a change could run without the approval question when `confirm` was sent as "true", 1 or "yes",
  or together with a `dry_run` the tool does not have. Update if you use a client that asks for approval.
- `attach_link`: local link targets must be in the allowed folders; programs and scripts are never linked.
- The plugin no longer drops `allowedFolders` when it rewrites config.json.
- Report CSVs are safe to open in a spreadsheet (formula cells neutralised); reports written in the same second no
  longer overwrite each other.
- TimeLiner delete, template import, set move, section box and several input checks made more robust.

**Since 1.3.0 (1.4.0)**
- Item ids that went stale after a model change are refused (`STALE_IDS`) instead of hitting the wrong element.
- Deleting a set inside a folder now really deletes it (it was reported as deleted but stayed).
- `equals` matches numbers with units ('300' matches '300 mm'); names containing '/' can be addressed ('Ducts\/Supply').
- Clients that support it ask you before every confirmed change; large clash reports are paged.

**Also since 1.2.1 (1.3.0)** - hardening after an independent audit, plus Navisworks 2024
- **Navisworks Manage 2024 support:** the installer adds the plugin for every installed 2024 and 2027; all 53 tools work in both.
- Tool failures reach the client as real MCP errors; long operations send progress so clients don't time out.
- One request at a time: Navisworks is never asked to run two operations at once (`NAVISWORKS_BUSY`).
- File tools only use `Documents\NavisworksMcp`, the open model's folder and folders you list under `allowedFolders`
  in config.json (network shares only when listed). Hyperlinks must be web addresses or existing local files.
- TimeLiner imports with numeric P6 / MS Project IDs attach to the right parent; an unknown parent stops the dry run;
  CSV encoding is detected (or set with `encoding`, e.g. cp1256); deletes have a dry run.
- Bulk clash edits are one undo step; template tolerances convert between ft and mm; "1,200" reads as 1200.

**Upgrading:** reports and templates now default to `Documents\NavisworksMcp`; add other folders to `allowedFolders`.

**Verified (2026-12-08):** server contract suite 77/77; offline smoke test OK (53 tools); packaged exe probe OK.
Live on Navisworks Manage 2024 and 2027 (Snowdon Towers sample, 1.5.0 plugin), identical on both: read/view 28/28,
writes 53/53, Phase 3/4 writes 126/126, persistence after save / close / reopen 25/25, 4D report OK.
This release contains the 2024 and 2027 plugins; 2025/2026 can be built from source with `build.bat` where those versions are installed.

Licence: PolyForm Noncommercial 1.0.0. Commercial use requires a separate licence from the copyright holder.
