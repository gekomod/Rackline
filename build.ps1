<#
.SYNOPSIS
  Builds Rackline and its Windows installers.

.DESCRIPTION
  1. Publishes the WPF app as a self-contained, single-file win-x64 executable
     (target machines do not need .NET installed) into artifacts\publish.
  2. Builds the graphical installer (design "Instalator aplikacji · 6 kroków"):
       artifacts\Rackline-Setup-3.2.0.exe   ← for people (wizard, uninstaller in "Apps & features")
  3. Builds the WiX v5 MSI for unattended deployment (GPO / Intune):
       artifacts\installer\Rackline-<version>-x64-pl-PL.msi and ...-en-US.msi (MSI wizard language)
  4. Builds Rackline Server (3.18) into artifacts\server:
       Rackline-Server-Setup-<version>.exe       ← same wizard as the app's (also /quiet for scripts)
       RacklineServer-<version>-x64-<culture>.msi ← GPO / Intune
       rackline-server_<version>_amd64.deb / _arm64.deb, rackline-server-<version>-linux-x64.tar.gz / -arm64.tar.gz
       (Docker image: packaging\docker\Dockerfile over artifacts\server\linux-x64)
     -ServerOnly builds just this part, -SkipServer leaves it out. The Linux packages need Python 3.

  Requirements: .NET 8 SDK. WiX and libraries are restored from NuGet; the setup targets
  .NET Framework 4.8 (built into Windows 10/11) via reference assemblies from NuGet.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\build.ps1
