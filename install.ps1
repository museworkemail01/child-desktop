# Child Desktop one-click installer (no compiling needed).
# The package ships prebuilt x64 binaries in .\bin.
#
# Usage:
#   Double-click install.bat     (self-elevates via UAC)
#   or:  powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
#   Options:
#     -BaseDir <path>   install somewhere else (default C:\ChildDesktop)
#     -Uninstall        remove the scheduled task and the install folder
#     -DryRun           print every action without changing anything

[CmdletBinding()]
param(
    [string]$BaseDir = 'C:\ChildDesktop',
    [switch]$Uninstall,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$TaskName = 'ChildDesktopLauncher'
# Task name registered by early pre-release builds; removed during install for a clean upgrade.
$LegacyTaskNames = @('MuseChildSessionLauncher')

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}
function Step($msg) { Write-Host "[*] $msg" }
function Good($msg) { Write-Host "[+] $msg" -ForegroundColor Green }
function Warn($msg) { Write-Host "[!] $msg" -ForegroundColor Yellow }

# ---------------- uninstall ----------------
if ($Uninstall) {
    if (-not $DryRun -and -not (Test-IsAdmin)) {
        throw 'Uninstall needs administrator rights. Run this script from an elevated PowerShell.'
    }
    Step "Deleting scheduled task $TaskName"
    if ($DryRun) { Step "  DRYRUN: schtasks /Delete /TN $TaskName /F" }
    else { & schtasks /Delete /TN $TaskName /F 2>$null | Out-Null }

    if (Test-Path $BaseDir) {
        $leaf = Split-Path $BaseDir -Leaf
        if ($leaf -ne 'ChildDesktop' -and $leaf -ne 'child-desktop') {
            Warn "Refusing to delete '$BaseDir': the folder name is not 'ChildDesktop' or 'child-desktop' (safety guard). Delete it manually if that is intended."
        }
        else {
            Step "Removing $BaseDir"
            if ($DryRun) { Step "  DRYRUN: Remove-Item -Recurse -Force '$BaseDir'" }
            else {
                Get-Process -Name Worker,Launcher,ChildMonitor -ErrorAction SilentlyContinue |
                    Stop-Process -Force -ErrorAction SilentlyContinue
                Remove-Item -Recurse -Force $BaseDir
                Good "Removed $BaseDir"
            }
        }
    }
    Good 'Uninstall complete.'
    return
}

# ---------------- install ----------------
if (-not $DryRun -and -not (Test-IsAdmin)) {
    throw 'Install needs administrator rights. Double-click install.bat (it self-elevates), or run PowerShell as administrator and execute install.ps1.'
}
if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'This package is x64-only and cannot run on 32-bit Windows.'
}

$src  = $PSScriptRoot
$bin  = Join-Path $src 'bin'
$sums = Join-Path $src 'SHA256SUMS.txt'

foreach ($exe in 'ChildMonitor.exe','Launcher.exe','Worker.exe') {
    if (-not (Test-Path (Join-Path $bin $exe))) { throw "Package incomplete: missing bin\$exe" }
}

Step 'Verifying executable checksums against SHA256SUMS.txt'
$sumLines = Get-Content $sums
foreach ($exe in 'ChildMonitor.exe','Launcher.exe','Worker.exe') {
    $expected = $null
    foreach ($l in $sumLines) {
        if ($l -match [regex]::Escape($exe)) {
            $parts = $l.Trim() -split '\s+'
            if ($parts.Count -ge 2) { $expected = $parts[0].ToLowerInvariant() }
        }
    }
    if (-not $expected) { throw "SHA256SUMS.txt has no entry for $exe" }
    $actual = (Get-FileHash -Algorithm SHA256 -Path (Join-Path $bin $exe)).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { throw "Checksum mismatch for $exe - package corrupted or tampered. Re-download the release." }
}
Good 'Checksums OK'

Step "Installing to $BaseDir"
Step 'Stopping a previous instance, if running'
if ($DryRun) { Step '  DRYRUN: Stop-Process Worker,Launcher,ChildMonitor' }
else { Get-Process -Name Worker,Launcher,ChildMonitor -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue }

Step 'Creating directories'
if ($DryRun) { Step "  DRYRUN: New-Item $BaseDir and mailbox\inbox, mailbox\outbox, mailbox\done" }
else {
    New-Item -ItemType Directory -Force -Path $BaseDir,
        (Join-Path $BaseDir 'mailbox\inbox'),
        (Join-Path $BaseDir 'mailbox\outbox'),
        (Join-Path $BaseDir 'mailbox\done') | Out-Null
    Good 'Directories ready'
}

Step 'Granting the installing account write access to the install folder'
# The Worker runs as a normal user and must be able to read/write the mailbox,
# logs and STOP files. Grant modify access to the installing account only (not the
# whole Users group), so other local accounts cannot drive the child desktop.
# The SID form avoids quoting problems with user names that contain spaces.
$installSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if ($DryRun) { Step "  DRYRUN: icacls $BaseDir /grant '*${installSid}:(OI)(CI)M' /T /Q" }
else {
    & icacls $BaseDir /grant "*${installSid}:(OI)(CI)M" /T /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed (exit $LASTEXITCODE)" }
    Good 'Folder permissions ready'
}

Step 'Copying prebuilt executables'
if ($DryRun) { Step "  DRYRUN: Copy-Item '$bin\*' -> '$BaseDir\'" }
else {
    Copy-Item (Join-Path $bin '*') "$BaseDir\" -Force
    Copy-Item (Join-Path $src 'README.md') (Join-Path $BaseDir 'README.md') -Force
    Copy-Item (Join-Path $src 'LICENSE')  (Join-Path $BaseDir 'LICENSE')  -Force
    Unblock-File (Join-Path $BaseDir '*.exe') -ErrorAction SilentlyContinue
    Good 'Executables copied (Mark-of-the-Web cleared)'
}

Step 'Removing legacy scheduled tasks from earlier builds'
foreach ($legacy in $LegacyTaskNames) {
    if ($DryRun) { Step "  DRYRUN: schtasks /Delete /TN $legacy /F" }
    else { & schtasks /Delete /TN $legacy /F 2>$null | Out-Null }
}

Step "Registering scheduled task '$TaskName' (SYSTEM, runs at logon)"
$launcherPath = Join-Path $BaseDir 'Launcher.exe'
$taskRun = '"' + $launcherPath + '"'
if ($DryRun) {
    Step "  DRYRUN: schtasks /Create /TN $TaskName /TR $taskRun /SC ONLOGON /RU SYSTEM /RL HIGHEST /F"
}
else {
    & schtasks /Create /TN $TaskName /TR $taskRun /SC ONLOGON /RU SYSTEM /RL HIGHEST /F | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "schtasks /Create failed (exit $LASTEXITCODE)" }
    & schtasks /Query /TN $TaskName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "schtasks /Query verification failed (exit $LASTEXITCODE)" }
    Good 'Scheduled task registered and verified'
}

Good 'Install complete.'
Write-Host ''
Write-Host 'Next steps:' -ForegroundColor Cyan
Write-Host "  1. Run '$BaseDir\ChildMonitor.exe' (double-click; the UAC prompt is normal)."
Write-Host '  2. The child desktop opens inside the monitor window - sign in with your account password.'
Write-Host '  3. If the first connection fails, reboot once (child sessions were just enabled).'
Write-Host '  4. Drive it through the mailbox - see README.md (also copied next to the exes).'
