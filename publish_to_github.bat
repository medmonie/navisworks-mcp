@echo off
rem Pushes this folder to https://github.com/medmonie/navisworks-mcp in one commit (creates the public repository on the
rem first run). Commit message from tools\commit_message.txt. The first push opens a GitHub sign-in window once
rem (Git Credential Manager). .gitignore keeps out build output, dist, .venv, Autodesk DLLs and machine-specific files.
rem Log: publish_result.txt
setlocal
cd /d "%~dp0"
set "LOG=%~dp0publish_result.txt"
echo Navisworks MCP publish  %DATE% %TIME% > "%LOG%"
where git >nul 2>nul || (echo GIT_MISSING >> "%LOG%" & echo Git is not installed: https://git-scm.com/download/win & pause & exit /b 1)
if not exist "tools\commit_message.txt" (echo tools\commit_message.txt missing >> "%LOG%" & goto failed)

if not exist ".git" git init -b main >> "%LOG%" 2>&1
git remote get-url origin >nul 2>nul || git remote add origin https://github.com/medmonie/navisworks-mcp.git
git remote set-url origin https://github.com/medmonie/navisworks-mcp.git
git config core.autocrlf false
git config user.name >nul 2>nul || git config user.name "Mohamed A. Hamed"
git config user.email >nul 2>nul || git config user.email "medmonie@users.noreply.github.com"

rem Create the public repository on the first run (uses the stored GitHub sign-in); no-op when it exists.
powershell -NoProfile -ExecutionPolicy Bypass -File "tools\ensure_repo.ps1" >> "%LOG%" 2>&1 || (echo REPO_CHECK_FAILED >> "%LOG%" & goto failed)

rem Start from what is on GitHub when it has history (keeps it); a new empty repository has none.
echo step fetch >> "%LOG%"
call git ls-remote --exit-code --heads origin main >nul 2>nul
if errorlevel 1 goto :nohistory
call git fetch origin main >> "%LOG%" 2>&1
if errorlevel 1 goto failed
call git reset --mixed origin/main >> "%LOG%" 2>&1
if errorlevel 1 goto failed
goto :stage
:nohistory
echo new repository: no history on GitHub yet >> "%LOG%"
:stage
echo step add >> "%LOG%"
call git add -A >> "%LOG%" 2>&1
if errorlevel 1 goto failed
echo ---- changed files >> "%LOG%"
git diff --cached --name-status >> "%LOG%" 2>&1
git diff --cached --quiet && (echo NOTHING_TO_COMMIT >> "%LOG%" & echo Nothing changed since the last push. & echo RESULT=OK >> "%LOG%" & pause & exit /b 0)
echo step commit >> "%LOG%"
call git commit -F "%~dp0tools\commit_message.txt" >> "%LOG%" 2>&1
if errorlevel 1 goto failed
echo step push >> "%LOG%"
call git push -u origin HEAD:main >> "%LOG%" 2>&1
if errorlevel 1 goto failed
git log -1 --oneline >> "%LOG%" 2>&1
echo RESULT=OK >> "%LOG%"
echo Pushed to https://github.com/medmonie/navisworks-mcp
pause
exit /b 0

:failed
echo RESULT=FAILED >> "%LOG%"
echo Publishing failed. See publish_result.txt
pause
exit /b 1
