"""HTTP client for the NavisworksMcpPlugin bridge running inside Navisworks (127.0.0.1)."""

from __future__ import annotations

import asyncio
import itertools
import json
import logging
import os
import sys
from pathlib import Path
from typing import Any

import httpx

log = logging.getLogger("navisworks_mcp.bridge")

DEFAULT_PORT = 48027
TOKEN_HEADER = "X-Navisworks-Mcp-Token"
NAVISWORKS_EXE = "Roamer.exe"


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

    # ------------------------------------------------------------------ config

    def _settings(self) -> dict[str, Any]:
        cfg: dict[str, Any] = {}
        path = config_path()
        try:
            cfg = json.loads(path.read_text(encoding="utf-8-sig"))
        except FileNotFoundError:
            cfg = {}
        except (OSError, ValueError) as exc:
            log.warning("Cannot read %s: %s", path, exc)
        port = int(cfg.get("port", DEFAULT_PORT))
        return {
            "config_found": path.exists(),
            "config_path": str(path),
            "url": os.environ.get("NAVISWORKS_MCP_URL", f"http://127.0.0.1:{port}").rstrip("/"),
            "token": os.environ.get("NAVISWORKS_MCP_TOKEN") or cfg.get("token"),
            "ui_timeout_s": int(cfg.get("uiTimeoutMs", 30000)) / 1000.0,
            "long_timeout_s": int(cfg.get("longOperationTimeoutMs", 900000)) / 1000.0,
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
                "Autodesk Navisworks Manage 2027 is not running.",
                "Ask the user to start Navisworks Manage 2027 and open a model.",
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
            return r.json()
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
        payload = {"id": next(self._ids), "method": method,
                   "params": {k: v for k, v in (params or {}).items() if v is not None}}
        try:
            async with httpx.AsyncClient(timeout=httpx.Timeout(timeout_s, connect=5.0), trust_env=False) as client:
                r = await client.post(f"{s['url']}/rpc", json=payload, headers={TOKEN_HEADER: s["token"]})
        except httpx.ConnectError:
            return await self._unreachable(s)
        except httpx.TimeoutException:
            return error(
                "CLIENT_TIMEOUT",
                f"No reply from Navisworks within {timeout_s:.0f}s for '{method}'.",
                "Navisworks may be frozen or busy. Ask the user to check the Navisworks window; do not repeat write operations blindly.",
            )
        except httpx.HTTPError as exc:
            return error("BRIDGE_ERROR", f"HTTP error talking to Navisworks: {exc}")

        try:
            body = r.json()
        except ValueError:
            return error("BRIDGE_ERROR", f"Non-JSON reply (HTTP {r.status_code}) from the bridge.")
        if r.status_code == 401:
            body.setdefault("hint", "Token mismatch: restart this MCP server or check NAVISWORKS_MCP_TOKEN / config.json.")
        if isinstance(body, dict):
            body.pop("id", None)
        return body
