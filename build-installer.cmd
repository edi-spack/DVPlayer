@echo off
rem Builds DV Player and packs it with Velopack into .\releases\DVPlayerApp-win-Setup.exe.
rem Setup.exe installs for the current user (no admin), adds Start menu and desktop shortcuts and "Open with" for video
rem files; it uninstalls from Settings > Apps. Needs the .NET 10 SDK (or newer); the vpk tool comes from dotnet-tools.json.
rem For an update, raise <Version> in DVPlayer.csproj and run this again; keep the releases folder, so the next pack
rem can make a small delta package from the previous one.
setlocal
cd /d "%~dp0"
call "%~dp0get-ffmpeg.cmd" || echo Continuing without FFmpeg.
call "%~dp0get-libdovi.cmd" || echo Continuing without libdovi.
rem Start from an empty folder, so no file from an older build ends up in the installer.
if exist publish rmdir /s /q publish
if exist publish (echo Close DV Player first: publish\ is in use. & pause & exit /b 1)
dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 -o publish
if %errorlevel% neq 0 (echo Build failed & pause & exit /b 1)
for /f %%v in ('dotnet msbuild DVPlayer.csproj -getProperty:Version') do set "VERSION=%%v"
dotnet tool restore || (echo Could not get the vpk tool & pause & exit /b 1)
rem The package id is also the install folder, %LocalAppData%\DVPlayerApp. It must differ from %LocalAppData%\DVPlayer,
rem where the player keeps its settings, because uninstalling deletes the whole install folder.
dotnet vpk pack --runtime win-x64 --packId DVPlayerApp --packTitle "DV Player" --packVersion %VERSION% --packDir publish --mainExe DVPlayer.exe --icon Assets\DVPlayer.ico --outputDir releases
if %errorlevel% neq 0 (echo Packing failed & pause & exit /b 1)
echo.
echo Done: %~dp0releases\DVPlayerApp-win-Setup.exe
pause
