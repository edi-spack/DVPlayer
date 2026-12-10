@echo off
rem Builds DV Player (WinUI 3) into .\publish\DVPlayer.exe. Needs the .NET 10 SDK: winget install Microsoft.DotNet.SDK.10
rem The .NET and Windows App SDK runtimes are copied next to the exe, so nothing else has to be installed.
rem FFmpeg (for converting DTS / TrueHD audio) is downloaded once into .\ffmpeg; without it those tracks are left out.
rem build-installer.cmd makes an installer instead.
cd /d "%~dp0"
call "%~dp0get-ffmpeg.cmd" || echo Continuing without FFmpeg.
rem libdovi (for converting Dolby Vision profile 7 to 8.1) is downloaded once into .\dovi; without it profile 7 plays as HDR10.
call "%~dp0get-libdovi.cmd" || echo Continuing without libdovi.
rem Start from an empty folder, so no file from an older build stays behind.
if exist publish rmdir /s /q publish
if exist publish (echo Close DV Player first: publish\ is in use. & pause & exit /b 1)
dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 -o publish
if %errorlevel% neq 0 (echo Build failed & pause & exit /b 1)
echo.
echo Done: %~dp0publish\DVPlayer.exe
pause
