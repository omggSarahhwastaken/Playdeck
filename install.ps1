# Playdeck one-line installer.
# Friends install by pasting this into PowerShell (no GitHub browsing, no unzip):
#   irm https://raw.githubusercontent.com/omggSarahhwastaken/Playdeck/main/install.ps1 | iex
# The script downloads the latest release installer and runs it. The
# installer self-elevates (UAC prompt) when it needs to write to Program Files.
$ErrorActionPreference = 'Stop'
$url = 'https://github.com/omggSarahhwastaken/Playdeck/releases/latest/download/PlaydeckSetup_x64.exe'
$tmp = Join-Path $env:TEMP 'PlaydeckSetup_x64.exe'
Write-Host "Downloading Playdeck..."
Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
Write-Host 'Running installer...'
Start-Process -FilePath $tmp -Wait
Remove-Item $tmp -ErrorAction SilentlyContinue
Write-Host "Done. Playdeck is installed."
