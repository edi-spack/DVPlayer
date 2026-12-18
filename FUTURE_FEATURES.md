# Possible future features

Ideas for DV Player that are not planned or started yet.

## Subtitles in the black bars

In a wide film (2.39:1 on a 16:9 screen), subtitles would be drawn in the black bar below the picture instead of over it.

- **Finding the picture area:**
  - Dolby Vision files give it in the RPU's active-area data (level 5 offsets). DV Player already parses the RPU through libdovi, but doesn't use level 5 yet.
  - Other files need it measured from the decoded picture, by finding the black rows at the top and bottom.
- **Why it is easy:** DV Player already draws all subtitles itself as XAML elements over the video, so only their position has to change.
- **Details to decide:**
  - Lines that don't fit in the bar.
  - Films whose aspect ratio changes during the film (level 5 changes shot by shot).
  - A setting to turn it off.

## Choosing among editions in one MKV

An MKV can hold several editions of a film in one file (for example the theatrical cut and the director's cut). Each edition is a different list of chapters, and ordered chapters let editions share the same video.

- Read the editions from the MKV's Chapters element.
- Let the user choose one, from the info dialog or a menu, or when the file opens.
- Play the chosen edition's chapters in order. Playback, seeking and the seek bar would then follow the edition's own timeline, not the file's.

## Passing TrueHD Atmos / DTS-HD untouched to a receiver

Today, Windows has no TrueHD or DTS decoder. DV Player decodes these tracks with FFmpeg and converts them to FLAC (or AAC / AC-3). The 7.1 / 5.1 channels are kept losslessly, but the Atmos and DTS:X height and object information is lost.

With passthrough (bitstreaming), the original compressed track would be sent unchanged over HDMI. An AV receiver or soundbar would then decode it, Atmos or DTS:X objects included.

This needs a custom audio output, because Windows MediaPlayer can't bitstream these formats:

- **Exclusive device access:** open the HDMI audio device with WASAPI in exclusive mode, using an IEC 61937 format (for example `KSDATAFORMAT_SUBTYPE_IEC61937_DOLBY_MLP` for TrueHD, or the DTS-HD subtype).
- **Packing:** wrap the stream in IEC 61937 bursts. TrueHD goes in MAT frames of 24 access units, sent as high bit rate audio (8 channels at 192 kHz).
- **Timing:** deliver the data at a steady rate without gaps, or the receiver drops out.
- **Clock and sync:** DV Player would own the audio clock instead of MediaPlayer.
  - When DV Player renders the video itself (FEL, profile 10, HDR10+), the clock it follows now comes from MediaPlayer's audio and would need replacing.
  - When Windows renders the video, the video would have to be kept in step with DV Player's own audio output, which is harder.

Trade-offs:

- While a film plays, the audio device belongs to DV Player, so no other program can make sound.
- Volume is set on the receiver, not in Windows.
- The whole HDMI chain has to support high bit rate audio. A TV's plain ARC connection can't carry TrueHD; eARC can.
- The FLAC conversion is still needed as a fallback when no capable receiver is connected.
