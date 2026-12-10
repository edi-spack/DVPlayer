# DV Player

A small open-source (MIT) Windows video player that plays Dolby Vision MKV/MP4 files through
Windows' own media pipeline — the same one "Movies & TV" and "Media Player" use — so the
**Dolby Vision Extensions** and **HEVC Video Extensions** do the decoding and Dolby Vision processing.

## Requirements
- Windows 10 2004+ / Windows 11 with an HDR-capable display
- From the Microsoft Store: **HEVC Video Extensions** and **Dolby Vision Extensions**
  (on some laptops Dolby Vision support comes preinstalled as "Dolby Vision Access")
- To build: .NET 8 SDK (the Windows App SDK comes from NuGet) (`winget install Microsoft.DotNet.SDK.8`)

## Build
Double-click `build.cmd` (or run `dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o publish`).
The player is `publish\DVPlayer.exe`; keep the whole `publish` folder together (it holds the Windows App SDK runtime
and the app's UI resources). You can set it as "Open with" for .mkv/.mp4.

## Controls
| Action | Mouse | Keyboard |
|---|---|---|
| Play / pause | ▶ button | Space |
| Back / forward 10 s | ↶ 10s / 10s ↷ | Left / Right |
| Seek | click or drag the bar | |
| Audio track | "Audio" list | |
| Subtitle track (embedded or loaded) | "Subs" list | |
| Load external subtitles (.srt .ass .ssa .vtt) | "Load…" or drag the file onto the window | |
| Subtitle offset (+ = later) | the number box and its ▲ / ▼ buttons | `[` / `]` (±0.1 s) |
| Volume | slider | Up / Down |
| Fullscreen | fullscreen button or double-click video | F / F11, Esc to leave |
| Open file | "Open…", drag & drop | Ctrl+O |

Subtitle files next to the video whose names start with the video's name are listed automatically.
Non-UTF-8 subtitle files are read as Windows-1250 (Romanian/Central European).

## Dolby Vision and HDR: what Windows does
- **Windows applies Dolby Vision only to MP4 files.** Its MKV reader passes on only the base layer (e.g. HDR10 for
  profile 8.1) and never loads the Dolby Vision plugin. So DV Player **remuxes MKV files to MP4 on the fly, in memory**:
  Windows reads a virtual fragmented MP4 built from the MKV while it plays (see "MKV remuxing" below), its MP4 reader
  loads the Dolby Vision plugin, and the picture is the same as for the file remuxed to MP4 by other tools.
- The "Dolby Vision" logo at the start of playback is drawn by Windows' Dolby Vision component, not by the app,
  so it appears in DV Player too for DV MP4 files.
- If Windows' "Use HDR" setting is off, DV Player switches it on when HDR or Dolby Vision video goes
  fullscreen, and switches it off again when fullscreen ends or the player closes, like Media Player.
  If HDR is already on, DV Player leaves the setting alone.

## MKV remuxing
- Nothing is converted ahead of time and no temporary file is written. When the MKV is opened, DV Player reads its
  header, track list, cues and the position of every cluster (one small read per cluster). Each cluster becomes one
  MP4 fragment (`moof` + `mdat`) only when Windows reads that part of the virtual MP4, and frames are copied unchanged.
- The Dolby Vision configuration record (`dvcC`/`dvvC` in the MKV's BlockAdditionMapping) goes into the MP4 sample
  description, next to `hvcC`; the per-frame Dolby Vision metadata (RPU) travels inside the HEVC frames. Profile 8 uses
  the `hvc1` sample entry, profile 5 `dvh1` (override with `DVPLAYER_DV_SAMPLE_ENTRY=hvc1|hev1|dvh1|dvhe`). HDR10
  colour, mastering display and light level metadata are copied into `colr`, `mdcv` and `clli`.
- Carried over: the first HEVC or AVC video track; AAC, AC-3, E-AC-3, MP3 and FLAC audio; text subtitles (SRT,
  ASS/SSA, WebVTT) and image subtitles (PGS from Blu-rays, VobSub from DVDs). DV Player reads the subtitles itself and
  draws them like other subtitles, offset included; PGS and VobSub pictures are decoded only when they are shown.
- Left out: DTS and TrueHD (Windows has no decoder for them), Opus (Windows decodes it, but its MP4 reader refuses
  Opus in MP4) and Vorbis (no common MP4 mapping). If the MKV can't be remuxed (no HEVC/AVC video, clusters of
  unknown size, encrypted), it is played directly as before. Set `DVPLAYER_REMUX=0` to always play MKV files directly.
- FLAC: Windows decodes FLAC from the remuxed MP4 (16 and 24 bit tested), but lists the track as "(unsupported)"; it
  does the same for FLAC in MP4 files made by other tools.
- Each MKV cluster becomes one `moof` + `mdat` pair per track. With all tracks in one `moof`, Windows deadlocks when
  it seeks in a fragmented MP4 with audio and Dolby Vision video (files fragmented by ffmpeg do the same).
- Opening a very large MKV from a hard disk takes a little longer than before, because of the cluster index.
- Diagnostics: `DVPlayer.exe --remux input.mkv output.mp4` writes the virtual MP4 to a file (result in
  `output.mp4.log`); `DVPlayer.exe --mf-transcode input.mkv output.mp4` lets Windows' media pipeline read it and
  transcode it to H.264; `DVPlayer.exe --verify input.mkv 4000` reads the virtual MP4 in random pieces from several
  threads and checks that the bytes always match (result in `input.mkv.verify.log`). `--remux` also saves the
  image subtitles it finds as PNG files next to the output.

## Status line
- **File:** what the file declares, read from its Dolby Vision configuration record (e.g. "Dolby Vision profile 8.1").
- **Windows:** what Windows is doing with the video. Windows' playback API does not report Dolby Vision, so the
  player shows "Dolby Vision active" when the file is a DV MP4 (or a remuxed DV MKV) and Windows has loaded its
  Dolby Vision plugin; for DV in an MKV played directly it names the base layer that is shown instead.
- "MKV remuxed to MP4 by DV Player" is shown while an MKV plays through the remuxer.

## How it works
- `Windows.Media.Playback.MediaPlayer` handles demuxing (MKV/MP4), decoding, HDR and Dolby Vision.
- The UI is WinUI 3 (Windows App SDK, unpackaged) built from standard controls: the video is a `MediaPlayerElement`
  (its own transport controls are off), with `Slider`, `ComboBox`, `NumberBox` and `Button` in the control bar.
  In fullscreen (`AppWindow` full-screen presenter) the bar floats over the picture and hides after 3 s.
- Subtitles are drawn by the app as XAML elements over the video, so an offset can be applied: embedded text
  tracks and image tracks (PGS / VobSub, which Windows decodes into bitmaps) via `TimedMetadataTrack`, and
  external subtitle files parsed by the app. Text subtitles are shown on a translucent box (WinUI has no text outline).
- Diagnostics: set the environment variable `DVPLAYER_LOG=1` to write `%TEMP%\DVPlayer.log`.

## Known limitations
- For embedded subtitles, a *negative* offset (subtitles earlier) only works for lines already shown, e.g. after
  seeking back: Windows hands each subtitle to the app only when playback reaches it. External subtitle files
  support any offset.
- **DTS / DTS-HD audio plays silent**: Windows has no DTS decoder, although it reports the track as supported.
  Such tracks are labelled "(no sound: Windows can't decode DTS)". Media Player has the same problem.
- Other audio codecs Windows can't decode (e.g. TrueHD) show as "(unsupported)".
