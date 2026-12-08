@echo off
rem Builds the distributables in dist\ (log: package_build.txt):
rem   NavisworksMcp.zip         installer: plugin bundle for Navisworks Manage 2024-2027 (those built), navisworks-mcp-server.exe,
rem                             install.bat / uninstall.bat
rem   NavisworksMcp-source.zip  clean source tree for building on another PC (no bin, obj, .venv, dist, refs, logs)
rem Needs on THIS machine only: .NET SDK 8+, Python 3.10+ with server\.venv (run setup_server.bat once).
rem A year is built against its installed Navisworks, else against refs\<year>\ (build.bat copies them there). A year
rem that cannot be built here is taken from plugin\prebuilt\<year>\ only when its manifest (version + SHA-256) matches.
rem Everything is built in dist\_staging and checked first (the exe is started and probed over stdio against a fake
rem Navisworks bridge); only then does it replace the previous dist\ contents. A failed build leaves dist\ untouched.
setlocal
cd /d "%~dp0"
set "LOG=%~dp0package_build.txt"
echo Navisworks MCP package build  %DATE% %TIME% > "%LOG%"
if not exist "server\.venv\Scripts\python.exe" (echo server\.venv missing: run setup_server.bat first >> "%LOG%" & goto fail)
set "PY=server\.venv\Scripts\python.exe"
set "VER="
for /f "usebackq delims=" %%V in (`%PY% -c "import sys; sys.path.insert(0, 'server'); import catalog; print(catalog.BRIDGE_VERSION)"`) do set "VER=%%V"
if not defined VER (echo could not read the version from server\catalog.py >> "%LOG%" & goto fail)
echo version %VER% >> "%LOG%"
findstr /c:"<Version>%VER%</Version>" plugin\NavisworksMcpPlugin.csproj >nul || (echo plugin csproj Version differs from %VER% >> "%LOG%" & goto fail)
set "STAGE=dist\_staging"
if exist "%STAGE%" rmdir /s /q "%STAGE%"
set "OUT=%STAGE%\NavisworksMcp"
mkdir "%OUT%\plugin"

echo [1/5] plugin >> "%LOG%"
set FOUND=0
set "MISSING="
for %%Y in (2024 2025 2026 2027) do call :release %%Y || goto fail
if "%FOUND%"=="0" goto fail

echo [2/5] server exe >> "%LOG%"
rem Release builds install the hash-locked set (audit L8); a changed or substituted package fails the build.
%PY% -m pip install --require-hashes -r server\requirements-lock.txt >> "%LOG%" 2>&1 || goto fail
%PY% -m PyInstaller --onefile --noconfirm --name navisworks-mcp-server --collect-all mcp --paths server ^
  --hidden-import catalog --hidden-import app --hidden-import bridge_client --hidden-import paths ^
  --hidden-import tools_core --hidden-import tools_see --hidden-import tools_clash ^
  --hidden-import tools_memory --hidden-import tools_4d --hidden-import report --hidden-import client_config ^
  --distpath "%OUT%" --workpath "%STAGE%\_work" --specpath "%STAGE%\_work" server\server.py >> "%LOG%" 2>&1 || goto fail
if not exist "%OUT%\navisworks-mcp-server.exe" goto fail

echo [3/5] probe the staged exe (handshake, version %VER%, 53 tools, fake bridge, image, guards, report, clean exit) >> "%LOG%"
%PY% tools\probe_exe.py "%OUT%\navisworks-mcp-server.exe" >> "%LOG%" 2>&1 || goto fail

echo [4/5] installer zip >> "%LOG%"
for %%F in (install.bat uninstall.bat check_user.ps1 INSTALL.txt) do copy /y "package\%%F" "%OUT%\" >> "%LOG%" 2>&1 || goto fail
for %%F in (README.md CHANGELOG.md LICENSE.md) do copy /y "%%F" "%OUT%\" >> "%LOG%" 2>&1 || goto fail
powershell -NoProfile -Command "Compress-Archive -Path '%OUT%\*' -DestinationPath '%STAGE%\NavisworksMcp.zip' -Force" >> "%LOG%" 2>&1 || goto fail

echo [5/5] source zip >> "%LOG%"
set "SRC=%STAGE%\_src\navisworks-mcp"
robocopy . "%SRC%" /E /NFL /NDL /NJH /NJS /XD dist bin obj .venv __pycache__ .git .vs results refs prebuilt ^
  /XF local.props build_result.txt setup_result.txt package_build.txt publish_result.txt install_result.txt release_result.txt ^
  claude_config_snippet.json codex_config_snippet.toml gemini_config_snippet.json publish_to_github.bat commit_message.txt *.user *.suo *.zip *.old* >> "%LOG%" 2>&1
if errorlevel 8 goto fail
powershell -NoProfile -Command "Compress-Archive -Path '%STAGE%\_src\navisworks-mcp' -DestinationPath '%STAGE%\NavisworksMcp-source.zip' -Force" >> "%LOG%" 2>&1 || goto fail
rmdir /s /q "%STAGE%\_src"
rmdir /s /q "%STAGE%\_work"

