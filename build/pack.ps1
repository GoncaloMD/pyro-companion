# Packs Pyro Companion for Windows with Velopack (M7): Setup.exe, a full package and a delta from the previous release.
#
#   .\build\pack.ps1 -Version 0.1.5            the alpha (the default): sign-in and links on http://localhost:5173, updates from Releases\
#   .\build\pack.ps1 -Version 1.0.0 -Public    a release: pyroledger.com, updates from GitHub releases
# (Until 2026-12-04 the alpha needed -Dev and a release was the default: alphas 0.1.0-0.1.5 were packed without it and
# look for updates on GitHub. -Dev is still accepted and changes nothing.)
#
# Output: Releases\ (git-ignored). Packing again with a higher version in the same folder adds a delta. To publish an
# alpha (the user's call): vpk upload github --repoUrl https://github.com/GoncaloMD/pyro-companion --publish
#   --pre --releaseName "Pyro Companion <version>" --tag v<version> --token <a GitHub token> -o Releases
# Needs: the .NET 10 SDK and vpk (dotnet tool install -g vpk --version 1.2.161).
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Channel = "win",
    # A public release: pyroledger.com and GitHub releases. Without it, the dev flag (build/DevSite.props): the dev
    # server for sign-in / links, this repo's Releases folder for updates
    [switch]$Public,
    [switch]$Dev,
    [string]$SiteOrigin = "http://localhost:5173"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root "publish\app"
$releases = Join-Path $root "Releases"

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }

# The App, self-contained for win-x64 (vpk defaults to x86 without --runtime: spike 6)
$devProps = if (-not $Public) { @("-p:PyroDevSiteOrigin=$SiteOrigin", "-p:PyroDevUpdateUrl=$releases") } else { @() }
dotnet publish (Join-Path $root "src\Companion.App\Companion.App.csproj") -c Release -r win-x64 --self-contained `
    -p:Version=$Version @devProps -o $publish
if ($LASTEXITCODE -ne 0) { throw "publishing the App failed" }

# The MTGO agent in its own folder: self-contained too, so its libraries never meet the App's
dotnet publish (Join-Path $root "src\Companion.MtgoAgent\Companion.MtgoAgent.csproj") -c Release -r win-x64 --self-contained `
    -p:Version=$Version -o (Join-Path $publish "agent")
if ($LASTEXITCODE -ne 0) { throw "publishing the agent failed" }

vpk pack --packId PyroCompanion --packVersion $Version --packTitle "Pyro Companion" --packAuthors "Pyro Ledger" `
    --packDir $publish --mainExe PyroCompanion.exe --icon (Join-Path $root "src\Companion.App\Assets\icon.ico") `
    --runtime win-x64 --channel $Channel --outputDir $releases
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed" }

Get-ChildItem $releases | Where-Object { $_.Name -like "*$Version*" -or $_.Name -like "*Setup*" } |
    Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
