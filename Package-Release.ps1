# Monta o pacote de lancamento do mod grafico: um zip para extrair direto na pasta do
# jogo (BepInEx incluso). Uso:
#   .\Package-Release.ps1 -Version 1.0.0
# Opcional: -Game "D:\SteamLibrary\steamapps\common\BlockStory" (de onde vem o BepInEx)
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Game = 'D:\SteamLibrary\steamapps\common\BlockStory'
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$name = "BlockStory-GraphicsMod-$Version"
$out = Join-Path $root "Release\$name"
$zip = Join-Path $root "Release\$name.zip"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
New-Item -ItemType Directory -Force $out | Out-Null

# 1. BepInEx 5 (o carregador de mods), do jogo ja configurado.
foreach ($file in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version') {
    Copy-Item (Join-Path $Game $file) $out
}
New-Item -ItemType Directory -Force "$out\BepInEx\core", "$out\BepInEx\plugins", "$out\BepInEx\config" | Out-Null
Copy-Item "$Game\BepInEx\core\*" "$out\BepInEx\core" -Recurse

# 2. O mod: so o necessario (sem logs, sem o plugin antigo DynamicLighting).
$plugin = "$out\BepInEx\plugins\TerrainRenderer"
New-Item -ItemType Directory -Force $plugin | Out-Null
Copy-Item "$root\Build-0742\bin\TerrainRenderer.dll" $plugin
Copy-Item "$root\RenderizadorTerreno\UnityProject\BuiltBundles\blockstory-terrain" $plugin
Copy-Item "$root\RenderizadorTerreno\UnityProject\BuiltBundles\blockstory-terrain.manifest" $plugin
Copy-Item "$root\RenderizadorTerreno\UnityProject\BuiltBundles\blockstory-mobs" $plugin
# Numeros do rebalanceamento (mobs, itens, pets, baus, quests).
New-Item -ItemType Directory -Force "$out\BepInEx\config\BlockStory" | Out-Null
Copy-Item "$root\Release-Files\config\balanceamento.json" "$out\BepInEx\config\BlockStory"
# DLSS: a ponte + so o recurso de super resolucao do Streamline (o mod nao usa
# geracao de quadros nem reconstrucao de raios: ~110 MB a menos).
$sl = "$root\RenderizadorTerreno\Native\Streamline\bin"
foreach ($file in 'BsDlss.dll', 'sl.interposer.dll', 'sl.common.dll', 'sl.dlss.dll', 'nvngx_dlss.dll', 'sl.pcl.dll', 'sl.reflex.dll') {
    $source = if (Test-Path "$sl\$file") { "$sl\$file" } else { "$Game\BepInEx\plugins\TerrainRenderer\$file" }
    Copy-Item $source $plugin
}

# 3. Licencas e leia-me.
New-Item -ItemType Directory -Force "$out\GraphicsMod-Licenses" | Out-Null
Copy-Item "$root\RenderizadorTerreno\Native\Streamline\external\ngx-sdk\license.txt" "$out\GraphicsMod-Licenses\NVIDIA-DLSS-SDK-License.txt"
Copy-Item "$root\Release-Files\THIRD-PARTY-NOTICES.txt" "$out\GraphicsMod-Licenses"
Copy-Item "$root\Release-Files\LEIA-ME.txt" $out
Copy-Item "$root\Release-Files\README.txt" $out

Compress-Archive -Path "$out\*" -DestinationPath $zip
$size = (Get-Item $zip).Length / 1MB
Write-Output ("Pacote: {0} ({1:N1} MB)" -f $zip, $size)
