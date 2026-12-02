@echo off
rem Server-side Phase 4 tools against the live session (CSV tasks, 4D QA report). Output: tests\results\live_4d.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0live_4d_report.py" > "%~dp0results\live_4d.txt" 2>&1
