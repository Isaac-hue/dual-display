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
    if (-not (Test-Path -LiteralPath $nefconw)) {
        Write-Host "nefconw.exe not found in $VddDir - nothing to remove."
        exit 0
    }

    # Verified against NefCon v1.14.0: `--remove-device-node` removes every device matching the
    # hardware id AND cleans the driver package from the driver store once no device uses it
    # (unlike the devcon-compatible `remove`, which deletes only the device node). The class GUID
    # matches MttVDD.inf (Class=Display, ClassGUID={4D36E968-E325-11CE-BFC1-08002BE10318}).
    Write-Host "Removing the virtual display driver (hardware id Root\MttVDD)..."
    & $nefconw --remove-device-node --hardware-id "Root\MttVDD" --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
    Write-Host "nefconw --remove-device-node exit code: $LASTEXITCODE"
}
catch {
    Write-Host "Extend virtual screen removal failed (this is non-fatal): $($_.Exception.Message)"
}

# Removal is best-effort - never fail the app uninstall.
exit 0
