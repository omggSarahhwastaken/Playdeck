Playdeck

A fullscreen game launcher for Windows. Big Picture style, no title bar.

Download: https://github.com/omggSarahhwastaken/Playdeck/releases

Website: https://omggsarahhwastaken.github.io/

Discord: https://discord.gg/BQHNEKB9Q8

It finds games you already have installed. It knows a list of games by their exe names and checks the usual places: Steam, Epic, XboxGames, Program Files, Roblox. There is a full drive scan too if a game is buried somewhere. You can also add any app yourself, pick the exe and name it.

Roblox games can be added by link or by searching the name. If you log in with Roblox it pulls your favorites and recently played games, and shows your friends. If Watchblox is installed it can use that login instead of asking again.

Hovering a game makes it the big preview and the background changes to that game's art. Rows on the left open along the bottom. Music controls bottom left, works with Spotify. Playtime tracking, including last two weeks. It updates itself, checks on launch and asks before installing.

On an XInput controller, use the D-pad or left stick to move left or right through your games. LB and RB skip a page at a time. Press A to launch the selected game, X to open search or B to close it.

Your library and settings live in `%LOCALAPPDATA%\Playdeck`.

Building it needs the .NET 8 SDK and zig for the installer.

```
dotnet publish src/Playdeck/Playdeck.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableWindowsTargeting=true -o publish
python3 installer/build_installer.py . <zig> PlaydeckSetup_x64.exe --payload-dir publish --native-dll-dir src/Playdeck/bin/Release/net8.0-windows10.0.17763/win-x64
```

The native DLLs have to go in the payload next to Playdeck.exe. The ones the single-file exe extracts on its own do not load on some PCs.

MIT. See LICENSE.
