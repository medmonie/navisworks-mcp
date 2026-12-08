"""Generate development configuration snippets (venv python + server.py) from this checkout's location."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def main() -> None:
    command = str(ROOT / "server" / ".venv" / "Scripts" / "python.exe")
    server = str(ROOT / "server" / "server.py")
    claude = {"mcpServers": {"navisworks": {"command": command, "args": [server]}}}
    (ROOT / "claude_config_snippet.json").write_text(json.dumps(claude, indent=2) + "\n", encoding="utf-8")
    gemini = {"mcpServers": {"navisworks": {"command": command, "args": [server], "timeout": 3600000}}}
    (ROOT / "gemini_config_snippet.json").write_text(json.dumps(gemini, indent=2) + "\n", encoding="utf-8")
    codex = (
        "[mcp_servers.navisworks]\n"
        f"command = {json.dumps(command, ensure_ascii=False)}\n"
        f"args = [{json.dumps(server, ensure_ascii=False)}]\n"
        "startup_timeout_sec = 30\n"
        "tool_timeout_sec = 3600\n"
    )
    (ROOT / "codex_config_snippet.toml").write_text(codex, encoding="utf-8")


if __name__ == "__main__":
    main()
