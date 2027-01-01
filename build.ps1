# Child Desktop - build the three executables from src/.
# The release already ships prebuilt binaries in bin\; this script is for
# rebuilding after changing the source. Uses the built-in .NET Framework 4.x
# compiler (csc.exe) - no SDK or packages needed.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 [-Out <dir>]
param([string]$Out = "$PSScriptRoot\bin")

$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw 'csc.exe not found (.NET Framework 4.x is required)' }
New-Item -ItemType Directory -Force -Path $Out | Out-Null

& $csc /nologo /target:winexe /platform:x64 /codepage:65001 /win32manifest:"$PSScriptRoot\src\app.manifest" /out:"$Out\ChildMonitor.exe" /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll "$PSScriptRoot\src\ChildMonitor.cs"
if ($LASTEXITCODE) { throw "ChildMonitor compile failed ($LASTEXITCODE)" }

& $csc /nologo /target:exe /platform:x64 /codepage:65001 /out:"$Out\Launcher.exe" /r:System.dll "$PSScriptRoot\src\Launcher.cs"
if ($LASTEXITCODE) { throw "Launcher compile failed ($LASTEXITCODE)" }

& $csc /nologo /target:exe /platform:x64 /codepage:65001 /out:"$Out\Worker.exe" /r:System.dll /r:System.Drawing.dll "$PSScriptRoot\src\Worker.cs" "$PSScriptRoot\src\Mailbox.cs"
if ($LASTEXITCODE) { throw "Worker compile failed ($LASTEXITCODE)" }

Write-Host "Built ChildMonitor.exe, Launcher.exe, Worker.exe into $Out"
