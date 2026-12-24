<#
.SYNOPSIS
    Indexes Verre in Windows 11 Start Menu Search and App Paths (Win+R -> verre).
.DESCRIPTION
    Creates a Start Menu shortcut (%APPDATA%\Microsoft\Windows\Start Menu\Programs\Verre.lnk)
    and registers HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\Verre.exe
    pointing to the Release binary so Windows Search finds and launches Verre cleanly.
#>
param(
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not $ExePath) {
    $candidates = @(
        (Join-Path $repoRoot 'publish\Verre.exe'),
        (Join-Path $repoRoot 'src\Verre.App\bin\Release\net8.0-windows10.0.22621.0\Verre.exe'),
        (Join-Path $repoRoot 'src\Verre.App\bin\Debug\net8.0-windows10.0.22621.0\Verre.exe')
    )
    $ExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $ExePath -or -not (Test-Path $ExePath)) {
    throw "Verre.exe not found. Run 'dotnet build Verre.sln -c Release' first."
}

$exeDir = Split-Path -Parent $ExePath
$icoPath = Join-Path $repoRoot 'src\Verre.App\Assets\verre.ico'
$startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$shortcutPath = Join-Path $startMenuDir 'Verre.lnk'

$wsh = New-Object -ComObject WScript.Shell
$lnk = $wsh.CreateShortcut($shortcutPath)
$lnk.TargetPath = $ExePath
$lnk.WorkingDirectory = $exeDir
$lnk.Description = 'Verre — Minimal macOS-style Top Bar, Living Notch & Floating Dock for Windows 11'
if (Test-Path $icoPath) {
    $lnk.IconLocation = "$icoPath,0"
} else {
    $lnk.IconLocation = "$ExePath,0"
}
$lnk.Save()

# Register per-user App Paths so Win+R -> "verre" and Windows Search resolve immediately (no admin needed)
$appPathsKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\Verre.exe'
New-Item -Path $appPathsKey -Force | Out-Null
Set-ItemProperty -Path $appPathsKey -Name '(Default)' -Value $ExePath
Set-ItemProperty -Path $appPathsKey -Name 'Path' -Value $exeDir

Write-Output "SHORTCUT=$shortcutPath"
Write-Output "TARGET=$ExePath"
Write-Output "APP_PATHS=$appPathsKey"
