# GlobalWarehouse build/deploy/package script (verified path: bundled Roslyn csc.exe)
# Usage:
#   powershell -ExecutionPolicy Bypass -File build.ps1
#   powershell -ExecutionPolicy Bypass -File build.ps1 -NoDeploy
param(
    [string]$CoIRoot = 'C:\Program Files (x86)\Steam\steamapps\common\Captain of Industry',
    [string]$CscPath = 'C:\Users\jftpng\WorkBuddy\2026-12-19-15-25-45\tools\compilers\tasks\net472\csc.exe',
    [switch]$NoDeploy
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$managed = Join-Path $CoIRoot 'Captain of Industry_Data\Managed'
if (-not (Test-Path $CscPath)) { throw "csc.exe not found: $CscPath" }
if (-not (Test-Path $managed)) { throw "Game Managed directory not found: $managed" }

$refNames = @(
    'mscorlib.dll', 'System.dll', 'System.Core.dll', 'netstandard.dll',
    'Mafi.dll', 'Mafi.Core.dll', 'Mafi.Base.dll', 'Mafi.Unity.dll', 'Mafi.UnityCore.dll',
    'UnityEngine.CoreModule.dll', 'UnityEngine.InputLegacyModule.dll', 'UnityEngine.UIElementsModule.dll'
)
$refs = $refNames | ForEach-Object { '/r:"' + (Join-Path $managed $_) + '"' }
$refs += '/r:"' + (Join-Path $root 'lib\0Harmony.dll') + '"'

$sources = @(
    'src\GlobalWarehouseMod.cs', 'src\WarehouseService.cs', 'src\GlobalWarehouseUi.cs',
    'src\GlobalWarehouseKeybinds.cs', 'src\HarmonyPatches.cs'
) | ForEach-Object { Join-Path $root $_ }

$outDll = Join-Path $root 'bin\GlobalWarehouse.dll'
New-Item -ItemType Directory (Join-Path $root 'bin') -Force | Out-Null

Push-Location $root
try {
    & $CscPath /nologo /target:library /langversion:latest /out:"$outDll" @refs @sources
    if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

$manifest = Get-Content (Join-Path $root 'manifest.json') -Encoding UTF8 -Raw | ConvertFrom-Json
$config = Get-Content (Join-Path $root 'config.json') -Encoding UTF8 -Raw | ConvertFrom-Json
Write-Host ("manifest version = " + $manifest.version)

if (-not $NoDeploy) {
    $deploy = Join-Path $env:APPDATA 'Captain of Industry\Mods\GlobalWarehouse'
    New-Item -ItemType Directory $deploy -Force | Out-Null
    Copy-Item $outDll (Join-Path $deploy 'GlobalWarehouse.dll') -Force
    Copy-Item (Join-Path $root 'lib\0Harmony.dll') (Join-Path $deploy '0Harmony.dll') -Force
    foreach ($f in 'manifest.json', 'config.json', 'README.md') {
        Copy-Item (Join-Path $root $f) (Join-Path $deploy $f) -Force
    }
    Write-Host ("deployed to " + $deploy)
}

$zip = Join-Path $root ("GlobalWarehouse-" + $manifest.version + '.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
$tmp = Join-Path $root 'pack_tmp'
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory $tmp | Out-Null
Copy-Item $outDll (Join-Path $tmp 'GlobalWarehouse.dll')
Copy-Item (Join-Path $root 'lib\0Harmony.dll') (Join-Path $tmp '0Harmony.dll')
foreach ($f in 'manifest.json', 'config.json', 'README.md') {
    Copy-Item (Join-Path $root $f) (Join-Path $tmp $f)
}
Compress-Archive -Path (Join-Path $tmp '*') -DestinationPath $zip -Force
Remove-Item $tmp -Recurse -Force
$dllItem = Get-Item $outDll
Write-Host ("dll bytes = " + $dllItem.Length + "; sha256 = " + (Get-FileHash $dllItem.FullName -Algorithm SHA256).Hash)
Write-Host ("zip = " + $zip + " (" + (Get-Item $zip).Length + " bytes)")
