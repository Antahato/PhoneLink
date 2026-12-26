param(
    [string]$Version = "1.0.0",
    [string]$Notes = "PhoneLink release",
    [switch]$Publish
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$relDir = Join-Path $root "dist\release"
$winDist = Join-Path $root "dist\windows"

Write-Host "=== PhoneLink Release Builder v$Version ===" -ForegroundColor Cyan

Get-Process -Name "PhoneLink" -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

Write-Host "[1/4] Building Windows WPF App (Release)..." -ForegroundColor Yellow
dotnet build "$root\windows\PhoneLink.Windows.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw "Windows build failed" }

Write-Host "[2/4] Running Automated Tests..." -ForegroundColor Yellow
dotnet run --project "$root\windows-tests\PhoneLink.Tests.csproj"
if ($LASTEXITCODE -ne 0) { throw "Windows tests failed" }

New-Item -ItemType Directory -Force -Path $winDist, $relDir | Out-Null
Copy-Item "$root\windows\bin\Release\net10.0-windows\*" $winDist -Recurse -Force

$winZip = Join-Path $relDir "PhoneLink-windows.zip"
if (Test-Path $winZip) { Remove-Item $winZip -Force }
Compress-Archive -Path "$winDist\*" -DestinationPath $winZip -Force
Write-Host "Created $winZip" -ForegroundColor Green

Write-Host "[3/4] Building Signed Android Release APK..." -ForegroundColor Yellow
Push-Location "$root\android"
try {
    .\gradlew.bat assembleRelease --no-daemon
    if ($LASTEXITCODE -ne 0) { throw "Android release build failed" }
} finally {
    Pop-Location
}

$apkSrc = Join-Path $root "android\app\build\outputs\apk\release\app-release.apk"
if (-not (Test-Path $apkSrc)) { throw "Signed APK not found at $apkSrc" }

$apkRel = Join-Path $relDir "PhoneLink-android.apk"
$apkDist = Join-Path $root "dist\PhoneLink-release.apk"
Copy-Item $apkSrc $apkRel -Force
Copy-Item $apkSrc $apkDist -Force
Write-Host "Created $apkRel" -ForegroundColor Green

if ($Publish) {
    Write-Host "[4/4] Publishing v$Version to GitHub Releases (Antahato/PhoneLink)..." -ForegroundColor Yellow
    $gh = "C:\Users\glaz1\.gemini\config\plugins\github\skills\github\scripts\gh.cmd"
    $env:PSModulePath = ""
    & $gh release create "v$Version" $winZip $apkRel -R Antahato/PhoneLink --title "PhoneLink v$Version" --notes $Notes
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
    Write-Host "Published v$Version!" -ForegroundColor Green
} else {
    Write-Host "[4/4] Done (local package only). Pass -Publish to upload to GitHub Releases." -ForegroundColor Cyan
}
