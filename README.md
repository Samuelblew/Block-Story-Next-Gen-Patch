# Block Story Next-Gen Patch

A graphics and gameplay overhaul mod for **Block Story** (BepInEx 5, Unity built-in pipeline, DirectX 12).

**Download:** see [Releases](../../releases). Extract the zip into the game folder (where `Block Story.exe` is). That's it.

## Features
- Per-pixel terrain lighting with sun shadows, sky light and atmospheric fill light
- Optional hardware ray tracing (DXR inline): soft sun shadows, indirect light, traced reflections
- Distant Horizons-style LOD horizon (terrain, trees and structures far beyond the view distance)
- Physically based sky, sun, moon phases and stars; volumetric clouds driven by the game's weather, with cloud shadows
- Volumetric rain and snow, wet ground and puddles, light shafts
- 3D dropped items that spin and float (like Minecraft)
- Real shadows for mobs: the round blob under them is hidden while the mod's renderer is on (F10 toggles)
- 3D grass tufts that bend when the player or mobs walk through them
- Water with reflections and refraction
- NVIDIA DLSS (Super Resolution) on RTX GPUs. It now draws into the game's own frame (no more black screen), but in this game it often doesn't raise FPS: most of the cost is geometry that a lower resolution doesn't make cheaper
- **Optimized** switch under DLSS in the game's graphics menu: same look with fewer per-pixel lights and lighter 3D grass
- The game's cloud blocks are invisible while the mod's renderer is on (the volumetric clouds replace them)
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

## Rebalance
The whole combat side of the game now follows one set of numbers, in `BepInEx/config/BlockStory/balanceamento.json`:
- **Tiers T1 to T5**, by region: from the land near spawn up to deep space. Mob strength follows the region, and the mob's name shows its tier.
- **Armor is a percentage** (damage x 100 / (100 + armor)) and works against all combat damage.
- **Levels no longer add damage:** damage comes from your weapon and gear. Health, mana and breath points have a cap.
- **Bosses and mobs** have new health and damage, so fewer one-hit kills. A boss that can't reach you can't be hurt by you.
- **Pets** grow along one curve. A pet that would die is knocked out for 30 seconds and gets back up.
- **Chests** give loot for the tier of the place.
- **Quests:** the old daily quests now repeat per in-game day instead of the real calendar. The daily login gift is gone.

## Mobs and items
- Mobs keep moving off screen, turn faster, face the way they walk and wander like in Minecraft.
- Dropped items last longer, merge into stacks, get saved with the world and no longer freeze in the air.
- A mob that dies without the player (fall, lava, another mob) drops its items, with no XP or achievement.
- Name and health above mobs and NPCs only show when you aim at them up close, or for a few seconds after they take damage.
- **Sea creatures:** Tentaclon, Megalodon and the prehistoric creatures of space (Tylosaurus, Liopleurodon, Dunkleosteus) are twice as large. Their Earth equivalents, the **Mosasaur**, **Pliosaur** and **Placoderm**, live in Earth's deep and medium seas, with Earth-tier strength and loot.
- **Special drops** (the rare item some mobs drop at high level) are always reachable: bosses always drop theirs, and no mob asks for a level above its own maximum.

## Recipes and weapons
- Recipes for mob spawners (bosses and monsters), player armor (helmet, chest, pants, boots) and swords are unlocked from the start. The materials are the same.
- All weapons deal **50% more damage** (`Dano das armas` in the `[Combate]` config section; 1 = no buff).

## Spiffo
A new character with its own toon shader and animations:
- **NPC:** a single Spiffo shows up near you from time to time and says random lines. His eyes follow you, and if you stay close he may smile and wave. He is neutral, has 2000 health, hits for 25 and drops nothing.
- **Quest:** he is hungry. Bring him 150 raw meat and you get the **Spiffo Soul**. (No quests in Creative and Sandbox, as in the base game.)
- **Pet:** has the spider pet's health and the bear's attack and sounds.
- **Spawner block:** capture him with the Soul Catcher, or find the block in the Creative *Animals* tab.
- Texts in English and Portuguese, following the game's language.
- Single player only: Spiffo's NPC does not appear in multiplayer.

## Testing panel
`Insert` opens a temporary test panel (give items, spawn mobs, travel, quests). Turn it off in the `[Debug]` config section.

## Requirements
- Block Story (Steam, Windows)
- Ray tracing and DLSS need the game on **DirectX 12** (`-force-d3d12` in the Steam launch options) and a ray tracing GPU (NVIDIA RTX 20+ / AMD RX 6000+). DLSS is NVIDIA RTX only. Without them the mod still works.

