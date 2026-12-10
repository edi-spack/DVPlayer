@echo off
rem Downloads libdovi (quietvoid's dovi_tool library, MIT) into .\dovi. DV Player uses it to convert Dolby Vision
rem profile 7 (dual layer, which Windows can't show as Dolby Vision) to profile 8.1 while playing.
setlocal
set "VER=2.3.4"
set "LIB=libdovi-3.4.0-x86_64-pc-windows-msvc"
if exist "%~dp0dovi\dovi.dll" (echo libdovi is already in %~dp0dovi & exit /b 0)
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop'; $zip = Join-Path $env:TEMP 'dvplayer-libdovi.zip'; $dir = Join-Path $env:TEMP 'dvplayer-libdovi';" ^
  "Write-Host 'Downloading libdovi...'; Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/quietvoid/dovi_tool/releases/download/%VER%/%LIB%.zip' -OutFile $zip;" ^
  "if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }; Expand-Archive $zip $dir;" ^
  "$out = New-Item -ItemType Directory -Force '%~dp0dovi';" ^
  "Copy-Item (Get-ChildItem -Recurse $dir -Filter dovi.dll | Select-Object -First 1).FullName $out;" ^
  "Invoke-WebRequest -UseBasicParsing -Uri 'https://raw.githubusercontent.com/quietvoid/dovi_tool/%VER%/LICENSE' -OutFile (Join-Path $out 'LICENSE.txt');" ^
  "Remove-Item -Recurse -Force $dir, $zip; Write-Host ('libdovi copied to ' + $out.FullName)"
if errorlevel 1 (echo Could not download libdovi & exit /b 1)
