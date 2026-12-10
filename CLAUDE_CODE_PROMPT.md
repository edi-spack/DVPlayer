You are working in the folder that contains **DV Player**, a small C# (.NET 8, WinForms) video player for Windows. It was written on Linux without being compiled or run, so your job is to build it, fix it, and test it on this Windows 11 laptop, which has a certified Dolby Vision display.

## Goal
Play Dolby Vision MKV and MP4 files with **real Dolby Vision processing**, meaning the same result as the built-in "Media Player" / "Movies & TV" apps. To get that, the player uses Windows' media pipeline (`Windows.Media.Playback.MediaPlayer`) with the Microsoft Store **HEVC Video Extensions** and **Dolby Vision Extensions**. It must not use FFmpeg, libVLC, mpv or any other decoder, because those can't produce Dolby Vision output on Windows.

## Required features (all are already written; check that each one works)
1. Opens and plays MKV and MP4 files (Open button, drag and drop, command-line argument).
2. Easy-to-use back-10-second and forward-10-second buttons, plus Left and Right arrow keys.
3. Picks an audio track from the file.
4. Picks a subtitle track from the file (embedded text subtitles).
5. Loads an external subtitle file (.srt, .ass/.ssa, .vtt).
6. Adjusts the subtitle offset (− and + buttons, a number box, and the [ and ] keys). The offset must work for both embedded and external subtitles.
7. Play/pause, seek bar, volume, and fullscreen with an auto-hiding control bar.
8. A status line that shows the file's Dolby Vision profile (parsed from dvcC/dvvC) and what the Windows decoder reports.

## Project layout
- `DVPlayer.csproj`: net8.0-windows10.0.22621.0, WinForms.
- `CompositionVideoHost.cs`: shows MediaPlayer video in an HWND through `MediaPlayer.GetSurface(Compositor)`, a `DesktopWindowTarget` created via `ICompositorDesktopInterop`, and a DispatcherQueue created with `CreateDispatcherQueueController`.
- `MainForm.cs`: the UI, the tracks and the subtitle logic.
- `Subtitles.cs`: SRT/VTT/ASS parsing and the cue store.
- `Controls.cs`: the click-through subtitle overlay window and the seek bar.
- `DolbyVisionProbe.cs`: reads the Dolby Vision configuration record from the file.

## Steps
1. Check that the .NET 8 SDK is installed (`dotnet --list-sdks`). If it isn't, install it with `winget install Microsoft.DotNet.SDK.8`.
2. Run `dotnet build -c Release` and fix every compile error. Keep the architecture unless it can't work.
3. Ask me for the path to a Dolby Vision test file, or to a folder with several. Run the app with it: `dotnet run -c Release -- "<file>"`. Ask me what I see on screen, because you can't see the display's Dolby Vision state yourself.
4. Verify the risky parts, in this order:
   a. **Video shows up at all.** The composition hosting is the riskiest code. If it fails, fix it. If it really can't work, move to WinUI 3 (Windows App SDK 1.5+ `MediaPlayerElement`, packaged with MSIX) and keep the same features.
   b. **Dolby Vision is really engaged.** Have me play the same file in the built-in Media Player app and in DV Player, side by side or one after the other. They should look identical, and the status line should say "Decoder: Dolby Vision …" for DV files. If the unpackaged desktop app does not get the Store codec extensions, try package identity (a sparse MSIX package with an external location, or a full MSIX package), then test again.
   c. **The "Dolby Vision" logo.** Movies & TV shows a Dolby Vision logo when DV playback starts. Find out whether Windows / Dolby Vision Extensions shows it at the system level or the Movies & TV app draws it. If it's system-level, check that it appears in DV Player too. If it's app-drawn, do NOT copy Dolby's logo or artwork into this app. Instead, make sure the status line clearly reports what Windows says about the stream. Tell me which case it is.
   d. MKV embedded subtitles show up as tracks (`TimedMetadataTracks`), and audio tracks list correctly. Test the subtitle offset in both directions.
   e. Fullscreen, the auto-hiding bar, and the subtitle overlay staying correctly positioned when the window moves or resizes, including on a high-DPI display.
5. When everything works, publish a single-file exe with `build.cmd` and tell me where it is.

## Rules
- Don't add third-party decoders or download codecs from outside the Microsoft Store.
- Keep the app small and readable, and keep the MIT license.
- If something can't be done (for example, image-based PGS subtitles), say so plainly instead of faking it.
