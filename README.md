# DV Player

A small open-source (MIT) Windows video player that plays Dolby Vision MKV/MP4 files through
Windows' own media pipeline — the same one "Movies & TV" and "Media Player" use — so the
**Dolby Vision Extensions** and **HEVC Video Extensions** do the decoding and Dolby Vision processing.

## Requirements
- Windows 10 2004+ / Windows 11 with an HDR-capable display
- From the Microsoft Store: **HEVC Video Extensions** and **Dolby Vision Extensions**
  (on some laptops Dolby Vision support comes preinstalled as "Dolby Vision Access"); for AV1 videos (Dolby Vision
  profile 10) also **AV1 Video Extension**
- To build: .NET 10 SDK (the Windows App SDK comes from NuGet) (`winget install Microsoft.DotNet.SDK.10`)

## Build
One command: `dotnet publish DVPlayer.csproj -c Release -r win-x64 -p:Platform=x64 -o publish`, or double-click
`build.cmd`, which runs it into an emptied `publish` folder.
The player is `publish\DVPlayer.exe`; keep the whole `publish` folder together (it holds the .NET and Windows App SDK
runtimes, the app's UI resources and the `ffmpeg` and `dovi` folders), so it runs on any Windows PC without installing anything.

The build downloads FFmpeg and libdovi itself (`NativeDeps.targets`): each download is checked against the SHA-256
written there, and the build fails if it doesn't match. They are kept in `.native-cache\`, so later builds don't download
them again. Both exist for x64 only; an arm64 build leaves them out.

## Installer
`build-installer.cmd` builds the player and packs it with [Velopack](https://velopack.io) (MIT) into
`releases\DVPlayer-win-Setup.exe` (79 MB); `releases\DVPlayer-win-Portable.zip` is the same without installing.
Setup installs for the current user, without an admin prompt, into `%LocalAppData%\DVPlayer`, adds Start menu and
desktop shortcuts, and adds DV Player to "Open with" and to Settings > Apps > Default apps for .mkv, .mp4, .m4v, .mov,
.ts and .m2ts (it never makes itself the default player). Uninstall it from Settings > Apps; that removes those entries
too. The settings in `%AppData%\DVPlayer` stay. The installer isn't signed, so Windows SmartScreen asks once:
*More info* > *Run anyway*.

## Releases and updates
The Build workflow (`.github/workflows/build.yml`) builds the player and the installer on every push and pull request
(the installer is the run's artifact). To publish a version:
1. raise `<Version>` in `DVPlayer.csproj` and push it to `main`;
2. tag that commit and push the tag: `git tag v2.0.2` and `git push origin v2.0.2` (the tag must be `v` + the version).

The workflow then publishes `DVPlayer-win-Setup.exe`, the portable zip and Velopack's update packages (a full one
and a small delta against the previous release) as the GitHub release `v2.0.2`. An installed player checks the
releases at startup, downloads a newer version in the background and installs it when it is closed, so the next start
runs the new version (`Updates.cs`). A copy run from `publish\` never updates; `DVPLAYER_UPDATES=0` turns updates off.

## FFmpeg and libdovi
FFmpeg is a small 8.1.4 build (2.3 MB instead of about 95 MB, which makes the installer 79 MB instead of 118 MB). It
contains only what the audio converter uses: the DTS, TrueHD and MLP decoders, the FLAC, AAC and AC-3 encoders, and
the resampler. `build-ffmpeg.sh` compiles it in a throwaway Linux container; the FFmpeg workflow
(`.github/workflows/ffmpeg.yml`) runs it when a tag `ffmpeg-<version>` is pushed and publishes the DLLs as that
release (marked pre-release, so the updater ignores it), from which the build downloads them. `ffmpeg\BUILD.txt`
records the version and configure options. For a new FFmpeg version: change `VERSION` in `build-ffmpeg.sh`, push a
tag `ffmpeg-<version>`, then put the new release's URL, SHA-256 (in its release notes) and DLL names into
`NativeDeps.targets`. libdovi 3.4.0 (`dovi.dll`, 0.5 MB) comes from
[quietvoid/dovi_tool](https://github.com/quietvoid/dovi_tool)'s release 2.3.4. Neither library is in the repository.
Without FFmpeg, DTS and TrueHD tracks are left out of remuxed MKV files; without libdovi, Dolby Vision profile 7 plays
as HDR10 and profile 10 as its base layer.

The app icon (`Assets\DVPlayer.ico`) is drawn by `Assets\make-icon.ps1`; run it again after changing the design.

## Controls
The control bar has the file and track buttons on the left, the transport in the centre and volume and window
buttons on the right, with the seek bar above and the status line below. The audio, subtitle and volume buttons open
a panel above the bar. The window can be made as narrow as 600 pixels (at 100 % scaling) and the bar still fits.
While a video plays, in a window or in full screen, the screen stays on (no dimming, screen saver or sleep), as
in other video players; paused, Windows' normal screen timeout applies again.

| Action | Mouse | Keyboard |
|---|---|---|
| Play / pause | ▶ button or click the video | Space (anywhere, unless a panel is open), media key |
| Back / forward 10 s | ↶ 10 / ↷ 10 buttons | Left / Right |
| Previous / next video in the folder | ⏮ / ⏭ buttons | Ctrl+B / Ctrl+F, media keys |
| Seek | click or drag the bar | |
| Audio track, and the format DTS / TrueHD are converted to | ♫ button | |
| What happens to Dolby Vision profile 7 (convert to 8.1, or compose in DV Player), whether DV Player shows HDR10+ videos, refresh rate matching | video button | |
| Subtitle track (embedded or loaded), load a subtitle file, subtitle offset (+ = later) | subtitles button, or drag the file onto the window | `[` / `]` (offset ±0.1 s) |
| Volume, mute | speaker button (or the mouse wheel over it) | Up / Down, M |
| Fullscreen | fullscreen button or double-click video | F / F11, Esc to leave |
| Window buttons in fullscreen (minimize, exit full screen in place of maximize, close) | move the pointer to the top edge of the screen | |
| Open file | open button, drag & drop | Ctrl+O |
| Stream a video from a web address (see "Streaming") | "Stream from URL…" on the start screen, or drag a link onto the window | Ctrl+U |
| File, transformation and playback details | ⓘ button | I |

Previous goes back to the start of the video; within its first 3 seconds it opens the previous video in the folder
instead (at the first one, it goes back to the start). Next opens the next video and is greyed out at the last one.
Videos are in File Explorer's order (numbers in names sorted by value: "Episode 2" before "Episode 10").

External subtitle formats (recognised by their content, so a .sub or .txt file can be any of its kinds):
- text: SubRip (.srt), WebVTT (.vtt), ASS / SSA, MicroDVD (.sub / .txt, frame-based: the file's own frame rate line
  or the video's), SubViewer (.sub), MPL2 (.mpl / .txt), TMPlayer (.txt), SAMI (.smi, the first language),
  TTML / DFXP (.ttml .dfxp .xml), YouTube (.sbv). Styling is not kept.
- pictures: Blu-ray PGS (.sup) and DVD VobSub (.idx + .sub; pick either file, every language is listed).

Subtitle files next to the video whose names start with the video's name are listed automatically.
Non-UTF-8 subtitle files are read as Windows-1250 (Romanian/Central European).

## Dolby Vision and HDR: what Windows does
- **Windows applies Dolby Vision only to MP4 files.** Its MKV reader passes on only the base layer (e.g. HDR10 for
  profile 8.1) and never loads the Dolby Vision plugin. So DV Player **remuxes MKV files to MP4 on the fly, in memory**:
  Windows reads a virtual fragmented MP4 built from the MKV while it plays (see "MKV remuxing" below), its MP4 reader
  loads the Dolby Vision plugin, and the picture is the same as for the file remuxed to MP4 by other tools.
- The "Dolby Vision" logo at the start of playback is drawn by Windows' Dolby Vision component, not by the app,
  so it appears in DV Player too for DV MP4 files.
- When an HDR video (Dolby Vision, HDR10, HDR10+ or HLG) opens on a display that supports HDR but has Windows'
  "Use HDR" setting off, a dialog says so, once per file: **Enable HDR** pauses playback, turns HDR on for that
  display (the same switch as in Settings; the screen goes black for a moment) and resumes; **Dismiss** leaves it
  off, and Windows shows the video tone-mapped to SDR. DV Player never turns HDR on or off by itself: earlier
  versions switched it on and off with fullscreen, which blacked out the screen each time and once froze the PC.

## MKV remuxing
- Nothing is converted ahead of time and no temporary file is written. When the MKV is opened, DV Player reads its
  header, track list, cues and the position of every cluster (one small read per cluster). Each cluster becomes one
  MP4 fragment (`moof` + `mdat`) only when Windows reads that part of the virtual MP4, and frames are copied unchanged.
- The Dolby Vision configuration record (`dvcC`/`dvvC` in the MKV's BlockAdditionMapping) goes into the MP4 sample
  description, next to `hvcC`; the per-frame Dolby Vision metadata (RPU) travels inside the HEVC frames. Profile 8 uses
  the `hvc1` sample entry, profile 5 `dvh1` (override with `DVPLAYER_DV_SAMPLE_ENTRY=hvc1|hev1|dvh1|dvhe`). AV1 goes
  into `av01` with `av1C` (the MKV's CodecPrivate, which is that record), its frames unchanged (Matroska and MP4 store
  AV1 the same way), also for Dolby Vision profile 10.0, whose own entry `dav1` Windows can't decode. HDR10
  colour, mastering display and light level metadata are copied into `colr`, `mdcv` and `clli`.
- Carried over: the first HEVC, AVC or AV1 video track; AAC, AC-3, E-AC-3, MP3 and FLAC audio; text subtitles (SRT,
  ASS/SSA, WebVTT) and image subtitles (PGS from Blu-rays, VobSub from DVDs). DV Player reads the subtitles itself and
  draws them like other subtitles, offset included; PGS and VobSub pictures are decoded only when they are shown.
- Converted: DTS (core, DTS-HD MA, DTS Express), TrueHD and MLP, which Windows can't decode (see "Audio conversion").
- Left out: Opus (Windows decodes it, but its MP4 reader refuses Opus in MP4) and Vorbis (no common MP4 mapping). If the MKV can't be remuxed (no HEVC/AVC/AV1 video, clusters of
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
  image subtitles it finds as PNG files next to the output. `DVPlayer.exe --probe input result.txt` writes what the
  status line's "File:" part reads (the Dolby Vision record) without playing anything.

## Dolby Vision profile 7
Profile 7 (UHD Blu-ray) has an HDR10 base layer plus an enhancement layer that a dual-layer decoder combines with it.
Windows' Dolby Vision Extensions only handle single-layer Dolby Vision (profiles 5 and 8), so on their own they show
profile 7 as plain HDR10. DV Player converts profile 7 to profile 8.1 while it plays, in MKV and MP4 files, the same as
`dovi_tool -m 2 convert --discard`: the enhancement layer's NAL units are dropped, each frame's RPU is rewritten with
libdovi, and the MP4 gets a profile 8.1 `dvvC` record (HDR10-compatible). Windows then applies Dolby Vision.
- With a minimal enhancement layer (MEL, most discs) nothing visible is lost. With a full one (FEL) its extra detail
  is lost, but Windows would not have shown it anyway. The status line shows e.g. "Dolby Vision profile 7 (MEL) → 8.1".
- Tested with a 60 s profile 7 MEL sample (4K, TrueHD Atmos): the video stream is byte-identical to dovi_tool's
  conversion, and Windows reports Dolby Vision active.
- MP4 files: other MP4 files still play directly; a profile 7 MP4 goes through the same in-memory remuxer as MKV files
  (so its DTS / TrueHD audio is converted too, and its text subtitles are drawn by DV Player). Both MP4 layouts work:
  the enhancement layer in the base layer's track (as ffmpeg and most tools write it), or in a track of its own
  (`dvhe` / `dvh1` with `tref/vdep`, Dolby's dual-track layout). In the dual-track layout the RPUs are in the
  enhancement layer track: each one is moved into the base layer frame with the same decode time, then converted,
  and the enhancement layer track is left out. Fragmented MP4 files (a header, then many small `moof` + `mdat`
  pieces, as written for streaming or by some recorders) work too: when the file is profile 7, each fragment's
  header is read once at open (one small read per fragment); other fragmented files play directly as before.
- Dual-track was tested with a file made from the profile 7 sample in Dolby's layout (no real one was available):
  the base layer comes through unchanged and the RPUs are identical to dovi_tool's conversion. Fragmented versions
  of both layouts (written by ffmpeg) give the same results.
- `DVPLAYER_DV_P7=keep` turns the conversion off.

### Full enhancement layer (FEL): composed by DV Player
A full enhancement layer carries picture detail that the base layer and RPU alone can't rebuild, so converting such a
file to 8.1 loses it. DV Player can compose profile 7 itself, as the Dolby Vision specification defines it
(ETSI GS CCM 001 V1.1.1, clause 5.4). It was written from the specification and checked against the reading of the
LibreELEC "Hades" fork (whose libplacebo patch composes the same way), without using its code:
- The video button chooses: **Automatic** (the default: FEL files are composed, MEL files converted to 8.1),
  **Convert to 8.1**, or **Compose in DV Player**. The choice is kept in `settings.txt` (`dvp7=`); changing it reopens
  the file at the same position. `DVPLAYER_DV_P7=auto|convert|compose` overrides it.
- How: the in-memory MP4 then has no video track, so Windows plays only the audio (and its clock says which picture
  is due). DV Player reads the video itself, splits every frame into base layer, enhancement layer (NAL type 63) and
  RPU (parsed with libdovi), decodes both layers with Windows' HEVC decoder (hardware, Direct3D 11, P010) and pairs
  them by time. Each picture is composed on the GPU in compute shaders, in integers as the clause says: the
  polynomial mapping of the luma and the NLQ inverse quantization from tables, the chroma's MMR mapping (orders 1-3)
  evaluated exactly per chroma sample with the luma down-sampled as the clause says, and a half-size enhancement
  layer up-sampled with the integer filters of annex B.3. The 12-bit result is converted to R'G'B' with the RPU's
  matrix and the stream's chroma location, and drawn into a `SwapChainPanel` as HDR10 (PQ, BT.2020).
- Shown as HDR10: Windows' Dolby Vision processing isn't used (it can't take a composed picture). DV Player tone
  maps with ITU-R BT.2390 when the picture is brighter than the display: the source peak is the shot's (RPU level 1),
  else the content's (level 6), the target the display's peak brightness as Windows reports it. With Windows HDR off
  it draws SDR (BT.709, gamma 2.2) itself. Composing needs an audio track; a file without one is converted to 8.1.
- Pictures the composer can't take are shown as the base layer (and counted in the info dialog): an RPU libdovi
  can't parse, a component that mixes polynomial and MMR pieces (libdovi doesn't keep which piece is which), MMR on
  the luma, an enhancement layer of an unexpected size, coefficients of more than 40 bits.
- Tested: the GPU composer gives the same samples as a CPU transcription of the clause (`Fel\CcmComposer.cs`) on
  random metadata (1 to 4 pieces, MMR of order 1-3, mixed pieces, `coefficient_log2_denom` 18 and 23, 10- and 12-bit
  output, no residual). End to end, a synthetic profile 7 FEL file (4K base layer, 1080p enhancement layer, RPUs with
  a three-piece luma polynomial, MMR chroma and NLQ, muxed with dovi_tool) played in DV Player gives exactly the
  reference's samples, picture for picture. Windows' HEVC decoder is bit-exact to ffmpeg's on both layers. The MEL
  sample composes to the base layer exactly (as it should), single- and dual-track. No real FEL disc was available.
- Not done: output to the TV as Dolby Vision (TV-led, as Hades does on Linux by sending the Dolby Vision tunnel over
  HDMI). Windows has no API for the HDMI metadata (VSIF) or a bit-exact path to the TV.

## HDR10+: tone mapped scene by scene
Windows plays HDR10+ as HDR10: it ignores the metadata of each scene and tone maps the whole film from the static
HDR10 metadata (mastering display, MaxCLL). DV Player can show an HDR10+ video itself, the same way it shows a composed
profile 7 file, and use the HDR10+ metadata (SMPTE ST 2094-40, in the HEVC SEI of every frame):
- The video button chooses: **Use it** (the default) or **Windows**. The choice is kept in `settings.txt`
  (`hdr10plus=dvplayer|windows`); changing it reopens the file. `DVPLAYER_HDR10PLUS=dvplayer|windows` overrides it.
  It applies to HEVC MKV and MP4 files whose first frames carry HDR10+ and that are not Dolby Vision (Windows shows
  Dolby Vision itself), with an audio track (whose clock drives the picture); otherwise Windows plays the file.
- A scene that fits the display (its peak, the largest of MaxSCL, at or below the display's peak) is shown as
  mastered. A brighter scene with a tone mapping curve (knee point and Bézier anchors, made for a display of
  `targeted_system_display_maximum_luminance`) is mapped with that curve on maxRGB, as annex B.4 of the standard
  describes, when the display is at most half again as bright as the one targeted; what is still above the display's
  peak is then brought down with ITU-R BT.2390. Otherwise BT.2390 maps the scene's peak (not the film's) to the
  display's. The standard leaves fitting the curve to another display to the player; this is DV Player's choice.
- The info dialog shows the current scene's metadata and the tone mapping in use; `DVPLAYER_LOG=1` logs each change.
- Tested: the HDR10+ parser reads the same values as FFmpeg's on a synthetic file (four scenes: with and without a
  curve, 2 to 9 anchors, two processing windows); the shader's curve and tone mapping match a CPU model to within
  1/30 of a 10-bit code; the synthetic file plays in MKV and MP4 with every picture's metadata used and each scene's
  tone mapping switching on time. No real HDR10+ film was tried.

## Dolby Vision profile 10 (AV1)
Profile 10 is Dolby Vision on AV1 video: one layer, with the RPU in an ITU-T T.35 metadata OBU of each frame. Windows'
Dolby Vision Extensions don't take it: their renderer registers only for profiles 5 and 8 (`dvhe.05`, `dvhe.08`) and
9 (`dvav.09`), so Windows shows the base layer. DV Player shows profile 10 itself, the way it shows a composed
profile 7 file:
- The in-memory MP4 has no video track, so Windows plays only the audio. DV Player reads the AV1 frames from the MKV or
  MP4 file, decodes them with Windows' AV1 decoder (AV1 Video Extension, hardware, Direct3D 11, P010; a temporal
  delimiter is put in front of each frame, which Matroska and MP4 leave out), reads each frame's RPU with libdovi, and
  maps the base layer with it on the GPU (the composer of profile 7, without an enhancement layer). It is shown as
  HDR10 with the same tone mapping (BT.2390 from the shot's peak, RPU level 1).
- This needs an audio track (whose clock drives the picture) and a base layer DV Player converts as YCbCr: 10.1
  (HDR10), 10.2 (SDR) and 10.4 (HLG). Otherwise Windows plays the file and shows the base layer: profile 10.0 has none
  that looks right (its IPT signal is not converted), as with profile 5 without Dolby Vision. If DV Player can't start
  its decoder, Windows plays the file the same way and the status line says why.
- Tested: synthetic 4K profile 10.1 files made with FFmpeg (SVT-AV1 with `-dolbyvision`) from a profile 8.1 HEVC
  file, one with a fixed RPU and one whose level 1 changes every second: every frame's RPU is read, the composing,
  level 1 and display metadata equal the HEVC original's, and the first picture composes like the HEVC one (mean
  difference 0.3 %, the lossy re-encode). In MKV and MP4 all 96 pictures were shown, none dropped. No real
  profile 10 film was tried.

## Refresh rate in full screen
In full screen, DV Player sets the display's refresh rate so that every picture is shown for the same time, and puts
the desktop's rate back when you leave full screen or close the player. On a 60 Hz display a 23.976 fps film otherwise
judders (pictures alternately shown 2 and 3 times).
- The video button turns it on (the default) or off; kept in `settings.txt` (`refresh=match|desktop`).
- The rate: nothing changes if the display's current rate is already a whole multiple of the frame rate (exactly, as
  Windows' display configuration reports it: 23.976 Hz is not 24 Hz). Otherwise the smallest multiple the display
  offers at its current resolution (23.976 fps → 23.976 Hz, 47.952 Hz or 119.88 Hz; 25 fps → 25, 50 or 100 Hz). If it
  offers none, a multiple 0.1% off (120 Hz for 23.976 fps: one picture repeated about every 40 seconds), unless the
  current rate already is one; else the rate is left alone. Variable or unusual frame rates are left alone.
- The change is temporary (`ChangeDisplaySettingsEx` with `CDS_FULLSCREEN`, not saved); the screen may go black for a
  moment while the display switches. The info dialog says what was done; `DVPLAYER_LOG=1` logs it.
- Tested: the choice on typical TV and monitor mode lists, and the switch and restore on a 240 Hz display put at 60 Hz
  (24 and 23.976 fps both switched to 240 Hz and back).

## Streaming
DV Player can play an MKV or MP4 file from an http or https address while it downloads, with everything a local file
gets: Dolby Vision (profile 7 composed or converted, profile 10, HDR10+), audio conversion, subtitles and the info
dialog. **Stream from URL…** on the start screen (or Ctrl+U, or dropping a link on the window) asks for the address; an
address on the clipboard is filled in. It can also be given on the command line (`DVPlayer.exe https://…`).
- The server must be able to send parts of a file (HTTP range requests), as web servers, NAS devices and media
  servers' direct links do; otherwise DV Player says so. Logins aren't asked for: an access token in the address works.
- DV Player reads the file itself (`Streaming\HttpCache.cs`), in blocks of 1 MB kept in memory, shared by everything
  that reads it. A download in the background keeps the part after the playback position filled, up to 1 GB ahead
  (`DVPLAYER_STREAM_BUFFER_MB` changes it), also while the video is paused; 256 MB before the position are kept for
  going back. Reading ahead uses one long request, the fastest way over the internet; a jump elsewhere is read with
  requests of its own until the download catches up.
- The seek bar shows how far the video has been downloaded (a lighter bar after the playback position). When playback
  is about to run out, DV Player pauses it and shows **Buffering…** with a progress bar, the download speed and the
  megabytes needed, then goes on by itself: once 4 seconds are downloaded ahead, twice that if it ran out again within a
  minute (up to 30 seconds). Pausing while it buffers leaves the video paused; the download goes on.
- All waiting is shown in the same place, the panel in the middle of the window: **Connecting…** (the first request),
  **Opening…** (until the picture first moves) and **Buffering…** (whenever the picture stands still although the video
  is meant to play, also when Windows itself waits for more data; with a moving bar, as Windows doesn't say how much it
  needs). A short wait, such as after a seek, shows nothing. Files on the computer use the same panel, if they are slow
  to open.
- Opening needs few requests: an MKV is indexed from its cues (one read) instead of one read per cluster, so a piece
  of the virtual MP4 runs from one key frame to the next; an MP4 needs its index (moov), wherever it is. Playback can
  start once the first piece is there, so a file with key frames far apart (some re-encodes put them 10 seconds apart;
  Blu-ray remuxes about 1 second) starts later on a slow connection. An MKV without cues is indexed cluster by cluster,
  which over the internet takes minutes.
- An MP4 is always remuxed when streamed (a local one plays directly unless it needs DV Player), so that DV Player
  reads it itself. A fragmented MP4, and anything that isn't MKV or MP4, is streamed by Windows directly, without the
  read-ahead.
- The brightness graph is built only from what has played (from the data already downloaded for it; nothing is
  downloaded for the graph), so it fills in as the video plays.
- Subtitle files next to the video aren't looked for (a local folder has nothing to do with a streamed video), and
  Previous / Next don't go to other files. Subtitle files can still be loaded or dropped.
- The info dialog's Playback column says how far ahead it is downloaded and how fast it downloads.
- Tested with a test server limiting the speed and adding 60 ms to every request: the 27 GB MP4 film opens in 2–5 s
  (its 9 MB index and the first second), and an 8-minute MKV with 10-second pieces in 5 s at 100 Mbit/s; every frame
  read over HTTP was identical to the local file (MKV and MP4); at 25 Mbit/s for a 33 Mbit/s file, playback paused for
  data at 10, 20 and 51 seconds, waiting a little longer each time.

## Audio conversion
Windows has no DTS or TrueHD decoder (it only has "IEC-61937 converters" that pass the bitstream to an AV receiver
over HDMI / S/PDIF). DV Player checks this on each PC: it asks Media Foundation for a decoder that turns the format
into PCM, and logs the answer. In a remuxed MKV such tracks are converted with FFmpeg while the file plays:
- Each cluster's audio is decoded and re-encoded when Windows reads that part of the virtual MP4, a few seconds ahead
  of playback. Packets lie on a fixed grid counted from the track's start, so parts converted separately (after a
  seek, say) join up exactly; decoding starts a little earlier (TrueHD can only start at a restart point).
- The format is chosen in the audio panel (♫ button), which shows the choice when a file has such tracks:
  **FLAC** (lossless, up to 7.1, the default), **AAC** (384 kb/s for 5.1) or **AC-3** (Dolby Digital, 640 kb/s).
  AAC and AC-3 carry at most 5.1; 7.1 is downmixed. Changing it reopens the file at the same position, with the same
  audio and subtitle tracks; the choice is saved in `%APPDATA%\DVPlayer\settings.txt`.
- Windows reads every audio track's data while playing (its reads span all tracks of a fragment), so every
  converted track is converted, not just the one playing. That costs a little CPU per track.
- Matroska timestamps are only rounded to the millisecond, and on Blu-ray rips they wobble by about a TrueHD frame,
  so each fragment is lined up with the audio decoded for the fragment before it (they overlap), not just by its
  timestamps; fragments then join seamlessly. A real gap in the audio stays silent.
- Converted tracks are labelled in the audio list, e.g. "TrueHD → FLAC". Atmos and DTS:X height/object information is
  lost (decoding keeps the 7.1 / 5.1 bed). Lossy conversion (AAC / AC-3) needs 32, 44.1 or 48 kHz audio; other rates
  are only converted to FLAC.
- Tested with DTS and TrueHD made by FFmpeg's encoders: TrueHD → FLAC is bit-identical to FFmpeg's own decoding
  over the whole file, also for the 8-channel Atmos track of a real Blu-ray sample; AAC and AC-3 match FFmpeg's continuous encoding with no glitches where clusters join.
  DTS-HD MA could not be tested (no encoder is freely available).
- `DVPLAYER_CONVERT=flac|aac|ac3` sets the format for `--remux`; `DVPLAYER_TRACE_READS=1` logs which tracks Windows
  reads.

## Info dialog
The ⓘ button (or I) opens three columns:
- **File Details:** the container (size, duration, overall bitrate, title, writing application; MP4 brands, where
  the index sits and whether the file is fragmented) and every stream: video codec, profile and level, resolution,
  frame rate, bit depth, bitrate, colour description, mastering display, MaxCLL / MaxFALL, HDR format (Dolby Vision,
  HDR10, HDR10+, HLG) and the Dolby Vision record (profile, level, layers, base layer compatibility); audio format,
  channels, sample rate, bit depth, bitrate, title and language; subtitle format, title and language; track flags.
  DV Player reads MKV and MP4 files itself; for other containers it lists what Windows reports.
- **Transformations:** everything DV Player changes: the MKV / MP4 → fragmented MP4 remux and why, the Dolby Vision
  profile 7 → 8.1 conversion, audio conversions (from, to, why), how subtitles are read and drawn, tracks left out.
- **Playback:** what is playing now: the video as Windows decodes it, whether Dolby Vision is applied (and which
  profile) or what is shown instead, the display's HDR state, the selected audio track as decoded and the selected
  subtitles.

Above the columns, for a Dolby Vision file (HEVC or AV1, in MKV or MP4), a **brightness graph of the whole film**
drawn from its Dolby Vision metadata: for every point in time the brightest pixel (level 1 max, the orange area) and
the average (level 1 avg, the blue line), on a PQ scale in nits. A dashed line marks the display's peak when HDR is
on, and a white line where playback is. Pointing at the graph shows the values at that time, and a line below sums
the film up: the brightest shot and when it comes, the mean of the frames' averages, the number of scenes, the
mastering display and the share of frames brighter than the display (which DV Player or Windows tone maps). DV Player
reads only the RPUs, not the pictures: the end of each HEVC frame, where the RPU NAL unit is, or the start of each
AV1 one, where its metadata OBU is. So a 27 GB, 2¼-hour film takes about 25 s from disk, or 6 s if it is already in
the file cache. The graph grows while it reads. It reads only while the dialog is open and carries on where it
stopped when the dialog opens again; the result is kept until another file is opened. Files without a Dolby Vision
configuration record (as ffmpeg writes MP4) are recognised by an RPU in their first frames. It needs libdovi.

`DVPlayer.exe --info input result.txt` writes the first two columns as text, without playing anything.
`DVPlayer.exe --subs file result.txt` shows how a subtitle file is read (and saves the first pictures as PNG).

## Status line
- **File:** what the file declares, read from its Dolby Vision configuration record (e.g. "Dolby Vision profile 8.1").
- **Windows:** what Windows is doing with the video. Windows' playback API does not report Dolby Vision, so the
  player shows "Dolby Vision active" when the file is a DV MP4 (or a remuxed DV MKV) and Windows has loaded its
  Dolby Vision plugin; for DV in an MKV played directly it names the base layer that is shown instead.
- "Dolby Vision profile 7 (FEL) composed by DV Player, shown as HDR10" while DV Player composes the picture itself,
  "Dolby Vision profile 10 (AV1) rendered by DV Player, shown as HDR10" while it shows profile 10, and "HDR10+ rendered
  by DV Player, tone mapped scene by scene" while it shows an HDR10+ video.
- "MKV remuxed to MP4 by DV Player" is shown while an MKV plays through the remuxer, and "Audio: TrueHD → FLAC"
  (for example) while a converted track plays.

## How it works
- `Windows.Media.Playback.MediaPlayer` handles demuxing (MKV/MP4), decoding, HDR and Dolby Vision.
- The UI is WinUI 3 (Windows App SDK, unpackaged) built from standard controls: the video is a `MediaPlayerElement`
  (its own transport controls are off), with `Slider`, `ComboBox`, `NumberBox` and `Button` in the control bar.
  In fullscreen (`AppWindow` full-screen presenter) the bar floats over the picture and hides after 3 s.
- Subtitles are drawn by the app as XAML elements over the video, so an offset can be applied: embedded text
  tracks and image tracks (PGS / VobSub, which Windows decodes into bitmaps) via `TimedMetadataTrack`, and
  external subtitle files parsed by the app. Text subtitles are shown on a translucent box (WinUI has no text outline).
- Dolby Vision profile 7 composed, and profile 10 and HDR10+ shown, by DV Player (`Fel\`): Vortice (Direct3D 11, DXGI, the shader compiler, Media
  Foundation) for the decoders, the compute shaders (`Composer.hlsl`) and the swap chain (`Present.hlsl`).
- Diagnostics: set the environment variable `DVPLAYER_LOG=1` to write `%TEMP%\DVPlayer.log`.
  `DVPLAYER_FEL_DUMP=<folder>` writes the composed planes of the first three pictures of a composed profile 7 file.

## Known limitations
- For embedded subtitles, a *negative* offset (subtitles earlier) only works for lines already shown, e.g. after
  seeking back: Windows hands each subtitle to the app only when playback reaches it. External subtitle files
  support any offset.
- **DTS / DTS-HD audio in MP4 files, or in MKV files played directly** (`DVPLAYER_REMUX=0`), plays silent: Windows has
  no DTS decoder, although it reports the track as supported. Such tracks are labelled "(no sound: Windows can't
  decode DTS)". Media Player has the same problem. In remuxed MKV files they are converted (see above).
- Other audio codecs Windows can't decode show as "(unsupported)".
- Composed profile 7, and profile 10 and HDR10+ shown by DV Player: after a seek the picture catches up from the key frame before the target while the sound already
  plays (a fraction of a second); the subtitle and audio offsets work as usual.

## Licence
DV Player is MIT-licensed. libdovi (`dovi\dovi.dll`) is MIT-licensed too (licence in `dovi\LICENSE.txt`). Vortice.Windows (Direct3D, Media Foundation bindings) is MIT-licensed. The FFmpeg DLLs are separate libraries under the
LGPL (version 2.1 or later; the licence is copied to `ffmpeg\LICENSE.txt`), loaded at run time and replaceable by any compatible FFmpeg 8.1 build. The source code is
FFmpeg's release from https://ffmpeg.org/releases/, built unchanged with the options in `ffmpeg\BUILD.txt`. DTS and Dolby hold patents on their formats; check what applies before
distributing builds that include the FFmpeg DLLs.
