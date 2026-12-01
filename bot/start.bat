@echo off
rem builds and starts tobenate, then opens the website (http://localhost:8000) in your browser.
rem every start is a fresh start: the bots forget the last run (it is kept in bin\Release\net10.0\memory.last).
rem to keep what they remember, use  run.bat --open  instead.
rem make, join, command and remove bots from the page. extra arguments pass through, e.g.  start.bat --web-port 8001
cd /d "%~dp0"
dotnet run -c Release --project "%~dp0tobenate.csproj" -- --open --fresh %*
if errorlevel 1 pause
