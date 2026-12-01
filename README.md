# Block Story Next-Gen Patch

A graphics overhaul mod for **Block Story** (BepInEx 5, Unity built-in pipeline, DirectX 12).

**Download:** see [Releases](../../releases). Extract the zip into the game folder (where `Block Story.exe` is). That's it.

## Features
- Per-pixel terrain lighting with sun shadows, sky light and atmospheric fill light
- Optional hardware ray tracing (DXR inline): soft sun shadows, indirect light, traced reflections
- Distant Horizons-style LOD horizon (terrain, trees and structures far beyond the view distance)
- Physically based sky, sun, moon phases and stars; volumetric clouds driven by the game's weather, with cloud shadows
- Volumetric rain and snow, wet ground and puddles, light shafts
- 3D grass tufts that bend when the player or mobs walk through them
- Water with reflections and refraction
- NVIDIA DLSS (Super Resolution) on RTX GPUs
- All settings in the in-game **ESC > Graphics** menu, in the game's language (Portuguese, English, Spanish); rebindable shortcut keys
- First run picks settings for your GPU

## Gameplay tweaks
The mod also removes some of the mobile-style grind from the PC version:
- **Furnace:** a whole batch smelts in 5 seconds (same fuel and material cost as the original: 1 fuel per item). In multiplayer the server keeps its own timing.
- **Anvil:** a full repair takes 5 seconds.
- **Replicator:** can copy any block outside Creative (ores, spawners, crystals, machines...). Double blocks (beds, doors, pistons) still can't be copied.
- **Levels:** no level 199 cap; XP per level follows the game's curve up to a fixed cap (default 169 XP, the cost of level 20; `XP maximo por nivel` in the `[Nivel]` config section); every level gives 3 skill points. Existing characters receive the missing points once.
- **Water and lava (Minecraft-style):** the original liquids spread with "energy" that every nearby block change reset to full, so a single block could flood an area and was almost impossible to contain. Now:
  - Still water/lava (world-generated or placed with a bucket) is a **source**. Flowing liquid loses one level per block (water 7 blocks, lava 2 levels per block) and only exists while a source or a fall above feeds it: **block the path and the cut-off part dries up**.
  - Liquid falls first, then flows toward the nearest drop (up to 4 blocks for water); two adjacent water sources create a new source.
  - Lava touching water: still lava becomes obsidian, flowing lava becomes stone.
  - Shallow flowing liquid is drawn at its real height with a sloped surface.
  - Toggle: `Agua e lava finitas` in the `[Liquidos]` config section. Multiplayer keeps the original behavior. Old floods from the original logic dry up when a block next to them changes.

## Requirements
- Block Story (Steam, Windows)
- Ray tracing and DLSS need the game on **DirectX 12** (`-force-d3d12` in the Steam launch options) and a ray tracing GPU (NVIDIA RTX 20+ / AMD RX 6000+). DLSS is NVIDIA RTX only. Without them the mod still works.

## Building from source
- `Build-0742/` - the BepInEx plugin (C#, `dotnet build -c Release`). Needs the game's managed assemblies (see the `.csproj`).
- `RenderizadorTerreno/UnityProject/` - shaders, built into an AssetBundle with Unity 6000.5.6 (`RenderizadorTerreno/Build-Bundle.ps1`).
- `RenderizadorTerreno/Native/BsDlss.cpp` - the DLSS bridge (NVIDIA Streamline). The NVIDIA SDK is **not** in this repository; get it from NVIDIA.
- `Package-Release.ps1 -Version x.y.z` builds the release zip.

## Licenses
The mod's own source code is in this repository. The release zip also contains BepInEx (LGPL-2.1) and NVIDIA DLSS/Streamline binaries under the NVIDIA license; those are not covered by this repository's license. See `Release-Files/THIRD-PARTY-NOTICES.txt`.

Not affiliated with or endorsed by Mindblocks or NVIDIA.

---

## Português
Mod gráfico para **Block Story**. Baixe o zip em [Releases](../../releases) e extraia dentro da pasta do jogo. As opções ficam no menu **ESC > Gráficos**. Ray tracing e DLSS precisam do jogo em DirectX 12 (`-force-d3d12` nas opções de inicialização da Steam) e de uma placa com ray tracing.

Mudanças de jogabilidade: fornalha funde o lote inteiro em 5 s, bigorna conserta em 5 s, o replicador copia qualquer bloco fora do Criativo, e o sistema de nível não tem mais o limite de 199, com teto fixo de XP por nível (padrão 169, o custo do nível 20) e 3 pontos de habilidade por nível.

Água e lava funcionam como no Minecraft: água/lava parada (do mapa ou do balde) é fonte; a corrente perde um nível por bloco e só existe enquanto é alimentada, então tampando o caminho a parte cortada seca. A água desce primeiro, procura o declive mais próximo, e duas fontes vizinhas criam uma fonte nova. Lava parada encostando na água vira obsidiana, e lava corrente vira pedra. A água rasa aparece com a altura real e superfície inclinada. Dá para desligar em `[Liquidos] Agua e lava finitas`; no multiplayer vale a lógica original.
