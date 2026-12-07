@echo off
title Android 14 VM (Cuttlefish AEHD + RTX GPU)
setlocal
set "REPO_ROOT=%~dp0..\.."
set "APP=%REPO_ROOT%\src\Android14Win\bin\Release\net9.0-windows\Android14Win.exe"
if not exist "%APP%" (
    echo Building Android14Win Release...
    dotnet build "%REPO_ROOT%\src\Android14Win\Android14Win.csproj" -c Release
)
start "" "%APP%"
