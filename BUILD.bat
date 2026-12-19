@echo off
cd /d "%~dp0"
set "BB="
for /r "D:\SPT\BepInEx\plugins" %%f in (*BigBrain*.dll) do if not defined BB set "BB=%%f"
if not defined BB (
  echo Could not find BigBrain in D:\SPT\BepInEx\plugins - screenshot this and send it to Claude
  pause
  exit /b
)
dotnet build DumberBots.csproj -c Release -p:SptPath=D:\SPT "-p:BigBrainPath=%BB%"
if errorlevel 1 goto fail
set "OUT="
for /r "%~dp0bin\Release" %%f in (DumberBots.dll) do if exist "%%f" if not defined OUT set "OUT=%%f"
if not defined OUT goto fail
if not exist "previous" mkdir "previous"
if not exist "previous\DumberBots.dll" if exist "D:\SPT\BepInEx\plugins\DumberBots\DumberBots.dll" copy "D:\SPT\BepInEx\plugins\DumberBots\DumberBots.dll" "previous\" >nul
copy /y "%OUT%" "D:\SPT\BepInEx\plugins\DumberBots\DumberBots.dll"
if errorlevel 1 (
  echo It built, but I could not install it. Is Tarkov still open? Close it and run me again.
  pause
  exit /b
)
echo.
echo DONE. 0.1.11 is installed. One bad SAIN moment no longer switches it off for the whole session.
pause
exit /b
:fail
echo.
echo BUILD FAILED - screenshot this window and send it to Claude
pause
