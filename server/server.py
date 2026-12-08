"""Navisworks Manage MCP server - entry point (stdio by default; optional Streamable HTTP).

    navisworks-mcp-server.exe                                   stdio (Claude Desktop, Codex/ChatGPT, Gemini CLI/Antigravity)
    navisworks-mcp-server.exe --transport streamable-http --port 8765
    navisworks-mcp-server.exe --configure-clients <installed exe>    used by install.bat
    navisworks-mcp-server.exe --remove-clients                       used by uninstall.bat
    navisworks-mcp-server.exe --version

Every tool forwards to the NavisworksMcpPlugin bridge inside Navisworks (127.0.0.1) and returns its envelope:
    success {"ok": true, "result": {...}}   failure {"ok": false, "code": ..., "error": ..., "hint": ...}
Nothing in this process may write to stdout except the MCP protocol (logging goes to stderr).
"""
from __future__ import annotations

import argparse
import logging
import os
import sys

import catalog


def main() -> None:
    if len(sys.argv) > 1 and sys.argv[1] in ("--configure-clients", "--remove-clients"):
        import client_config
        if sys.argv[1] == "--configure-clients" and len(sys.argv) != 3:
            sys.exit(f"usage: {catalog.EXE_NAME}.exe --configure-clients <path of the installed exe>")
        if sys.argv[1] == "--remove-clients" and len(sys.argv) != 2:
            sys.exit(f"usage: {catalog.EXE_NAME}.exe --remove-clients")
        sys.exit(client_config.run(sys.argv[2] if sys.argv[1] == "--configure-clients" else None))
    if len(sys.argv) > 1 and sys.argv[1] == "--version":
        print(catalog.BRIDGE_VERSION)
        return

    parser = argparse.ArgumentParser(description="Navisworks Manage MCP server")
    parser.add_argument("--transport", choices=["stdio", "streamable-http"], default="stdio")
    parser.add_argument("--host", default="127.0.0.1", help="HTTP bind address (keep 127.0.0.1 unless behind an authenticating proxy).")
    parser.add_argument("--port", type=int, default=8765)
    args = parser.parse_args()
    if args.transport == "streamable-http" and args.host not in ("127.0.0.1", "localhost", "::1"):
        # The HTTP transport has no authentication, and the SDK's Host/Origin check is set up for loopback names
        # only, so another bind address would be either unusable or open to the network.
        parser.error("--host must be 127.0.0.1, localhost or ::1. For remote access put an authenticating reverse "
                     "proxy in front and keep this server on loopback.")

    from app import mcp
    import tools_core  # noqa: F401  (each module registers its tools on mcp)
    import tools_see  # noqa: F401
    import tools_clash  # noqa: F401
    import tools_memory  # noqa: F401
    import tools_4d  # noqa: F401

    if args.transport == "streamable-http":
        mcp.settings.host = args.host
        mcp.settings.port = args.port
        logging.getLogger("navisworks_mcp").info("Streamable HTTP on http://%s:%d/mcp", args.host, args.port)
    try:
        mcp.run(transport=args.transport)
    finally:
        # The stdio transport closes the standard streams at end of input. The frozen exe's launcher flushes them once
        # more after Python returns, which printed "ValueError: I/O operation on closed file" to stderr. Point any
        # closed standard stream at the null device so that last flush is harmless.
        devnull = None
        for name in ("stdout", "stderr", "__stdout__", "__stderr__"):
            stream = getattr(sys, name, None)
            if stream is not None and getattr(stream, "closed", False):
                if devnull is None:
                    devnull = open(os.devnull, "w", encoding="utf-8")
                setattr(sys, name, devnull)


if __name__ == "__main__":
    main()
