"""HTTP client for the NavisworksMcpPlugin bridge running inside Navisworks (127.0.0.1)."""

from __future__ import annotations

import asyncio
import itertools
import json
import logging
import os
import re
import sys
import time
from pathlib import Path
from typing import Any

import httpx

log = logging.getLogger("navisworks_mcp.bridge")

DEFAULT_PORT = 48027
DEFAULT_MAX_REQUEST_BYTES = 1048576   # the plugin's default "maxRequestBytes"
TOKEN_HEADER = "X-Navisworks-Mcp-Token"
NAVISWORKS_EXE = "Roamer.exe"
# Item ids: "m<model>/<child>/<child>..." (audit H7). Keys whose values are item ids in tool arguments.
_ITEM_ID = re.compile(r"^m[0-9]{1,9}(?:/[0-9]{1,9})*$")
_ID_KEYS = frozenset({"item_ids", "item_id", "scope_item_id", "root_item_id"})
_MAX_TRACKED_IDS = 500_000


def _int(cfg: dict[str, Any], key: str, default: int, low: int, high: int) -> int:
    """Integer setting from config.json; a missing, non-numeric or out-of-range value falls back to the default."""
    value = cfg.get(key, default)
    if isinstance(value, bool) or not isinstance(value, (int, float, str)):
        return default
    try:
        number = int(float(value))
    except (TypeError, ValueError, OverflowError):
        return default
    return number if low <= number <= high else default


def _bridge_url(port: int) -> str:
    """Bridge URL. NAVISWORKS_MCP_URL may only point at this PC (the token travels over plain HTTP) unless
    NAVISWORKS_MCP_ALLOW_REMOTE=1 is set as well (audit L15)."""
    default = f"http://127.0.0.1:{port}"
    url = os.environ.get("NAVISWORKS_MCP_URL")
    if not url:
        return default
    from urllib.parse import urlsplit
    host = (urlsplit(url).hostname or "").lower()
    if host in ("127.0.0.1", "localhost", "::1") or os.environ.get("NAVISWORKS_MCP_ALLOW_REMOTE") == "1":
        return url.rstrip("/")
    log.warning("NAVISWORKS_MCP_URL %s is not loopback; ignored (set NAVISWORKS_MCP_ALLOW_REMOTE=1 to allow)", url)
    return default


def config_path() -> Path:
    override = os.environ.get("NAVISWORKS_MCP_CONFIG")
    if override:
        return Path(override)
    base = os.environ.get("LOCALAPPDATA") or str(Path.home() / ".local" / "share")
    return Path(base) / "NavisworksMcp" / "config.json"


def error(code: str, message: str, hint: str | None = None, **extra: Any) -> dict[str, Any]:
    out: dict[str, Any] = {"ok": False, "code": code, "error": message, "hint": hint}
    out.update(extra)
    return out


