@echo off
rem Phase 3/4 live test with document writes; ends by saving a TEST COPY tests\results\<model>_mcp_test_<time>.nwf
rem (never over the open file). Output: tests\results\live_p34_write.txt
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0live_phase34.py" --write > "%~dp0results\live_p34_write.txt" 2>&1
