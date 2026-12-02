@echo off
rem Runs the calls in tests\rpc_calls.json against the live plugin. Output: tests\results\rpc_out.json
if not exist "%~dp0results" mkdir "%~dp0results"
"%~dp0..\server\.venv\Scripts\python" "%~dp0rpc.py" > "%~dp0results\rpc_log.txt" 2>&1
