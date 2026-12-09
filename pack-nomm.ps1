# Pack DarkSkies-Alas-<version>.zip for NOMM.
# Does not copy into BepInEx\plugins. Import the zip with NOMM Add From Files.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

dotnet build (Join-Path $root 'Alas.csproj') -c Release
if ($LASTEXITCODE -ne 0) { Write-Error 'Build failed' }

$pluginCs = Get-Content (Join-Path $root 'src\AlasPlugin.cs') -Raw
if ($pluginCs -notmatch 'PluginVersion\s*=\s*"([^"]+)"') {
  Write-Error 'Could not find PluginVersion in AlasPlugin.cs'
}
$version = $Matches[1]
$modId = 'DarkSkies.Alas'
$zipName = "DarkSkies-Alas-$version.zip"
$dist = Join-Path $root 'dist'
$handout = Join-Path $root 'handout'
$staging = Join-Path $env:TEMP 'Alas-nomm-pack'
$tempZip = Join-Path $env:TEMP $zipName

if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
if (Test-Path $tempZip) { Remove-Item -Force $tempZip }
$modStaging = Join-Path $staging $modId
New-Item -ItemType Directory -Force -Path $dist, $handout, $modStaging | Out-Null

Copy-Item -Force (Join-Path $root 'bin\Alas.dll') (Join-Path $modStaging 'Alas.dll')
Copy-Item -Force (Join-Path $root 'README.md') (Join-Path $modStaging 'README.md')

$meta = @"
{
  "id": "$modId",
  "artifact": {
    "fileName": "$zipName",
    "version": "$version",
    "category": "release",
    "type": "plugin",
    "gameVersion": "0.34.2",
    "downloadUrl": "",
    "downloadURL": null,
    "hash": "",
    "extends": null,
    "dependencies": [],
    "incompatibilities": []
  }
}
"@
$utf8 = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText((Join-Path $modStaging 'meta.json'), $meta.Trim() + "`n", $utf8)

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($tempZip, [System.IO.Compression.ZipArchiveMode]::Create)
try {
  $stagingFull = (Resolve-Path $staging).Path.TrimEnd('\')
  Get-ChildItem $staging -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($stagingFull.Length).TrimStart('\').Replace('\', '/')
    [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
      $zip, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
  }
}
finally {
  $zip.Dispose()
}

Copy-Item -Force $tempZip (Join-Path $dist $zipName)
Copy-Item -Force $tempZip (Join-Path $handout $zipName)
Write-Output (Join-Path $handout $zipName)
