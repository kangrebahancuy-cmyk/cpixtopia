@echo off
rem Starts the server from the repository root (config.txt/items.txt/player.dat live there).
rem Extra arguments are forwarded, e.g.:  scripts\run.bat --port 10002
setlocal EnableExtensions

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] "dotnet" was not found. Install the .NET 10 SDK first.
    exit /b 1
)

pushd "%~dp0.." >nul
dotnet run --project "%~dp0..\PixelWorldsServer2\PixelWorldsServer2.csproj" -c Release -- --root "%~dp0.." %*
set RESULT=%errorlevel%
popd >nul
exit /b %RESULT%
