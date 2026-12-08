"""Add or remove the "navisworks" server in the MCP clients on this PC (run by install.bat / uninstall.bat).

    navisworks-mcp-server.exe --configure-clients <path of the installed exe>
    navisworks-mcp-server.exe --remove-clients

Done in Python (inside the exe) rather than PowerShell: company Group Policy often blocks PowerShell scripts, which
used to leave Claude Desktop without the entry and no message. Every file is backed up, merged (other servers and
settings kept), written to a temporary file and moved into place, then read back to confirm. Exit code 0 when every
client found was handled.

Claude Desktop: %APPDATA%\\Claude\\claude_desktop_config.json, for the Microsoft Store (MSIX) app also
%LOCALAPPDATA%\\Packages\\Claude_*\\LocalCache\\Roaming\\Claude\\claude_desktop_config.json when that folder exists, and
for Claude Desktop 6.x %LOCALAPPDATA%\\Claude-Data\\claude_*\\claude_desktop_config.json (the file 6.x reads; it holds other
settings too, which are kept). The file is created when Claude Desktop is installed but has never been started.
Codex: %CODEX_HOME%\\config.toml, else ~/.codex/config.toml (created when the .codex folder exists but the file does
not); the result is checked as TOML before it is kept. The ChatGPT desktop app reads the same file (OpenAI: "The
ChatGPT desktop app, Codex CLI, and IDE extension share this configuration"), so this one entry serves both. It sets
tool_timeout_sec: Codex / ChatGPT stop a tool call after 60 s by default, shorter than a clash run or a report with
snapshots.
Gemini CLI: %GEMINI_CLI_HOME%\\.gemini\\settings.json, else ~/.gemini/settings.json, when the .gemini folder or the
gemini command exists. The entry sets "timeout" (milliseconds; Gemini CLI's default is 10 minutes) unless the user
already set one.
Google Antigravity: ~/.gemini/config/mcp_config.json (the file current releases read) and
~/.gemini/antigravity/mcp_config.json (earlier releases), each when its folder exists.
"""
from __future__ import annotations

import json
import os
import shutil
import time
import uuid
from pathlib import Path
from typing import Any

NAME = "navisworks"
CODEX_STARTUP_TIMEOUT = 30     # s; the one-file exe unpacks itself before it answers (Codex default 10)
CODEX_TOOL_TIMEOUT = 3600      # s; clash runs and reports with snapshots can take minutes (Codex / ChatGPT default 60)
GEMINI_TIMEOUT_MS = 3600000    # ms; 1 hour, matching Codex tool_timeout_sec


def _env(name: str) -> Path | None:
    value = os.environ.get(name)
    return Path(value) if value else None


def _home() -> Path:
    return _env("USERPROFILE") or Path.home()


def claude_files() -> list[Path]:
    appdata, local = _env("APPDATA"), _env("LOCALAPPDATA")
    files: list[Path] = []
    packages = sorted((local / "Packages").glob("Claude_*")) if local and (local / "Packages").is_dir() else []
    installed = bool(packages) or bool(local and (local / "AnthropicClaude").is_dir())
    if appdata and ((appdata / "Claude").is_dir() or installed):
        files.append(appdata / "Claude" / "claude_desktop_config.json")
    for package in packages:
        store = package / "LocalCache" / "Roaming" / "Claude"
        if store.is_dir():
            files.append(store / "claude_desktop_config.json")
    # Claude Desktop 6.x reads its MCP servers from Claude-Data\claude_<profile>\claude_desktop_config.json.
    data = local / "Claude-Data" if local else None
    if data and data.is_dir():
        for profile in sorted(data.glob("claude_*")):
            if profile.is_dir():
                files.append(profile / "claude_desktop_config.json")
    return files


def gemini_targets(removing: bool = False) -> list[tuple[str, Path, dict[str, Any]]]:
    """(client_label, config_path, extra_entry_fields) for installed Gemini MCP clients."""
    home = _home()
    targets: list[tuple[str, Path, dict[str, Any]]] = []
    seen: set[str] = set()

    def add(label: str, path: Path, extra: dict[str, Any]) -> None:
        key = os.path.normcase(str(path.resolve(strict=False)))
        if key not in seen:
            seen.add(key)
            targets.append((label, path, extra))

    # Gemini CLI: %GEMINI_CLI_HOME%\.gemini\settings.json else ~/.gemini/settings.json
    cli_home = _env("GEMINI_CLI_HOME")
    gemini_dir = (cli_home / ".gemini") if cli_home else (home / ".gemini")
    gemini_settings = gemini_dir / "settings.json"
    cli_present = gemini_settings.exists() or gemini_dir.is_dir() or cli_home is not None or bool(shutil.which("gemini"))
    if gemini_settings.exists() or (not removing and cli_present):
        add("Gemini CLI", gemini_settings, {"timeout": GEMINI_TIMEOUT_MS})

    # Google Antigravity: ~/.gemini/config/mcp_config.json and ~/.gemini/antigravity/mcp_config.json
    for sub in ("config", "antigravity"):
        ag_dir = home / ".gemini" / sub
        ag_cfg = ag_dir / "mcp_config.json"
        if ag_cfg.exists() or (not removing and ag_dir.is_dir()):
            add("Antigravity", ag_cfg, {})

    return targets


