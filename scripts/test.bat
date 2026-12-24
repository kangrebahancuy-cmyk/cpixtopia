@echo off
rem Runs the unit + protocol integration test suite.
rem   scripts\test.bat            run everything
rem   scripts\test.bat /pay       only tests whose name contains "/pay"
setlocal EnableExtensions

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] "dotnet" was not found. Install the .NET 10 SDK first.
    exit /b 1
)

pushd "%~dp0.." >nul
dotnet run --project "%~dp0..\tests\PixelWorldsServer2.Tests\PixelWorldsServer2.Tests.csproj" -c Release -- %*
set RESULT=%errorlevel%
popd >nul
exit /b %RESULT%
