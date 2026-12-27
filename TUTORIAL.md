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