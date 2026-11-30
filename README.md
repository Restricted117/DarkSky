**Last tested KSA version for latest release: v2026.11.25.5949**

# DarkSky
Dark Sky is a KSA mod that dynamically dims the skybox based on how obstructed the current star is to the view port camera. Dark sky also allows you to change the max brightness of the stars/milky way and adjust the size/brightness of distant object sprites.

## Installation
DarkSky supports manual installation through StarMap or by using the mod loader Borea.

### Borea
1. Install [Borea](https://github.com/KSAModding/Borea)
2. Search for DarkSky and install.
3. Launch from Borea to use the mod.

### StarMap
1. Follow the install instructions and install [StarMap](https://github.com/StarMapLoader/StarMap).
2. Download and extract the latest release DarkSky from the releases.
3. Place the DarkSky folder into ```Documents/My Games/Kitten Space Agency/mods/``` (recommended, persists across game updates) or ```<KSA Installation>/Content/<ModName>/```
   make sure the mod is ```DarkSky/<mod files>``` and not ```DarkSky/DarkSky/<mod files>```
4. Open ```Documents/My Games/Kitten Space Agency/manifest.toml``` and add this to it and save:
```
[[mods]]
id = "DarkSky"
enabled = true
```
5.Launch KSA using StarMap to use the mod.

## Gallery

### Day side
![daySide](https://github.com/Restricted117/DarkSky/blob/master/images/day.png)

### Night side
![nightSide](https://github.com/Restricted117/DarkSky/blob/master/images/night.png)
