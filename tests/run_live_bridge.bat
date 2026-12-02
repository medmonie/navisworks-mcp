@echo off
rem Live read + view-state test against Navisworks (open a model first). Output: tests\results\live_bridge.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0live_bridge.py" > "%~dp0results\live_bridge.txt" 2>&1
