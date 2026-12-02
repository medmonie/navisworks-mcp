@echo off
rem Offline test of the MCP server sources against a fake Navisworks bridge. Output: tests\results\smoke_test.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0..\tools\probe_exe.py" --source > "%~dp0results\smoke_test.txt" 2>&1
