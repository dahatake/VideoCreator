<#
.SYNOPSIS
  Prepares the audio-repair environment using the same GPU/CPU selection as the app.
  Run scripts/get-tools.ps1 first, and stop VideoCreator if it uses the same data folder.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dotnet = Get-Command dotnet -ErrorAction Stop
$artifactsRoot = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifactsRoot | Out-Null
$artifacts = Join-Path $artifactsRoot ("audio-repair-setup-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $artifacts -ErrorAction Stop | Out-Null
Push-Location $root
try {
    & $dotnet.Source run --project (Join-Path $root 'src\VideoCreator.App') -c Release --artifacts-path $artifacts --no-launch-profile -- --prepare-audio
    if ($LASTEXITCODE -ne 0) { throw "Audio repair setup failed (exit $LASTEXITCODE)." }
}
finally {
    Pop-Location
    $cleanup = $artifacts
    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT -and -not $cleanup.StartsWith('\\?\')) {
        $cleanup = if ($cleanup.StartsWith('\\')) { '\\?\UNC\' + $cleanup.Substring(2) } else { '\\?\' + $cleanup }
    }
    # Best-effort: a locked build file (antivirus, indexer) must not hide the setup result or turn success into failure.
    try { Remove-Item -LiteralPath $cleanup -Recurse -Force -ErrorAction Stop }
    catch { Write-Warning "Could not remove the temporary build folder $artifacts : $($_.Exception.Message)" }
}
