# Haven Server CS (`haven-server-cs`) Commercial License

**Copyright (C) 2026 Daniel Elliott / Barrer Software. All rights reserved.**

Haven Server CS (`haven-server-cs`, including the `.NET 10` Control Plane, Unified Web Chat UI, Built-In 1-Click Sovereign Model Hub, Native Image Studio UI, Admin Control Plane, OpenAI Gateway `/v1/*`, RBAC/OAuth/PromptGuard security layer, Discord/Slack/Telegram bridges, MCP Bridge, Compute Grid, and the All-In-One Haven AI Suite Installer) is **multi-licensed** under:

1. **GNU Affero General Public License v3.0 (AGPLv3)** — see [LICENSE](LICENSE),
2. **The Haven Server CS Commercial License** — described below (for internal enterprise, closed-source embedding, and proprietary SaaS), and
3. **The Haven Server CS Resell, Marketplace & OEM Commercial License** — see [RESELL_COMMERCIAL_LICENSE.md](RESELL_COMMERCIAL_LICENSE.md) (for commercial redistribution, white-label platforms, AI agent marketplaces, and OEM appliances).

You may choose the open-source AGPLv3 license or obtain the applicable commercial license depending on how you use, modify, embed, host, or distribute Haven Server CS.

---

## Quick Decision Guide: Do You Need a Commercial License?

| Use Case | GNU AGPLv3 (Free) | Commercial License |
| :--- | :---: | :---: |
| Personal local AI hosting, home labs, research, education, or private self-hosting | Permitted | Not required |
| Open-source projects & public services that release their complete corresponding source code under AGPLv3 (including network-interaction disclosures per AGPLv3 Section 13) | Permitted | Not required |
| **Proprietary SaaS / Commercial Hosted AI Platforms** (running `haven-server-cs` or exposing its Web UI, OpenAI `/v1/*` API, Discord/Slack/Telegram bots, or MCP bridges to external customers without publishing your full service source code under AGPLv3) | Not permitted | **Required** |
| **Closed-Source Product Embedding** (bundling `haven-server-cs` or the Haven AI Suite inside proprietary desktop, enterprise, or workstation products) | Not permitted | **Required** |
| **Commercial Reselling, White-Label SaaS, Agent Marketplaces & OEM Bundles** | Not permitted | **Resell License Required** ([RESELL_COMMERCIAL_LICENSE.md](RESELL_COMMERCIAL_LICENSE.md)) |
| **Enterprise Support, Custom Auth/Compliance & Legal Indemnification** | Not included | **Included** |

---

## Commercial License Benefits

Organizations purchasing a Haven Server CS Commercial License receive:

- **Full Proprietary Rights:** Deploy, customize, or embed `haven-server-cs` (and the unified All-In-One Haven AI Suite packaging with `haven-cpp` and `haven-diffusion`) inside closed-source applications and private cloud services with **zero AGPLv3 copyleft or source-disclosure obligations**.
- **Hosted Cloud & Multi-Tenant Fleet Rights:** Operate commercial AI chat, vision, diffusion, and Compute Grid clusters across enterprise infrastructure with full RBAC, audit logging, and PromptGuard controls.
- **Priority Engineering Support & Custom Integrations:** Direct support from Barrer Software for custom SSO/OAuth providers, internal plugins, MCP tool servers, compliance hardening, and priority patches.

---

## Licensing Tiers

- **Startup / Indie Commercial:** For teams embedding `haven-server-cs` inside proprietary desktop software, internal company workspaces, or self-hosted commercial products.
- **Cloud & Hosted Platform:** Per-cluster or per-deployment licensing for SaaS platforms, commercial bot hosting, and managed AI gateways exposing `haven-server-cs` over network APIs.
- **Enterprise, OEM & Marketplace Resell:** Unlimited internal deployment, custom SLA, and authorized commercial redistribution/white-label terms (governed jointly with [RESELL_COMMERCIAL_LICENSE.md](RESELL_COMMERCIAL_LICENSE.md)).

---

## How to Obtain a Commercial License

To request commercial pricing, evaluation terms, or an enterprise licensing agreement, contact:

- **Copyright Holder:** Daniel Elliott (Barrer Software)
- **Email:** `sales@barrersoftware.com` (Subject: `Haven Server CS Commercial License Inquiry`)
- **Repository:** https://github.com/ssfdre38/haven-server-cs

Please include a brief description of your deployment model (internal enterprise, closed-source desktop bundle, or hosted SaaS/bot platform), expected user/cluster scale, and whether you require bundled commercial rights for `haven-cpp` and `haven-diffusion`.

---

## Your Chats, Prompts, Companion Personas, Memories & Outputs (Always 100% Yours)

**Haven Server CS does not claim any ownership or copyleft rights over your data, conversations, or creative outputs.** Everything you create or store while running Haven Server CS — including chat histories, SQLite databases, 64-bit HMB memory vaults, custom companion personas (`soul.json`), RAG documents, model weights, LoRAs, and generated images — belongs **100% to you**, even when using Haven Server CS under GNU AGPLv3.

The multi-licensing requirements in this document apply strictly to the **Haven Server CS software itself** (source code, compiled binaries, Web UI / Admin UI assets, installer scripts, and derivative platforms or wrappers).

---

## Scope, Anti-Circumvention & Effective Date

Effective with the AGPLv3 multi-license adoption of `haven-server-cs`, all current and future source code, binaries, web assets, installers, and releases on `master` are governed by this multi-licensing model (GNU AGPLv3, Haven Server CS Commercial License, or Haven Server CS Resell Commercial License).

- **Network & Proxy Wrapper Boundary:** Hosting `haven-server-cs` or wrapping its Web UI, OpenAI `/v1/*` gateway, WebSocket protocol, or bot bridges behind a proprietary SaaS portal or commercial API without making the complete Corresponding Source of the integrated service available under GNU AGPLv3 Section 13 requires a Commercial or Resell Commercial License.
- **No Implied Trademark Rights:** Except as expressly granted under GNU AGPLv3 (including Section 7 legal-notice preservation) or a countersigned written Commercial License, no rights are granted to Barrer Software trademarks (`Haven AI Suite`, `Haven Server CS`, `Barrer Software`, `HAVENMEM`).
- **Prior Snapshots:** Nothing in this document retroactively revokes permissions already granted for exact snapshots published under prior commits or legacy tags (`v1.0.0`–`v1.2.0` / `v2.0.0`–`v2.0.3`).
