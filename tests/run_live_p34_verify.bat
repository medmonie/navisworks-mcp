@echo off
rem Run after reopening the saved test copy: checks that the Phase 3/4 data survived save / close / reopen.
rem Output: tests\results\live_p34_verify.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0live_phase34.py" --verify > "%~dp0results\live_p34_verify.txt" 2>&1
