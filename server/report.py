"""Clash report writer (HTML with embedded snapshots + CSV) from get_clash_report_data output."""

from __future__ import annotations

import csv
import html
import os
import re
from datetime import datetime
from pathlib import Path
from typing import Any


def default_report_dir() -> Path:
    override = os.environ.get("NAVISWORKS_MCP_REPORT_DIR")
    if override:
        return Path(override)
    return Path.home() / "Documents" / "NavisworksMcp" / "reports"


def _safe(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]+", "_", name).strip("_")[:80] or "clash_test"


def _item(i: dict[str, Any] | None) -> tuple[str, str, str]:
    if not i:
        return "", "", ""
    return i.get("name") or "", i.get("path") or "", i.get("guid") or i.get("id") or ""


def _element(e: dict[str, Any] | None) -> tuple[str, str, str, str]:
    """(type/name, category, source element id, source file) of the element behind a clash item."""
    if not e:
        return "", "", "", ""
    return (e.get("type") or e.get("name") or "", e.get("category") or "", str(e.get("element_id") or ""),
            e.get("source_file") or "")


def _element_html(e: dict[str, Any] | None, item: tuple[str, str, str]) -> str:
    x = html.escape
    el = _element(e)
    if not any(el):
        return f"<b>{x(item[0])}</b><br><small>{x(item[1])}</small>"
    parts = [f"<b>{x(el[0])}</b>"]
    if el[1] or el[2]:
        parts.append(" · ".join(p for p in (x(el[1]), f"Element ID {x(el[2])}" if el[2] else "") if p))
    if el[3]:
        parts.append(f"<small>{x(el[3])}</small>")
    parts.append(f"<small>geometry: {x(item[0])}</small>")
    return "<br>".join(parts)


def _csv_cell(v: Any) -> Any:
    """Neutralize spreadsheet formula injection on untrusted model strings while keeping numeric values intact."""
    if not isinstance(v, str) or not v:
        return v
    if v[0] in ("=", "+", "-", "@", "\t", "\r"):
        try:
            float(v)
            return v
        except ValueError:
            return "'" + v
    return v


def _csv_row(values: list[Any]) -> list[Any]:
    return [_csv_cell(v) for v in values]


def _unique_stem(out_dir: Path, base: str, suffixes: list[str]) -> str:
    """Avoid silently overwriting reports generated within the same second."""
    stem = base
    n = 1
    while any((out_dir / f"{stem}{suf}").exists() for suf in suffixes):
        n += 1
        stem = f"{base}_{n}"
    return stem


def _num(v: Any) -> str:
    try:
        return f"{float(v):.4g}"
    except (TypeError, ValueError):
        return str(v or "")


