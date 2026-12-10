#Requires -Version 5.1
<#
.SYNOPSIS
    Haven Sovereign Full-Stack AI Launcher & First-Run Bootstrapper (Windows)
    Unifies:
      1. haven-cpp          (haven-server.exe,      port 11436) — Bare-Metal LLM + Vision + 64-bit HMB
      2. haven-diffusion    (haven-diff-server.exe, port 1235)  — Clean-Room Diffusion + Multi-LoRA + ESRGAN
      3. haven-server-cs    (haven-server-cs.exe,   port 18799) — .NET 10 Control Plane (Web UI, RBAC, OAuth, Discord, MCP, Grid)

.EXAMPLE
    .\haven-stack.ps1                  # Attach to live daemons or launch missing ones
    .\haven-stack.ps1 -Status          # Print live 3-daemon health & model counts
    .\haven-stack.ps1 -BootstrapModels # Download default sovereign starter GGUF if missing
    .\haven-stack.ps1 -OpenBrowser     # Start stack and open Control Plane UI
    .\haven-stack.ps1 -Stop            # Gracefully stop Haven stack daemons
#>
[CmdletBinding()]
param(
    [switch]$Status,
    [switch]$Stop,
    [switch]$Restart,
    [switch]$BootstrapModels,
    [switch]$OpenBrowser,
    [int]$LlmPort = 11436,
    [int]$DiffusionPort = 1235,
    [int]$GatewayPort = 18799,
    [string]$HmbVault = ""
)

$ErrorActionPreference = "Stop"

function Info($msg) { Write-Host "[haven-stack] $msg" -ForegroundColor Cyan }
function Ok($msg)   { Write-Host "[haven-stack] $msg" -ForegroundColor Green }
function Warn($msg) { Write-Host "[haven-stack] $msg" -ForegroundColor Yellow }

function Test-HttpHealth([string]$Url) {
    try {
        $r = Invoke-WebRequest -Uri $Url -TimeoutSec 2 -UseBasicParsing
        if ($r.StatusCode -ge 200 -and $r.StatusCode -lt 300) { return $r.Content }
    } catch {}
    return $null
}

function Find-FirstPath([string[]]$Candidates) {
    foreach ($c in $Candidates) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and (Test-Path $c)) { return $c }
    }
    return $null
}

$UserHome = $env:USERPROFILE
$RepoRoot = Split-Path -Parent $PSScriptRoot

# Honor installer-written config.json settings if present
$ProbeHost = "127.0.0.1"
$CfgModelsDir = $null
$CfgDiffModelsDir = $null
$CfgDiffLorasDir = $null
$CfgPath = Join-Path $RepoRoot "config.json"
if (Test-Path $CfgPath) {
    try {
        $cfg = Get-Content -Path $CfgPath -Raw | ConvertFrom-Json
        if ($cfg.Host) {
            $h = ([string]$cfg.Host).Trim()
            if ($h -and $h -ne "0.0.0.0" -and $h -ne "*" -and $h -ne "any") { $ProbeHost = $h }
        }
        if ($cfg.Port -and -not $PSBoundParameters.ContainsKey('GatewayPort')) { $GatewayPort = [int]$cfg.Port }
        if ($cfg.HavenStack) {
            if ($cfg.HavenStack.DiffusionPort -and -not $PSBoundParameters.ContainsKey('DiffusionPort')) { $DiffusionPort = [int]$cfg.HavenStack.DiffusionPort }
            if ($cfg.HavenStack.LlmUrl -and -not $PSBoundParameters.ContainsKey('LlmPort')) {
                try { $u = [Uri]$cfg.HavenStack.LlmUrl; if ($u.Port -gt 0) { $LlmPort = $u.Port } } catch {}
            }
            if ([string]::IsNullOrWhiteSpace($HmbVault) -and $cfg.HavenStack.HmbVaultPath) { $HmbVault = [string]$cfg.HavenStack.HmbVaultPath }
            if ($cfg.HavenStack.ModelsDir)          { $CfgModelsDir     = [string]$cfg.HavenStack.ModelsDir }
            if ($cfg.HavenStack.DiffusionModelsDir) { $CfgDiffModelsDir = [string]$cfg.HavenStack.DiffusionModelsDir }
            if ($cfg.HavenStack.DiffusionLorasDir)  { $CfgDiffLorasDir  = [string]$cfg.HavenStack.DiffusionLorasDir }
        }
    } catch {}
}

