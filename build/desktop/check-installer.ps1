# Installs the desktop client without questions, starts it, updates it over itself and removes it: check-installer.ps1 <setup.exe>
param([Parameter(Mandatory)][string] $Setup)
$ErrorActionPreference = 'Stop'

function Invoke-Setup([string] $file, [string[]] $arguments) {
    $process = Start-Process $file -ArgumentList $arguments -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "$file $arguments ended with $($process.ExitCode)." }
}

function Wait-For([string] $what, [scriptblock] $condition) {
    foreach ($i in 1..60) {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 500
    }
    throw "Waited in vain: $what."
}

$folder = Join-Path $env:LOCALAPPDATA 'Programs\Pocket Music'
$program = Join-Path $folder 'PocketMusic.Desktop.exe'
$running = { Get-Process PocketMusic.Desktop -ErrorAction SilentlyContinue }

Invoke-Setup $Setup '/S'
foreach ($file in $program, (Join-Path $folder 'libmpv-2.dll'), (Join-Path $folder 'Uninstall.exe')) {
    if (-not (Test-Path $file)) { throw "Missing: $file" }
}

Start-Process $program -ArgumentList '--audio-output', 'null'
Start-Sleep -Seconds 10
if (-not (& $running)) { throw 'The app did not stay up.' }

# The way of an update: the installer waits for the end of the app and starts it again.
$update = Start-Process $Setup -ArgumentList '/S', '/UPDATE' -PassThru
$null = $update.Handle
Start-Sleep -Seconds 3
if ($update.HasExited) { throw 'The installer did not wait for the running app.' }
& $running | Stop-Process -Force
if (-not $update.WaitForExit(60000) -or $update.ExitCode -ne 0) { throw 'The update failed.' }
Wait-For 'the app starts after the update' $running

& $running | Stop-Process -Force
Wait-For 'the app ends' { -not (& $running) }
# The uninstaller goes on from a copy of itself.
Start-Process (Join-Path $folder 'Uninstall.exe') -ArgumentList '/S' -Wait
Wait-For 'the folder is removed' { -not (Test-Path $folder) }
Write-Host 'Installed, started, updated and removed.'