def write_reports(data: dict[str, Any], formats: list[str], out_dir: Path) -> dict[str, str]:
    out_dir.mkdir(parents=True, exist_ok=True)
    test = data.get("test", {})
    base = f"{_safe(test.get('name', 'clash'))}_{datetime.now():%Y%m%d-%H%M%S}"
    stem = _unique_stem(out_dir, base, [f".{fmt}" for fmt in formats])
    paths: dict[str, str] = {}
    rows = data.get("results", [])

    if "csv" in formats:
        p = out_dir / f"{stem}.csv"
        with p.open("w", newline="", encoding="utf-8-sig") as f:
            w = csv.writer(f)
            w.writerow(["Clash", "Status", "Distance", "Grid location", "Group", "Assigned to", "Description",
                        "Centre X", "Centre Y", "Centre Z", "Item 1", "Item 1 path", "Item 1 id",
                        "Item 2", "Item 2 path", "Item 2 id", "Clash GUID",
                        "Element 1", "Element 1 category", "Element 1 ID", "Element 1 file",
                        "Element 2", "Element 2 category", "Element 2 ID", "Element 2 file"])
            for r in rows:
                c = r.get("center") or {}
                i1, i2 = _item(r.get("item1")), _item(r.get("item2"))
                w.writerow(_csv_row([r.get("name"), r.get("status"), r.get("distance"), r.get("grid_location"), r.get("group"),
                                     r.get("assigned_to"), r.get("description"), c.get("x"), c.get("y"), c.get("z"),
                                     *i1, *i2, r.get("guid"), *_element(r.get("element1")), *_element(r.get("element2"))]))
        paths["csv"] = str(p)

    if "html" in formats:
        p = out_dir / f"{stem}.html"
        e = html.escape
        counts = " · ".join(f"{k}: {test.get(k, 0)}" for k in ("total", "new", "active", "reviewed", "approved", "resolved"))
        body = []
        for r in rows:
            img = ""
            if r.get("image_base64"):
                mime = r.get("image_mime") if r.get("image_mime") in ("image/jpeg", "image/png") else "image/jpeg"
                img = f'<img src="data:{mime};base64,{e(str(r["image_base64"]))}" alt="{e(str(r.get("name", "")))}">'
            i1, i2 = _item(r.get("item1")), _item(r.get("item2"))
            body.append(
                "<tr>"
                f"<td class='img'>{img}</td>"
                f"<td><b>{e(str(r.get('name', '')))}</b><br><span class='st {e(str(r.get('status', '')))}'>{e(str(r.get('status', '')))}</span>"
                f"<br>Distance {e(str(r.get('distance', '')))}<br>{e(str(r.get('grid_location') or ''))}"
                f"<br><small>{e(str(r.get('group') or ''))}</small></td>"
                f"<td>{_element_html(r.get('element1'), i1)}</td>"
                f"<td>{_element_html(r.get('element2'), i2)}</td>"
                f"<td>{e(str(r.get('assigned_to') or ''))}<br><small>{e(str(r.get('description') or ''))}</small></td>"
                "</tr>"
            )
        doc = f"""<!DOCTYPE html><html><head><meta charset="utf-8"><title>{e(test.get('name', 'Clash report'))}</title>
<style>
body{{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#1f2328}} h1{{font-size:20px;margin:0 0 4px}}
.meta{{color:#57606a;font-size:13px;margin-bottom:16px}} table{{border-collapse:collapse;width:100%;font-size:13px}}
th,td{{border-bottom:1px solid #d0d7de;padding:8px;vertical-align:top;text-align:left}} th{{background:#f6f8fa}}
td.img img{{width:320px;border:1px solid #d0d7de}} small{{color:#57606a}}
.st{{display:inline-block;padding:1px 6px;border-radius:8px;background:#eaeef2;font-size:12px}}
.st.new{{background:#ffebe9}} .st.active{{background:#fff8c5}} .st.resolved,.st.approved{{background:#dafbe1}}
</style></head><body>
<h1>{e(test.get('name', 'Clash report'))}</h1>
<div class="meta">{e(str(data.get('document', '')))} · generated {e(str(data.get('generated', '')))} ·
type {e(str(test.get('test_type', '')))} · tolerance {e(_num(test.get('tolerance')))} {e(str(data.get('document_units', '')))}<br>
{e(counts)} · {len(rows)} results in this report{' (truncated)' if data.get('truncated') else ''} ·
{e(str(data.get('image_legend', '')))}</div>
<table><tr><th>View</th><th>Clash</th><th>Item 1</th><th>Item 2</th><th>Assigned / notes</th></tr>
{''.join(body)}
</table></body></html>"""
        p.write_text(doc, encoding="utf-8")
        paths["html"] = str(p)

    return paths


