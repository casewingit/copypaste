#Requires -Version 5.1
# Windows용 Copypaste.exe, 포터블 zip, 설치 프로그램(Inno Setup)을 빌드한다.
param(
    [switch]$SkipInstaller,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Version = (Get-Content (Join-Path $RepoRoot "VERSION") -Raw).Trim()
$NumericVersion = ($Version -split '-')[0]
$BuildOut = Join-Path $RepoRoot "build\windows"
$DistDir = Join-Path $RepoRoot "dist"

Write-Host "Building Copypaste for Windows ($Version)..."

if (Test-Path $BuildOut) {
    Remove-Item -Recurse -Force $BuildOut
}
New-Item -ItemType Directory -Force -Path $BuildOut | Out-Null
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

# 1. Build Copypaste.exe (.NET Framework 4.8, AnyCPU)
$Proj = Join-Path $PSScriptRoot "Copypaste\Copypaste.csproj"
& dotnet build $Proj `
    -c Release `
    -o $BuildOut `
    "/p:Version=$Version" `
    "/p:FileVersion=$NumericVersion.0" `
    "/p:InformationalVersion=$Version" `
    "/p:DebugType=none" `
    "/p:DebugSymbols=false"

if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$ExePath = Join-Path $BuildOut "Copypaste.exe"
if (-not (Test-Path $ExePath)) {
    throw "Expected output not found: $ExePath"
}

# 2. Run automated tests
if (-not $SkipTests) {
    Write-Host "Running Copypaste.Tests..."
    $TestProj = Join-Path $PSScriptRoot "Copypaste.Tests\Copypaste.Tests.csproj"
    & dotnet run --project $TestProj -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "Copypaste.Tests failed with exit code $LASTEXITCODE"
    }
}

# 3. Create portable zip: dist/Copypaste-<version>-windows.zip
$ZipPath = Join-Path $DistDir "Copypaste-$Version-windows.zip"
if (Test-Path $ZipPath) {
    Remove-Item -Force $ZipPath
}
Compress-Archive -Path $ExePath -DestinationPath $ZipPath -CompressionLevel Optimal
Write-Host "Created portable zip: $ZipPath"

# 4. Build Inno Setup installer: dist/Copypaste-<version>-windows-setup.exe
if (-not $SkipInstaller) {
    $Iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $Iscc) {
        $Candidate = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        if (Test-Path $Candidate) { $Iscc = $Candidate }
    }
    if ($Iscc) {
        $IssPath = Join-Path $PSScriptRoot "installer.iss"
        & $Iscc "/DMyAppVersion=$Version" $IssPath
        if ($LASTEXITCODE -ne 0) {
            throw "ISCC failed with exit code $LASTEXITCODE"
        }
        $SetupPath = Join-Path $DistDir "Copypaste-$Version-windows-setup.exe"
        Write-Host "Created installer: $SetupPath"
    } else {
        Write-Warning "Inno Setup (iscc) not found; skipping installer generation."
    }
}

Write-Host "Windows build complete."
Get-ChildItem $DistDir -Filter "Copypaste-$Version-windows*" | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "  $($_.Name)  $hash"
}
