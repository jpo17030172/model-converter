# How to use Model Converter

## 1. Install it

1. Go to the [latest release](../../releases/latest) and download **Model.Converter.Setup.exe**.
2. Open it and press **Install**.
3. Press **Open Model Converter**.

Windows may say "Windows protected your PC", because the installer isn't digitally signed. If you downloaded it from this page and want to continue, choose **More info**, then **Run anyway**.

The first time it opens, the app installs Blender if you don't have it. This can take several minutes. You can press **Skip for now**: OBJ export works without Blender.

## 2. Choose a game

![The welcome screen](docs/welcome.png)

1. Type in **Search games**, or scroll to your game.
2. Click its picture.
3. Choose the folder where you want your exported models to go.

The game's models are then listed. A big game can take a little while.

**If the game isn't found,** press **Choose game folder** and pick the folder where it's installed. For a Steam game, right-click it in Steam and choose **Manage > Browse local files** to see where that is.

## 3. Find a model

![Searching for a car in Cyberpunk 2077](docs/models.png)

- **Search:** type part of a name. With several words, only models with all of them are shown.
- **Folders:** click a folder on the left to see only what's inside it. Click **All models** to see everything again.
- **Names** come from the game's own files, so some are short codes. Click one to see what it is.

In Cyberpunk 2077, look in **Whole models** for complete people, cars and weapons. The other folders have single pieces.

In Hogwarts Legacy, look in **Whole characters** and **Whole outfits** for complete people and clothes.

In Firefighting Simulator - Ignite, look in **FFX/Vehicles/PV** for the fire trucks. They come in pieces, such as body, cabin and wheels, because the game puts them together itself. The firefighters and their gear are in **FFX/Character**, and the everyday cars are in **FFX/Vehicles/NPV**.

In Ghost Recon Breakpoint, look in **Vehicles** for whole cars, trucks, helicopters and planes, and in **Drones** for the drones. Weapons and characters come in pieces, such as barrel, receiver and stock, or head, top and trousers, because the game puts them together itself. All pieces of one weapon are in one folder.

In F1 25, look in **Cars** for whole F1 and F2 cars on their tyres, and in **People/Drivers** for the drivers in race suit and helmet. Teams keep the names the game uses in its files: **lotus** is Alpine, **force_india** is Aston Martin and **toro_rosso** is Racing Bulls. The drivers' faces are in **People/Heads**. Tracks come in pieces, such as buildings, barriers and sponsor boards.

In GRID (2019), look in **Cars** for whole cars, sorted by maker. Each car is there without race paint, once for each of its liveries, and once as **interior**, the detailed inside that the game shows from the driver's seat. The spectators in **People/Crowd** wear grey clothes, because the game gives them their colours as it runs. Tracks come in pieces, such as buildings, trees and barriers.

In the Batman: Arkham games, look in **Characters and vehicles** for people, gadgets and the Batmobile, and in **Scenery and objects** for buildings, statues and signs. Some characters come in pieces, such as head, body and cape, because the game puts them together itself. In Arkham Knight, search for **Batmobile_V2** to find the Batmobile. Its body has one plain colour, because the game paints it as it runs.

In RoboCop: Rogue City, look in **Characters** for RoboCop and ED-209, and in **Vehicles** for the cars.

In Call of Duty: Modern Warfare II, look in **Complete guns** for whole weapons and in **Characters/Complete** for whole operators. **Weapon parts** has every barrel, stock and sight on its own. Names are the game's own code names, such as **mike4** for the M4 and **akilo** for the AK. A few parts have one plain colour, and most pictures are 256 pixels wide, because the game fetches larger ones from the internet while you play.

In Call of Duty: WWII, look in **Weapons/As you hold them** for whole guns, such as **vm_usa_m1garand_base**, in **Vehicles** for tanks, trucks and planes, and in **Characters** for people. The game keeps heads and bodies apart, so they are separate models. **Things** has everything else, by mission. The first time you open this game, the list takes about 20 seconds. After that it takes a second or two.

In Lawn Mowing Simulator, look in **Machines** for the mowers and strimmers, and in **Vehicles**, **People** and **Plants**. **Maps** has houses, castle walls, dinosaurs, benches and other things, by the map they stand in. Things that stand in three or more maps are in **In several maps**. The Toro Groundsmaster 3300 is there three times, once with each of its cutting decks.

In Bus Simulator 21, look in **Buses**. In Tram Simulator Urban Transit, look in **TramBase**. In Police Simulator Patrol Officers, look in **Art/Vehicles** for the cars.

## 4. Look at it in 3D

| To | Mouse | Keyboard (click the 3D view first) |
| --- | --- | --- |
| Turn | Drag | Arrow keys |
| Move | Right-drag | |
| Zoom | Scroll | + and - |
| Start again | **Reset view** | |

## 5. Export

1. Click the model you want. To export several, tick their boxes instead. **Tick all** ticks everything in the list you're looking at, and **Clear** unticks everything.
2. Choose **OBJ (.obj)** or **Blender (.blend)**.
3. Press **Export**.
4. Press **Open folder** to see your files.

![The export buttons are at the bottom right](docs/export.png)

Files are saved in the same folders you see in the app. To save somewhere else, press **Choose export folder**.

**Which format?**

- **Blender (.blend)** opens straight in Blender.
- **OBJ (.obj)** opens in almost any 3D program. Keep the `.mtl` file and the `textures` folder next to it, or the model loses its colours.

## If something goes wrong

| Problem | What to do |
| --- | --- |
| "Blender is needed" | Press **Install now** on the welcome screen, or export as OBJ |
| "There is nothing to show in this one" | The game only uses that entry for shadows or effects. Choose another |
| The model has no colours in another program | Move the `.mtl` file and `textures` folder along with the `.obj` |
| The installer says Model Converter is open | Close the app, then try again |
| A game stopped working after an update | Its files may have changed. Report it under [Issues](../../issues) |

## Uninstall it

Open Windows **Settings > Apps > Installed apps**, find **Model Converter** and choose **Uninstall**. Models you exported are kept.