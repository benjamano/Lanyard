# Turns one of GitHub's Windows machines into something like a venue PC, for the virtual kiosk: a
# full HD screen with no notices on it, a sound card, and a Postgres server for Lanyard. Run it with
# Windows PowerShell (Set-DisplayResolution isn't in PowerShell 7).
#
# Only for a machine that's thrown away afterwards, and it checks: it makes the machine trust a
# certificate made here, so that Windows will install the sound driver without asking anyone.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw "This changes which certificates Windows trusts, so it only runs on GitHub's own throwaway machines."
}

function Assert-LastExitCode([string] $doing) {
    if ($LASTEXITCODE -ne 0) { throw "$doing failed (exit code $LASTEXITCODE)." }
}

Write-Host '::group::Screen'
Set-DisplayResolution -Width 1920 -Height 1080 -Force
Start-Sleep -Seconds 2
Add-Type -AssemblyName System.Windows.Forms
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
Write-Host "The screen is $($bounds.Width)x$($bounds.Height)"
if ($bounds.Width -ne 1920 -or $bounds.Height -ne 1080) { throw 'The screen should be 1920x1080.' }

# On about a third of these machines, Windows opens a notice about its paging file when it starts, and
# the show can end up behind it. No venue PC would have it.
$notice = Get-Process SystemPropertiesPerformance -ErrorAction SilentlyContinue
if ($notice) {
    Stop-Process $notice
    Write-Host "Closed Windows' notice about its paging file"
}
Write-Host '::endgroup::'

# Scream is a sound card that exists only in software. Its publisher's certificate ran out in 2023,
# which makes Windows stop and ask on a screen nobody is looking at, so its catalogue is signed
# again with a certificate made here and trusted only by this machine.
Write-Host '::group::Sound card'
$work = Join-Path $env:RUNNER_TEMP 'scream'
Invoke-WebRequest https://github.com/duncanthrax/scream/releases/download/4.0/Scream4.0.zip -OutFile "$work.zip" -UseBasicParsing
if ((Get-FileHash "$work.zip" -Algorithm SHA256).Hash -ne 'FA33E25F9A46C61E4E0CD83362C51C3D2A45C6FE4091AAD7507E240E40F1A520') {
    throw "Scream4.0.zip isn't the file this was written for."
}
Expand-Archive "$work.zip" -DestinationPath $work
$driver = Join-Path $work 'Install\driver\x64'

$certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Lanyard virtual kiosk (this machine only)' -CertStoreLocation Cert:\CurrentUser\My -HashAlgorithm SHA256
Export-Certificate -Cert $certificate -FilePath "$work.cer" | Out-Null
Import-Certificate "$work.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
Import-Certificate "$work.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1
& $signtool.FullName sign /fd SHA256 /s My /sha1 $certificate.Thumbprint (Join-Path $driver 'scream.cat')
Assert-LastExitCode 'Signing the sound driver'
& (Join-Path $work 'Install\helpers\devcon-x64.exe') install (Join-Path $driver 'Scream.inf') '*Scream'
Assert-LastExitCode 'Installing the sound driver'

Start-Service audiosrv
for ($i = 0; $i -lt 30 -and -not (Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 1 }
$speakers = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue
if (-not $speakers) { throw "The sound card didn't appear." }
Write-Host "Playing through: $($speakers.FriendlyName -join ', ')"
Write-Host '::endgroup::'

Write-Host '::group::Postgres'
$postgres = (Get-Service postgresql* | Select-Object -First 1).Name
Set-Service $postgres -StartupType Manual
Start-Service $postgres
Write-Host "$postgres is $((Get-Service $postgres).Status)"
Write-Host '::endgroup::'