def _backup(path: Path) -> None:
    if path.exists():
        # unique: two installs in the same second must not overwrite each other's backup
        backup = path.with_name(path.name + ".bak-" + time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:6])
        backup.write_bytes(path.read_bytes())


def _atomic_write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(f"{path.name}.{uuid.uuid4().hex[:8]}.tmp")
    try:
        temporary.write_text(text, encoding="utf-8")
        os.replace(temporary, path)
    except Exception:
        try:
            temporary.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def _json_mcp(path: Path, exe: str | None, extra: dict[str, Any] | None = None) -> str:
    """Merge or remove the 'navisworks' entry inside a JSON config file with a top-level 'mcpServers' object."""
    text = path.read_text(encoding="utf-8-sig") if path.exists() else ""
    try:
        config = json.loads(text) if text.strip() else {}
    except ValueError as exc:
        raise RuntimeError(f"not valid JSON ({exc}); fix it or add the entry by hand") from None
    if not isinstance(config, dict):
        raise RuntimeError("the file is not a JSON object; add the entry by hand")
    servers = config.get("mcpServers")
    if servers is None:
        servers = {}
    if not isinstance(servers, dict):
        raise RuntimeError('"mcpServers" is not an object; add the entry by hand')
    if exe is None:
        if NAME not in servers:
            return "no navisworks entry"
        _backup(path)
        del servers[NAME]
    else:
        previous = servers.get(NAME)
        if previous is not None and not isinstance(previous, dict):
            raise RuntimeError('the existing "navisworks" entry is not an object; fix it or add the entry by hand')
        # Keep what the user added to the entry (env ...); the exe takes no arguments, so old python + server.py args go.
        updated: dict[str, Any] = {**(previous or {}), "command": exe}
        updated.pop("args", None)
        if extra:
            for k, v in extra.items():
                updated.setdefault(k, v)
        if previous == updated:
            return "already configured"
        _backup(path)
        servers[NAME] = updated
    config["mcpServers"] = servers
    _atomic_write(path, json.dumps(config, indent=2, ensure_ascii=False) + "\n")
    check = json.loads(path.read_text(encoding="utf-8")).get("mcpServers", {})
    if (exe is None) == (NAME in check) or (exe is not None and check[NAME].get("command") != exe):
        raise RuntimeError("written but not found when read back")
    return "removed" if exe is None else "configured"


def codex_entry(exe: str) -> list[str]:
    """The [mcp_servers.navisworks] table for Codex and the ChatGPT desktop app (they share ~/.codex/config.toml)."""
    return ["[mcp_servers.navisworks]", "command = " + json.dumps(exe),
            f"startup_timeout_sec = {CODEX_STARTUP_TIMEOUT}", f"tool_timeout_sec = {CODEX_TOOL_TIMEOUT}"]


def _strip_toml_comment(line: str) -> str:
    in_single = False
    in_double = False
    escaped = False
    for idx, ch in enumerate(line):
        if escaped:
            escaped = False
            continue
        if ch == "\\" and in_double:
            escaped = True
            continue
        if ch == '"' and not in_single:
            in_double = not in_double
        elif ch == "'" and not in_double:
            in_single = not in_single
        elif ch == "#" and not in_single and not in_double:
            return line[:idx]
    return line


def _codex_table(line: str) -> str | None:
    """The table a TOML header line names, without quotes or spaces; None for any other line."""
    t = _strip_toml_comment(line).strip()
    if not t.startswith("[") or not t.endswith("]"):
        return None
    if t.startswith("[[") and t.endswith("]]"):
        inner = t[2:-2]
    elif not t.startswith("[[") and not t.endswith("]]"):
        inner = t[1:-1]
    else:
        return None
    # Reject inline array literals (e.g. ["a", "b"]) which contain commas outside quoted table keys.
    in_q: str | None = None
    for ch in inner:
        if in_q:
            if ch == in_q:
                in_q = None
        elif ch in ('"', "'"):
            in_q = ch
        elif ch in (",", "[", "]"):
            return None
    if in_q is not None:
        return None
    return inner.replace('"', "").replace("'", "").replace(" ", "")


