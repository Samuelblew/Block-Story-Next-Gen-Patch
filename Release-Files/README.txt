GRAPHICS MOD FOR BLOCK STORY
============================

INSTALL
1. In Steam: right-click Block Story > Manage > Browse local files.
2. Drag EVERYTHING from this zip into that folder (where "Block Story.exe" is).
   Replace files if asked.
3. Start the game. On the first run the mod tunes its settings to your PC.

SETTINGS
ESC menu > Graphics: the mod section is at the end of the page (toggle each
feature, horizon distance, grass, clouds, DLSS and the shortcut keys).

RAY TRACING AND DLSS
- Both need the game running on DirectX 12. If the mod warns you, in Steam:
  Properties > Launch options > type: -force-d3d12
- Ray tracing: a ray tracing GPU (NVIDIA RTX 20 or newer, AMD RX 6000 or newer).
  DLSS: NVIDIA RTX only.
- Without those GPUs the mod still works, without these two features.

UNINSTALL
Delete the folder BepInEx\plugins\TerrainRenderer.
To remove everything: also delete the BepInEx folder, winhttp.dll,
doorstop_config.ini and .doorstop_version.

This mod bundles BepInEx 5 (mod loader, LGPL 2.1) and NVIDIA DLSS components
(NVIDIA license). See the GraphicsMod-Licenses folder.
