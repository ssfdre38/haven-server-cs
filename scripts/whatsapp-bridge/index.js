/**
 * Haven Server CS — Optional Personal WhatsApp QR Linked-Device Bridge
 *
 * Pairs with your personal WhatsApp account via QR code (WhatsApp -> Linked Devices)
 * and forwards inbound text & photo messages to haven-server-cs (/whatsapp/bridge/webhook)
 * with sync_reply=true — no Meta Business account or public domain required.
 *
 * Environment variables:
 *   HAVEN_URL            Default: http://127.0.0.1:18799
 *   HAVEN_WA_SECRET      Shared secret matching ThirdPartyChat:WhatsApp:BridgeSecret
 *   WA_AUTH_DIR          Default: ./auth_state
 *   WA_ALLOW_SELF_CHAT   Default: true (allows messaging yourself / "Message Yourself" chat)
 */
import makeWASocket, {
  DisconnectReason,
  downloadMediaMessage,
  fetchLatestBaileysVersion,
  useMultiFileAuthState
} from '@whiskeysockets/baileys';
import pino from 'pino';
import qrcode from 'qrcode-terminal';

const HAVEN_URL = (process.env.HAVEN_URL || 'http://127.0.0.1:18799').replace(/\/+$/, '');
const WA_SECRET = process.env.HAVEN_WA_SECRET || '';
const AUTH_DIR = process.env.WA_AUTH_DIR || './auth_state';
const ALLOW_SELF_CHAT = (process.env.WA_ALLOW_SELF_CHAT || 'true').toLowerCase() !== 'false';

const logger = pino({ level: process.env.LOG_LEVEL || 'warn' });

function extractText(msg) {
  const m = msg.message;
  if (!m) return '';
  return (
    m.conversation ||
    m.extendedTextMessage?.text ||
    m.imageMessage?.caption ||
    m.videoMessage?.caption ||
    m.buttonsResponseMessage?.selectedDisplayText ||
    m.listResponseMessage?.title ||
    ''
  ).trim();
}

async function startBridge() {
  const { state, saveCreds } = await useMultiFileAuthState(AUTH_DIR);
  const { version } = await fetchLatestBaileysVersion();

  const sock = makeWASocket({
    version,
    auth: state,
    logger,
    printQRInTerminal: false,
    browser: ['Haven AI Suite', 'Desktop', '2.0']
  });

  sock.ev.on('creds.update', saveCreds);

  sock.ev.on('connection.update', ({ connection, lastDisconnect, qr }) => {
    if (qr) {
      console.log('\n[haven-wa-bridge] Scan this QR code in WhatsApp -> Settings -> Linked Devices:\n');
      qrcode.generate(qr, { small: true });
    }
    if (connection === 'open') {
      console.log(`[haven-wa-bridge] Connected to WhatsApp! Forwarding to ${HAVEN_URL}/whatsapp/bridge/webhook`);
    } else if (connection === 'close') {
      const code = lastDisconnect?.error?.output?.statusCode;
      const shouldReconnect = code !== DisconnectReason.loggedOut;
      console.warn(`[haven-wa-bridge] Connection closed (code=${code}). ${shouldReconnect ? 'Reconnecting in 3s…' : 'Logged out — delete auth_state to re-pair.'}`);
      if (shouldReconnect) setTimeout(startBridge, 3000);
    }
  });

  // Track bot-sent message IDs so self-chat replies never loop
  const sentByBridge = new Set();

  sock.ev.on('messages.upsert', async ({ messages, type }) => {
    if (type !== 'notify') return;

    const myJid = (sock.user?.id || '').split(':')[0];

    for (const msg of messages) {
      try {
        const msgId = msg.key?.id || '';
        if (!msgId || sentByBridge.has(msgId)) continue;

        const remoteJid = msg.key?.remoteJid || '';
        if (!remoteJid || remoteJid === 'status@broadcast') continue;

        const isGroup = remoteJid.endsWith('@g.us');
        const isSelfChat = myJid && remoteJid.startsWith(myJid);

        // Ignore our own outbound messages unless user explicitly messaged themselves ("Message Yourself")
        if (msg.key?.fromMe && !(ALLOW_SELF_CHAT && isSelfChat)) continue;

        const sender = isGroup ? (msg.key?.participant || remoteJid) : remoteJid;
        const text = extractText(msg);

        let imageBase64 = null;
        if (msg.message?.imageMessage) {
          try {
            const buf = await downloadMediaMessage(msg, 'buffer', {}, { logger, reuploadRequest: sock.updateMediaMessage });
            const mime = msg.message.imageMessage.mimetype || 'image/jpeg';
            imageBase64 = `data:${mime};base64,${buf.toString('base64')}`;
          } catch (err) {
            console.warn('[haven-wa-bridge] Could not download inbound image:', err.message);
          }
        }

        if (!text && !imageBase64) continue;

        await sock.sendPresenceUpdate('composing', remoteJid).catch(() => {});

        const headers = { 'Content-Type': 'application/json' };
        if (WA_SECRET) headers['X-Haven-WhatsApp-Secret'] = WA_SECRET;

        const resp = await fetch(`${HAVEN_URL}/whatsapp/bridge/webhook`, {
          method: 'POST',
          headers,
          body: JSON.stringify({
            id: msgId,
            from: sender,
            chat_id: remoteJid,
            sender_name: msg.pushName || '',
            text,
            is_group: isGroup,
            image_base64: imageBase64,
            sync_reply: true
          })
        });

        await sock.sendPresenceUpdate('paused', remoteJid).catch(() => {});

        if (!resp.ok) {
          console.warn(`[haven-wa-bridge] Haven returned HTTP ${resp.status}: ${await resp.text()}`);
          continue;
        }

        const data = await resp.json();
        if (data.ignored || !data.handled) continue;

        if (data.image_base64) {
          const sent = await sock.sendMessage(
            remoteJid,
            {
              image: Buffer.from(data.image_base64, 'base64'),
              caption: data.image_caption || data.reply || ''
            },
            { quoted: msg }
          );
          if (sent?.key?.id) sentByBridge.add(sent.key.id);
        } else if (data.reply) {
          const sent = await sock.sendMessage(remoteJid, { text: data.reply }, { quoted: msg });
          if (sent?.key?.id) sentByBridge.add(sent.key.id);
        }

        if (sentByBridge.size > 1000) {
          const first = sentByBridge.values().next().value;
          sentByBridge.delete(first);
        }
      } catch (err) {
        console.error('[haven-wa-bridge] Message handler error:', err);
      }
    }
  });
}

startBridge().catch(err => {
  console.error('[haven-wa-bridge] Fatal startup error:', err);
  process.exit(1);
});
