@echo off
rem Builds DV Player (WinUI 3) into .\publish\DVPlayer.exe. Needs the .NET 8 SDK: winget install Microsoft.DotNet.SDK.8
rem The Windows App SDK runtime is copied next to the exe, so nothing else has to be installed.
dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o publish
if errorlevel 1 (echo Build failed & pause & exit /b 1)
echo.
echo Done: %~dp0publish\DVPlayer.exe
pause
