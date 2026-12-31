#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the complete All-In-One Haven Sovereign Full-Stack AI Suite packages via BarrerPack:
      - Publishes self-contained single-file haven-server-cs (win-x64 & linux-x64)
      - Stages haven-cpp (haven-server.exe + haven-cli.exe + haven-bake.exe)
      - Stages haven-diffusion (haven-diff-server.exe + haven-diff-cli.exe)
      - Stages haven-voice (haven-voice-server.exe + haven-voice-cli.exe)
      - Bundles required LLVM-MinGW UCRT DLLs (libc++.dll, libunwind.dll, libomp.dll)
      - Packs NativeAOT Windows Installer (HavenSuite-Setup-v<Version>-win-x64.exe) via BarrerPack
      - Packs pure-C# Linux Debian (.deb) & portable (.tar.gz) packages via BarrerPack
      - Generates SHA256SUMS.txt
#>
[CmdletBinding()]
param(
    [string]$Version = "2.1.3",
    [string]$HavenCppDir = "C:\Users\admin\source\haven-cpp",
    [string]$HavenDiffDir = "C:\Users\admin\source\haven-diffusion-cpp",
    [string]$HavenVoiceDir = "C:\Users\admin\source\haven-voice-cpp",
    [string]$BarrerPackDir = $(if ($env:BARRERPACK_DIR) { $env:BARRERPACK_DIR } else { "C:\Users\admin\source\barrerpack" }),
    [ValidateSet("fast", "balanced", "max")]
    [string]$Compression = "balanced",
    [switch]$SkipPublish,
    [switch]$SkipLinux
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$StageWin = Join-Path $RepoRoot "build\suite-stage\win-x64"
$StageLin = Join-Path $RepoRoot "build\suite-stage\linux-x64"
$BinDir   = Join-Path $StageWin "bin"
$OutDir   = Join-Path $RepoRoot "build\dist"
$Manifest = Join-Path $PSScriptRoot "barrerpack.json"
$Helper   = Join-Path $BarrerPackDir "Invoke-BarrerPack.ps1"
$IconPath = Join-Path $PSScriptRoot "haven-suite.ico"
$cleanVer = $Version -replace '^v', ''
$numericVer = $cleanVer -replace '-.*$', ''

if (-not (Test-Path $Helper)) { throw "BarrerPack helper not found at: $Helper" }

function Info($m) { Write-Host "[haven-suite-build] $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[haven-suite-build] $m" -ForegroundColor Green }

function Scrub-Stage([string]$stageDir) {
    foreach ($trash in @(
        "wwwroot\uploads", "build", "Plugins", "web.config", "aspnetcorev2_inprocess.dll",
        "config.json", "appsettings.json", "appsettings.Development.json",
        "google_oauth_tokens.json", "google_oauth_config.json", ".haven_master.key"
    )) {
        $tPath = Join-Path $stageDir $trash
        if (Test-Path $tPath) { Remove-Item $tPath -Recurse -Force }
    }
    Get-ChildItem -Path $stageDir -Force -Include "*.db", "*.db-*", "*.pdb", "*.hmb", "*client_secret*.json", ".haven_master.key" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
}

function Stage-SharedAssets([string]$stageDir) {
    $pluginsSrc = Join-Path $RepoRoot "Plugins"
    if (Test-Path $pluginsSrc) {
        $pluginsDst = Join-Path $stageDir "plugins"
        foreach ($pDir in @("core-tools", "example-http")) {
            $manifestFile = Join-Path $pluginsSrc "$pDir\plugin.json"
            if (Test-Path $manifestFile) {
                $dstDir = Join-Path $pluginsDst $pDir
                New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
                Copy-Item $manifestFile $dstDir -Force
            }
        }
    }
    $scriptsDst = Join-Path $stageDir "scripts"
    New-Item -ItemType Directory -Force -Path $scriptsDst | Out-Null
    Copy-Item (Join-Path $RepoRoot "scripts\haven-stack.ps1") $scriptsDst -Force
    $waSrc = Join-Path $RepoRoot "scripts\whatsapp-bridge"
    if (Test-Path $waSrc) {
        $waDst = Join-Path $scriptsDst "whatsapp-bridge"
        New-Item -ItemType Directory -Force -Path $waDst | Out-Null
        foreach ($wf in @("index.js", "package.json", "README.md")) {
            $wp = Join-Path $waSrc $wf
            if (Test-Path $wp) { Copy-Item $wp $waDst -Force }
        }
    }
    foreach ($doc in @("LICENSE", "COMMERCIAL_LICENSE.md", "RESELL_COMMERCIAL_LICENSE.md")) {
        $dp = Join-Path $RepoRoot $doc
        if (Test-Path $dp) { Copy-Item $dp $stageDir -Force }
    }
    Copy-Item (Join-Path $PSScriptRoot "INSTALLER_LICENSE.txt") $stageDir -Force
}

function Assert-CleanStage([string]$stageDir) {
    $forbidden = Get-ChildItem -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue | Where-Object {
        $_.FullName -match 'wwwroot[\\/]uploads' -or
        $_.FullName -match 'whatsapp-bridge[\\/](auth_state|node_modules)' -or
        $_.Name -match '\.(db|db-wal|db-shm|hmb)$' -or
        $_.Name -eq '.haven_master.key' -or
        $_.Name -match '^(config|appsettings|appsettings\.Development|google_oauth.*|.*client_secret.*)\.json$'
    }
    if ($forbidden) {
        throw "SECURITY GATE FAILED — private/dev files found in ${stageDir}: $($forbidden.FullName -join ', ')"
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$artifacts = @()

# 1. Clean & publish self-contained single-file haven-server-cs.exe (win-x64)
if (-not $SkipPublish -or -not (Test-Path (Join-Path $StageWin "haven-server-cs.exe"))) {
    if (Test-Path $StageWin) { Remove-Item $StageWin -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $StageWin, $BinDir, (Join-Path $StageWin "scripts"), (Join-Path $StageWin "data") | Out-Null
    Info "Publishing self-contained single-file haven-server-cs.exe (win-x64)..."
    dotnet publish (Join-Path $RepoRoot "haven-server-cs.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:AssemblyVersion=$numericVer -p:FileVersion=$numericVer -p:InformationalVersion="v$cleanVer" `
        -o $StageWin --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (win-x64) failed" }
} else {
    New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
}
Scrub-Stage $StageWin

# 2. Stage haven-cpp binaries & featherlight UI
$havenSrv = Join-Path $HavenCppDir "build\haven-server.exe"
if (-not (Test-Path $havenSrv)) { throw "Missing $havenSrv — build haven-cpp first." }
Info "Staging haven-cpp binaries..."
Copy-Item $havenSrv $BinDir -Force
foreach ($extra in @("haven-cli.exe", "haven-bake.exe")) {
    $ep = Join-Path $HavenCppDir "build\$extra"
    if (Test-Path $ep) { Copy-Item $ep $BinDir -Force }
}
$cppModulesSrc = Join-Path $HavenCppDir "build\modules"
if (Test-Path $cppModulesSrc) {
    foreach ($sub in @("arch", "backend", "cap")) {
        $subSrc = Join-Path $cppModulesSrc $sub
        if (Test-Path $subSrc) {
            $subDst = Join-Path $BinDir "modules\$sub"
            New-Item -ItemType Directory -Force -Path $subDst | Out-Null
            Get-ChildItem -Path $subSrc -Filter "*.dll" -File | ForEach-Object { Copy-Item $_.FullName $subDst -Force }
        }
    }
}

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

# 3. Stage haven-diffusion & haven-voice binaries
$diffSrv = Join-Path $HavenDiffDir "build\haven-diff-server.exe"
if (-not (Test-Path $diffSrv)) { throw "Missing $diffSrv — build haven-diffusion-cpp first." }
Info "Staging haven-diffusion binaries..."
Copy-Item $diffSrv $BinDir -Force
$diffCli = Join-Path $HavenDiffDir "build\haven-diff-cli.exe"
if (Test-Path $diffCli) { Copy-Item $diffCli $BinDir -Force }

$voiceSrv = Join-Path $HavenVoiceDir "build\haven-voice-server.exe"
if (Test-Path $voiceSrv) {
    Info "Staging haven-voice binaries..."
    Copy-Item $voiceSrv $BinDir -Force
    $voiceCli = Join-Path $HavenVoiceDir "build\haven-voice-cli.exe"
    if (Test-Path $voiceCli) { Copy-Item $voiceCli $BinDir -Force }
}

# 4. Bundle required LLVM-MinGW UCRT DLLs
Info "Bundling LLVM-MinGW UCRT runtime DLLs..."
foreach ($dll in @("libc++.dll", "libunwind.dll", "libomp.dll")) {
    $srcDll = ($env:PATH -split ';') | ForEach-Object { if ($_) { Join-Path $_ $dll } } | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $srcDll) { throw "Required runtime DLL not found in PATH: $dll" }
    Copy-Item $srcDll $BinDir -Force
}

# 5. Stage launchers, shared plugins, icon, licenses, and run security gate
Stage-SharedAssets $StageWin
Copy-Item (Join-Path $PSScriptRoot "Start_Haven_Suite.bat") $StageWin -Force
Copy-Item (Join-Path $PSScriptRoot "Stop_Haven_Suite.bat") $StageWin -Force
Copy-Item $IconPath $StageWin -Force
Assert-CleanStage $StageWin

# 6. Build NativeAOT Windows Installer via BarrerPack
$setupExe = Join-Path $OutDir "HavenSuite-Setup-v$cleanVer-win-x64.exe"
Info "Building NativeAOT Windows Installer via BarrerPack..."
& $Helper -Target win -ManifestPath $Manifest -InputDir $StageWin -OutputPath $setupExe -Version $cleanVer -IconPath $IconPath -Compression $Compression -InspectAfterBuild
$artifacts += $setupExe

# 7. Publish Linux x64 & pack pure-C# .deb + .tar.gz via BarrerPack (zero WSL/dpkg-deb required)
if (-not $SkipLinux) {
    if (-not $SkipPublish -or -not (Test-Path (Join-Path $StageLin "haven-server-cs"))) {
        if (Test-Path $StageLin) { Remove-Item $StageLin -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $StageLin | Out-Null
        Info "Publishing self-contained single-file haven-server-cs (linux-x64)..."
        dotnet publish (Join-Path $RepoRoot "haven-server-cs.csproj") `
            -c Release -r linux-x64 --self-contained true `
            -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
            -p:AssemblyVersion=$numericVer -p:FileVersion=$numericVer -p:InformationalVersion="v$cleanVer" `
            -o $StageLin --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish (linux-x64) failed" }
    }
    Scrub-Stage $StageLin
    Stage-SharedAssets $StageLin
    Assert-CleanStage $StageLin

    $debPath = Join-Path $OutDir "haven-suite_${cleanVer}_amd64.deb"
    $tarPath = Join-Path $OutDir "HavenSuite-v$cleanVer-linux-x64.tar.gz"
    Info "Building Debian (.deb) & portable (.tar.gz) packages via BarrerPack..."
    & $Helper -Target deb -ManifestPath $Manifest -InputDir $StageLin -OutputPath $debPath -Version $cleanVer -Arch amd64 -InspectAfterBuild
    & $Helper -Target targz -ManifestPath $Manifest -InputDir $StageLin -OutputPath $tarPath -Version $cleanVer -TarRoot "haven-suite-$cleanVer"
    $artifacts += @($debPath, $tarPath)
}

# 8. Generate SHA256SUMS.txt
$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
$lines = foreach ($artifact in $artifacts) {
    $hash = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $artifact)"
}
Set-Content -Path $sumsPath -Value $lines -Encoding ASCII

Ok "============================================================="
Ok "Haven AI Suite BarrerPack Build Complete!"
foreach ($a in $artifacts) {
    Ok "  $(Split-Path -Leaf $a) : $([math]::Round((Get-Item $a).Length / 1MB, 2)) MB"
}
Ok "  Checksums : $sumsPath"
Ok "============================================================="
