#Requires -Version 5.1
# Best-effort removal of the optional "Extend" virtual-display driver when the Dual Display app is
# uninstalled. Runs regardless of whether the driver was ever installed (harmless if it wasn't) and
# NEVER fails the uninstall: it exits 0 no matter what.
[CmdletBinding()]
param(
    [string]$VddDir = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'

try {
    $nefconw = Join-Path $VddDir 'nefconw.exe'
    if (Test-Path -LiteralPath $nefconw) {
        # Remove matching devices and clean the driver package from the driver store once unused.
        Write-Host "Removing the virtual display driver (hardware id Root\MttVDD)..."
        & $nefconw --remove-device-node --hardware-id "Root\MttVDD" --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
        Write-Host "nefconw --remove-device-node exit code: $LASTEXITCODE"
    }

    # Also remove any leftover ROOT\DISPLAY\* Virtual Display Driver nodes.
    $leftover = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'ROOT\DISPLAY\*' -and $_.FriendlyName -like '*Virtual Display*' }
    foreach ($dev in $leftover) {
        Write-Host "Removing leftover virtual display device: $($dev.InstanceId)"
        & pnputil.exe /remove-device $dev.InstanceId | Out-Null
    }
}
catch {
    Write-Host "Extend virtual screen removal failed (this is non-fatal): $($_.Exception.Message)"
}

# Removal is best-effort - never fail the app uninstall.
exit 0
