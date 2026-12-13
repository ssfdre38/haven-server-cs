#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the complete All-In-One Haven Sovereign Full-Stack AI Suite Installer:
      - Publishes self-contained single-file haven-server-cs.exe
      - Stages haven-cpp (haven-server.exe + haven-cli.exe)
      - Stages haven-diffusion (haven-diff-server.exe + haven-diff-cli.exe)
      - Bundles required LLVM-MinGW UCRT DLLs (libc++.dll, libunwind.dll, libomp.dll)
      - Compiles HavenSuite-Setup-v<Version>-win-x64.exe via Inno Setup 6
      - Creates HavenSuite-v<Version>-win-x64-portable.zip & SHA256SUMS.txt
#>
[CmdletBinding()]
param(
    [string]$Version = "2.1.3",
    [string]$HavenCppDir = "C:\Users\admin\source\haven-cpp",
    [string]$HavenDiffDir = "C:\Users\admin\source\haven-diffusion-cpp",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$StageDir = Join-Path $RepoRoot "build\suite-stage\win-x64"
$BinDir   = Join-Path $StageDir "bin"
$OutDir   = Join-Path $RepoRoot "build\dist"
$cleanVer = $Version -replace '^v', ''
$numericVer = $cleanVer -replace '-.*$', ''

function Info($m) { Write-Host "[haven-suite-build] $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[haven-suite-build] $m" -ForegroundColor Green }

New-Item -ItemType Directory -Force -Path $StageDir, $BinDir, $OutDir, (Join-Path $StageDir "scripts"), (Join-Path $StageDir "data") | Out-Null

# 1. Clean & publish self-contained single-file haven-server-cs.exe
if (-not $SkipPublish -or -not (Test-Path (Join-Path $StageDir "haven-server-cs.exe"))) {
    if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $StageDir, $BinDir, $OutDir, (Join-Path $StageDir "scripts"), (Join-Path $StageDir "data") | Out-Null
    Info "Publishing self-contained single-file haven-server-cs.exe..."
    dotnet publish (Join-Path $RepoRoot "haven-server-cs.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:AssemblyVersion=$numericVer -p:FileVersion=$numericVer -p:InformationalVersion="v$cleanVer" `
        -o $StageDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}
# Scrub any dev artifacts / IIS shims / private uploads or secrets (hard security boundary)
foreach ($trash in @(
    "wwwroot\uploads", "build", "Plugins", "web.config", "aspnetcorev2_inprocess.dll",
    "config.json", "appsettings.json", "appsettings.Development.json",
    "google_oauth_tokens.json", "google_oauth_config.json", ".haven_master.key"
)) {
    $tPath = Join-Path $StageDir $trash
    if (Test-Path $tPath) { Remove-Item $tPath -Recurse -Force }
}
Get-ChildItem -Path $StageDir -Force -Include "*.db", "*.db-*", "*.pdb", "*.hmb", "*client_secret*.json", ".haven_master.key" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

# 2. Stage haven-cpp binaries & featherlight UI
$havenSrv = Join-Path $HavenCppDir "build\haven-server.exe"
$havenCli = Join-Path $HavenCppDir "build\haven-cli.exe"
if (-not (Test-Path $havenSrv)) { throw "Missing $havenSrv — build haven-cpp first." }
Info "Staging haven-cpp binaries..."
Copy-Item $havenSrv $BinDir -Force
if (Test-Path $havenCli) { Copy-Item $havenCli $BinDir -Force }

# Stage clean haven-cpp wwwroot UI files (excluding private vault/uploads)
$cppWwwSrc = Join-Path $HavenCppDir "wwwroot"
$cppWwwDst = Join-Path $BinDir "wwwroot"
if (Test-Path $cppWwwSrc) {
    New-Item -ItemType Directory -Force -Path $cppWwwDst | Out-Null
    foreach ($f in @("index.html", "gallery.html", "memories.html")) {
        $p = Join-Path $cppWwwSrc $f
        if (Test-Path $p) { Copy-Item $p $cppWwwDst -Force }
    }
    if (Test-Path (Join-Path $cppWwwSrc "assets")) {
        Copy-Item (Join-Path $cppWwwSrc "assets") $cppWwwDst -Recurse -Force
    }
}

# 3. Stage haven-diffusion binaries
$diffSrv = Join-Path $HavenDiffDir "build\haven-diff-server.exe"
$diffCli = Join-Path $HavenDiffDir "build\haven-diff-cli.exe"
if (-not (Test-Path $diffSrv)) { throw "Missing $diffSrv — build haven-diffusion-cpp first." }
Info "Staging haven-diffusion binaries..."
Copy-Item $diffSrv $BinDir -Force
if (Test-Path $diffCli) { Copy-Item $diffCli $BinDir -Force }

# 4. Bundle required LLVM-MinGW UCRT DLLs so clean Windows PCs need zero runtime installs
Info "Bundling LLVM-MinGW UCRT runtime DLLs..."
foreach ($dll in @("libc++.dll", "libunwind.dll", "libomp.dll")) {
    $srcDll = ($env:PATH -split ';') | ForEach-Object { if ($_) { Join-Path $_ $dll } } | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $srcDll) { throw "Required runtime DLL not found in PATH: $dll" }
    Copy-Item $srcDll $BinDir -Force
    Write-Host "  + $dll ($((Get-Item $srcDll).Length) bytes)"
}

# 5. Stage unified launchers, built-in plugin manifests, WhatsApp QR bridge script, icon, and license documents
$pluginsSrc = Join-Path $RepoRoot "Plugins"
if (Test-Path $pluginsSrc) {
    $pluginsDst = Join-Path $StageDir "plugins"
    foreach ($pDir in @("core-tools", "example-http")) {
        $manifest = Join-Path $pluginsSrc "$pDir\plugin.json"
        if (Test-Path $manifest) {
            $dstDir = Join-Path $pluginsDst $pDir
            New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
            Copy-Item $manifest $dstDir -Force
        }
    }
}
Copy-Item (Join-Path $RepoRoot "scripts\haven-stack.ps1") (Join-Path $StageDir "scripts\") -Force
$waSrc = Join-Path $RepoRoot "scripts\whatsapp-bridge"
if (Test-Path $waSrc) {
    $waDst = Join-Path $StageDir "scripts\whatsapp-bridge"
    New-Item -ItemType Directory -Force -Path $waDst | Out-Null
    foreach ($wf in @("index.js", "package.json", "README.md")) {
        $wp = Join-Path $waSrc $wf
        if (Test-Path $wp) { Copy-Item $wp $waDst -Force }
    }
}
Copy-Item (Join-Path $PSScriptRoot "Start_Haven_Suite.bat") $StageDir -Force
Copy-Item (Join-Path $PSScriptRoot "Stop_Haven_Suite.bat") $StageDir -Force
Copy-Item (Join-Path $PSScriptRoot "haven-suite.ico") $StageDir -Force
Copy-Item (Join-Path $PSScriptRoot "INSTALLER_LICENSE.txt") $StageDir -Force
Copy-Item (Join-Path $RepoRoot "LICENSE") $StageDir -Force
Copy-Item (Join-Path $RepoRoot "COMMERCIAL_LICENSE.md") $StageDir -Force
Copy-Item (Join-Path $RepoRoot "RESELL_COMMERCIAL_LICENSE.md") $StageDir -Force

# 5.5 Hard security hygiene gate before packaging
$forbidden = Get-ChildItem -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue | Where-Object {
    $_.FullName -match 'wwwroot\\uploads' -or
    $_.FullName -match 'whatsapp-bridge\\(auth_state|node_modules)' -or
    $_.Name -match '\.(db|db-wal|db-shm|hmb)$' -or
    $_.Name -eq '.haven_master.key' -or
    $_.Name -match '^(config|appsettings|appsettings\.Development|google_oauth.*|.*client_secret.*)\.json$'
}
if ($forbidden) {
    throw "SECURITY GATE FAILED — private/dev files found in staging dir: $($forbidden.FullName -join ', ')"
}

# 6. Build Portable ZIP
$zipPath = Join-Path $OutDir "HavenSuite-v$cleanVer-win-x64-portable.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Info "Creating portable archive -> $zipPath"
Compress-Archive -Path "$StageDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

# 7. Compile Inno Setup 6 Windows Installer (.exe)
$iscc = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found." }

Info "Compiling Windows Installer via Inno Setup 6..."
& $iscc "/DAppVersion=$cleanVer" "/DAppFileVersion=$numericVer" "/DStageDir=$StageDir" "/DOutDir=$OutDir" (Join-Path $PSScriptRoot "HavenSuite.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

# 8. Generate SHA256SUMS.txt
$setupExe = Join-Path $OutDir "HavenSuite-Setup-v$cleanVer-win-x64.exe"
$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
$lines = foreach ($artifact in @($setupExe, $zipPath)) {
    $hash = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $artifact)"
}
Set-Content -Path $sumsPath -Value $lines -Encoding ASCII

Ok "============================================================="
Ok "Haven AI Suite All-In-One Installer Build Complete!"
Ok "  Setup EXE : $setupExe ($(([math]::Round((Get-Item $setupExe).Length / 1MB, 2))) MB)"
Ok "  Portable  : $zipPath ($(([math]::Round((Get-Item $zipPath).Length / 1MB, 2))) MB)"
Ok "  Checksums : $sumsPath"
Ok "============================================================="
