# Playdeck

A fullscreen game launcher for Windows. Big Picture style, no title bar.

Download: https://github.com/omggSarahhwastaken/Playdeck/releases

## What it does

- Finds games you already have installed. It knows a list of games by
  their exe names and checks the usual places: Steam, Epic, XboxGames,
  Program Files, Roblox. There is a full drive scan too if a game is
  buried somewhere.
- You can add any app yourself. Pick the exe, name it, done.
- Roblox games can be added by link or by searching the name. If you log
  in with Roblox it pulls your favorites and recently played games, and
  shows your friends. If Watchblox is installed it can use that login
  instead of asking again.
- Hovering a game makes it the big preview and the background changes to
  that game's art. Thumbnails are downloaded once and cached.
- Rows on the left. Click a row name to open it along the bottom. Make
  your own rows and put games in them.
- Music controls bottom left, works with Spotify.
- Playtime tracking, including last two weeks.
- Updates itself. It checks on launch and asks before installing.

Your library and settings live in `%LOCALAPPDATA%\Playdeck`.

## Building

You need the .NET 8 SDK. The installer script also needs zig.

```
dotnet publish src/Playdeck/Playdeck.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableWindowsTargeting=true -o publish
python3 installer/build_installer.py . <zig> PlaydeckSetup_x64.exe --payload-dir publish --native-dll-dir src/Playdeck/bin/Release/net8.0-windows10.0.17763/win-x64
```

The native DLLs have to go in the payload next to Playdeck.exe. The ones
the single-file exe extracts on its own do not load on some PCs.

## License

MIT. See LICENSE.
