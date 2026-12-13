#Requires -Version 5.1
# Installs the optional "Extend" virtual screen: the MIT-licensed, SignPath-signed VirtualDrivers
# Virtual Display Driver (github.com/VirtualDrivers/Virtual-Display-Driver).
#
# The Dual Display installer runs this elevated, only when the user ticks the "Set up an Extend
# virtual screen" task. The Extend screen is OPTIONAL, so this script must NEVER fail or roll back
# the app install: on any problem it logs a message and exits 0.
[CmdletBinding()]
param(
    [string]$VddDir = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'

$logDir = Join-Path $env:ProgramData 'Dual Display'
$logFile = Join-Path $logDir 'vdd-install.log'
function Write-Log([string]$Message) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Message"
    Write-Host $line
    try {
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        Add-Content -LiteralPath $logFile -Value $line -Encoding UTF8
    }
    catch { }
}

try {
    Write-Log "Setting up the Extend virtual screen from: $VddDir"

    $driverDir = Join-Path $VddDir 'VirtualDisplayDriver'
    $inf       = Join-Path $driverDir 'MttVDD.inf'
    $cat       = Join-Path $driverDir 'MttVDD.cat'
    $xmlSource = Join-Path $driverDir 'vdd_settings.xml'
    $nefconw   = Join-Path $VddDir 'nefconw.exe'

    foreach ($f in @($inf, $cat, $nefconw)) {
        if (-not (Test-Path -LiteralPath $f)) {
            Write-Log "Virtual display driver file not found: $f - skipping Extend setup."
            exit 0
        }
    }

    # Remove ALL existing Root\MttVDD device nodes first so re-running the installer upgrades cleanly
    # instead of stacking duplicate Virtual Display Driver instances (ROOT\DISPLAY\0000, 0001, 0002...),
    # which collide on MttVDDGroup and prevent Windows Display Settings from extending.
    Write-Log "Removing any existing Virtual Display Driver device nodes..."
    & $nefconw --remove-device-node --hardware-id "Root\MttVDD" --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
    Write-Log "nefconw --remove-device-node exit code: $LASTEXITCODE"

    # Belt-and-suspenders cleanup for any leftover ROOT\DISPLAY\* Virtual Display Driver nodes.
    try {
        $leftover = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.InstanceId -like 'ROOT\DISPLAY\*' -and $_.FriendlyName -like '*Virtual Display*' }
        foreach ($dev in $leftover) {
            Write-Log "Removing leftover virtual display device: $($dev.InstanceId) ($($dev.FriendlyName))"
            & pnputil.exe /remove-device $dev.InstanceId 2>&1 | ForEach-Object { Write-Log "  pnputil: $_" }
        }
    }
    catch {
        Write-Log "Leftover device check skipped: $($_.Exception.Message)"
    }

    Start-Sleep -Seconds 1

    # Stage vdd_settings.xml where MttVDD.dll reads it (C:\VirtualDisplayDriver\vdd_settings.xml)
    # if the user hasn't already customized one.
    if (Test-Path -LiteralPath $xmlSource) {
        $confDir = 'C:\VirtualDisplayDriver'
        $confXml = Join-Path $confDir 'vdd_settings.xml'
        try {
            New-Item -ItemType Directory -Path $confDir -Force | Out-Null
            if (-not (Test-Path -LiteralPath $confXml)) {
                Copy-Item -LiteralPath $xmlSource -Destination $confXml -Force
                Write-Log "Installed default driver settings to $confXml"
            }
            else {
                Write-Log "Keeping existing driver settings at $confXml"
            }
        }
        catch {
            Write-Log "Could not stage vdd_settings.xml (continuing anyway): $($_.Exception.Message)"
        }
    }

    # Trust the driver's SignPath publisher certificate so the signed driver installs silently,
    # without an interactive "Would you like to install this device software?" prompt.
    Write-Log "Trusting the driver's signing certificate(s)..."
    try {
        $certs = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2Collection
        $certs.Import([System.IO.File]::ReadAllBytes($cat))
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'LocalMachine')
        $store.Open('ReadWrite')
        foreach ($cert in $certs) {
            Write-Log "  - $($cert.Subject) [$($cert.Thumbprint)]"
            $store.Add($cert)
        }
        $store.Close()
    }
    catch {
        Write-Log "Could not pre-trust the signing certificate (continuing anyway): $($_.Exception.Message)"
    }

    # Create a single clean ROOT-enumerated device node and install the driver.
    Write-Log "Installing the virtual display driver (hardware id Root\MttVDD)..."
    & $nefconw install $inf "Root\MttVDD"
    $code = $LASTEXITCODE
    Write-Log "nefconw install exit code: $code"

    Start-Sleep -Seconds 2
    try {
        $adapters = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
            ForEach-Object { "$($_.Status) | $($_.FriendlyName) | $($_.InstanceId)" }
        Write-Log "Display adapters after install:"
        foreach ($line in $adapters) { Write-Log "  $line" }
    }
    catch { }
}
catch {
    Write-Log "Extend virtual screen setup failed (this is non-fatal): $($_.Exception.Message)"
}

# The Extend driver is optional - never fail or roll back the app install.
exit 0