## Building from source
- `Build-0742/` - the BepInEx plugin (C#, `dotnet build -c Release`). Needs the game's managed assemblies (see the `.csproj`).
- `RenderizadorTerreno/UnityProject/` - shaders, built into an AssetBundle with Unity 6000.5.6 (`RenderizadorTerreno/Build-Bundle.ps1`).
- `Spiffo/*.py` - Blender scripts that create Spiffo's animations and export the game model. The `.blend` source is not in this repository; the exported model is in `UnityProject/Assets/Mobs/`.
- `RenderizadorTerreno/Native/BsDlss.cpp` - the DLSS bridge (NVIDIA Streamline). The NVIDIA SDK is **not** in this repository; get it from NVIDIA.
- `Package-Release.ps1 -Version x.y.z` builds the release zip.

## Licenses
The mod's own source code is in this repository. The release zip also contains BepInEx (LGPL-2.1) and NVIDIA DLSS/Streamline binaries under the NVIDIA license; those are not covered by this repository's license. Spiffo is a character from Project Zomboid, by The Indie Stone; the 3D model here is fan art. See `Release-Files/THIRD-PARTY-NOTICES.txt`.

Not affiliated with or endorsed by Mindblocks, NVIDIA or The Indie Stone.

---

## Português
Mod de gráficos e jogabilidade para **Block Story**. Baixe o zip em [Releases](../../releases) e extraia dentro da pasta do jogo. As opções ficam no menu **ESC > Gráficos**. Ray tracing e DLSS precisam do jogo em DirectX 12 (`-force-d3d12` nas opções de inicialização da Steam) e de uma placa com ray tracing.

Mudanças de jogabilidade: fornalha funde o lote inteiro em 5 s, bigorna conserta em 5 s, o replicador copia qualquer bloco fora do Criativo, e o sistema de nível não tem mais o limite de 199, com teto fixo de XP por nível (padrão 169, o custo do nível 20) e 3 pontos de habilidade por nível.

Água e lava funcionam como no Minecraft: água/lava parada (do mapa ou do balde) é fonte; a corrente perde um nível por bloco e só existe enquanto é alimentada, então tampando o caminho a parte cortada seca. A água desce primeiro, procura o declive mais próximo, e duas fontes vizinhas criam uma fonte nova. Lava parada encostando na água vira obsidiana, e lava corrente vira pedra. A água rasa aparece com a altura real e superfície inclinada. Dá para desligar em `[Liquidos] Agua e lava finitas`; no multiplayer vale a lógica original.

**Rebalanceamento:** regiões divididas em tiers de T1 a T5 (o nome do mob mostra o tier), armadura em porcentagem, dano vindo só da arma e do equipamento, vida e dano novos para mobs e bosses, baús por tier, e pets que caem por 30 segundos em vez de morrer. As missões diárias agora repetem por dia do jogo, e o presente de login saiu. Os números ficam em `BepInEx/config/BlockStory/balanceamento.json`.

**Mobs e itens:** os mobs continuam se mexendo fora da tela, viram mais rápido e passeiam como no Minecraft. Os itens no chão são 3D, duram mais, se juntam e são salvos com o mundo. Mob que morre sem o jogador solta os itens (sem XP nem conquista). O nome e a vida em cima dos mobs só aparecem ao mirar de perto ou logo depois de um golpe.

**Criaturas marinhas:** Tentaclon, Megalodon e os pré-históricos do espaço (Tylosaurus, Liopleurodon, Dunkleosteus) ficaram 2x maiores. Os equivalentes da Terra, **Mossassauro**, **Pliossauro** e **Placodermo**, vivem nos mares fundos e médios da Terra, com força e loot desse nível. Os drops especiais de nível alto sempre podem cair: bosses sempre soltam o deles.

**Receitas e armas:** spawners de mob, armaduras do jogador e espadas já vêm liberados (os materiais são os mesmos). Todas as armas dão **50% a mais de dano** (`[Combate] Dano das armas`).

**Gráficos:** chave **Otimizado** abaixo do DLSS nos gráficos do jogo (mesmo visual, menos custo), e os blocos de nuvem do jogo ficam invisíveis com o renderizador do mod (as nuvens volumétricas os substituem). O DLSS agora funciona sem tela preta, mas neste jogo costuma não aumentar o FPS.

**Spiffo:** um personagem novo, com shader toon e animações próprias. Um único Spiffo aparece perto de você de vez em quando e solta frases. Os olhos dele seguem você e, se você ficar por perto, às vezes ele sorri e acena. Dê a ele 150 carnes cruas e ganhe o pet (Spiffo Soul). Também dá para capturá-lo com o Soul Catcher e usar o bloco de spawn, que aparece na aba *Animals* do Criativo. No Criativo e no Sandbox ele aparece, mas sem a missão. No multiplayer o NPC não aparece.

**Painel de testes:** a tecla `Insert` abre um painel temporário. Dá para desligar na seção `[Debug]` da configuração.
