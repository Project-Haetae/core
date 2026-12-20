# Compiles the editor package in Unity 2022.3 (batchmode) and runs the import smoke test.
# Run tests/run.ps1 first (it builds tests/out/*.unitypackage).
$ErrorActionPreference = 'Stop'
$unity = "C:\Program Files\Unity\Hub\Editor\2022.3.22f1\Editor\Unity.exe"
$proj = Join-Path $PSScriptRoot 'UnityProject'
$out = Join-Path $PSScriptRoot 'out'

if (-not (Test-Path "$proj\Packages\manifest.json")) {
    $p = Start-Process $unity -ArgumentList @('-batchmode', '-quit', '-nographics', '-createProject', "`"$proj`"", '-logFile', "`"$out\unity-create.log`"") -PassThru
    $p.PriorityClass = 'BelowNormal'; $p.WaitForExit()
}

# reference the package in place
$manifest = Get-Content "$proj\Packages\manifest.json" -Raw | ConvertFrom-Json
$deps = @{}; $manifest.dependencies.PSObject.Properties | ForEach-Object { $deps[$_.Name] = $_.Value }
$deps.Remove('com.haetae.editor')   # the package's old ID
$deps['dev.rerac.haetae'] = 'file:../../../Packages/dev.rerac.haetae'
$manifest.dependencies = [pscustomobject]$deps
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 "$proj\Packages\manifest.json"

# fresh smoke test, and a clean slate for imported files
$smoke = "$proj\Assets\Editor\Smoke"
New-Item -ItemType Directory -Force $smoke | Out-Null
Copy-Item "$PSScriptRoot\unity\*" $smoke -Force
Remove-Item -Recurse -Force "$proj\Assets\CoolGimmick*" -ErrorAction SilentlyContinue
Remove-Item -Force "$out\unity-smoke.txt" -ErrorAction SilentlyContinue
# a folder carrying vpm-good's legacyFolders GUID, moved away from the declared Assets/GoodTool
$moved = "$proj\Assets\SmokeMoved\GoodTool"
New-Item -ItemType Directory -Force $moved | Out-Null
Set-Content -Encoding ascii "$moved.meta" "fileFormatVersion: 2`nguid: 0123456789abcdef0123456789abcdef`nfolderAsset: yes`nDefaultImporter:`n  externalObjects: {}`n  userData: `n  assetBundleName: `n  assetBundleVariant: `n"

$log = "$out\unity-smoke.log"
$p = Start-Process $unity -ArgumentList @('-batchmode', '-nographics', '-projectPath', "`"$proj`"", '-executeMethod', 'Haetae.Tests.HaetaeSmoke.Run', '-logFile', "`"$log`"") -PassThru
$p.PriorityClass = 'BelowNormal'; $p.WaitForExit()

$errors = Select-String -Path $log -Pattern '(dev.rerac.haetae|Smoke).*error CS\d+' | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique
$warns = Select-String -Path $log -Pattern 'dev.rerac.haetae.*warning CS\d+' | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique
if ($errors) { Write-Host 'COMPILE ERRORS:'; $errors | ForEach-Object { Write-Host "  $_" } }
if ($warns) { Write-Host 'WARNINGS:'; $warns | ForEach-Object { Write-Host "  $_" } }
if (Test-Path "$out\unity-smoke.txt") { Get-Content "$out\unity-smoke.txt" } else { Write-Host "no smoke result (exit $($p.ExitCode)); see $log" }
exit $p.ExitCode
