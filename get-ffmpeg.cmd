@echo off
rem Downloads the FFmpeg DLLs DV Player uses to convert audio Windows can't decode (DTS, TrueHD) into .\ffmpeg.
rem LGPL build from https://github.com/BtbN/FFmpeg-Builds (FFmpeg 8.1); only avcodec, avutil and swresample are kept.
rem build-ffmpeg.cmd makes a much smaller FFmpeg with only the codecs the player uses (needs Docker).
setlocal
set "URL=https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip"
if exist "%~dp0ffmpeg\avcodec-62.dll" (echo FFmpeg is already in %~dp0ffmpeg & exit /b 0)
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop'; $zip = Join-Path $env:TEMP 'dvplayer-ffmpeg.zip'; $dir = Join-Path $env:TEMP 'dvplayer-ffmpeg';" ^
  "Write-Host 'Downloading FFmpeg (about 80 MB)...'; Invoke-WebRequest -UseBasicParsing -Uri '%URL%' -OutFile $zip;" ^
  "if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }; Expand-Archive $zip $dir;" ^
  "$out = New-Item -ItemType Directory -Force '%~dp0ffmpeg';" ^
  "foreach ($n in 'avcodec-62.dll','avutil-60.dll','swresample-6.dll','LICENSE.txt') { Copy-Item (Get-ChildItem -Recurse $dir -Filter $n | Select-Object -First 1).FullName $out }" ^
  "Remove-Item -Recurse -Force $dir, $zip; Write-Host ('FFmpeg copied to ' + $out.FullName)"
if errorlevel 1 (echo Could not download FFmpeg & exit /b 1)
