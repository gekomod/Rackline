<#
  Builds the Rackline Android app (APK) into artifacts\Rackline-Mobile-<version>.apk.

  Signing: set RACKLINE_KEYSTORE (path to a .keystore/.jks), RACKLINE_KEYSTORE_PASS and optionally RACKLINE_KEY_ALIAS
  (default "rackline"). Without them the APK is signed with the debug key — fine for testing, not for distribution.
  The keystore never goes into the repository.

  Android SDK / JDK 21: by default %LOCALAPPDATA%\Android\Sdk and %LOCALAPPDATA%\Android\openjdk (override with ANDROID_HOME
  and RACKLINE_JDK); the first run installs them:
    .\build-android.ps1 -InstallDependencies
#>
param(
    [switch]$InstallDependencies,
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $PSScriptRoot "Rackline.Mobile\Rackline.Mobile.csproj"
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk" }
# The Android build needs JDK 21: prefer the one InstallAndroidDependencies puts next to the SDK, since JAVA_HOME is often newer.
$localJdk = Join-Path $env:LOCALAPPDATA "Android\openjdk"
$jdk = if ($env:RACKLINE_JDK) { $env:RACKLINE_JDK } elseif ((Test-Path $localJdk) -or -not $env:JAVA_HOME) { $localJdk } else { $env:JAVA_HOME }
$common = @("-f", "net10.0-android", "-p:AndroidSdkDirectory=$sdk", "-p:JavaSdkDirectory=$jdk")

if ($InstallDependencies) {
    dotnet build $project @common -t:InstallAndroidDependencies -p:AcceptAndroidSDKLicenses=true
    if ($LASTEXITCODE -ne 0) { throw "Installing the Android SDK failed." }
}

[xml]$props = Get-Content (Join-Path $root "Directory.Build.props")
$version = $props.Project.PropertyGroup.RacklineVersion

$sign = @()
if ($env:RACKLINE_KEYSTORE) {
    if (-not $env:RACKLINE_KEYSTORE_PASS) { throw "RACKLINE_KEYSTORE is set but RACKLINE_KEYSTORE_PASS is not." }
    $alias = if ($env:RACKLINE_KEY_ALIAS) { $env:RACKLINE_KEY_ALIAS } else { "rackline" }
    $sign = @("-p:AndroidKeyStore=true", "-p:AndroidSigningKeyStore=$env:RACKLINE_KEYSTORE", "-p:AndroidSigningKeyAlias=$alias",
              "-p:AndroidSigningKeyPass=env:RACKLINE_KEYSTORE_PASS", "-p:AndroidSigningStorePass=env:RACKLINE_KEYSTORE_PASS")
} else {
    Write-Warning "RACKLINE_KEYSTORE not set: the APK is signed with the debug key (testing only)."
}

$out = Join-Path $PSScriptRoot "Rackline.Mobile\bin\publish"
dotnet publish $project @common -c $Configuration -p:AndroidPackageFormat=apk -o $out @sign
if ($LASTEXITCODE -ne 0) { throw "The Android build failed." }

$apk = Get-ChildItem $out -Filter "*-Signed.apk" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $apk) { throw "No signed APK in $out." }
$artifacts = Join-Path $root "artifacts"
New-Item -ItemType Directory -Force $artifacts | Out-Null
$target = Join-Path $artifacts "Rackline-Mobile-$version.apk"
Copy-Item $apk.FullName $target -Force
Write-Host "APK: $target"