#>
param(
    [string]$Configuration = 'Release',
    [switch]$SkipInstaller,
    [switch]$SkipMsi,
    [switch]$SkipServer,
    [switch]$ServerOnly
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publishDir = Join-Path $root 'artifacts\publish'
$setupProj = Join-Path $root 'installer\setup\RacklineSetup.csproj'
# Version: single source in Directory.Build.props (bump it with every release).
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.RacklineVersion
Write-Host "Rackline $version" -ForegroundColor Cyan

function Build-RacklineServer {
    $serverDir = Join-Path $root 'artifacts\server'
    $serverProj = Join-Path $root 'src\Rackline.Server\Rackline.Server.csproj'
    foreach ($rid in 'win-x64', 'linux-x64', 'linux-arm64') {
        Write-Host "==> Publikowanie Rackline Server ($rid)…" -ForegroundColor Cyan
        $out = Join-Path $serverDir $rid
        if (Test-Path $out) { Remove-Item -Recurse -Force $out }
        dotnet publish $serverProj -c $Configuration -r $rid --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $out -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Publikacja serwera ($rid) nie powiodła się." }
    }

    Write-Host '==> Budowanie instalatora Rackline-Server-Setup.exe…' -ForegroundColor Cyan
    $uninst = Join-Path $serverDir 'uninstaller'
    if (Test-Path $uninst) { Remove-Item -Recurse -Force $uninst }
    dotnet build $setupProj -c $Configuration -p:Server=true -p:Payload=false --no-incremental -o $uninst -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Budowanie dezinstalatora serwera nie powiodło się.' }
    $setupOut = Join-Path $serverDir 'setup-build'
    if (Test-Path $setupOut) { Remove-Item -Recurse -Force $setupOut }
    dotnet build $setupProj -c $Configuration -p:Server=true -p:Payload=true -p:ServerPayloadDir="$serverDir\win-x64" `
        -p:UninstallerPath="$uninst\Uninstall.exe" --no-incremental -o $setupOut -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Budowanie instalatora serwera nie powiodło się.' }
    $setup = Join-Path $serverDir "Rackline-Server-Setup-$version.exe"
    Copy-Item (Join-Path $setupOut 'Rackline-Server-Setup.exe') $setup -Force
    Write-Host "Gotowe: $setup" -ForegroundColor Green

    Write-Host '==> Budowanie MSI serwera…' -ForegroundColor Cyan
    dotnet build (Join-Path $root 'installer\server\RacklineServer.wixproj') -c $Configuration -p:ServerDir="$serverDir\win-x64" -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Budowanie MSI serwera nie powiodło się.' }
    foreach ($culture in 'pl-PL', 'en-US') {
        $built = Join-Path $serverDir "installer\$culture\RacklineServer-$version-x64.msi"
        if (-not (Test-Path $built)) { throw "Brak MSI serwera dla $culture." }
        Copy-Item $built (Join-Path $serverDir "RacklineServer-$version-x64-$culture.msi") -Force
    }

    $python = Get-Command python -ErrorAction SilentlyContinue
    if (-not $python) { Write-Warning 'Brak Pythona 3 — pomijam paczki .deb i tar.gz dla Linuksa.'; return }
    Write-Host '==> Paczki Linux (.deb, tar.gz)…' -ForegroundColor Cyan
    foreach ($pair in @(@('linux-x64', 'amd64'), @('linux-arm64', 'arm64'))) {
        & $python.Source (Join-Path $root 'packaging\linux\make-deb.py') (Join-Path $serverDir $pair[0]) $version $pair[1] $serverDir
        if ($LASTEXITCODE -ne 0) { throw "Paczka Linux ($($pair[1])) nie powiodła się." }
    }
    Write-Host "Gotowe: paczki serwera w $serverDir" -ForegroundColor Green
}

if ($ServerOnly) { Build-RacklineServer; return }

Write-Host '==> Publikowanie aplikacji (self-contained, win-x64)…' -ForegroundColor Cyan
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
dotnet publish (Join-Path $root 'src\Rackline\Rackline.csproj') `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none `
    -o $publishDir -nologo
if ($LASTEXITCODE -ne 0) { throw 'Publikacja nie powiodła się.' }

if ($SkipInstaller) { Write-Host "Gotowe: $publishDir\Rackline.exe" -ForegroundColor Green; return }

Write-Host '==> Budowanie dezinstalatora…' -ForegroundColor Cyan
$uninstDir = Join-Path $root 'artifacts\uninstaller'
if (Test-Path $uninstDir) { Remove-Item -Recurse -Force $uninstDir }
dotnet build $setupProj -c $Configuration -p:Payload=false --no-incremental -o $uninstDir -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie dezinstalatora nie powiodło się.' }

Write-Host '==> Budowanie instalatora Rackline-Setup.exe…' -ForegroundColor Cyan
$setupOut = Join-Path $root 'artifacts\setup-build'
if (Test-Path $setupOut) { Remove-Item -Recurse -Force $setupOut }
dotnet build $setupProj -c $Configuration -p:Payload=true -p:PayloadDir="$publishDir" -p:UninstallerPath="$uninstDir\Uninstall.exe" --no-incremental -o $setupOut -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie instalatora nie powiodło się.' }
$setup = Join-Path $root "artifacts\Rackline-Setup-$version.exe"
Copy-Item (Join-Path $setupOut 'Rackline-Setup.exe') $setup -Force
Write-Host "Gotowe: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)" -ForegroundColor Green

if ($SkipMsi) { return }

Write-Host '==> Budowanie instalatora MSI (WiX, wdrożenia GPO/Intune)…' -ForegroundColor Cyan
dotnet build (Join-Path $root 'installer\Rackline.Installer.wixproj') -c $Configuration -p:PublishDir="$publishDir" -nologo
if ($LASTEXITCODE -ne 0) { throw 'Budowanie instalatora MSI nie powiodło się.' }

$msiDir = Join-Path $root 'artifacts\installer'
foreach ($culture in 'pl-PL', 'en-US') {
    $built = Get-ChildItem (Join-Path $msiDir $culture) -Filter "Rackline-$version-x64.msi" | Select-Object -First 1
    if (-not $built) { throw "Brak MSI dla $culture." }
    $msi = Join-Path $msiDir "Rackline-$version-x64-$culture.msi"
    Copy-Item $built.FullName $msi -Force
    Write-Host "Gotowe: $msi ($([math]::Round((Get-Item $msi).Length / 1MB, 1)) MB)" -ForegroundColor Green
}

if (-not $SkipServer) { Build-RacklineServer }
