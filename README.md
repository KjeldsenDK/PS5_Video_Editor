# PS5 Video Editor

> [!CAUTION]
> ## Consider this abandonware
>
> This is a rough editor I made for PS5 recordings. I share it for one reason: so that other people can give it a try.
>
> **Yes, this is coded by AI.** If it weren't, it would not be here.
>
> - **No guarantees.** It may work well for you, badly, or not at all. I promise nothing.
> - **No support.** If you expect a request, question or bug report to be read or followed, please don't make it.
> - **No plans.** There may never be a fix or a new version.
> - **Your own risk.** Watch your exported video before you delete the original recordings.
>
> You are free to copy it, change it and make it your own. See the [MIT license](LICENSE).

Joins PS5 screen recordings (4K60 HDR `.webm`) and removes pauses, maps and menus, without encoding the video again. It can also convert the result to SDR for normal screens (H.265 or H.264).

Not affiliated with Sony Interactive Entertainment.

## Download

**[Download the latest version](https://github.com/KjeldsenDK/PS5_Video_Editor/releases/latest)**. Take the zip under *Assets*, unzip it and start `PS5 Video Editor.exe`. There is nothing to install.

It needs 64-bit Windows 10 or 11 and an NVIDIA card with a driver from mid-2023 or newer. The program is not signed, so Windows may warn that it comes from an unknown publisher.

## Using it

Rest the mouse on anything in the editor to read what it does and which key does the same.

1. **Copy the recordings from your PS5** to a USB drive (Media Gallery). They have to be WebM files; the PS5 can also record MP4, which this editor does not read.
2. **Drop them on the window.** The editor looks for pauses, maps, menus and still pictures and takes them out. Your files are never changed. *Sort by date* puts the oldest recording first.
3. **Check the removed parts** in the list on the right. Click one to go there, double-click to watch the join, untick it to keep it. On the timeline, red is removed and green is kept.
4. **Remove more yourself.** Drag over the timeline to mark a part, then press `X`. Drag the edge of a removed part to adjust it.
5. **Export** everything as one video, in original HDR quality or converted for normal screens.

### Clips

A clip is what stays between two removed parts. The one under the playhead has a green frame, and the bar above the timeline shows what it is.

- **Name clip** (`N`, or right-click it): the name shows on the timeline and in the list of named clips on the left. Click a name in the list to go there, double-click to play it.
- **Export clip** (`Ctrl+Shift+E`, or right-click): writes only this clip, with its name as the suggested file name.
- **Show in Explorer**: opens the folder with the recording the clip comes from.

Names are saved with the project. When you change the cuts, a name stays with the clip that has most of what you named.

### Menus of other games

The map and pause menu of Grand Theft Auto VI are built in, and pictures that stand still are found in every game. For other menus, mark a stretch of the timeline that shows only the menu and choose **Teach as menu** (`T`). It is then found everywhere, also in later projects.

### Keys

| Key | What it does |
| --- | --- |
| `Space` | Play or pause |
| `←` `→` | One frame, with `Shift` five seconds |
| `↑` `↓` | Previous or next removed part |
| `Home` `End` | Start or end |
| `I` `O` | Mark the start or end of a part |
| `X` or `Delete` | Remove the marked part, or keep or remove the selected one |
| `Esc` | Forget the mark |
| `T` | Teach the marked part as a menu |
| `N` | Name the clip under the playhead |
| `Ctrl+Shift+E` | Export that clip |
| `Ctrl+E` | Export everything |
| Mouse wheel, `+` `-` | Zoom the timeline; `Shift`+wheel scrolls, `F` shows all of it |
| `Ctrl+Z` `Ctrl+Y` | Undo or redo |
| `Ctrl+I` `Ctrl+O` `Ctrl+S` | Add recordings, open or save a project |

## Build it yourself

Needs the .NET 10 SDK, and the same Windows and NVIDIA card as above. Nothing else has to be installed.

```powershell
dotnet publish src/Ps5Edit.App -c Release -o dist
```

Then start `dist\PS5 Video Editor.exe`.

## How it stays fast and lossless

- **Opening**: only the WebM index is read, so an 11 GB file opens in milliseconds.
- **Finding pauses**: PS5 recordings have a keyframe every half second. Only those are decoded, on the graphics card, at reduced size. One pass gives the timeline pictures and the pause detection. A picture that is needed on screen before that is taken straight from the file.
- **Lossless export**: the recorded VP9 and Opus packets are copied bit for bit. A kept part can end on any frame, but has to *begin* on a keyframe, so the end of a cut snaps to half-second steps. Sound can only be cut in 20 ms packets; it runs on one gapless clock that stays within 10 ms of the picture.
- **HDR**: on an SDR screen the preview is tone-mapped on the graphics card. That affects the preview only. The lossless export keeps the original HDR; the SDR export is converted.
- **SDR export**: the edit is cut into pieces of about eight seconds. Two or three workers each decode (NVDEC), convert (`Convert.cu`) and encode (NVENC) one piece at a time, and pictures never leave the graphics card. The pieces are written in order as one MP4, with the sound as AAC. With little free video memory it is one worker.

PS5 files carry a wrong flag inside the VP9 stream that claims full-range video. The picture is limited range (black = 64 of 1023), as the WebM header says. Programs that trust the VP9 flag show washed-out blacks.

## Finding pauses

Pauses are recognised from the picture: known menus by their fixed parts (built in: the GTA VI map and pause menu; others can be taught in the editor), and pictures that stand still for two seconds or more. The built-in menus were learned from two recordings of one game.

Packet sizes alone were tried and rejected. They show a picture that stands still, but the paused map is mostly being moved, which looks like driving: 31 % of the paused time was found, against all of it from the picture. The PS5 also spends spare data on sharpening still pictures, so an unchanged frame is not small.

To retune the built-in menus, dump the keyframes as the editor sees them and learn again:

```powershell
ps5edit dump <recording.webm> <folder>\long.p010
detecttest learn-builtin <folder>
detecttest eval <folder>
```

## The SDR conversion

`src/Ps5Edit.Encode/Convert.cu` holds all of the colour maths: the ITU-R BT.2390 tone curve with one fixed peak of 1000 nits, so brightness never pumps, and clipping to BT.709 that keeps the hue. It runs from the compiled `Convert.ptx`, which is part of the program. After changing `Convert.cu`, compile it again (needs NVIDIA's CUDA toolkit 12 and the Visual C++ build tools):

```powershell
src\Ps5Edit.Encode\build-kernel.ps1
```

To check an export, write the same edit both ways and compare every frame and the sound:

```powershell
encodetest export sdr.mp4 lossless=edit.webm <recording.webm>:60-72.3 <recording.webm>:608-621.7
python tools\verify_sdr.py sdr.mp4 edit.webm
```

`encodetest speed <recording.webm>` shows what decoding, conversion and encoding can each do on their own.

## What is where

| Folder | What it does |
| --- | --- |
| `src/Ps5Edit.Core` | WebM reader, lossless stitcher, project file, pause and menu detection |
| `src/Ps5Edit.Media` | NVDEC decoding, HDR preview, audio playback |
| `src/Ps5Edit.Encode` | SDR export (H.265 / H.264) |
| `src/Ps5Edit.App` | The editor (WPF) |
| `tests/Ps5Edit.Tests` | Unit tests |
| `tools/Ps5Edit.Cli` | `ps5edit info`, `cut` and `dump` on the command line |
| `tools/Ps5Edit.DetectTest`, `MediaTest`, `EncodeTest` | Accuracy and speed checks for detection, playback and SDR export |
| `tools/verify_export.py` | Checks a lossless export against its sources, packet by packet (needs ffmpeg) |
| `tools/verify_sdr.py` | Checks an SDR export against the lossless export of the same edit, frame by frame (needs ffmpeg) |

## License

[MIT](LICENSE). Provided as is, without warranty of any kind.
