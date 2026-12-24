@echo off
rem Seeds the local Cognito identity that the Pixel Worlds v103 PC client reads, so the client
rem stops failing with "Critical login error..." before it even sends its GPd (logon) packet.
rem Needs no admin rights (HKCU only). Existing, non-empty identities are left alone unless
rem you pass /force.
setlocal EnableExtensions

set "KEY=HKCU\Software\Kukouri\Pixel Worlds"
set "VALUE=CognitoIdentity:IdentityId:us-east-1:b9d5be2b-8fae-4bc6-8a4b-e35fab411d76_h774736173"
set "HEX=75732D656173742D313A30303030303030302D303030302D303030302D303030302D30303030303030303030303100"

echo Current value (empty output means "not stored yet"):
reg query "%KEY%" /v "%VALUE%" 2>nul
echo.

reg query "%KEY%" /v "%VALUE%" >nul 2>nul
if not errorlevel 1 (
    if /i not "%~1"=="/force" (
        echo A Cognito identity is already stored, nothing was changed.
        echo If the client still shows "Critical login error...", close the client, then run:
        echo     scripts\fix-client-login.bat /force
        exit /b 0
    )
)

reg add "%KEY%" /v "%VALUE%" /t REG_BINARY /d %HEX% /f >nul
if errorlevel 1 (
    echo [ERROR] Could not write the registry value. Try again in a normal user session.
    exit /b 1
)

echo [OK] Local Cognito identity stored in %KEY%
echo      Close the Pixel Worlds client COMPLETELY, start it again, then log in.
exit /b 0
