# uninstall-apo.ps1 — Cleanly detach and unregister Halo PixelBar Parametric EQ APO
param(
    [switch]$Elevate,
    [switch]$NoRestartAudio
)

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    if ($Elevate) {
        $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
        if ($NoRestartAudio) { $argList += " -NoRestartAudio" }
        Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait
        exit 0
    }
    throw "Administrator privileges are required. Re-run elevated or pass -Elevate."
}

$clsid = '{E4A7C910-5B2D-4F88-9C3E-7A1F2B8D4E60}'
$deployDir = 'C:\ProgramData\PixelBar'
$deployDll = Join-Path $deployDir 'PixelBarApo.dll'
$backupPath = Join-Path $deployDir 'fx-backup.json'
$statusPath = Join-Path $deployDir 'apo-status.json'

$stoppedAudio = $false
if (-not $NoRestartAudio) {
    $svc = Get-Service -Name Audiosrv -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -eq 'Running') {
        Write-Host 'Stopping Audiosrv...' -ForegroundColor Cyan
        Stop-Service -Name Audiosrv -Force
        Start-Sleep -Milliseconds 600
        $stoppedAudio = $true
    }
}

try {
    $efxClsidKey = '{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7'
    $efxModesKey = '{d3993a3f-99c2-4402-b5ec-a92a0367664b},7'

    # Restore from backup if present, otherwise remove our CLSID from any endpoint referencing it
    if (Test-Path $backupPath) {
        $backups = Get-Content $backupPath -Raw | ConvertFrom-Json
        if ($backups -isnot [System.Array]) { $backups = @($backups) }
        foreach ($b in $backups) {
            $fxKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($b.RegPath, $true)
            if ($fxKey) {
                try {
                    if ($null -eq $b.OriginalEfxClsid) { $fxKey.DeleteValue($efxClsidKey, $false) }
                    else { $fxKey.SetValue($efxClsidKey, $b.OriginalEfxClsid, [Microsoft.Win32.RegistryValueKind]::String) }

                    if ($null -eq $b.OriginalEfxModes) { $fxKey.DeleteValue($efxModesKey, $false) }
                    else { $fxKey.SetValue($efxModesKey, [string[]]$b.OriginalEfxModes, [Microsoft.Win32.RegistryValueKind]::MultiString) }
                    Write-Host "Restored FxProperties for $($b.Guid) ($($b.Name))" -ForegroundColor Green
                } finally {
                    $fxKey.Close()
                }
            }
        }
        Remove-Item $backupPath -Force -ErrorAction SilentlyContinue
    } else {
        $renderRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render'
        Get-ChildItem $renderRoot | ForEach-Object {
            $sub = "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\$($_.PSChildName)\FxProperties"
            $fxKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($sub, $true)
            if ($fxKey) {
                try {
                    if ($fxKey.GetValue($efxClsidKey, '') -eq $clsid) {
                        $fxKey.DeleteValue($efxClsidKey, $false)
                        $fxKey.DeleteValue($efxModesKey, $false)
                    }
                } finally { $fxKey.Close() }
            }
        }
    }

    Remove-Item "HKLM:\SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\$clsid" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "HKLM:\SOFTWARE\Classes\CLSID\$clsid" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $deployDll -Force -ErrorAction SilentlyContinue
    Remove-Item $statusPath -Force -ErrorAction SilentlyContinue
}
finally {
    if ($stoppedAudio) {
        Write-Host 'Starting Audiosrv...' -ForegroundColor Cyan
        Start-Service -Name Audiosrv
        Start-Sleep -Milliseconds 800
    }
}

Write-Host 'Halo PixelBar Parametric EQ APO uninstalled cleanly.' -ForegroundColor Green
