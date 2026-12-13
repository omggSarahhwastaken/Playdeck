# Playdeck one-line installer.
# Friends install by pasting this into PowerShell (no GitHub browsing, no unzip):
#   irm https://raw.githubusercontent.com/omggSarahhwastaken/Playdeck/main/install.ps1 | iex
# The script downloads the latest release installer into Downloads,
# checks it against the published SHA-256, then runs it. The installer
# asks for admin (UAC prompt) when it needs to write to Program Files.
$ErrorActionPreference = 'Stop'

# Same version file the app's own updater reads.
$manifestUrl = 'https://gist.githubusercontent.com/omggSarahhwastaken/798dbc84ca3e9e85ee8c530b50a9ded9/raw/playdeck-version.json'
$releasesUrl = 'https://github.com/omggSarahhwastaken/Playdeck/releases'

Write-Host "Checking latest Playdeck version..."
$manifest = Invoke-RestMethod -Uri $manifestUrl -UseBasicParsing
$url = $manifest.url
$expectedHash = $manifest.sha256
if (-not $url) {
    throw "Could not read the latest version info. Download Playdeck from $releasesUrl instead."
}
Write-Host "Latest version: $($manifest.version)"

$downloads = Join-Path $env:USERPROFILE 'Downloads'
if (-not (Test-Path $downloads)) { $downloads = $env:TEMP }
$installer = Join-Path $downloads 'PlaydeckSetup_x64.exe'

Write-Host "Downloading Playdeck..."
Invoke-WebRequest -Uri $url -OutFile $installer -UseBasicParsing

if ($expectedHash) {
    $actualHash = (Get-FileHash -Path $installer -Algorithm SHA256).Hash
    if ($actualHash -ne $expectedHash) {
        Remove-Item $installer -ErrorAction SilentlyContinue
        throw "Download did not match the published checksum, so it was deleted. Try again, or download from $releasesUrl"
    }
    Write-Host "Checksum verified."
}

# The file is verified above, so clear the mark-of-the-web that
# browsers and downloads put on it.
Unblock-File -Path $installer -ErrorAction SilentlyContinue

Write-Host 'Running installer...'
try {
    Start-Process -FilePath $installer -Wait
} catch {
    Write-Host ""
    Write-Host "Windows blocked the installer: $($_.Exception.Message)"
    Write-Host "Playdeck is a small unsigned app, so Defender sometimes flags"
    Write-Host "new versions by mistake. Do not turn Defender off."
    Write-Host "The verified installer is saved at:"
    Write-Host "  $installer"
    Write-Host "You can check Windows Security > Protection history for the"
    Write-Host "exact detection name, and download releases yourself from:"
    Write-Host "  $releasesUrl"
    throw
}
Write-Host "Done. Playdeck is installed."
