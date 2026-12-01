@echo off
rem builds and starts the bot. pass --host/--port/--name/--debug through, e.g.  run.bat --port 25566
cd /d "%~dp0"
dotnet run -c Release --project "%~dp0tobenate.csproj" -- %*
if errorlevel 1 pause
