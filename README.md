# Sleepify

Sleepify is a Windows sleep timer for Spotify Desktop. Set a countdown before bed, follow synced lyrics, and choose what Sleepify should do when the timer ends.

## Download

Open the repository's **Releases** page, expand **Assets**, and download **Sleepify-2.0.0-win-x64.exe**. Open the EXE on an x64 Windows PC. It includes the .NET runtime and runs as a standalone app.

Open Spotify Desktop and play a track to use playback controls and lyrics. Internet access is required to fetch lyrics.

## What it does

- **Sleep timer.** Set hours, minutes, and seconds or pick a 15-minute, 30-minute, or 1-hour preset. Pause or reset the countdown whenever you need to.
- **End actions.** Choose whether to close Spotify and shut down Windows when the timer ends. Settings also let you turn off the display after starting the timer. Check the selected end actions before starting your first countdown.
- **Spotify controls.** Play, pause, skip tracks, and seek using the playback bar. **Spacebar** toggles playback while the main window is active.
- **Synced lyrics.** Follow the highlighted line as the track plays, or click a timed line to seek. Sleepify looks up lyrics through LRCLIB, LiriQo, and Lyrics.ovh. It displays plain text when a timed match is unavailable.
- **Timing adjustment.** Open **Settings → Lyric timing** to shift synced lyrics in half-second steps. Sleepify saves the adjustment per track.
- **Layouts and themes.** Put playback beside or above the lyrics, expand the lyrics, or hide the timer. Sleepify remembers the layout and timer visibility. Press **F11** to toggle fullscreen.

## Data and settings

Sleepify gets playback information from Windows media controls for Spotify Desktop. To find lyrics, it sends track metadata to the lyrics providers as needed. Preferences, including lyric timing adjustments, are stored locally.

## Build from source

Install the .NET 10 SDK on Windows, then run this command from the repository folder:

```powershell
dotnet run --project SleepTimer.csproj
```

The bundled DM Sans fonts include their license in [Fonts/OFL.txt](Fonts/OFL.txt).