$HavenCppExe = Find-FirstPath @(
    (Join-Path $RepoRoot "bin\haven-server.exe"),
    (Join-Path $UserHome "source\haven-cpp\haven-server.exe"),
    (Join-Path $UserHome "source\haven-cpp\build\haven-server.exe")
)
$HavenDiffExe = Find-FirstPath @(
    (Join-Path $RepoRoot "bin\haven-diff-server.exe"),
    (Join-Path $UserHome "source\haven-diffusion-cpp\build\haven-diff-server.exe"),
    (Join-Path $UserHome "source\haven-diffusion-cpp\haven-diff-server.exe")
)
$HavenCsExe = Find-FirstPath @(
    (Join-Path $RepoRoot "haven-server-cs.exe"),
    (Join-Path $RepoRoot "build\dist\win-x64\haven-server-cs.exe"),
    (Join-Path $RepoRoot "bin\Release\net10.0\haven-server-cs.exe"),
    (Join-Path $RepoRoot "bin\Release\net10.0\win-x64\haven-server-cs.exe")
)

if ([string]::IsNullOrWhiteSpace($HmbVault)) {
    $HmbVault = Find-FirstPath @(
        (Join-Path $RepoRoot "data\haven_vault.hmb"),
        (Join-Path $UserHome "source\ag2-discord-gateway\data\memory_vault.hmb"),
        (Join-Path $UserHome "source\haven-cpp\wwwroot\aura_vault.hmb")
    )
    if (-not $HmbVault) {
        New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot "data") | Out-Null
        $HmbVault = Join-Path $RepoRoot "data\haven_vault.hmb"
    }
}

if ($Stop -or $Restart) {
    Info "Stopping Haven Stack daemons..."
    Get-Process -Name "haven-server-cs", "haven-diff-server", "haven-server" -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
    if ($Stop -and -not $Restart) {
        Ok "Haven Stack stopped."
        exit 0
    }
}

if ($Status) {
    Write-Host "`n==================== HAVEN SOVEREIGN FULL-STACK STATUS ====================" -ForegroundColor Magenta
    $llm  = Test-HttpHealth "http://127.0.0.1:$LlmPort/health"
    $diff = Test-HttpHealth "http://127.0.0.1:$DiffusionPort/health"
    $gw   = Test-HttpHealth "http://127.0.0.1:$GatewayPort/api/stack/status"

    if ($llm)  { Ok   "haven-cpp       ($LlmPort) : ONLINE  $llm" } else { Warn "haven-cpp       ($LlmPort) : OFFLINE" }
    if ($diff) { Ok   "haven-diffusion ($DiffusionPort) : ONLINE  $diff" } else { Warn "haven-diffusion ($DiffusionPort) : OFFLINE" }
    if ($gw)   { Ok   "haven-server-cs ($GatewayPort) : ONLINE  http://127.0.0.1:$GatewayPort" } else { Warn "haven-server-cs ($GatewayPort) : OFFLINE" }
    Info "Shared 64-bit HMB Vault: $HmbVault"
    Write-Host "===========================================================================`n" -ForegroundColor Magenta
    exit 0
}

