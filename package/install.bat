@echo off
rem Navisworks MCP bridge installer. Installs the plugin bundle (for every Navisworks Manage release it was built for),
rem the MCP server (a single exe, no Python needed), and adds "navisworks" to Claude Desktop, Codex / ChatGPT desktop, and Gemini CLI / Antigravity.
setlocal
cd /d "%~dp0"
set "LOG=%~dp0install_result.txt"
echo Navisworks MCP bridge install  %DATE% %TIME% > "%LOG%"
rem Options: /this_user (install for the account running this window), /claude_open (do not stop for Claude Desktop),
rem /no_pause (never wait for a key: for scripted installs)
set "THIS_USER=" & set "CLAUDE_OPEN=" & set "NO_PAUSE="
for %%A in (%*) do (
  if /i "%%~A"=="/this_user" set "THIS_USER=1"
  if /i "%%~A"=="/claude_open" set "CLAUDE_OPEN=1"
  if /i "%%~A"=="/no_pause" set "NO_PAUSE=1"
)

tasklist /fi "imagename eq Roamer.exe" | find /i "Roamer.exe" >nul && (
  echo Navisworks is running. Close Navisworks and run install.bat again.
  echo RESULT=STOPPED: Navisworks running >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)
rem Claude Desktop keeps its settings in memory and can write them back over the entry added here; it also holds the
rem server exe open. Quit it first (tray icon > Quit), then start it again after installing.
if not defined CLAUDE_OPEN tasklist /fi "imagename eq claude.exe" | find /i "claude.exe" >nul && (
  echo Claude is running ^(Claude Desktop, or Claude Code: also claude.exe^). Quit Claude Desktop completely
  echo ^(tray icon ^> Quit^), then run install.bat again. ^(install.bat /claude_open installs anyway.^)
  echo RESULT=STOPPED: Claude Desktop running >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)
if not exist "navisworks-mcp-server.exe" (
  echo navisworks-mcp-server.exe is missing next to install.bat. Unzip the whole package first.
  echo RESULT=FAILED: server exe missing >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)

echo Installing for %USERDOMAIN%\%USERNAME%  (%USERPROFILE%)
echo ACCOUNT %USERDOMAIN%\%USERNAME% >> "%LOG%"
if defined THIS_USER goto :user_ok
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0check_user.ps1" >> "%LOG%" 2>&1
if errorlevel 2 goto :other_user
:user_ok

rem Files from a downloaded zip carry the internet mark; .NET refuses to load such a DLL. Remove the mark.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -LiteralPath '%~dp0' -Recurse -File | Unblock-File" >> "%LOG%" 2>&1

rem ---------------------------------------------------------------- plugin bundle (per user, no admin rights)
set "FOUNDNW="
for %%Y in (2024 2025 2026 2027) do if exist "C:\Program Files\Autodesk\Navisworks Manage %%Y\Roamer.exe" call set "FOUNDNW=%%FOUNDNW%% %%Y"
if not defined FOUNDNW (
  echo No Navisworks Manage 2024-2027 found on this PC. Install it, then run install.bat again.
  echo RESULT=FAILED: no Navisworks Manage >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)
echo NAVISWORKS%FOUNDNW% >> "%LOG%"
set "BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle"
if exist "%BUNDLE%" rmdir /s /q "%BUNDLE%" >> "%LOG%" 2>&1
xcopy "plugin\NavisworksMcp.bundle" "%BUNDLE%\" /E /I /Y /Q >> "%LOG%" 2>&1 || (
  echo Could not copy the plugin to %BUNDLE%.
  echo RESULT=FAILED: plugin copy >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)
echo PLUGIN %BUNDLE% >> "%LOG%"
dir /s /b "%BUNDLE%" >> "%LOG%" 2>&1

rem ---------------------------------------------------------------- server
set "SRV=%LOCALAPPDATA%\NavisworksMcpBridge"
if not exist "%SRV%" mkdir "%SRV%"
copy /y "navisworks-mcp-server.exe" "%SRV%\" >> "%LOG%" 2>&1 || (
  echo Could not copy the server to %SRV%. If an MCP client is running it, quit the client and try again.
  echo RESULT=FAILED: server copy >> "%LOG%"
  if not defined NO_PAUSE pause
  exit /b 1
)
set "EXE=%SRV%\navisworks-mcp-server.exe"
echo SERVER %EXE% >> "%LOG%"
> "%SRV%\claude_desktop_config_snippet.json" echo { "mcpServers": { "navisworks": { "command": "%EXE:\=\\%" } } }
> "%SRV%\gemini_config_snippet.json" echo { "mcpServers": { "navisworks": { "command": "%EXE:\=\\%", "timeout": 3600000 } } }
> "%SRV%\codex_mcp_config_snippet.toml" echo [mcp_servers.navisworks]
>> "%SRV%\codex_mcp_config_snippet.toml" echo command = "%EXE:\=\\%"
>> "%SRV%\codex_mcp_config_snippet.toml" echo startup_timeout_sec = 30
>> "%SRV%\codex_mcp_config_snippet.toml" echo tool_timeout_sec = 3600

rem ---------------------------------------------------------------- MCP clients
echo.
echo Connecting MCP clients:
set "CLIENTS=%TEMP%\navisworksmcp_clients_%RANDOM%.txt"
"%~dp0navisworks-mcp-server.exe" --configure-clients "%EXE%" > "%CLIENTS%" 2>&1
set "CRC=%ERRORLEVEL%"
type "%CLIENTS%"
type "%CLIENTS%" >> "%LOG%"
del /q "%CLIENTS%" 2>nul
echo CLIENTS exit %CRC% >> "%LOG%"
if not "%CRC%"=="0" (
  echo.
  echo Some MCP client settings could not be changed ^(see above^). Add the navisworks entry by hand:
  echo   Snippets saved in %SRV%\ ^(claude_desktop_config_snippet.json, codex_mcp_config_snippet.toml, gemini_config_snippet.json^).
  echo NOTE: MCP client settings not ^(all^) changed >> "%LOG%"
)
echo RESULT=OK >> "%LOG%"

echo.
echo Installed.
echo   For user: %USERDOMAIN%\%USERNAME%
echo   Plugin: %BUNDLE%   (Navisworks Manage%FOUNDNW%)
echo   Server: %EXE%
echo.
echo Next:
echo   1. Restart your MCP client (Claude Desktop: tray icon ^> Quit, then reopen; Gemini CLI / Codex / Antigravity: start a new session).
echo   2. Start Navisworks Manage and open a model. The bridge starts by itself (Tool add-ins tab ^> MCP Bridge shows status).
echo   3. Ask Claude, ChatGPT/Codex or Gemini: "Ping Navisworks and tell me which model is open."
if not defined NO_PAUSE pause
exit /b 0

:other_user
echo.
echo This window runs as %USERDOMAIN%\%USERNAME%, but the desktop belongs to another user - see install_result.txt.
echo Close this window and double-click install.bat as the user who runs Navisworks (no Run as administrator).
echo To install for %USERNAME% on purpose, run:  install.bat /this_user
echo RESULT=STOPPED: running as another account than the desktop user >> "%LOG%"
if not defined NO_PAUSE pause
exit /b 1