def write_4d_report(title: str, tasks: dict[str, Any], links: dict[str, Any], unattached: dict[str, Any] | None,
                    unattached_rows: list[dict[str, Any]], out_dir: Path) -> dict[str, str]:
    """4D QA report: task issues + unscheduled geometry summary (HTML) and the detail rows (two CSVs)."""
    out_dir.mkdir(parents=True, exist_ok=True)
    base = f"{_safe(title)}_4D_QA_{datetime.now():%Y%m%d-%H%M%S}"
    stem = _unique_stem(out_dir, base, [".html", "_task_issues.csv", "_unscheduled_items.csv"])
    e = html.escape
    paths: dict[str, str] = {}
    issues = links.get("issues", [])
    unattached = unattached or {}

    p = out_dir / f"{stem}_task_issues.csv"
    with p.open("w", newline="", encoding="utf-8-sig") as f:
        w = csv.writer(f)
        w.writerow(["Issue", "Task", "Index path", "Display id", "Detail"])
        for i in issues:
            w.writerow(_csv_row([i.get("issue"), i.get("task"), i.get("index_path"), i.get("display_id"), i.get("detail")]))
    paths["task_issues_csv"] = str(p)

    p = out_dir / f"{stem}_unscheduled_items.csv"
    with p.open("w", newline="", encoding="utf-8-sig") as f:
        w = csv.writer(f)
        w.writerow(["Item", "Path", "Item id", "Instance GUID"])
        for r in unattached_rows:
            w.writerow(_csv_row([r.get("name"), r.get("path"), r.get("id"), r.get("instance_guid") or r.get("guid")]))
    paths["unscheduled_csv"] = str(p)

    counts = links.get("issue_counts", {}) or {}
    def _sort_count(kv: tuple[str, Any]) -> float:
        try:
            return -float(kv[1])
        except (TypeError, ValueError):
            return 0.0
    def _depth(raw: Any) -> int:
        try:
            return max(0, min(20, int(raw or 0)))
        except (TypeError, ValueError):
            return 0
    count_rows = "".join(f"<tr><td>{e(str(k))}</td><td>{e(str(v))}</td></tr>" for k, v in sorted(counts.items(), key=_sort_count))
    issue_rows = "".join(
        f"<tr><td>{e(str(i.get('issue')))}</td><td>{e(str(i.get('task') or ''))}</td>"
        f"<td>{e(str(i.get('display_id') or ''))}</td><td>{e(str(i.get('detail') or ''))}</td></tr>" for i in issues[:1000])
    summary_rows = "".join(
        f"<tr><td>{e(str(s.get('group')))}</td><td>{e(str(s.get('count', '')))}</td></tr>" for s in unattached.get("summary", []))
    task_rows = "".join(
        f"<tr><td>{'&nbsp;' * 4 * _depth(t.get('depth'))}{e(str(t.get('name')))}</td><td>{e(str(t.get('display_id') or ''))}</td>"
        f"<td>{e(str(t.get('task_type') or ''))}</td><td>{e(str(t.get('planned_start') or ''))}</td><td>{e(str(t.get('planned_end') or ''))}</td>"
        f"<td>{e(str(t.get('attached_to') or t.get('attached') or ''))}</td><td>{e(str(t.get('attached_item_count', '')))}</td></tr>"
        for t in tasks.get("tasks", []))
    doc = f"""<!DOCTYPE html><html><head><meta charset="utf-8"><title>4D QA - {e(title)}</title>
<style>
body{{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#1f2328}} h1{{font-size:20px;margin:0 0 4px}} h2{{font-size:16px;margin:24px 0 8px}}
.meta{{color:#57606a;font-size:13px;margin-bottom:16px}} table{{border-collapse:collapse;width:100%;font-size:13px}}
th,td{{border-bottom:1px solid #d0d7de;padding:6px 8px;vertical-align:top;text-align:left}} th{{background:#f6f8fa}}
.kpi{{display:inline-block;margin-right:24px}} .kpi b{{font-size:22px;display:block}}
</style></head><body>
<h1>4D QA - {e(title)}</h1>
<div class="meta">generated {datetime.now():%Y-%m-%d %H:%M} · facts from the TimeLiner schedule and model; no sequencing judgement</div>
<div><span class="kpi"><b>{e(str(tasks.get('task_total', 0)))}</b>tasks</span>
<span class="kpi"><b>{len(issues)}</b>task issues</span>
<span class="kpi"><b>{e(str(unattached.get('unattached_items', 0)))}</b>unscheduled geometry items</span>
<span class="kpi"><b>{e(str(unattached.get('attached_percent', 0)))}%</b>geometry scheduled</span></div>
<h2>Task issues by type</h2><table><tr><th>Issue</th><th>Count</th></tr>{count_rows or '<tr><td colspan=2>None</td></tr>'}</table>
<h2>Unscheduled geometry by location</h2><table><tr><th>Group</th><th>Items</th></tr>{summary_rows or '<tr><td colspan=2>None</td></tr>'}</table>
<h2>Task issues</h2><table><tr><th>Issue</th><th>Task</th><th>Id</th><th>Detail</th></tr>{issue_rows or '<tr><td colspan=4>None</td></tr>'}</table>
<h2>Schedule</h2><table><tr><th>Task</th><th>Id</th><th>Type</th><th>Planned start</th><th>Planned end</th><th>Attached to</th><th>Items</th></tr>{task_rows}</table>
</body></html>"""
    p = out_dir / f"{stem}.html"
    p.write_text(doc, encoding="utf-8")
    paths["html"] = str(p)
    return paths