# Optional First-Run Starter Model Bootstrapper (Official Barrer Software / ssfdre38 Hugging Face Weights)
if ($BootstrapModels) {
    $LlmDir  = if ($CfgModelsDir)     { $CfgModelsDir }     else { Join-Path $UserHome "HavenSuite\models\llm" }
    $DiffDir = if ($CfgDiffModelsDir) { $CfgDiffModelsDir } else { Join-Path $UserHome "HavenSuite\models\diffusion" }
    New-Item -ItemType Directory -Force -Path $LlmDir, $DiffDir | Out-Null

    $existingGguf = Get-ChildItem -Path $LlmDir -Filter "*.gguf" -ErrorAction SilentlyContinue
    if ($existingGguf.Count -eq 0) {
        $starterUrl = "https://huggingface.co/ssfdre38/gemma4.5-turbo-gguf/resolve/main/gemma4.5-e4b-iq4xs-mmproj.gguf"
        $starterOut = Join-Path $LlmDir "gemma4.5-e4b-iq4xs-mmproj.gguf"
        Info "Downloading starter sovereign LLM + Vision weights (Gemma 4.5 E4B Vision IQ4_XS, 5.63 GB) -> $starterOut"
        & curl.exe -fL -C - --progress-bar -o $starterOut $starterUrl
        if ($LASTEXITCODE -eq 0) { Ok "Starter LLM + Vision weights downloaded." }
        else { Warn "Starter LLM download skipped/failed — use the built-in Model Hub inside http://127.0.0.1:$GatewayPort." }
    } else {
        Ok "Local GGUF models already present in $LlmDir ($($existingGguf.Count) file(s))."
    }

    $existingDiff = Get-ChildItem -Path $DiffDir -Include "*.safetensors","*.gguf","*.haven" -Recurse -ErrorAction SilentlyContinue
    if ($existingDiff.Count -eq 0) {
        $diffUrl = "https://huggingface.co/haven-ai-companion/haven-sd-dreamshaper-lcm/resolve/main/DreamShaper8_LCM.safetensors"
        $diffOut = Join-Path $DiffDir "DreamShaper8_LCM.safetensors"
        Info "Downloading starter Diffusion checkpoint (DreamShaper 8 LCM, 1.99 GB) -> $diffOut"
        & curl.exe -fL -C - --progress-bar -o $diffOut $diffUrl
        if ($LASTEXITCODE -eq 0) { Ok "Starter Diffusion checkpoint downloaded." }
        else { Warn "Starter Diffusion download skipped/failed — pull any checkpoint from the built-in Model Hub." }
    } else {
        Ok "Local Diffusion checkpoints already present in $DiffDir ($($existingDiff.Count) file(s))."
    }
}

Write-Host "`n==================================================================" -ForegroundColor Magenta
Write-Host "  ⬡ HAVEN SOVEREIGN FULL-STACK AI SUITE (End-to-End Local)" -ForegroundColor White
Write-Host "==================================================================" -ForegroundColor Magenta

