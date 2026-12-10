@echo off
rem Builds a small FFmpeg (about 4 MB instead of 95 MB) into .\ffmpeg with only the codecs DV Player uses; see
rem build-ffmpeg.sh. Needs Docker Desktop (it compiles in a throwaway Linux container). Without Docker,
rem get-ffmpeg.cmd downloads the full FFmpeg build instead, which works the same.
setlocal
cd /d "%~dp0"
docker run --rm -v "%~dp0.:/repo" debian:trixie-slim sh /repo/build-ffmpeg.sh
if %errorlevel% neq 0 (echo Could not build FFmpeg & exit /b 1)
echo FFmpeg built into %~dp0ffmpeg
