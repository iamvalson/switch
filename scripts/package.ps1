<#
.SYNOPSIS
  Builds everything a release needs: the installer, a portable zip and their checksums.
.EXAMPLE
  ./scripts/package.ps1            # uses the version in Directory.Build.props
#>
[CmdletBinding()]
param([string]$Version)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $Version) {
    $Version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3, got '$Version'" }

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed with exit code $LASTEXITCODE" }
}

$output = "$root/artifacts"
$app = "$output/app"
if (Test-Path $output) { Remove-Item $output -Recurse -Force }

# Self-contained: people who download Switch don't need to install .NET.
Invoke-Checked dotnet @('publish', "$root/src/Switch.App", '-c', 'Release', '-o', $app, '--self-contained',
    "-p:Version=$Version", '-p:PublishReadyToRun=true', '-p:DebugType=none', '--nologo')
Copy-Item "$root/LICENSE", "$root/THIRD-PARTY-NOTICES.md" $app
Compress-Archive "$app/*" "$output/Switch-$Version-portable.zip"

$compiler = @(
    foreach ($base in ${env:ProgramFiles(x86)}, $env:ProgramFiles, "$env:LOCALAPPDATA\Programs") {
        foreach ($major in 7, 6) { "$base\Inno Setup $major\ISCC.exe" }
    }
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) { throw 'Inno Setup is missing. Install it with: winget install JRSoftware.InnoSetup' }
Invoke-Checked $compiler @('/Qp', "/DAppVersion=$Version", "/DSourceDir=$app", "/DOutputDir=$output", "$root/installer/Switch.iss")

Get-ChildItem $output -File | Get-FileHash -Algorithm SHA256 |
    ForEach-Object { "$($_.Hash.ToLower())  $(Split-Path $_.Path -Leaf)" } |
    Set-Content "$output/SHA256SUMS.txt" -Encoding ascii
Get-ChildItem $output -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
