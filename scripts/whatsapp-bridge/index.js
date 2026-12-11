/**
 * Haven Server CS — Personal WhatsApp QR Linked-Device Bridge
 *
 * Pairs with your personal WhatsApp account via QR code (in terminal OR live inside Haven Admin UI)
 * and forwards inbound text, photo, and voice-note messages to haven-server-cs (/whatsapp/bridge/webhook).
 * Also accepts NDJSON proactive send commands on stdin from WhatsAppBridgeSupervisor (reminders/alerts).
 */
import makeWASocket, {
  DisconnectReason,
  downloadMediaMessage,
  fetchLatestBaileysVersion,
  useMultiFileAuthState
} from '@whiskeysockets/baileys';
import pino from 'pino';
import QRCode from 'qrcode';
import qrcodeTerminal from 'qrcode-terminal';
import readline from 'node:readline';

const HAVEN_URL = (process.env.HAVEN_URL || 'http://127.0.0.1:18799').replace(/\/+$/, '');
const WA_SECRET = process.env.HAVEN_WA_SECRET || '';
const AUTH_DIR = process.env.WA_AUTH_DIR || './auth_state';
const ALLOW_SELF_CHAT = (process.env.WA_ALLOW_SELF_CHAT || 'true').toLowerCase() !== 'false';
const EMIT_QR_JSON = process.env.HAVEN_WA_EMIT_QR_JSON === '1';

const logger = pino({ level: process.env.LOG_LEVEL || 'warn' });
const sentByBridge = new Set();
let activeSock = null;

function emitEvent(obj) {
  if (EMIT_QR_JSON) {
    process.stdout.write(`HAVEN_WA_EVENT:${JSON.stringify(obj)}\n`);
  }
}

function trackSentId(id) {
  if (!id) return;
  sentByBridge.add(id);
  if (sentByBridge.size > 1000) {
    const first = sentByBridge.values().next().value;
    sentByBridge.delete(first);
  }
}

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

// Accept proactive outbound messages over stdin from Haven's WhatsAppBridgeSupervisor
if (process.stdin && !process.stdin.isTTY) {
  const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
  rl.on('line', async (line) => {
    const trimmed = line.trim();
    if (!trimmed) return;
    try {
      const cmd = JSON.parse(trimmed);
      if (cmd.type === 'send' && activeSock && cmd.to) {
        const jid = cmd.to.includes('@') ? cmd.to : `${cmd.to.replace(/\D+/g, '')}@s.whatsapp.net`;
        if (cmd.audio_base64) {
          const sent = await activeSock.sendMessage(jid, {
            audio: Buffer.from(cmd.audio_base64, 'base64'),
            mimetype: cmd.audio_mime || 'audio/ogg; codecs=opus',
            ptt: true
          });
          trackSentId(sent?.key?.id);
        }
        if (cmd.image_base64) {
          const sent = await activeSock.sendMessage(jid, {
            image: Buffer.from(cmd.image_base64, 'base64'),
            caption: cmd.text || ''
          });
          trackSentId(sent?.key?.id);
        } else if (cmd.text) {
          const sent = await activeSock.sendMessage(jid, { text: cmd.text });
          trackSentId(sent?.key?.id);
        }
      }
    } catch (err) {
      console.warn('[haven-wa-bridge] stdin command error:', err.message);
    }
  });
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
  activeSock = sock;

  sock.ev.on('creds.update', saveCreds);

  sock.ev.on('connection.update', async ({ connection, lastDisconnect, qr }) => {
    if (qr) {
      if (EMIT_QR_JSON) {
        try {
          const dataUrl = await QRCode.toDataURL(qr, { width: 260, margin: 2 });
          emitEvent({ type: 'qr', data_url: dataUrl });
        } catch (err) {
          console.warn('[haven-wa-bridge] QR render error:', err.message);
        }
      } else {
        console.log('\n[haven-wa-bridge] Scan this QR code in WhatsApp -> Settings -> Linked Devices:\n');
        qrcodeTerminal.generate(qr, { small: true });
      }
    }

    if (connection === 'open') {
      const jid = (sock.user?.id || '').split(':')[0];
      emitEvent({ type: 'status', state: 'open', jid });
      console.log(`[haven-wa-bridge] Connected to WhatsApp (${jid}) -> ${HAVEN_URL}/whatsapp/bridge/webhook`);
    } else if (connection === 'close') {
      const code = lastDisconnect?.error?.output?.statusCode;
      const loggedOut = code === DisconnectReason.loggedOut;
      if (loggedOut) emitEvent({ type: 'status', state: 'logged_out' });
      console.warn(`[haven-wa-bridge] Connection closed (code=${code}). ${!loggedOut ? 'Reconnecting in 3s…' : 'Logged out.'}`);
      if (!loggedOut) setTimeout(startBridge, 3000);
    }
  });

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

        let audioBase64 = null;
        let audioMime = null;
        if (msg.message?.audioMessage) {
          try {
            const buf = await downloadMediaMessage(msg, 'buffer', {}, { logger, reuploadRequest: sock.updateMediaMessage });
            audioMime = msg.message.audioMessage.mimetype || 'audio/ogg; codecs=opus';
            audioBase64 = buf.toString('base64');
          } catch (err) {
            console.warn('[haven-wa-bridge] Could not download inbound voice note:', err.message);
          }
        }

        if (!text && !imageBase64 && !audioBase64) continue;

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
            audio_base64: audioBase64,
            audio_mime: audioMime,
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
          trackSentId(sent?.key?.id);
        } else if (data.reply) {
          const sent = await sock.sendMessage(remoteJid, { text: data.reply }, { quoted: msg });
          trackSentId(sent?.key?.id);
        }

        if (data.audio_base64) {
          const sentAudio = await sock.sendMessage(
            remoteJid,
            {
              audio: Buffer.from(data.audio_base64, 'base64'),
              mimetype: data.audio_mime || 'audio/ogg; codecs=opus',
              ptt: true
            },
            { quoted: msg }
          );
          trackSentId(sentAudio?.key?.id);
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
