# with Director

[日本語](README.md)

A Windows app that runs beside Football Manager 27 and does the work of your Sporting Director or Director of Football (DoF).
It reads the board's policy, the DoF's attributes and tendencies and your Team Planner, and works on signings, sales, loans, scouting and contract renewals.

**This is a beta. Make a copy of your save before you use it.**

## What it does

- Assesses the squad and finds the positions that need strengthening
- Creates recruitment focuses and assigns scouts to them
- Asks the agents of targets for their terms, makes offers and negotiates
- Answers transfer and loan offers for your players and offers out surplus players
- Negotiates renewals for the players you allow
- Writes the reason for every decision to a log

## What you need

- Windows 10 or 11 (64-bit)
- Football Manager 27 (Steam), **shown in English or Japanese**. The app reads FM's texts, so it does not work in other languages. It follows FM's language by itself, and the 日本語 | English button at the top of the window switches it
- [BepInEx 6](https://builds.bepinex.dev/projects/bepinex_be) (Unity IL2CPP, win-x64; tested with 6.0.0-be.791)

Only the Steam version has been tested. The app was made with the Japanese game; English support is newer and less tested.

## Installing

1. Close FM27.
2. Extract BepInEx into the FM27 folder (where `fm.exe` is). Start FM27 once and close it at the title screen.
3. Download `WithDirector-<version>.zip` from Releases and extract it.
4. Copy its `BepInEx` folder over the one in the FM27 folder.
5. Put the `WithDirector` folder wherever you like.
6. Start FM27, load your save and start `WithDirector.exe`.

### If Windows shows a warning

`WithDirector.exe` is not digitally signed, so Windows may say "Windows protected your PC" the first time.
If you downloaded it from the Releases of this page, choose "More info" and then "Run anyway". Do not run a copy from anywhere else.

### Before the first start

**"Leave it to the DoF" is on from the start.** If a save is loaded when you start the app, it sets FM's responsibilities and recruitment focuses and makes and answers offers by itself.
If you do not want that, start the app before you load a save and switch off "Leave it to the DoF" at the bottom left.

To only watch, start it with `WithDirector.exe --readonly`. Nothing is sent to the game.

By default the final decision on every transfer is yours.

## Updating and removing

- **Update**: close FM27 and the app and overwrite the files with those of the new zip. Settings and records are kept.
- **Remove**: delete the app's folder and `BepInEx\plugins\DirectorJP` in the FM27 folder. Settings and records are in `%APPDATA%\WithDirector`.

## Reporting a problem

"Log" → "Create error report" makes a file called `error-report.txt`. Attach it to an issue.

- It holds the versions of the app and FM, the errors and the in-game date. Names of players and clubs may be in it.
- The name of your Windows user folder is replaced with `%USERPROFILE%`.
- Nothing is sent by itself. You can read the file before you attach it.

An FM27 update can break some functions. An error report helps then too.

## How it works, and what to know

- The app and the plugins inside FM27 talk to each other on this PC only (127.0.0.1, ports 47827 and 47829). The app sends nothing to the internet.
- Some information is read directly from FM27's memory. Recruitment focus settings are also written there.
- The connection has no password. Requests from web pages are refused, but other programs on the same PC can use it.
- Use it in single-player games only.

## Building it yourself

You need the .NET SDK 6 or later and an FM27 with BepInEx that has been started once.

```powershell
./build-release.ps1 -GameDir "C:\Program Files (x86)\Steam\steamapps\common\Football Manager 27"
```

The zip is made in `dist`.

| Folder | Contents |
|---|---|
| `WithDirector` | The app |
| `DirectorJP` | The plugin that runs inside FM27 |
| `ContractConversation` | The plugin for contract talks |

The app's texts are written in Japanese in the source; their English is in `WithDirector/texts-en.tsv`. Corrections are welcome.
Research functions are not in the normal build. Build the plugins with `-p:Research=true` to include them.

## Support the development

You can leave a tip on [Ko-fi](https://ko-fi.com/sakaiyahonpo). Tips are optional and do not change what the app can do.

## Licence

Author: 堺屋本舗 (sakaiyahonpo)

with Director is under the [MIT Licence](LICENSE). You may use, change and share it as long as the copyright notice and the licence text stay with it.

Football Manager is a trademark of Sports Interactive / SEGA. This app is not connected with or approved by either company.
The exe contains Microsoft's .NET and ZstdSharp. Their licences are in the `licenses` folder of the zip.
