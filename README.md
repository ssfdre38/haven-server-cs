# ⬡ Haven Server CS (`haven-server-cs`)

*(Formerly Ash Server — unified under the Haven Sovereign Full-Stack AI Suite)*

<p align="center">
  <img src="docs/logo.png" alt="Haven Server CS — Sovereign Full-Stack AI Control Plane" width="600">
</p>

> **Hardened, local-first `.NET 10` AI Control Plane** uniting bare-metal **`haven-cpp`** (LLM + SigLIP Vision + 64-bit HMB), bare-metal **`haven-diffusion`** (Clean-Room SD1.5 / SDXL / FLUX / Diffusion Forge `HavenBundle` + Multi-LoRA), and **RBAC / OAuth / Discord / Slack / Telegram / MCP / P2P Compute Grid** into one end-to-end sovereign AI stack.

[![License: AGPLv3 / Commercial](https://img.shields.io/badge/License-AGPLv3%20%2F%20Commercial-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-purple)](https://dotnet.microsoft.com/download)
[![Haven Stack](https://img.shields.io/badge/Haven%20Stack-End--to--End%20Sovereign-06b6d4)](https://haven.barrersoftware.com/)
[![Documentation](https://img.shields.io/badge/Docs-Haven%20AI%20Suite%20Guides-ec4899)](https://haven.barrersoftware.com/docs/)
[![API Reference](https://img.shields.io/badge/API-OpenAI%20%2Fv1%2F*%20%26%20REST-8b5cf6)](https://haven.barrersoftware.com/api.html)

**Quick Links:** [Official Portal](https://haven.barrersoftware.com/) · [Documentation & Guides](https://haven.barrersoftware.com/docs/) · [Full REST & OpenAI API Reference](https://haven.barrersoftware.com/api.html) · [Latest Releases](https://github.com/ssfdre38/haven-server-cs/releases/latest)

---

## The Haven Full-Stack Architecture

| Component | Binary / Runtime | Default Port | Role |
| :--- | :--- | :---: | :--- |
| **`haven-cpp`** | `haven-server` (ISO C++20) | `11436` | Bare-metal LLM, native SigLIP Vision, CUDA / TPU v6e / AVX2, 64-bit HMB vault |
| **`haven-diffusion`** | `haven-diff-server` (ISO C++20) | `1235` | Clean-room SD1.5 / SDXL / FLUX / `HavenBundle` generation, Multi-LoRA, ESRGAN, shared `--hmb` |
| **`haven-server-cs`** | `haven-server-cs` (`.NET 10`) | `18799` | Unified Control Plane: Web UI, JWT/RBAC, PromptGuard, Discord/Slack/Telegram/WhatsApp, Voice STT/TTS, Shared HMB Vault, Smart `auto` Router, Reminders, MCP, OpenAI `/v1/*` Gateway, Multi-Provider Mesh VPN, Hardened OTA, Compute Grid v2, AGY CLI Subsystem |

**One-command full-stack launch:**
```powershell
# Windows (attaches to live haven-cpp & haven-diffusion, or launches them cleanly)
.\scripts\haven-stack.ps1
.\scripts\haven-stack.ps1 -Status
.\scripts\haven-stack.ps1 -BootstrapModels
```
```bash
# Linux / macOS
./scripts/haven-stack.sh
./scripts/haven-stack.sh --status
```

---

## Why Haven Server CS Exists

Self-hosted AI platforms like [OpenClaw](https://github.com/badlogic/lemmy) have grown rapidly — but without security foundations. The result is a class of real vulnerabilities:

| Problem | OpenClaw | Haven Server CS |
|---------|----------|-----------------|
| Identity layer | ❌ None | ✅ JWT auth + RBAC roles |
| External chat permissions | ❌ Anyone can invoke agent | ✅ Permission-gated by linked identity |
| Prompt injection protection | ❌ None | ✅ 7-pattern injection guard |
| Rate limiting | ❌ None | ✅ Per-user sliding window |
| Credential management | ❌ Edit JSON files | ✅ Admin panel, masked storage |
| Audit trail | ❌ None | ✅ Full per-action audit log |
| Discord/Slack/Telegram/WhatsApp security | ❌ No gates | ✅ RBAC via identity linking + HMAC |
| Service deployment | ❌ Manual | ✅ Windows/Linux/macOS installer + SHA-256 OTA |

Haven Server CS is not a wrapper around OpenClaw — it is a clean-room sovereign implementation in **C# / ASP.NET Core** with safety and trust built into every layer.

---

## Powered by Gemma 4 Turbo

Haven Server CS ships with first-class support for [`ssfdre38/gemma4-turbo`](https://ollama.com/ssfdre38/gemma4-turbo) — a purpose-built quantization of Google's Gemma 4 family:

- **IQ4_XS** non-linear quantization applied to **original bf16 source weights** (not re-quantizing already-quantized weights)
- Full **vision + multimodal** capabilities preserved
- Runs on **commodity hardware** — no GPU required

| Tag | Size | RAM | Best For |
|-----|------|-----|----------|
| `e2b` | 4.3 GB | 8 GB+ | Laptops, Raspberry Pi 5 |
| `e4b` / `latest` | 6.1 GB | 10 GB+ | Desktops, servers *(recommended)* |
| `26b` | 15 GB | 20 GB+ | High quality |
| `31b` | 18 GB | 24 GB+ | Maximum quality |

```bash
ollama run ssfdre38/gemma4-turbo   # pull and run e4b (recommended)
```

**17,300+ downloads** on Ollama Hub as of submission date — the **#2 most downloaded Gemma 4 model in the world**, behind only Google's official release, with 6.8x more downloads than the next community model.

---

## Quick Start

### Option A — All-In-One Haven AI Suite Installer (Recommended)

One single installer bundles all three engines (`haven-server-cs`, `haven-cpp`, and `haven-diffusion`) plus runtime DLLs — zero `.NET`, Python, or MinGW install required. You can install the full suite or pick individual components in the wizard.

Download from the [latest release](https://github.com/ssfdre38/haven-server-cs/releases/latest) or build locally:

| Platform | Package / Installer | Includes |
|----------|---------------------|----------|
| **Windows (x64) Installer** | `HavenSuite-Setup-v2.1.2-win-x64.exe` | Full GUI wizard (`haven-server-cs` + built-in 1-Click Model Hub, `haven-cpp`, `haven-diffusion`, UCRT DLLs, bind IP & model folder config, Start Menu/Desktop launchers) |
| **Windows (x64) Portable** | `HavenSuite-v2.1.2-win-x64-portable.zip` | Extract anywhere and run `Start_Haven_Suite.bat` |
| **Linux / macOS (All-In-One)** | `installer/install-haven-suite.sh` | Builds and installs all 3 engines into `/opt/haven-suite` with `haven-suite` CLI |

**Built-In 1-Click Sovereign Model Hub (zero manual downloads):**
Open **http://127.0.0.1:18799** and click **`📦 Model Hub`** (or **`Model Hub`** in `/admin.html`) to browse and pull official Barrer Software models directly from Hugging Face with resumable progress, hardware-aware RAM & free-disk checks, safe local deletion, and automatic `haven-cpp` hot-loading:
- **LLMs & Native Vision**: Gemma 4.5 E2B / E4B / 26B / 31B Haven Turbo & Vision (`ssfdre38/gemma4.5-turbo-gguf`), Ava 4.5 26B-A4B MoE (`ssfdre38/ava`), Haven Chat v5.0, Gemma 4 12B.
- **Diffusion & LoRAs**: DreamShaper 8 LCM (`Safetensors`, `Q8_0`, `Q4_0`) + Detail Slider, Add Detail XL, Ghibli Style & Fantasy Painter LoRAs.
- **1-Click Starter Pack**: Downloads your best hardware-matched Vision LLM + DreamShaper 8 LCM together, or run `.\scripts\haven-stack.ps1 -BootstrapModels` / `haven-suite --bootstrap-models`.

**Windows (build the All-In-One installer locally with Inno Setup 6):**
```powershell
.\installer\build-suite-installer.ps1 -Version 2.1.2
# Outputs to build\dist\HavenSuite-Setup-v2.1.2-win-x64.exe + portable .zip + SHA256SUMS.txt
```

**Linux / macOS (All-In-One installer):**
```bash
curl -fsSL https://raw.githubusercontent.com/ssfdre38/haven-server-cs/master/installer/install-haven-suite.sh | bash
haven-suite          # start haven-cpp + haven-diffusion + haven-server-cs
haven-suite --status # inspect live 3-daemon health
```

---

### Option B — Install Control Plane from Source (`git clone`)

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download) (plus optional `haven-cpp`, `haven-diffusion`, or [Ollama](https://ollama.ai)).

**Linux / macOS:**
```bash
git clone https://github.com/ssfdre38/haven-server-cs
sudo bash haven-server-cs/install.sh     # build + install as system service
# — or —
bash haven-server-cs/install.sh --run    # build + run in foreground (no root needed)
```

**Windows** (PowerShell):
```powershell
git clone https://github.com/ssfdre38/haven-server-cs
cd haven-server-cs
.\install.ps1           # build + install as Windows Service (Admin)
# — or —
.\install.ps1 -Run      # build + run in foreground (no admin needed)
```

**Optional — pull a starter model:**
```bash
ollama pull ssfdre38/gemma4-turbo
```

Open **http://localhost:18799** — the first registered user becomes admin automatically.

### Uninstall

```bash
# Linux / macOS:
sudo bash haven-server-cs/install.sh --uninstall

# Windows (All-In-One Installer):
# Use Windows "Installed Apps" -> Haven AI Suite -> Uninstall (or .\install.ps1 -Uninstall for source install)
```

### Install as a System Service (from an already-built binary)

```bash
# Windows (run as Administrator):
haven-server-cs.exe install-service

# Linux / macOS (run as root):
sudo haven-server-cs install-service
```

Registers with the native service manager: **Windows SCM**, **systemd**, or **launchd**.

---

## Security Architecture

```
External Message (Discord / Slack / Telegram)
        │
        ▼
  ┌─────────────────────────────┐
  │  ExternalRateLimiter        │  sliding window per user
  │  (5 req / 10s default)      │
  └────────────┬────────────────┘
               │ pass
        ▼
  ┌─────────────────────────────┐
  │  PromptGuard                │  7 injection patterns
  │  (instruction override,     │  jailbreak, persona hijack,
  │   base64, delimiters…)      │  delimiter injection, etc.
  └────────────┬────────────────┘
               │ clean
        ▼
  ┌─────────────────────────────┐
  │  IdentityResolver           │  Discord/Slack/Telegram/WhatsApp user
  │                             │  → linked Haven Server CS account
  └────────────┬────────────────┘
               │ resolve
        ▼
  ┌─────────────────────────────┐
  │  RBAC Permission Check      │  role-based: can_chat,
  │                             │  can_use_agent, can_use_tools
  └────────────┬────────────────┘
               │ authorized
        ▼
  ┌─────────────────────────────┐
  │  ChatHandler / AgentRunner  │  streams from gemma4-turbo
  │                             │  via Ollama backend
  └────────────┬────────────────┘
               │
        ▼
  ┌─────────────────────────────┐
  │  Audit Log                  │  every action recorded
  └─────────────────────────────┘
```

---

## Features

### Chat & Agent
- **Streaming chat** — WebSocket token-by-token, just like ChatGPT
- **Agent mode** — tool-calling loop (web search, URL fetch, calculator, file ops)
- **Multimodal** — image input via gemma4-turbo vision encoder
- **Conversation export** — download as JSON, Markdown, or plain text
- **Full-text search** — search across all conversations (SQLite FTS5)
- **Personality system** — `soul.json` + per-user context files

### Security & Trust
- **JWT authentication** — RS256-compatible, configurable secret
- **RBAC roles & permissions** — DB-backed, fully managed via admin UI
- **Prompt injection guard** — 7 regex patterns, block or log mode
- **Rate limiting** — per-user sliding window (external) + fixed window (HTTP API)
- **External identity linking** — Discord/Slack/Telegram users link to accounts
- **Audit log** — every external chat action recorded with provider, channel, user
- **Masked credential storage** — tokens shown as `••••` + last 4 chars

### Integrations & Companion Systems
- **WhatsApp (Dual-Mode)** — Official Meta Cloud API (HMAC-SHA256 verified) **and** supervised self-hosted QR Bridge right inside Admin UI (live PNG QR scan, voice notes, images, `/remind`, `/models`)
- **Discord bot** — full gateway bot with `/link` command, thread support, shared HMB recall
- **Slack bot** — Socket Mode / Events API, rate-limited, permission-gated
- **Telegram bot** — polling-based, per-chat conversation state
- **Local Voice STT & TTS** — Windows SAPI, Piper, Whisper CLI/HTTP, FFmpeg Opus voice notes, Web UI mic/speak, and OpenAI-compatible `/v1/audio/speech` + `/v1/audio/transcriptions`
- **Shared 64-bit HMB Memory Vault** — auto-recall + `[REMEMBER:...]` persistence shared across Web UI, Discord, WhatsApp, `haven-cpp`, and `haven-diffusion` + interactive **🧠 Memory Vault** UI
- **Smart `auto` Router** — Local-First routing with automatic quota-aware frontier AGY escalation
- **Proactive Reminders** — SQLite-backed scheduler with `/remind` & `/reminders` across Web UI and WhatsApp
- **Hybrid RAG Engine** — multi-backend embeddings (Haven C++, OpenAI-compat, Ollama, Gemini) with built-in BM25 lexical fallback + `/api/rag/*` document CRUD
- **Optional Antigravity CLI (`agy`) Subsystem** — auto-detects installed `agy`, syncs grouped frontier models on demand, and sleeps cleanly when idle
- **OpenAI `/v1/*` Gateway** — `/v1/chat/completions`, `/v1/models`, `/v1/images/generations`, `/v1/audio/speech`, `/v1/audio/transcriptions`, `/v1/embeddings`
- All integrations: PromptGuard + ExternalRateLimiter enforced on every message

### Admin Panel (`/admin.html`)
- User management + role assignment
- AI backend CRUD (Ollama, OpenAI-compatible)
- **MCP App Store** — browse, configure required variables, and install servers with a single click
- **Update Center** — view current vs latest version, inspect release notes, and hot-swap binary updates
- Third-Party Chat credentials management
- Channel configs + allowUnlinked policy
- External identity link management
- Audit log viewer
- Analytics dashboard (messages/day, active users)

### Deployment & Lifecycle
- **Cross-platform service installer**: Windows Service, systemd, launchd
- **Native Self-Updating System**: Hot-swaps running locked binary executables and web assets seamlessly on all platforms (SCM, Systemd, Launchd)
- **Single binary** — `dotnet publish` produces self-contained executable
- **SQLite** — zero external DB dependencies
- **config.json** overlay — override settings without touching the repo

---

## P2P AI Compute Grid v2 & Multi-Provider Mesh VPN

Haven Server CS features a multiplexed compute cluster and zero-trust Mesh VPN subsystem built for private distributed AI:

### 1. Compute Grid v2 (Multiplexed & Model-Aware)
Link multiple `haven-server-cs` instances together across your Mesh VPN or LAN without opening inbound ports on worker nodes:
*   **Master Node (Coordinator)**: Maintains send-locked, `Channel<T>`-backed zero-drop WebSocket tunnels, displays live CPU/RAM/GPU/VRAM/model/RTT telemetry, exposes worker models as `grid:<workerId>/<model>` in `/api/models`, routes bare model names automatically, and propagates remote job cancellation when a user clicks Stop.
*   **Worker Node (Hot-Join & Hot-Leave)**: Join or leave a Master live from **Admin → Compute Grid → Worker Mode** (no server restart required) or via CLI:
        ```bash
        haven-server-cs --worker --master http://<mesh-master>:18799 --token <pairing-token>
        ```

### 2. Multi-Provider Mesh VPN Subsystem & Live Exposure Advisor
*   **Zero Vendor Lock-In**: Auto-detects **NetBird**, **Tailscale**, **ZeroTier**, and **WireGuard / Nebula** tunnels (plus standard VPN adapters), lists live peers, scans peers for active Haven services (`:18799` / `:11436` / `:1235`), registers peer LLM nodes in 1 click, and prioritizes Mesh VPN endpoints in Android QR pairing.
*   **Mesh-Only Lock**: Enabling `"MeshOnly": true` binds Kestrel exclusively to the active Mesh VPN IP + `127.0.0.1` (zero public exposure).
*   **Live Exposure Advisor**: Inspects actual Kestrel bindings, live `config.json`, and active Mesh/VPN adapters to offer 1-click lock-to-mesh, localhost binding, or firewall dismissal.

---

## One-Click MCP App Store & Update System

Ash Server introduces a state-of-the-art administrative experience with two native subsystems built into the core:

### 1. One-Click MCP App Store
Instead of manually typing NPM packages, arguments, and environment keys to configure tools, Ash Server features a fully integrated App Store:
*   **Git-based Registry**: Automatically pulls available packages from the community-driven, public repository at [ssfdre38/mcp-registry](https://github.com/ssfdre38/mcp-registry).
*   **Dynamic Variable Substitution**: Renders customized input forms for required keys (like GitHub personal tokens or folder paths), formats them into command-line arguments and environment variables, writes them to SQLite, and dynamically boots the server instantly in the background.
*   **Pre-built High-Fidelity Apps**: Includes out-of-the-box configurations for *Filesystem*, *Google Search*, *GitHub Integration*, *PostgreSQL*, *Puppeteer Browser*, and *SQLite Database Manager*.
*   **Universal Tool Calling**: Leverages our fully integrated OpenAI tool-calling adapter to enable multi-step agents and MCP tool execution for OpenAI, Groq, Mistral, Together AI, OpenRouter, and local OpenAI endpoints (LM Studio, Jan, LocalAI).

### 2. Hardened SHA-256 OTA Update System
*   **Strict Release Integrity**: Enforces an official GitHub Release URL allowlist, verifies `SHA256SUMS*.txt` digests before modifying any file, and blocks Zip-Slip archive traversal.
*   **Server & Full Haven Suite OTA**: Supports updating `haven-server-cs` standalone (`wwwroot/`, `scripts/`, native libs) or updating the **Full Haven AI Suite** (`haven-server-cs` + `bin/haven-server.exe` & `bin/haven-diff-server.exe`) while preserving databases, `config.json`, `personality/`, uploads, and WhatsApp `auth_state/`.
*   **Automatic Rollback & PID-Synchronized Restarts**: Rolls back `.old` automatically on swap failure, preserves Unix `0755` permissions, triggers clean systemd restarts (`exit 42`) under `NoNewPrivileges=true`, waits for the previous PID to release port `18799` before relaunching, and streams live progress to the Admin Update Center.

---

## Configuration

`appsettings.json` (or create `config.json` beside the exe to override):

```json
{
  "Port": 18799,
  "MeshOnly": false,
  "MeshProvider": "auto",
  "DatabasePath": "haven_server.db",
  "PersonalityDir": "personality",
  "Jwt": {
    "Secret": "change-me-32-chars-minimum-in-production"
  },
  "RateLimit": {
    "External": { "MaxRequests": 5, "WindowSeconds": 10 },
    "Http":     { "PermitLimit": 60, "WindowSeconds": 60 }
  },
  "PromptGuard": {
    "BlockOnDetect": true,
    "MaxMessageLength": 8000
  },
  "ThirdPartyChat": {
    "BotLinkSecret": "your-bot-secret",
    "Discord":  { "Enabled": false, "BotToken": "", "ApplicationId": "" },
    "Slack":    { "Enabled": false, "BotToken": "", "AppToken": "" },
    "Telegram": { "Enabled": false, "BotToken": "" }
  }
}
```

> ⚠️ **Always change `Jwt:Secret`** before exposing to the network.

---

## Project Structure

```
haven-server-cs/
├── AI/              # Backend manager, Haven C++, Smart Router, AGY, Voice, Hybrid RAG, Compute Grid
├── Agent/           # Tool definitions + agent runner loop
├── Auth/            # JWT + BCrypt + RBAC permission evaluation
├── Chat/
│   ├── Discord/     # Discord.Net gateway bot + message router
│   ├── Slack/       # Slack Events API bot (HMAC verified)
│   ├── Telegram/    # Telegram polling bot
│   ├── WhatsApp/    # Meta Cloud API + supervised QR bridge bot
│   ├── ChatHandler.cs      # Core WebSocket/streaming handler
│   ├── IdentityResolver.cs # Provider → RBAC resolution
│   └── PromptGuard.cs      # Injection detection
├── Controllers/     # REST API (auth, conversations, admin, OpenAI /v1, RAG, Voice, Reminders, MCP, bots)
├── Data/            # SQLite WAL + FTS5 + VACUUM INTO online backup layer
├── Middleware/      # ExternalRateLimiter
├── Models/          # Records + DTOs
├── Personality/     # soul.json loader + default personality/
├── Plugins/         # Plugin manifest + manager
├── Service/         # Mesh VPN, Hardened OTA Updater, Reminders scheduler, Service installer
├── build/
│   ├── publish-all.ps1     # Build all 5 platform targets
│   ├── publish-all.sh
│   ├── windows/
│   │   └── installer.nsi   # NSIS Windows installer script
│   ├── linux/
│   │   └── install.sh      # Linux systemd installer
│   └── macos/
│       └── install.sh      # macOS launchd installer
├── .github/workflows/
│   └── release.yml         # CI: build all targets + GitHub Release on tag push
├── wwwroot/
│   ├── index.html   # Chat UI (vanilla JS SPA)
│   └── admin.html   # Admin panel
├── install.sh       # One-liner: git clone + build + install (Linux/macOS)
├── install.ps1      # One-liner: git clone + build + install (Windows)
├── Program.cs       # Entry point, DI, service hosting
└── appsettings.json
```

---

## The Haven Sovereign Ecosystem

| Project | Description |
|---------|-------------|
| **[haven-server-cs](https://github.com/ssfdre38/haven-server-cs)** | Unified `.NET 10` AI Control Plane, Web UI, 1-Click Model Hub & All-In-One Installer |
| **[haven-cpp](https://github.com/ssfdre38/haven-cpp)** | Bare-metal ISO C++20 LLM, SigLIP Vision, CUDA / TPU v6e & 64-bit HMB engine |
| **[haven-diffusion](https://github.com/ssfdre38/haven-diffusion)** | Clean-room ISO C++20 SD 1.5 / SDXL / FLUX / `HavenBundle` + Multi-LoRA engine |
| **[diffusion-forge](https://github.com/ssfdre38/diffusion-forge)** | Zero-Python `.NET 10` from-scratch image model trainer (CUDA / Vulkan / AVX2) |
| **[Haven AI Portal](https://haven.barrersoftware.com)** | Downloads, live screenshots, architecture & API docs |
| **[Discord](https://discord.gg/DCYC2fFQQ6)** | Join the Barrer Software / G4Turbo community |

---

## License

**Copyright (C) 2026 Daniel Elliott / Barrer Software. All rights reserved.**

`haven-server-cs` (and the entire All-In-One Haven Sovereign Full-Stack AI Suite) is **multi-licensed** under the same Barrer Software shield as `haven-cpp`, `haven-diffusion`, and `diffusion-forge`:

- **GNU Affero General Public License v3.0 (AGPLv3)** — free for personal, academic, indie, and open-source self-hosting; see [LICENSE](LICENSE).
- **Commercial License** — for proprietary internal/enterprise deployment, closed-source embedding, or commercial hosted SaaS without AGPLv3 Section 13 source disclosure; see [COMMERCIAL_LICENSE.md](COMMERCIAL_LICENSE.md).
- **Resell, Marketplace & OEM Commercial License** — for white-label SaaS, paid marketplaces, and OEM bundling; see [RESELL_COMMERCIAL_LICENSE.md](RESELL_COMMERCIAL_LICENSE.md).

**100% Creator & User Output Ownership:** No copyleft ever touches your chats, prompts, custom companion personas, 64-bit HMB vaults, trained weights, LoRAs, or generated artwork. Everything you create belongs 100% to you.

Model weights remain subject to their respective upstream model licenses (e.g., [Gemma Terms of Use](https://ai.google.dev/gemma/terms)).

