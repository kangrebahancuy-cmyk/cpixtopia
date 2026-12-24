@echo off
rem Release build of the whole solution (.NET 10 SDK required) - Windows version of build.sh.
setlocal EnableExtensions

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] "dotnet" was not found.
    echo         Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0
    echo         and open a new terminal so PATH is refreshed.
    exit /b 1
)

pushd "%~dp0.." >nul

echo == dotnet --version ==
dotnet --version
if errorlevel 1 goto :fail

echo.
echo == restore ==
dotnet restore PixelWorldsServer2.sln
if errorlevel 1 goto :fail

echo.
echo == build (Release) ==
dotnet build PixelWorldsServer2.sln -c Release --no-restore -warnaserror
if errorlevel 1 goto :fail

echo.
echo Release build finished without warnings.
popd >nul
exit /b 0

:fail
set RESULT=%errorlevel%
popd >nul
exit /b %RESULT%
