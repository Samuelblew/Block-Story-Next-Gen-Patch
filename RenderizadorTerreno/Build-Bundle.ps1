param([Parameter(Mandatory = $true)][string]$UnityEditor)

$ErrorActionPreference = 'Stop'
$editor = (Resolve-Path -LiteralPath $UnityEditor).Path
$project = Join-Path $PSScriptRoot 'UnityProject'
$log = Join-Path $PSScriptRoot 'unity-assetbundle.log'
$arguments = '-batchmode -nographics -quit -projectPath "' + $project +
    '" -executeMethod BuildTerrainBundle.Run -logFile "' + $log + '"'
$process = Start-Process -FilePath $editor -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
$bundle = Join-Path $project 'BuiltBundles\blockstory-terrain'
if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $bundle)) {
    throw "O Unity não gerou o AssetBundle. Consulte $log."
}
$shaderErrors = Select-String -LiteralPath $log -SimpleMatch 'Shader error in'
if ($shaderErrors) {
    $shaderErrors | ForEach-Object { Write-Warning $_.Line }
    throw "O Unity registrou erros de compilação de shader. Consulte $log."
}
Write-Output $bundle

