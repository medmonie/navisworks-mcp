@echo off
rem Builds the Navisworks plugin for every installed Navisworks Manage (2027, 2026, 2025, 2024) and deploys it as a per-user
rem Autodesk bundle: %APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle   Log: build_result.txt
rem Needs the .NET SDK (8 or later); the first build downloads one small NuGet package (.NET Framework 4.8 reference
rem assemblies). Navisworks may stay open: the loaded DLL is moved aside. Restart Navisworks to load the new one.
setlocal
set "ROOT=%~dp0"
set "LOG=%ROOT%build_result.txt"
cd /d "%ROOT%plugin"
if errorlevel 1 exit /b 1
echo Navisworks MCP bridge build  %DATE% %TIME% > "%LOG%"
where dotnet >> "%LOG%" 2>&1 || (echo RESULT=FAILED: .NET SDK not found >> "%LOG%" & echo .NET SDK not found. & exit /b 1)
dotnet --list-sdks >> "%LOG%" 2>&1

set "FAILED=0"
set "BUILT=0"
for %%Y in (2027 2026 2025 2024) do call :build %%Y

echo. >> "%LOG%"
echo ================ bundle >> "%LOG%"
dir /s /b "%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle" >> "%LOG%" 2>&1
type "%APPDATA%\Autodesk\ApplicationPlugins\NavisworksMcp.bundle\PackageContents.xml" >> "%LOG%" 2>&1
echo. >> "%LOG%"
echo ================ Navisworks running? >> "%LOG%"
tasklist /fi "imagename eq Roamer.exe" /fo csv /nh >> "%LOG%" 2>&1
if "%BUILT%"=="0" (
  echo RESULT=FAILED: no installed Navisworks Manage found >> "%LOG%"
  echo No installed Navisworks Manage was built. See build_result.txt
  exit /b 1
)
if not "%FAILED%"=="0" (
  echo RESULT=FAILED >> "%LOG%"
  echo Build or deployment failed. See build_result.txt
  exit /b 1
)
echo RESULT=OK >> "%LOG%"
echo Build and deployment completed. See build_result.txt
exit /b 0

:build
set "Y=%1"
set "NW=C:\Program Files\Autodesk\Navisworks Manage %Y%"
echo. >> "%LOG%"
echo ================ Navisworks Manage %Y% >> "%LOG%"
if not exist "%NW%\Autodesk.Navisworks.Api.dll" (
  echo SKIPPED_%Y%: "%NW%\Autodesk.Navisworks.Api.dll" not found >> "%LOG%"
  goto :eof
)
rem Reference copies of the API DLLs (+ XML docs when present), so the sources can be compile-checked against this
rem exact release on another machine. Never committed (see .gitignore).
if not exist "%ROOT%refs\%Y%" mkdir "%ROOT%refs\%Y%"
for %%F in (Autodesk.Navisworks.Api Autodesk.Navisworks.Clash Autodesk.Navisworks.Timeliner Autodesk.Navisworks.ComApi Autodesk.Navisworks.Interop.ComApi Autodesk.Navisworks.Takeoff Autodesk.Navisworks.Automation) do (
  if exist "%NW%\%%F.dll" copy /y "%NW%\%%F.dll" "%ROOT%refs\%Y%\" >nul 2>&1
  if exist "%NW%\%%F.xml" copy /y "%NW%\%%F.xml" "%ROOT%refs\%Y%\" >nul 2>&1
)
dir /b "%ROOT%refs\%Y%" >> "%LOG%" 2>&1
for %%V in ("%NW%\Roamer.exe") do echo Roamer.exe %%~tV >> "%LOG%"
set "BUILT=1"
dotnet build -c Release --no-incremental -p:NavisworksYear=%Y% >> "%LOG%" 2>&1
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" set "FAILED=1"
echo EXIT_%Y%=%RESULT% >> "%LOG%"
goto :eof
