@echo off
rem Starts the server from the repository root (config.txt with the port lives there).
rem The server moves into its build output folder on start, because that is where the Data
rem folder is copied to; SaveData and log.txt are written next to the executable.
setlocal EnableExtensions

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] "dotnet" was not found. Install the .NET 10 SDK first.
    exit /b 1
)

pushd "%~dp0.." >nul
dotnet run --project "%~dp0..\PixelWorldsServer2\PixelWorldsServer2.csproj" -c Release -- %*
set RESULT=%errorlevel%
popd >nul
exit /b %RESULT%
