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

In Arma 3, **People** has whole soldiers and civilians in their uniform, vest and helmet, sorted by faction such as NATO or CSAT. **Vehicles** is sorted by kind and has one entry for each paint. **Vehicles/Inside** has the detailed inside that you see from the driver's seat, with only part of the outside. **Clothes and gear** and **Weapons** have the single pieces, and **Buildings and structures** has houses with their ruins. The end of a name, such as B_Soldier_F, is the name the game uses in its editor. People stand with their arms out, and many rifles are shown without a magazine or sight. Some walls and rocks repeat one picture, where the game blends several.

In Fernbus Simulator, look in **Vehicles** for the coaches. They come in pieces, such as the outside, the windows, the seats and the wheels, because the game puts them together itself. Coaches wear the paint the game gives them first, which is FlixBus green for most. The other cars, vans and trucks are in **Assets/Vehicles_2020**, buildings and landmarks are in **Assets**, and people are in **Character_2017** and **Character_2018**. The house fronts in **Generated_Buildings** are plain grey, because the game picks their walls as it runs.

In Bus Simulator 21, look in **Buses**. In Tram Simulator Urban Transit, look in **TramBase**. In Police Simulator Patrol Officers, look in **Art/Vehicles** for the cars.

In Construction Simulator 2015, look in **Vehicles/Machines and trucks** for the cranes, excavators and trucks, complete with their cab. **People** has the workers and the people in the street. **Buildings** has finished houses, **House parts** has the walls, roofs and windows they are built from, and **Big projects** has the larger ones, such as the bridge, the stadium and the wind turbine. **Town** has the roads, the ground and the districts of the map; the roads are over two kilometres wide, so zoom in to see them. Cars in the street are light grey here, because the game picks their paint by chance. The game builds the houses of its missions piece by piece as you play, so they are not here half built.

In Two Point Campus, **Items** is sorted by course and room, such as Magic, Robotics or Bedroom. **Characters/People and outfits** has whole people: students such as F_Goth 1 or M_Knight 2 (four of each, with different clothes, hair and skin), staff such as Staff_Teacher_Female 1, and VIPs. **Characters/Clothes and hair** has every piece in each of its colours; the end of a name says which colour it is. Names that start with RI are items as they stand in a room, and names that start with A_Prop are the things they are made of.

In Two Point Hospital, look in **Room items** for the machines and furniture. **Characters/People and outfits** has whole people, such as F_Scrubs, M_Clown or VIP_Mayor_F; a few have no head, because the game puts any head on them. Their skin and hair colour is one of those the game picks from. **Characters/Clothes and hair** has every piece in each of its colours. In **Walls, doors and floors** the end of a name says which room it's for, for example I_Wall_Blank_A_V1 - Toilet.

In Trepang2, look in **Character** for the soldiers, cultists and creatures, in **Weapon** for the guns, and in **Environment/Generic/Prop/Vehicle** for the cars. **Environment/Sets** has the buildings and furniture, one folder for each place. The first time you open a model that the game paints only where it's put down, such as a car, it can take a few seconds.

In Trainz Simulator 12, look in **Trains** first: **Locomotives**, **Carriages** and **Wagons** come complete with their wheels, and **Cabs** has the driver's cabs. Some models were made by players and are simple, such as people and animals that are flat pictures. Trees are shown in their summer leaves.

In TT Isle of Man 2, look in **Whole bikes** first: each bike has its wheels on and wears its rider's colours. The ones called **Custom** are white because you choose their colours in the game. **Bike parts** has the bikes and wheels apart, and **Characters/Riders** the riders. **Terrain** and **Roads** come in squares of the map, with matching numbers in their names (such as **X17 Y06**). Roads and walls are long and thin, so zoom in to see them.

In Underground Garage, look in **Whole cars** and **Whole engines** first: the app puts them together from the parts they have before you change anything. They are large, so each can take a few seconds. The cars are white because the game paints them itself, their wheels are a size that the app picks, and the engine is a model of its own. **Car parts** and **Engine parts** have every loose part, one folder for each car or engine. **CC_NPC** has the people.

In Voidtrain, look in **Ansora/Art/Train** for the train: **Sheathing** has the cladding, **Engines** the engines and **Decore** the furnishings. The train is built from pieces in the game, so each piece is a model of its own. **Ansora/Art/Weapon** has the guns, **Ansora/Characters** and **Ansora/Art/Characters** the people and creatures, and **Ansora/Art/Environment** and **Ansora/Art/Buildings** the scenery.

In World of Tanks, look in **Tanks** for the tanks by country and class. The plain name is the tank with its best turret and gun; the same name followed by a gun is the tank with that gun. **Tanks in 3D styles** has the special looks and **Wrecks** has the destroyed ones. Tanks are in their basic paint, without the camouflage you choose in the game. Large buildings are often made of several pieces, and each piece is a model of its own.

In Trainz A New Era and Trainz Railroad Simulator 2022, look in **Trains** for the locomotives, carriages and wagons, complete with their wheels, and in **Trains/Cabs** for the driver's cabs. A steam locomotive's tender is a model of its own. **Collections** has the separate shapes that other things in the game are made from, such as sleepers, containers and rocks. Trees are shown as they look in summer. Only what came with the game and its packages is listed, not what you download inside the game. Some models in A New Era are encrypted, and a note above the list says how many are left out.

In Train Simulator Classic, whose folder is called **RailWorks**, look in **Trains** for the locomotives, carriages and wagons. **Engine** folders have the outside and **CabView** folders the driver's cab. **Stations**, **Scenery** and **Track and signals** have the rest. The makers of many add-ons have protected the shapes in them. Model Converter leaves those alone, so trains from those add-ons are not in the list. A note above the list says how many are left out.

In Train Sim World 6, look in **Trains** for the locomotives, carriages and wagons, one folder for each add-on. A name that ends in **Ext** is the outside, **Cab** is the driver's cab and **Int** is the inside; each is a model of its own. **Routes** has the stations, buildings, bridges, track and signals of each line, **Base game** has the people and shared things, and **Extras** has the props of the scenarios. Which trains and routes you see depends on the add-ons you have installed. The list takes 10 to 20 seconds to appear, because there is a lot to look through.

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

- **Blender (.blend)** opens straight in Blender, with successfully decoded textures packed into the file.
- **OBJ (.obj)** opens in almost any 3D program. Keep the `.mtl` file and the `textures` folder next to it, or the model loses its colours. The `.textures.json` file records which image belongs to each material and texture role.

Train Sim World 6 exports also preserve identifiable normal, metallic, roughness, ambient occlusion, emissive and additional source texture maps when they are readable. PNG names contain a content fingerprint so different liveries cannot overwrite each other's textures. Weather, detail, decal and other game-specific shader masks are kept for editing but are not necessarily connected to a standard material automatically.

Very deeply nested asset paths are shortened as needed to fit Windows' path limits. The models, material files and their relative texture links stay together.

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
