@echo off
rem One-time setup of the MCP server for development: creates server\.venv, installs the pinned 'mcp' package and
rem writes the blocks to add to Claude / Codex / Gemini (claude_config_snippet.json, codex_config_snippet.toml, gemini_config_snippet.json).
rem Log: setup_result.txt     Needs Python 3.10+ and internet. (End users install dist\NavisworksMcp.zip instead.)
setlocal
cd /d "%~dp0"
set "LOG=%~dp0setup_result.txt"
echo Navisworks MCP server setup  %DATE% %TIME% > "%LOG%"

if exist "server\.venv\Scripts\python.exe" goto :install
py -3 -m venv "server\.venv" >> "%LOG%" 2>&1
if exist "server\.venv\Scripts\python.exe" goto :install
python -m venv "server\.venv" >> "%LOG%" 2>&1
if exist "server\.venv\Scripts\python.exe" goto :install
for /d %%P in ("%LOCALAPPDATA%\Python\pythoncore-*") do if not exist "server\.venv\Scripts\python.exe" "%%P\python.exe" -m venv "server\.venv" >> "%LOG%" 2>&1
if exist "server\.venv\Scripts\python.exe" goto :install
echo RESULT=FAILED: Python was not found >> "%LOG%"
echo Python was not found. Install Python 3.10 or later, then run this again.
if /i not "%~1"=="/no_pause" pause
exit /b 1

:install
"server\.venv\Scripts\python.exe" -m pip install -r "server\requirements.txt" >> "%LOG%" 2>&1
if errorlevel 1 (
  echo RESULT=FAILED: pip install >> "%LOG%"
  echo pip install failed, see setup_result.txt
  if /i not "%~1"=="/no_pause" pause
  exit /b 1
)
"server\.venv\Scripts\python.exe" "tools\write_client_configs.py" >> "%LOG%" 2>&1 || (echo RESULT=FAILED: configuration generation >> "%LOG%" & exit /b 1)
"server\.venv\Scripts\python.exe" server\server.py --version >> "%LOG%" 2>&1
type claude_config_snippet.json >> "%LOG%"
echo RESULT=OK >> "%LOG%"
echo Server ready (development). Snippets: claude_config_snippet.json, codex_config_snippet.toml, gemini_config_snippet.json
if /i not "%~1"=="/no_pause" pause
exit /b 0
