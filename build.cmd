@echo off
rem Builds DV Player (WinUI 3) into .\publish\DVPlayer.exe. Needs the .NET 8 SDK: winget install Microsoft.DotNet.SDK.8
rem The Windows App SDK runtime is copied next to the exe, so nothing else has to be installed.
rem FFmpeg (for converting DTS / TrueHD audio) is downloaded once into .\ffmpeg; without it those tracks are left out.
call "%~dp0get-ffmpeg.cmd" || echo Continuing without FFmpeg.
rem libdovi (for converting Dolby Vision profile 7 to 8.1) is downloaded once into .\dovi; without it profile 7 plays as HDR10.
call "%~dp0get-libdovi.cmd" || echo Continuing without libdovi.
dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o publish
if errorlevel 1 (echo Build failed & pause & exit /b 1)
echo.
echo Done: %~dp0publish\DVPlayer.exe
pause
