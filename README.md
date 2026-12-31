# Model Converter

A free Windows app that finds the 3D models in games you have installed (48 games so far), shows them in 3D, and exports them as **OBJ** or **Blender (.blend)** files.

[**Download the installer**](../../releases/latest) · [**How to use it**](TUTORIAL.md)

![The welcome screen, with a search box and a picture for each game](docs/welcome.png)

## What it does

- **Finds your games** in the usual Steam folders, on any drive. You can also choose a folder yourself.
- **Lists every model it can read**, with folders and a search box.
- **Shows each model in 3D** with its colours and pictures before you export it.
- **Exports one model or many** as OBJ (with its pictures) or as Blender files.
- **Only reads your game files.** It never changes them.

![A car from Cyberpunk 2077 in the 3D view, after exporting](docs/export.png)

## Games it can read

There are 48 games. The ones marked **new** were added in version 1.3.

| Game | Notes |
| --- | --- |
| Arma 3 (**new**) | Dressed soldiers and civilians, vehicles, weapons, gear, buildings, signs, plants and animals. Add-ons that the game keeps encrypted are left out |
| Assetto Corsa | |
| Batman: Arkham Asylum, City, Origins and Knight | Some characters come in pieces, such as head, body and cape |
| Battlefield 1, V, 6 and 2042 | |
| Bus Simulator 21 | |
| Call of Duty: Modern Warfare II | Guns, gun parts, operators and charms. Not the maps, the campaign or weapon skins. Most pictures are small, because the game fetches larger ones from the internet |
| Call of Duty: WWII | Guns, vehicles, soldiers, civilians and props of the campaign. Not the ground and walls of the missions. The first opening takes longer, because the app has to search the game's files |
| Construction Simulator 2015 (**new**) | Machines, trucks, cars, people, buildings, house parts, cargo, signs, plants and the town. Not the half-built houses of the missions |
| Cyberpunk 2077 | Includes Phantom Liberty |
| Empire: Total War | |
| F1 25 | Tracks come in pieces |
| Fernbus Simulator (**new**) | Some generated house fronts have no pictures |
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
| Trainz A New Era (**new**) | Locomotives, carriages and wagons with their wheels, driver's cabs, buildings, vehicles, people, trees and plants, track, bridges and signals |
| Trainz Railroad Simulator 2022 (**new**) | Complete locomotives, carriages and wagons with their wheels, driver's cabs, buildings, vehicles, people, trees and plants, track, bridges and signals |
| Trainz Simulator 12 (**new**) | Complete locomotives, carriages and wagons with their wheels, driver's cabs, buildings, vehicles, people, trees and plants, track, bridges and signals |
| Train Simulator Classic (**new**) | The original locomotives, carriages and wagons, stations, scenery, track, signals and people, and add-ons whose shapes are stored openly. Many add-ons have protected shapes, which are left out |
| Train Sim World 6 (**new**) | Locomotives, carriages, wagons, cabs, stations, buildings, track, signals and people, from the base game and every installed add-on. Heads and clothes are separate models, and running numbers are left out |
| Transport Fever 2 | |
| Trepang2 (**new**) | Soldiers and other characters, weapons, vehicles, buildings, furniture, props and trees. Some characters come in pieces |
| TT Isle of Man 2 (**new**) | Whole bikes in each rider's colours, riders, spectators, animals, houses and landmarks, walls, signs, trees and plants, vehicles, props, terrain and stretches of road. Not a whole course put together |
| Two Point Campus (**new**) | Course and room items, dressed students, staff and VIPs, clothes and hair, vehicles, buildings, plants and the county map. Not the ground of the campuses |
| Two Point Hospital (**new**) | Room items, dressed people, clothes and hair, vehicles, buildings, plants and the county map. Not the ground of the hospitals |
| Underground Garage (**new**) | Whole cars and engines put together from their first parts, every car and engine part, people, traffic, buildings, streets and props. The game paints its cars itself, so they come in plain white; traffic cars have no pictures |
| Voidtrain (**new**) | Train wagons, engines and their cladding and decorations, weapons, characters and creatures, buildings, furniture, props and plants. A few unfinished models have no pictures |
| War Thunder | |
| World of Tanks (**new**) | Whole tanks with each gun and turret, their 3D styles and wrecks, buildings, scenery, trees, garage objects and tank decorations. Tanks are in their basic paint, without camouflage |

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
- Games with encrypted files aren't supported. In some games only part of the files is protected; those models are left out.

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
| `tests` | Small checks that need no game files. Run `test-pak.ps1` and `test-textures.ps1` |

## Legal

This is an unofficial fan project, not connected to or approved by any game company. Game names, logos and cover artwork belong to their owners. The models you export belong to the game's makers too: check a game's terms before you share or sell anything made with them.
