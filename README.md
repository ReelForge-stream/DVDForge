# DVDForge

Turn any videos into a DVD that plays in a home DVD player, with a simple menu.

- **Any video in**: MP4, MKV, AVI, MOV, WMV, phone videos, HDR, odd sizes. Wide films get letterboxed, upright phone
  videos get black bars at the sides; nothing is stretched or cropped.
- **A menu out**: the disc title, a big **Play all** button, and a button with a picture for each video, six to a page.
  Chapters every 5 minutes. Works with any remote.
- **Fills the disc**: one quality setting for everything, picked so the videos fill the disc as well as they can.
  The app shows how full it is and how good it'll look before you start.
- **NTSC** (North America and Japan), 16:9, Dolby Digital sound (5.1 kept when every video has it).
- **Burn**, or **save an ISO**, or **save a VIDEO_TS folder**. Burning uses Windows' own disc engine.

## Install

Download **DVDForge-Setup-*.exe** from [Releases](https://github.com/ReelForge-stream/DVDForge/releases) and run it.
Or unzip **DVDForge-Portable-*.zip** anywhere and run `DVDForge.exe`. Windows 10 or 11, 64-bit.

## Use

1. Drop videos on the window (or click **Add videos**). Put them in order with ▲ ▼; click a name to change what
   the menu says.
2. Type the disc title and pick the blank disc: single layer (4.7 GB, about 2 h 50 min at good quality) or dual layer
   (8.5 GB).
3. Put a blank DVD-R or DVD+R in and click **Burn DVD**. Converting takes roughly as long as the videos play.

## How it works

| Step | Tool |
| --- | --- |
| Read each video | ffprobe |
| Convert to DVD video (720×480, MPEG-2, AC-3) | ffmpeg |
| Draw the menu | SkiaSharp, ffmpeg, spumux |
| Put the disc together | dvdauthor |
| Disc image (UDF 1.02 + ISO 9660, files in DVD order) | DVDForge's own writer |
| Burn | Windows IMAPI2 |

`src/DVDForge.Core` does everything up to the disc image and runs on Windows and Linux. `src/DVDForge.App` is the
Windows app (WPF). `build/dvdauthor` cross-compiles dvdauthor and spumux for Windows.

### Build and test

```
dotnet test tests/DVDForge.Tests          # needs ffmpeg, dvdauthor (and lsdvd, udftools) on PATH for the full disc test
dotnet run --project src/DVDForge.App     # Windows; put ffmpeg/ffprobe/dvdauthor/spumux in src/DVDForge.App/tools
```

CI builds a real DVD with the Windows tools, opens the app (`DVDForge.exe --smoke window.png videos…`), and makes
the installer. Every merge to `main` publishes a release.

## Third-party programs

DVDForge ships these unchanged GPL programs alongside it, in `tools\`: **FFmpeg** (BtbN win64 GPL build,
[source](https://ffmpeg.org/download.html)) and **dvdauthor / spumux 0.7.2** ([source](https://github.com/ldo/dvdauthor),
our Windows patch and build script in `build/dvdauthor`). Their licences are installed in `licenses\`.
