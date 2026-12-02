Navisworks MCP bridge 1.2.1

Connects Claude Desktop (and Codex / other MCP clients) to a live **Autodesk Navisworks Manage 2027** session.

**Install:** download `NavisworksMcp.zip`, unzip, close Claude Desktop, run `install.bat` (no admin rights), start Claude
Desktop, open a model in Navisworks, then ask Claude: "Ping Navisworks and tell me which model is open."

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

**What's new in 1.2.1** (from a review on a real federated model)
- Clash results and reports name the element behind each geometry item; nested families resolve to the host element.
- Group clash results by element properties (e.g. Element Id) and by discipline file inside an NWD/NWF.
- Grid locations no longer repeat the level.
- 4D coverage skips MEP centre lines, boundaries, rooms and similar non-physical items; 17x faster on 40k items.
- Report snapshots are framed on the clash (section box, Item 1 red / Item 2 green); the user's view is restored.
- Templates carry clash-test ignore rules.

**Verified** on Navisworks Manage 2027 (24.0): live read 28/28, write 53/53, Phase 3/4 96/96 incl. save/close/reopen.
This release contains the 2027 plugin; 2025/2026 can be built from source with `build.bat` where those versions are installed.

Licence: PolyForm Noncommercial 1.0.0. Commercial use requires a separate licence from the copyright holder.