class BridgeClient:
    """Stateless per call: re-reads config.json each time, so a token created after this
    server started (first Navisworks launch) is picked up without restarting the MCP client."""

    def __init__(self) -> None:
        self._ids = itertools.count(1)
        # Navisworks has one UI thread and one view/selection/document state. Calls are sent one at a time, in the
        # order the tools were called, so parallel tool calls (zoom + snapshot) cannot overtake each other.
        self._lock: asyncio.Lock | None = None
        self._busy_with: str | None = None
        self._busy_since = 0.0
        # item id -> generation token it was last returned under (insertion order = age; oldest dropped first)
        self._id_gen: dict[str, str] = {}

    # ------------------------------------------------------------------ config

    def _settings(self) -> dict[str, Any]:
        cfg: dict[str, Any] = {}
        path = config_path()
        try:
            loaded = json.loads(path.read_text(encoding="utf-8-sig"))
            if isinstance(loaded, dict):
                cfg = loaded
            else:
                log.warning("%s is not a JSON object; using defaults", path)
        except FileNotFoundError:
            cfg = {}
        except (OSError, ValueError) as exc:
            log.warning("Cannot read %s: %s", path, exc)
        # Same ranges as the plugin (BridgeConfig.LoadOrCreate).
        port = _int(cfg, "port", DEFAULT_PORT, 1024, 65535)
        token = os.environ.get("NAVISWORKS_MCP_TOKEN") or cfg.get("token")
        return {
            "config_found": path.exists(),
            "config_path": str(path),
            "url": _bridge_url(port),
            "token": token if isinstance(token, str) and token else None,
            "ui_timeout_s": _int(cfg, "uiTimeoutMs", 30000, 1000, 600000) / 1000.0,
            "long_timeout_s": _int(cfg, "longOperationTimeoutMs", 900000, 10000, 7200000) / 1000.0,
            "max_request_bytes": _int(cfg, "maxRequestBytes", DEFAULT_MAX_REQUEST_BYTES, 4096, 16777216),
        }

    # ------------------------------------------------------------------ diagnostics

    @staticmethod
    async def navisworks_running() -> bool | None:
        """True/False on Windows (tasklist), None where it cannot be determined."""
        if sys.platform != "win32":
            return None
        try:
            proc = await asyncio.create_subprocess_exec(
                "tasklist", "/FI", f"IMAGENAME eq {NAVISWORKS_EXE}", "/NH", "/FO", "CSV",
                stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL,
                creationflags=0x08000000,  # CREATE_NO_WINDOW
            )
            out, _ = await asyncio.wait_for(proc.communicate(), timeout=10)
            return NAVISWORKS_EXE.lower() in out.decode(errors="ignore").lower()
        except Exception:  # noqa: BLE001 - diagnostics must never raise
            return None

    async def _unreachable(self, s: dict[str, Any]) -> dict[str, Any]:
        running = await self.navisworks_running()
        if running is False:
            return error(
                "NAVISWORKS_NOT_RUNNING",
                "Autodesk Navisworks Manage (2024-2027) is not running.",
                "Ask the user to start Navisworks Manage (2024-2027) and open a model.",
                navisworks_running=False,
            )
        if not s["config_found"]:
            return error(
                "PLUGIN_NOT_LOADED",
                f"Navisworks bridge is not reachable at {s['url']} and {s['config_path']} does not exist.",
                "The NavisworksMcpPlugin has never run: install it (install.bat, or build.bat from source) and restart Navisworks.",
                navisworks_running=running,
            )
        prefix = "Navisworks is running but the" if running else "The"
        return error(
            "BRIDGE_STOPPED",
            f"{prefix} MCP bridge is not listening at {s['url']}.",
            "In Navisworks: Tool add-ins tab > 'MCP Bridge' to start it (or set autoStart=true in config.json and restart).",
            navisworks_running=running,
        )

    # ------------------------------------------------------------------ calls

    async def health(self) -> dict[str, Any]:
        s = self._settings()
        try:
            async with httpx.AsyncClient(timeout=5.0, trust_env=False) as client:
                r = await client.get(f"{s['url']}/health")
            body = r.json()
            if not isinstance(body, dict):
                return error("BRIDGE_ERROR", f"Unexpected health reply (HTTP {r.status_code}) from the bridge.")
            return body
        except httpx.ConnectError:
            return await self._unreachable(s)
        except (httpx.HTTPError, ValueError) as exc:
            return error("BRIDGE_ERROR", f"Health check failed: {exc}", "Check the bridge log in %LOCALAPPDATA%\\NavisworksMcp.")

    async def call(self, method: str, params: dict[str, Any] | None = None, *,
                   long_running: bool = False, timeout_s: float | None = None) -> dict[str, Any]:
        s = self._settings()
        if not s["token"]:
            return await self._unreachable(s) if not s["config_found"] else error(
                "NO_TOKEN", f"No token in {s['config_path']}.", "Restart Navisworks so the plugin regenerates config.json.")

        if timeout_s is None:
            # Client waits a little longer than the plugin's own UI timeout so the plugin's precise error wins.
            timeout_s = (s["long_timeout_s"] if long_running else s["ui_timeout_s"]) + 10
        sent = {k: v for k, v in (params or {}).items() if v is not None}
        gens = self._generations_for(sent)
        if gens:
            sent["id_generations"] = gens
        payload = {"id": next(self._ids), "method": method, "params": sent}
        # The plugin refuses bodies over maxRequestBytes and closes the socket, which the client may only see as a
        # reset connection. Check here so the caller gets the reason and the fix.
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        if len(data) > s["max_request_bytes"]:
            return error(
                "PAYLOAD_TOO_LARGE",
                f"The request for '{method}' is {len(data)} bytes; the bridge accepts {s['max_request_bytes']}.",
                "Send less per call (fewer rows / ids / a smaller template), or raise maxRequestBytes in config.json "
                "and restart the bridge (Add-ins > MCP Bridge).",
            )

        if self._lock is None:
            self._lock = asyncio.Lock()
        # Wait for the call in flight no longer than the plugin itself would keep this one queued.
        try:
            await asyncio.wait_for(self._lock.acquire(), timeout=timeout_s)
        except asyncio.TimeoutError:
            running = int(time.monotonic() - self._busy_since)
            return error(
                "BRIDGE_BUSY",
                f"'{method}' was not sent: Navisworks is still working on '{self._busy_with}' (started {running}s ago).",
                "Wait for that call to finish, then retry. Nothing was changed by this call.",
            )
        self._busy_with, self._busy_since = method, time.monotonic()
        connect_failed = False
        try:
            async with httpx.AsyncClient(timeout=httpx.Timeout(timeout_s, connect=5.0), trust_env=False) as client:
                r = await client.post(f"{s['url']}/rpc", content=data,
                                      headers={TOKEN_HEADER: s["token"], "Content-Type": "application/json"})
        except httpx.ConnectError:
            connect_failed = True
        except httpx.TimeoutException:
            return error(
                "CLIENT_TIMEOUT",
                f"No reply from Navisworks within {timeout_s:.0f}s for '{method}'.",
                "Navisworks may be frozen or busy. Ask the user to check the Navisworks window; do not repeat write operations blindly.",
            )
        except httpx.HTTPError as exc:
            return error("BRIDGE_ERROR", f"HTTP error talking to Navisworks: {exc}")
        finally:
            self._busy_with = None
            self._lock.release()

        if connect_failed:
            return await self._unreachable(s)

        try:
            body = r.json()
        except ValueError:
            return error("BRIDGE_ERROR", f"Non-JSON reply (HTTP {r.status_code}) from the bridge.")
        if not isinstance(body, dict):
            return error("BRIDGE_ERROR", f"Unexpected reply (HTTP {r.status_code}) from the bridge: not a JSON object.")
        if r.status_code == 401:
            body.setdefault("hint", "Token mismatch: restart this MCP server or check NAVISWORKS_MCP_TOKEN / config.json.")
        if "ok" not in body:
            body["ok"] = r.status_code == 200
        body.pop("id", None)
        gen = body.pop("id_generation", None)
        if body.get("ok") and isinstance(gen, str):
            self._record_ids(body.get("result"), gen)
        return body

    # ------------------------------------------------------------------ item-id generations (audit H7)

    def _record_ids(self, result: Any, gen: str) -> None:
        """Remember the generation every item id in a reply was issued under."""
        stack, seen = [result], 0
        while stack and seen < 2_000_000:
            v = stack.pop()
            seen += 1
            if isinstance(v, dict):
                stack.extend(v.values())
            elif isinstance(v, list):
                stack.extend(v)
            elif isinstance(v, str) and _ITEM_ID.match(v):
                self._id_gen.pop(v, None)
                self._id_gen[v] = gen
        while len(self._id_gen) > _MAX_TRACKED_IDS:
            self._id_gen.pop(next(iter(self._id_gen)))

    def _generations_for(self, params: dict[str, Any]) -> list[str]:
        """Generations of the known item ids this call passes (item_ids / item_id / scope_item_id, also nested)."""
        gens: set[str] = set()
        stack: list[Any] = [params]
        while stack:
            v = stack.pop()
            if isinstance(v, dict):
                for k, x in v.items():
                    if k in _ID_KEYS:
                        for i in (x if isinstance(x, list) else [x]):
                            if isinstance(i, str) and i in self._id_gen:
                                gens.add(self._id_gen[i])
                    elif isinstance(x, (dict, list)):
                        stack.append(x)
            elif isinstance(v, list):
                stack.extend(v)
        return sorted(gens)
