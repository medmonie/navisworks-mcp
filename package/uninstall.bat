@echo off
rem Removes the Navisworks MCP bridge: the plugin bundle, the server, and the "navisworks" entry of Claude Desktop,
rem Codex / ChatGPT desktop, and Gemini CLI / Antigravity (their other servers and settings are kept; each file is backed up first).
setlocal
cd /d "%~dp0"
tasklist /fi "imagename eq Roamer.exe" | find /i "Roamer.exe" >nul && (echo Close Navisworks first, then run uninstall.bat again. & pause & exit /b 1)
echo Uninstalling for %USERDOMAIN%\%USERNAME%  (%USERPROFILE%)
set "THIS_USER="
for %%A in (%*) do if /i "%%~A"=="/this_user" set "THIS_USER=1"
if defined THIS_USER goto :user_ok
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0check_user.ps1" >nul 2>&1
if errorlevel 2 (echo This window runs as %USERNAME%, not as the desktop user. Run uninstall.bat as the user who runs Navisworks; or uninstall.bat /this_user. & pause & exit /b 1)
:user_ok
set "BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle"
if exist "%BUNDLE%" rmdir /s /q "%BUNDLE%"
set "TOOL=%~dp0navisworks-mcp-server.exe"
if not exist "%TOOL%" set "TOOL=%LOCALAPPDATA%\NavisworksMcpBridge\navisworks-mcp-server.exe"
if exist "%TOOL%" "%TOOL%" --remove-clients
set "SRV=%LOCALAPPDATA%\NavisworksMcpBridge"
del /q "%SRV%\navisworks-mcp-server.exe" "%SRV%\claude_desktop_config_snippet.json" "%SRV%\codex_mcp_config_snippet.toml" "%SRV%\gemini_config_snippet.json" 2>nul
echo.
echo Uninstalled. Bridge settings and log stay in %LOCALAPPDATA%\NavisworksMcp (delete the folder if not needed).
echo Restart Claude Desktop / Gemini / Antigravity. In ChatGPT desktop, remove the navisworks server under Settings ^> MCP servers if listed.
pause
