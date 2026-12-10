#!/bin/sh
# Builds the small FFmpeg DV Player needs; build-ffmpeg.cmd runs this inside a Debian container, with the
# repository mounted at /repo. Only what the audio converter uses is built: the DTS, TrueHD and MLP decoders,
# the FLAC, AAC and AC-3 encoders, and the resampler. LGPL (no --enable-gpl, no external libraries).
set -eu
VERSION=8.1.4
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends gcc libc6-dev gcc-mingw-w64-x86-64-win32 binutils-mingw-w64-x86-64 make nasm pkg-config curl xz-utils ca-certificates >/dev/null
curl -fsSL "https://ffmpeg.org/releases/ffmpeg-$VERSION.tar.xz" | tar -xJ -C /tmp
cd "/tmp/ffmpeg-$VERSION"
./configure --prefix=/tmp/out --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32- \
  --cc=x86_64-w64-mingw32-gcc-win32 --enable-shared --disable-static \
  --disable-programs --disable-doc --disable-network --disable-autodetect --enable-w32threads \
  --disable-everything --disable-avformat --disable-avdevice --disable-avfilter --disable-swscale \
  --enable-decoder=dca,truehd,mlp --enable-encoder=flac,aac,ac3 \
  --extra-ldflags=-static-libgcc
make -j"$(nproc)" >/dev/null
make install >/dev/null
rm -rf /repo/ffmpeg && mkdir /repo/ffmpeg
cp /tmp/out/bin/avcodec-*.dll /tmp/out/bin/avutil-*.dll /tmp/out/bin/swresample-*.dll /repo/ffmpeg/
cp COPYING.LGPLv2.1 /repo/ffmpeg/LICENSE.txt
echo "FFmpeg $VERSION, built by build-ffmpeg.sh with: $(grep -o 'FFMPEG_CONFIGURATION ".*"' config.h)" > /repo/ffmpeg/BUILD.txt
ls -l /repo/ffmpeg
