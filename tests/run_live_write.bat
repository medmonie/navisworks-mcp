@echo off
rem Live test including document writes (test sets, viewpoint, clash test; all named "MCP live test", most deleted
rem again). Use a model you will NOT save. Output: tests\results\live_write.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0live_bridge.py" --write > "%~dp0results\live_write.txt" 2>&1
