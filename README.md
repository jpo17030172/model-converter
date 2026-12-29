# Model Converter

A free Windows app that finds the 3D models in games you have installed, shows them in 3D, and exports them as **OBJ** or **Blender (.blend)** files.

[**Download the installer**](../../releases/latest) · [**How to use it**](TUTORIAL.md) · [Donate with PayPal](https://paypal.me/convertme369)

![The welcome screen, with a search box and a picture for each game](docs/welcome.png)

## What it does

- **Finds your games** in the usual Steam folders, on any drive. You can also choose a folder yourself.
- **Lists every model it can read**, with folders and a search box.
- **Shows each model in 3D** with its colours and pictures before you export it.
- **Exports one model or many** as OBJ (with its pictures) or as Blender files.
- **Only reads your game files.** It never changes them.

![A car from Cyberpunk 2077 in the 3D view, after exporting](docs/export.png)

## Games it can read

| Game | Notes |
| --- | --- |
| Assetto Corsa | |
| Batman: Arkham Asylum, City, Origins and Knight | Some characters come in pieces, such as head, body and cape |
| Battlefield 1, V, 6 and 2042 | |
| Bus Simulator 21 | |
| Call of Duty: Modern Warfare II | Guns, gun parts, operators and charms. Not the maps, the campaign or weapon skins. Most pictures are small, because the game fetches larger ones from the internet |
| Call of Duty: WWII | Guns, vehicles, soldiers, civilians and props of the campaign. Not the ground and walls of the missions. The first opening takes longer, because the app has to search the game's files |
| Cyberpunk 2077 | Includes Phantom Liberty |
| Empire: Total War | |
| F1 25 | Tracks come in pieces |
| Firefighting Simulator - Ignite | Needs another installed Steam game that comes with the Oodle unpacker, such as Cyberpunk 2077 |
| Forza Horizon 5 | |
| Forza Motorsport | |
| Ghost Recon Breakpoint | Weapons and characters come in pieces |
| GRID (2019) | Tracks come in pieces |
| Hogwarts Legacy | Needs another installed Steam game that comes with the Oodle unpacker, such as Cyberpunk 2077 |
| Lawn Mowing Simulator | Mowers, vehicles, people, houses, plants and props. Not the ground of the maps |
| Minecraft | Java Edition |
| Napoleon: Total War | |
| Police Simulator Patrol Officers | |
| Resident Evil 2 and 3 | |
| Resident Evil 4 | Expansion files only |
| RoboCop: Rogue City | Needs another installed Steam game that comes with the Oodle unpacker, such as Cyberpunk 2077 |
| Star Wars Battlefront II | |
| Tram Simulator Urban Transit | |
| Transport Fever 2 | |
| War Thunder | |

You need your own installed copy of a game. No game models are included here.

This is an ongoing project, so games will be added in future releases.

## What you need

- Windows 10 or 11, 64-bit
- [Blender](https://www.blender.org/), for .blend files. The app offers to install it the first time it opens, and skips this if you already have it.

## Limits

- Models are still: skeletons and animations aren't exported.
- Some parts have a plain colour instead of a picture, mostly glass, lights and special effects.
- A few entries have nothing to show, because the game only uses them for shadows or effects.
- Game updates can change how files are stored, so a game may stop working until the app is updated.
- Games with encrypted files aren't supported.

## Build it yourself

Nothing to install: it uses the C# compiler that comes with Windows. In PowerShell, in this folder:

```powershell
.\build.ps1      # makes ModelConverter.exe
.\package.ps1    # makes the installer and saves it to your desktop
```

If Windows blocks the scripts, run them with `powershell -ExecutionPolicy Bypass -File build.ps1`.

| Folder or file | What it is |
| --- | --- |
| `src` | The app. Each game's reader is in its own `…Format.cs` file |
| `installer` | The installer and uninstaller |
| `images` | The pictures on the welcome screen |
| `config.json` | The list of games and where to look for them |

## Legal

This is an unofficial fan project, not connected to or approved by any game company. Game names, logos and cover artwork belong to their owners. The models you export belong to the game's makers too: check a game's terms before you share or sell anything made with them.
