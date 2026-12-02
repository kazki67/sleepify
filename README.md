# Sleepify

Sleepify is a Windows sleep timer for Spotify Desktop. Set a countdown, follow synced lyrics, and choose what happens when the timer ends.

## Download

Open [Releases](https://github.com/kazki67/sleepify/releases), expand **Assets**, and download **Sleepify-2.0.0-win-x64-requires-dotnet.zip**. Extract the ZIP and open the EXE. This build requires the [Microsoft .NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Open Spotify Desktop and play a track to use the player controls and lyrics.

## Features

- **Sleep timer.** Set a custom duration or use a 15-minute, 30-minute, or 1-hour preset. Pause or reset the countdown whenever you need to.
- **End actions.** Choose whether to close Spotify and shut down Windows. You can also turn off your display after starting the timer. Check the selected end actions before starting your first countdown.
- **Spotify controls.** Play, pause, skip tracks, and seek. Press **Spacebar** to toggle playback from the main window.
- **Synced lyrics.** Follow highlighted lines or click a timed line to seek. Sleepify looks up lyrics through LRCLIB, LiriQo, and Lyrics.ovh, and displays plain lyrics when a timed match is unavailable.
- **Timing adjustment.** Use **Settings → Lyric timing** to shift lyrics in half-second steps. Adjustments are saved per track.
- **Layouts and themes.** Stack playback above lyrics, put them side by side, or expand the lyrics. Sleepify remembers your layout and timer visibility. Press **F11** to toggle fullscreen.

See the release page for screenshots.

## Data and settings

Sleepify gets playback information from Windows media controls. It sends track metadata to the lyrics providers when looking up lyrics. Preferences and timing adjustments are stored locally.

## Build from source

Download and extract **Sleepify-2.0.0-source.zip** from Releases. Install the .NET 10 SDK on Windows and run `dotnet run --project SleepTimer.csproj` from the repository folder. The bundled DM Sans fonts include their license in `Fonts/OFL.txt` in the source archive.