echo promote >> "%LOG%"
if exist dist\_previous rmdir /s /q dist\_previous
mkdir dist\_previous
for %%F in (NavisworksMcp NavisworksMcp.zip NavisworksMcp-source.zip) do if exist "dist\%%F" move "dist\%%F" "dist\_previous\" >> "%LOG%" 2>&1 || goto restore
for %%F in (NavisworksMcp NavisworksMcp.zip NavisworksMcp-source.zip) do move "%STAGE%\%%F" "dist\" >> "%LOG%" 2>&1 || goto restore
rmdir /s /q dist\_previous
rmdir /s /q "%STAGE%"

if defined MISSING (echo RESULT=OK_PARTIAL missing:%MISSING% >> "%LOG%") else (echo RESULT=OK >> "%LOG%")
echo Package built: dist\NavisworksMcp.zip  (see package_build.txt)
exit /b 0
:restore
echo promotion failed: a window or program has a file open in dist\; close it and build again. Restoring the previous build >> "%LOG%"
for %%F in (NavisworksMcp NavisworksMcp.zip NavisworksMcp-source.zip) do if exist "dist\_previous\%%F" (
  if exist "dist\%%F" if exist "%STAGE%" move "dist\%%F" "%STAGE%\" >> "%LOG%" 2>&1
  move "dist\_previous\%%F" "dist\" >> "%LOG%" 2>&1
)
:fail
echo RESULT=FAILED >> "%LOG%"
echo Package build failed: see package_build.txt (the previous dist\ is unchanged)
exit /b 1

rem :release <year> - put that year's plugin into the staged bundle: fresh build first, else a verified plugin\prebuilt\<year>.
:release
set "Y=%1"
if "%Y%"=="2024" set "S=21"
if "%Y%"=="2025" set "S=22"
if "%Y%"=="2026" set "S=23"
if "%Y%"=="2027" set "S=24"
set "API="
if exist "C:\Program Files\Autodesk\Navisworks Manage %Y%\Autodesk.Navisworks.Api.dll" set "API=C:\Program Files\Autodesk\Navisworks Manage %Y%"
if not defined API if exist "refs\%Y%\Autodesk.Navisworks.Api.dll" if exist "refs\%Y%\Autodesk.Navisworks.Clash.dll" set "API=%~dp0refs\%Y%"
set "BUNDLE=%~dp0%OUT%\plugin\NavisworksMcp.bundle"
set "PRE=plugin\prebuilt\%Y%"
if defined API (
  if exist "plugin\bin\%Y%" rmdir /s /q "plugin\bin\%Y%"
  dotnet build plugin -c Release --no-incremental -p:NavisworksYear=%Y% -p:DeployPlugin=false "-p:NavisworksDir=%API%\\" >> "%LOG%" 2>&1
  if errorlevel 1 exit /b 1
  if exist "plugin\bin\%Y%\NavisworksMcpPlugin.dll" (
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\deploy_plugin.ps1 -Dll "plugin\bin\%Y%\NavisworksMcpPlugin.dll" -Bundle "%BUNDLE%" -Series %S% -Version %VER% >> "%LOG%" 2>&1 || exit /b 1
    if exist "%PRE%" rmdir /s /q "%PRE%"
    mkdir "%PRE%" 2>nul
    copy /y "plugin\bin\%Y%\NavisworksMcpPlugin.dll" "%PRE%\" >> "%LOG%" 2>&1 || exit /b 1
    powershell -NoProfile -Command "Set-Content -Path '%PRE%\manifest.txt' -Value @('%VER%', (Get-FileHash '%PRE%\NavisworksMcpPlugin.dll' -Algorithm SHA256).Hash)" >> "%LOG%" 2>&1 || exit /b 1
    echo RELEASE %Y%: built here against %API% >> "%LOG%"
    set /a FOUND+=1
    exit /b 0
  )
  echo RELEASE %Y%: build FAILED, see above >> "%LOG%"
  exit /b 1
)
if exist "%PRE%\NavisworksMcpPlugin.dll" (
  powershell -NoProfile -Command "$m = Get-Content '%PRE%\manifest.txt' -ErrorAction Stop; if ($m[0] -ne '%VER%' -or $m[1] -ne (Get-FileHash '%PRE%\NavisworksMcpPlugin.dll' -Algorithm SHA256).Hash) { exit 1 }" >> "%LOG%" 2>&1
  if errorlevel 1 (
    echo RELEASE %Y%: plugin\prebuilt\%Y% is not from version %VER% or its DLL changed - refused; build it on a PC with Navisworks %Y% >> "%LOG%"
    exit /b 1
  )
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\deploy_plugin.ps1 -Dll "%PRE%\NavisworksMcpPlugin.dll" -Bundle "%BUNDLE%" -Series %S% -Version %VER% >> "%LOG%" 2>&1 || exit /b 1
  echo RELEASE %Y%: NOT built here, using plugin\prebuilt\%Y% ^(manifest: version %VER%, hash checked^) >> "%LOG%"
  set /a FOUND+=1
  exit /b 0
)
echo RELEASE %Y%: MISSING - no Navisworks Manage %Y% API found and no prebuilt DLL >> "%LOG%"
set "MISSING=%MISSING% %Y%"
exit /b 0
