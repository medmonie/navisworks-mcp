"""Where the file tools may read and write (audit H4).

Text in a model (comments, the review log, property values) comes from other people and is passed to the model as
data; a file path in a tool call can therefore have been planted. File tools only touch:

* Documents\\NavisworksMcp (reports, templates, test copies) and everything below it;
* the folder of the document that is open in Navisworks, and everything below it;
* folders listed in config.json "allowedFolders" or in NAVISWORKS_MCP_ALLOWED_DIRS (os.pathsep separated).

Network (UNC) paths are refused unless they are inside a folder listed explicitly.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any

from bridge_client import config_path
from report import default_report_dir


def documents_root() -> Path:
    return Path.home() / "Documents" / "NavisworksMcp"


def _configured() -> list[Path]:
    folders: list[str] = []
    try:
        cfg = json.loads(config_path().read_text(encoding="utf-8-sig"))
        if isinstance(cfg, dict) and isinstance(cfg.get("allowedFolders"), list):
            folders += [f for f in cfg["allowedFolders"] if isinstance(f, str) and f.strip()]
    except (OSError, ValueError):
        pass
    env = os.environ.get("NAVISWORKS_MCP_ALLOWED_DIRS")
    if env:
        folders += [f for f in env.split(os.pathsep) if f.strip()]
    return [Path(f.strip()) for f in folders]


def _norm(p: Path) -> str | None:
    """Resolve symlinks and collapse '..' segments; returns None on symlink loop or unresolvable path."""
    try:
        resolved = p.resolve(strict=False)
        return os.path.normcase(os.path.normpath(str(resolved))).rstrip("\\/")
    except RuntimeError:
        # Symlink loop: fail closed instead of falling back to an unresolved path.
        return None
    except OSError:
        return os.path.normcase(os.path.normpath(os.path.abspath(str(p)))).rstrip("\\/")


def _inside(path: Path, root: Path) -> bool:
    # A UNC path can never lie inside a local drive folder (and vice versa). Checking this before
    # Path.resolve() prevents Windows from doing a slow SMB network lookup on refused UNC paths.
    if _is_unc(path) != _is_unc(root):
        return False
    a, b = _norm(path), _norm(root)
    if a is None or b is None:
        return False
    return a == b or a.startswith(b + os.sep) or a.startswith(b + "/")


def _is_unc(path: Path) -> bool:
    s = str(path)
    return s.startswith("\\\\") or s.startswith("//")


def _is_drive_relative(text: str) -> bool:
    """Windows drive-relative path like 'C:foo.txt' (has drive letter, no root slash)."""
    return len(text) >= 2 and text[1] == ":" and text[0].isalpha() and (len(text) == 2 or text[2] not in ("\\", "/"))


async def _document_folder(bridge: Any) -> Path | None:
    try:
        res = await bridge.call("get_session_status")
        fp = (((res or {}).get("result") or {}).get("document") or {}).get("file_path")
        return Path(fp).parent if fp else None
    except Exception:  # noqa: BLE001 - no document folder is not an error here
        return None


async def check_path(bridge: Any, raw: str, purpose: str) -> tuple[Path | None, dict[str, Any] | None]:
    """(path, None) when allowed, else (None, error envelope)."""
    text = raw.strip().strip('"')
    if not text:
        return None, {"ok": False, "code": "INVALID_PARAMS", "error": f"{purpose}: path is empty."}
    if _is_drive_relative(text):
        return None, {"ok": False, "code": "PATH_NOT_ALLOWED",
                      "error": f"Drive-relative path refused for {purpose}: {text}",
                      "hint": "Use a full path (e.g. C:\\...) or a plain file name under Documents\\NavisworksMcp."}
    explicit = _configured()
    path = Path(text)
    if _is_unc(path) or text.startswith("\\\\") or text.startswith("//"):
        if not any(_inside(path, r) for r in explicit):
            return None, {"ok": False, "code": "PATH_NOT_ALLOWED",
                          "error": f"Network path refused for {purpose}: {text}",
                          "hint": "Add the share to \"allowedFolders\" in config.json if it is intended."}
        return path, None
    if not path.is_absolute():
        if text.startswith(("\\", "/")):
            return None, {"ok": False, "code": "PATH_NOT_ALLOWED",
                          "error": f"Root-relative path refused for {purpose}: {text}",
                          "hint": "Use a full path (e.g. C:\\...) or a relative name under Documents\\NavisworksMcp."}
        path = documents_root() / path
    roots = [documents_root(), default_report_dir()] + explicit
    if any(_inside(path, r) for r in roots):
        return path, None
    doc_dir = await _document_folder(bridge)
    if doc_dir is not None and not _is_unc(doc_dir):
        roots.append(doc_dir)
        if _inside(path, doc_dir):
            return path, None
    allowed = [str(r) for r in roots]
    return None, {"ok": False, "code": "PATH_NOT_ALLOWED",
                  "error": f"{purpose} is limited to known folders; {path} is outside them.",
                  "hint": "Use a path under " + "; ".join(allowed) +
                          ", or add the folder to \"allowedFolders\" in " + str(config_path()) + "."}
