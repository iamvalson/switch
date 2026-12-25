<#
.SYNOPSIS
  Installs the packaged app silently, checks that it runs, then uninstalls it. Meant for CI machines.
#>
$ErrorActionPreference = 'Stop'
$setup = Get-ChildItem "$PSScriptRoot/../artifacts/*-setup.exe" | Select-Object -First 1
$folder = Join-Path ([IO.Path]::GetTempPath()) 'SwitchSmokeTest'
$exe = Join-Path $folder 'Switch.exe'

$install = Start-Process $setup.FullName "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$folder`"" -Wait -PassThru
if ($install.ExitCode -ne 0) { throw "Setup failed with exit code $($install.ExitCode)" }

$app = Start-Process $exe -PassThru
Start-Sleep 6
if ($app.HasExited) { throw "Switch closed by itself with exit code $($app.ExitCode)" }

# A second copy must hand over to the first and leave.
$second = Start-Process $exe -PassThru
if (-not $second.WaitForExit(15000)) { throw 'A second copy kept running' }
if ($app.HasExited) { throw 'Opening a second copy closed the first' }
$log = Join-Path $env:LOCALAPPDATA 'Switch/switch.log'
if ((Test-Path $log) -and (Select-String '\[error\]' $log)) { Get-Content $log; throw 'Switch logged errors' }
Stop-Process $app
$app.WaitForExit()

$uninstall = Start-Process (Join-Path $folder 'unins000.exe') '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
if ($uninstall.ExitCode -ne 0) { throw "Uninstall failed with exit code $($uninstall.ExitCode)" }
for ($i = 0; (Test-Path $exe) -and $i -lt 20; $i++) { Start-Sleep -Milliseconds 500 }
if (Test-Path $exe) { throw 'Uninstall left the app behind' }
'Install, run, single instance and uninstall all work.'