# 1. Start or attach to haven-cpp (LLM + Vision + 64-bit HMB)
if (Test-HttpHealth "http://127.0.0.1:$LlmPort/health") {
    Ok "haven-cpp already online at http://127.0.0.1:$LlmPort"
} elseif ($HavenCppExe) {
    $llmArgs = "--host 127.0.0.1 --port $LlmPort"
    if ($HmbVault) { $llmArgs += " --hmb `"$HmbVault`"" }
    Info "Launching haven-cpp ($HavenCppExe) on port $LlmPort (shared HMB: $HmbVault)..."
    Start-Process -FilePath $HavenCppExe -ArgumentList $llmArgs -WorkingDirectory (Split-Path -Parent $HavenCppExe) -WindowStyle Hidden
} else {
    Warn "haven-server.exe not found. Build C:\Users\admin\source\haven-cpp or place it in .\bin\"
}

# 2. Start or attach to haven-diffusion (Clean-Room Diffusion + Multi-LoRA + ESRGAN)
if (Test-HttpHealth "http://127.0.0.1:$DiffusionPort/health") {
    Ok "haven-diffusion already online at http://127.0.0.1:$DiffusionPort"
} elseif ($HavenDiffExe) {
    $diffArgs = "--host 127.0.0.1 --port $DiffusionPort --tile 64"
    $diffModels = Find-FirstPath @($CfgDiffModelsDir, (Join-Path $UserHome "HavenSuite\models\diffusion"), (Join-Path $UserHome "stable-diffusion-cpp\models"), (Join-Path $UserHome "HavenDiffusion\models"))
    $diffLoras  = Find-FirstPath @($CfgDiffLorasDir, (Join-Path $UserHome "HavenSuite\models\loras"), (Join-Path $UserHome "stable-diffusion-cpp\models\lora-models"), (Join-Path $UserHome "HavenDiffusion\loras"))
    if ($diffModels) { $diffArgs += " --models-dir `"$diffModels`"" }
    if ($diffLoras)  { $diffArgs += " --loras-dir `"$diffLoras`"" }
    if ($HmbVault)   { $diffArgs += " --hmb `"$HmbVault`"" }
    Info "Launching haven-diffusion ($HavenDiffExe) on port $DiffusionPort..."
    Start-Process -FilePath $HavenDiffExe -ArgumentList $diffArgs -WorkingDirectory (Split-Path -Parent $HavenDiffExe) -WindowStyle Hidden
} else {
    Warn "haven-diff-server.exe not found. Build C:\Users\admin\source\haven-diffusion-cpp or place it in .\bin\"
}

# 3. Start or attach to haven-server-cs (Control Plane)
if (Test-HttpHealth "http://${ProbeHost}:$GatewayPort/api/stack/status") {
    Ok "haven-server-cs already online at http://${ProbeHost}:$GatewayPort"
} else {
    if (-not $HavenCsExe) {
        Info "Building haven-server-cs (Release)..."
        dotnet build (Join-Path $RepoRoot "haven-server-cs.csproj") -c Release | Out-Null
        $HavenCsExe = Find-FirstPath @(
            (Join-Path $RepoRoot "bin\Release\net10.0\haven-server-cs.exe"),
            (Join-Path $RepoRoot "bin\Release\net10.0\win-x64\haven-server-cs.exe")
        )
    }
    if ($HavenCsExe) {
        Info "Launching haven-server-cs ($HavenCsExe) on port $GatewayPort..."
        Start-Process -FilePath $HavenCsExe -WorkingDirectory $RepoRoot -WindowStyle Hidden
    } else {
        Warn "Could not find haven-server-cs.exe after build."
    }
}

# Wait actively (up to 25s) for Control Plane to bind before opening the browser (prevents cold-start ERR_CONNECTION_REFUSED)
$gwHealth = $null
for ($wait = 0; $wait -lt 50; $wait++) {
    $gwHealth = Test-HttpHealth "http://${ProbeHost}:$GatewayPort/api/stack/status"
    if ($gwHealth) { break }
    Start-Sleep -Milliseconds 500
}

Write-Host ""
Ok "Control Plane UI   : http://${ProbeHost}:$GatewayPort  (Admin: /admin.html)"
Ok "OpenAI Gateway API : http://${ProbeHost}:$GatewayPort/v1/chat/completions | /v1/images/generations | /v1/models"
Ok "Haven C++ LLM      : http://127.0.0.1:$LlmPort"
Ok "Haven Diffusion    : http://127.0.0.1:$DiffusionPort"
Ok "Shared 64-bit HMB  : $HmbVault"
if ($gwHealth) { Ok "Unified Stack Status: VERIFIED ONLINE" }
else { Warn "Control Plane is still warming up — refresh http://${ProbeHost}:$GatewayPort in a few seconds." }
Write-Host "==================================================================`n" -ForegroundColor Magenta

if ($OpenBrowser) {
    Start-Process "http://${ProbeHost}:$GatewayPort"
}
