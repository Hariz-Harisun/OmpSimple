@echo off
setlocal
cd /d "%~dp0"

echo Receiving email attachments...
dotnet run -- --receive-email --once
if errorlevel 1 (
    echo.
    echo Email receive failed. OMP processing not started.
    pause
    exit /b 1
)

echo.
echo Starting OMP manual menu...
dotnet run
if errorlevel 1 (
    echo.
    echo OMP processing failed. Result email not sent.
    pause
    exit /b 1
)

echo.
echo Retrying pending result emails...
dotnet run -- --send-results
pause
