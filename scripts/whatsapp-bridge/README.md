# Haven WhatsApp QR Bridge (Optional Personal Account Sidecar)

Pair your personal WhatsApp account with `haven-server-cs` in 2 minutes using a scannable QR code (**no Meta Business account or public HTTPS URL needed**).

## Quick Start

1. Open **Haven Admin** (`http://127.0.0.1:18799/admin.html`) → **Third-Party Chat** → **WhatsApp**:
   - Check **Enable (Hot-Reload)**
   - Set **Connection Mode** to `Self-Hosted QR Bridge Only` (or `Both`)
   - Set **Allowed Phone Numbers** to your own E.164 phone number (e.g. `15551234567`)
   - Set **Webhook Shared Secret** (e.g. `my-local-wa-secret`)
   - Click **Save** (takes effect immediately — no server restart!)

2. Install & launch the bridge:
   ```bash
   cd scripts/whatsapp-bridge
   npm install
   HAVEN_WA_SECRET=my-local-wa-secret npm start
   ```
   *(PowerShell: `$env:HAVEN_WA_SECRET="my-local-wa-secret"; npm start`)*

3. Scan the terminal QR code from **WhatsApp → Settings → Linked Devices → Link a Device**.

4. Open your **"Message Yourself"** chat in WhatsApp (or text from any allowlisted number) and try:
   - Any message or photo
   - `/help`, `/new`, `/model`, `/model agy:gemini-4-neon`, `/imagine a neon skyline at dusk`, `/link <CODE>`

> **Note:** For production/commercial/high-volume bots, use the built-in **Official Meta WhatsApp Cloud API** mode (`GET/POST /whatsapp/webhook`) directly inside `haven-server-cs` instead of an unofficial linked-device bridge.
