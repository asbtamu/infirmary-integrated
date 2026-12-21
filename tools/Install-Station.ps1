<#
  One-time setup of a sim room PC. Run it there as administrator, so the room opens for every
  account that signs in:

    powershell -ExecutionPolicy Bypass -File "<share>\Install-Station.ps1" -Station SIM1

  1. Installs II:SIM from the share's current package into C:\Infirmary Integrated\II-SIM
     (writable by signed-in users, so later builds install themselves at startup -- Updater.cs).
  2. Writes "II Room.cmd" beside the install and a minimized shortcut to it in the all-users
     Startup folder: at any account's sign-in II:SIM opens fullscreen on the patient monitor and
     joins the station's session (credentials from stations.json), then follows II Command
     whenever that room is broadcasting. The launcher keeps watch and reopens the monitor within
     ten seconds if it is closed or crashes. To stop that for maintenance, close the minimized
     "II Room watch" window, then the monitor; signing in again starts it afresh.
     Without administrator rights it falls back to this account's Startup folder only, and says so.

  Re-run it to change the station, or after credentials change in stations.json.
#>
param(
    [Parameter(Mandatory)] [string] $Station,
    [string] $Share,
    [string] $Install = 'C:\Infirmary Integrated\II-SIM',
    [string] $StartupFolder                 # Where the shortcut goes; default: all users, else this account
)
$ErrorActionPreference = 'Stop'
if (-not $Share) { $Share = Split-Path -Parent $MyInvocation.MyCommand.Path }   # PS 5.1: $PSScriptRoot is empty in param defaults

$stations = Get-Content (Join-Path $Share 'stations.json') -Raw | ConvertFrom-Json
$st = $stations.stations.PSObject.Properties | Where-Object { $_.Name -eq $Station } | Select-Object -First 1 -ExpandProperty Value
if (-not $st) { throw "No station '$Station' in stations.json. Known: $($stations.stations.PSObject.Properties.Name -join ', ')" }
if (-not $stations.server) { throw 'stations.json has no "server": set the relay address (see II Server\Setup.md). There is no default.' }
$server = $stations.server

# Launcher arguments go through cmd: refuse anything it would reinterpret
foreach ($v in $st.accession, $st.passwordAccess, $server) {
    if ($v -match '["%^&|<>]') { throw "stations.json value '$v' contains a character a launcher can't carry" }
}

$pkg = (Get-Content (Join-Path $Share 'manifest.json') -Raw | ConvertFrom-Json).sim
$zip = Join-Path $Share $pkg.package
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $pkg.sha256) { throw "SHA-256 mismatch for $($pkg.package); re-copy it to the share" }

$exe = Join-Path $Install 'infirmary-integrated.exe'
Get-Process infirmary-integrated -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force

if (Test-Path $Install) { Remove-Item $Install -Recurse -Force }
New-Item -ItemType Directory -Force $Install | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $Install)

# Built-in Users may modify: the updater renames this folder when a newer build arrives
icacls (Split-Path $Install -Parent) /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null

# The watch loop. It starts the monitor when this account has had none running for two checks in a
# row (5 to 10 s): that covers a crash or a closed window, and leaves the self-updater its few
# seconds to swap the install folder and restart II:SIM itself without a second copy appearing.
# Windows tools are named by full path (another "find" earlier on PATH once made every check fail and
# open a monitor each time), and the wait is a ping because "timeout" refuses to run without a keyboard.
$launcher = Join-Path (Split-Path $Install -Parent) 'II Room.cmd'
$image = Split-Path $exe -Leaf
@(
    '@echo off'
    "rem Infirmary Integrated room launcher: $($st.name) ($Station), from Install-Station.ps1"
    'title II Room watch (close this window to stop the monitor reopening)'
    'set miss=1'
    ':watch'
    "%SystemRoot%\System32\tasklist.exe /FI `"IMAGENAME eq $image`" /FI `"USERNAME eq %USERDOMAIN%\%USERNAME%`" 2>nul | %SystemRoot%\System32\find.exe /I `"$image`" >nul"
    'if errorlevel 1 (set /a miss+=1 >nul) else (set miss=0)'
    "if %miss% GEQ 2 start `"`" `"$exe`" --receive --accession `"$($st.accession)`" --password `"$($st.passwordAccess)`" --server `"$server`" --monitor --fullscreen"
    'if %miss% GEQ 2 set miss=0'
    '%SystemRoot%\System32\ping.exe -n 6 127.0.0.1 >nul'
    'goto watch'
) | Set-Content -Path $launcher -Encoding ascii

# One shortcut, minimized, in the Startup folder every account shares
$allUsers = [Environment]::GetFolderPath('CommonStartup')
if (-not $StartupFolder) { $StartupFolder = $allUsers }
try {
    New-Item -ItemType Directory -Force $StartupFolder | Out-Null
    $probe = Join-Path $StartupFolder 'ii-write-test.tmp'
    Set-Content -Path $probe -Value '' ; Remove-Item $probe
} catch {
    $StartupFolder = [Environment]::GetFolderPath('Startup')
    Write-Warning "Not running as administrator: the room will open for THIS account only. Re-run as administrator to cover every account."
}
$shortcut = Join-Path $StartupFolder 'II Room.lnk'
$lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
$lnk.TargetPath = $env:ComSpec
$lnk.Arguments = "/c `"`"$launcher`"`""
$lnk.WindowStyle = 7                        # Minimized: the watch loop needs no screen space
$lnk.Description = "Infirmary Integrated room monitor: $($st.name)"
$lnk.Save()

# Earlier versions left a launcher in each account's own Startup folder: with the shared shortcut a
# leftover would open a second monitor. Profiles we may not read are skipped.
$old = @(Join-Path ([Environment]::GetFolderPath('Startup')) 'II Room.cmd')
$old += Get-ChildItem 'C:\Users\*\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\II Room.*' -ErrorAction SilentlyContinue | ForEach-Object FullName
$old | Select-Object -Unique | Where-Object { $_ -ne $shortcut -and (Test-Path $_) } | ForEach-Object { Remove-Item $_ -Force -ErrorAction SilentlyContinue }

Write-Host "Installed II:SIM $($pkg.version) to $Install"
Write-Host "Launcher: $launcher"
Write-Host "Startup shortcut: $shortcut"
Write-Host "Sign out and back in (or run the launcher) to connect as $($st.name)."