def _codex(path: Path, exe: str | None) -> str:
    original = path.read_text(encoding="utf-8-sig") if path.exists() else ""
    kept: list[str] = []
    in_server = False
    had = False
    multiline_delim: str | None = None
    bracket_depth = 0
    for line in original.splitlines():
        if multiline_delim is None and bracket_depth == 0:
            table = _codex_table(line)
            if table is not None:
                # Also [mcp_servers."navisworks"]: a second table for the same server would make the file invalid TOML.
                in_server = table == "mcp_servers." + NAME or table.startswith("mcp_servers." + NAME + ".")
                had = had or in_server
        if not in_server:
            kept.append(line)
        # Track multiline triple-quoted strings and multiline arrays so continuation lines starting with '['
        # are never mistaken for TOML table headers.
        clean = _strip_toml_comment(line) if multiline_delim is None else line
        i = 0
        in_quote: str | None = None
        while i < len(clean):
            if multiline_delim is not None:
                if clean.startswith(multiline_delim, i):
                    multiline_delim = None
                    i += 3
                    continue
                if multiline_delim == '"""' and clean[i] == "\\":
                    i += 2
                    continue
                i += 1
                continue
            if in_quote is not None:
                if in_quote == '"' and clean[i] == "\\":
                    i += 2
                    continue
                if clean[i] == in_quote:
                    in_quote = None
                i += 1
                continue
            if clean.startswith('"""', i) or clean.startswith("'''", i):
                multiline_delim = clean[i:i + 3]
                i += 3
                continue
            if clean[i] in ('"', "'"):
                in_quote = clean[i]
                i += 1
                continue
            if clean[i] == "[":
                bracket_depth += 1
            elif clean[i] == "]" and bracket_depth > 0:
                bracket_depth -= 1
            i += 1
    if exe is None and not had:
        return "no navisworks entry"
    while kept and not kept[-1].strip():
        kept.pop()
    if exe is not None:
        if kept:
            kept.append("")
        kept += codex_entry(exe)
    text = ("\n".join(kept) + "\n") if kept else ""
    if exe is not None and path.exists() and text.strip() == original.replace("\r\n", "\n").strip():
        return "already configured"
    try:  # never leave Codex with a file it cannot read
        import tomllib
        parsed = tomllib.loads(text)
    except ModuleNotFoundError:
        parsed = None
    except ValueError as exc:
        raise RuntimeError(f"the result would not be valid TOML ({exc}); the file was left as it was") from None
    if parsed is not None and exe is not None and parsed.get("mcp_servers", {}).get(NAME, {}).get("command") != exe:
        raise RuntimeError("the navisworks entry was not found in the result; the file was left as it was")
    _backup(path)
    _atomic_write(path, text)
    if path.read_text(encoding="utf-8") != text:
        raise RuntimeError("written but different when read back")
    return "removed" if exe is None else "configured"


def run(exe: str | None) -> int:
    """exe: the installed server path to add, or None to remove. Prints one line per client."""
    failed_clients: list[str] = []
    files = claude_files()
    if not files:
        print("Claude Desktop: not installed for this user (no Claude folder or app found)")
    for path in files:
        try:
            print(f"Claude Desktop: {_json_mcp(path, exe)}: {path}")
        except Exception as exc:  # noqa: BLE001 - report every client, then fail at the end
            failed_clients.append("Claude Desktop")
            print(f"Claude Desktop: FAILED: {path}: {exc}")

    home = _home()
    codex_dir = _env("CODEX_HOME") or (home / ".codex")
    codex = codex_dir / "config.toml"
    if codex.exists() or (exe is not None and codex_dir.is_dir()):
        try:
            print(f"Codex / ChatGPT: {_codex(codex, exe)}: {codex}")
        except Exception as exc:  # noqa: BLE001
            failed_clients.append("Codex / ChatGPT")
            print(f"Codex / ChatGPT: FAILED: {codex}: {exc}")

    g_targets = gemini_targets(removing=exe is None)
    if not g_targets and exe is not None:
        print("Gemini CLI / Antigravity: not installed for this user (no .gemini folder or gemini CLI found)")
    for label, path, extra in g_targets:
        try:
            print(f"{label}: {_json_mcp(path, exe, extra)}: {path}")
        except Exception as exc:  # noqa: BLE001
            failed_clients.append(label)
            print(f"{label}: FAILED: {path}: {exc}")

    if failed_clients:
        placeholder = exe or "<path of navisworks-mcp-server.exe>"
        if "Claude Desktop" in failed_clients:
            print("Add the entry by hand (Claude Desktop > Settings > Developer > Edit Config), inside \"mcpServers\": "
                  + json.dumps({NAME: {"command": placeholder}}))
        if "Codex / ChatGPT" in failed_clients:
            print("Add the entry by hand (~/.codex/config.toml): " + " | ".join(codex_entry(placeholder)))
        if "Gemini CLI" in failed_clients or "Antigravity" in failed_clients:
            print("Add the entry by hand (~/.gemini/settings.json or ~/.gemini/config/mcp_config.json), inside \"mcpServers\": "
                  + json.dumps({NAME: {"command": placeholder, "timeout": GEMINI_TIMEOUT_MS}}))
    return 1 if failed_clients else 0
