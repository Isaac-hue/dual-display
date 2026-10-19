#Requires -Version 5.1
# Installs the optional "Extend" virtual screen: the MIT-licensed, SignPath-signed VirtualDrivers
# Virtual Display Driver (github.com/VirtualDrivers/Virtual-Display-Driver).
#
# The Dual Display installer runs this elevated, only when the user ticks the "Set up an Extend
# virtual screen" task. The Extend screen is OPTIONAL, so this script must NEVER fail or roll back
# the app install: on any problem it prints a message and exits 0.
#
# Mirrors the driver repo's own Community Scripts\silent-install.ps1, pinned to the same assets
# (NefCon v1.14.0, VDD 25.7.23) that build.yml bundles into this folder.
[CmdletBinding()]
param(
    [string]$VddDir = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'

try {
    Write-Host "Setting up the Extend virtual screen from: $VddDir"

    $inf     = Join-Path $VddDir 'VirtualDisplayDriver\MttVDD.inf'
    $cat     = Join-Path $VddDir 'VirtualDisplayDriver\mttvdd.cat'
    $nefconw = Join-Path $VddDir 'nefconw.exe'

    foreach ($f in @($inf, $cat, $nefconw)) {
        if (-not (Test-Path -LiteralPath $f)) {
            Write-Host "Virtual display driver file not found: $f - skipping Extend setup."
            exit 0
        }
    }

    # Trust the driver's SignPath publisher certificate so the signed driver installs silently,
    # without an interactive "Would you like to install this device software?" prompt. Read the
    # certificate(s) straight out of the signed catalog (.cat) and add them to the machine's
    # Trusted Publishers store, exactly as the repo's silent-install.ps1 does.
    Write-Host "Trusting the driver's signing certificate(s)..."
    try {
        $certs = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2Collection
        $certs.Import([System.IO.File]::ReadAllBytes($cat))
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'LocalMachine')
        $store.Open('ReadWrite')
        foreach ($cert in $certs) {
            Write-Host "  - $($cert.Subject) [$($cert.Thumbprint)]"
            $store.Add($cert)
        }
        $store.Close()
    }
    catch {
        Write-Host "Could not pre-trust the signing certificate (continuing anyway): $($_.Exception.Message)"
    }

    # Create the ROOT-enumerated device node and install the driver.
    # Verified against NefCon v1.14.0: `nefconw install <INFFile> <HardwareID>` is the
    # devcon-compatible "create ROOT device + install driver" command (the same invocation the
    # VDD repo's Community Scripts\silent-install.ps1 uses for hardware id Root\MttVDD).
    Write-Host "Installing the virtual display driver (hardware id Root\MttVDD)..."
    & $nefconw install $inf "Root\MttVDD"
    $code = $LASTEXITCODE
    Write-Host "nefconw install exit code: $code"
    # nefcon returns 0 on success; a non-zero code may also just mean "a reboot is required".
    # Either way the Extend screen is optional and the app install must not be affected.
}
catch {
    Write-Host "Extend virtual screen setup failed (this is non-fatal): $($_.Exception.Message)"
}

# The Extend driver is optional - never fail or roll back the app install.
exit 0
