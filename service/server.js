// Local WhatsApp sender for the Tally add-on.
//
// Runs as the Windows service "TallyWhatsApp" (install.ps1 wraps it with WinSW,
// which starts it at boot and restarts it when it crashes). It keeps one
// whatsapp-web.js session open and listens on 127.0.0.1 only. The COM DLL
// inside Tally posts { numbers, pdf, caption } to /send; the reply body is a
// single "Success: ..." or "Error: ..." line; the DLL logs it and shows errors.
//
// Open http://127.0.0.1:9340/ in a browser to scan the WhatsApp QR code.

const fs = require('fs');
const path = require('path');
const express = require('express');
const { Client, LocalAuth, MessageMedia } = require('whatsapp-web.js');
const QRCode = require('qrcode-terminal/vendor/QRCode');
const QRErrorCorrectLevel = require('qrcode-terminal/vendor/QRCode/QRErrorCorrectLevel');

const PORT = Number(process.env.WA_PORT) || 9340;
// The service sets WA_DATA_DIR to %ProgramData%\TallyWhatsAppSender. The
// WhatsApp login lives there, so reinstalling the code keeps the link.
const DATA_DIR = process.env.WA_DATA_DIR || path.join(__dirname, 'data');
const ACK_TIMEOUT_MS = 60000;

// WinSW writes stdout to %ProgramData%\TallyWhatsAppSender\logs.
function log(message) {
  console.log(`${new Date().toISOString()}  ${message}`);
}

// Validates what the DLL sends. Numbers arrive already normalised (country
// code + digits); anything else is rejected rather than guessed at.
function parseSendRequest(body) {
  if (!body || typeof body !== 'object') throw new Error('request body must be JSON');
  const { numbers, pdf, caption } = body;
  if (!Array.isArray(numbers) || numbers.length === 0) throw new Error('no mobile number was given');
  for (const n of numbers) {
    if (typeof n !== 'string' || !/^\d{8,15}$/.test(n)) throw new Error(`invalid mobile number: ${n}`);
  }
  if (typeof pdf !== 'string' || !pdf.toLowerCase().endsWith('.pdf')) throw new Error('pdf must be a path to a .pdf file');
  return { numbers, pdf, caption: typeof caption === 'string' ? caption : '' };
}

// Only answer requests addressed to this machine by name. A web page cannot
// rebind its own hostname to 127.0.0.1 and drive the sender that way.
function isLocalHost(hostHeader) {
  return hostHeader === `127.0.0.1:${PORT}` || hostHeader === `localhost:${PORT}`;
}

function qrSvg(text) {
  const qr = new QRCode(-1, QRErrorCorrectLevel.L);
  qr.addData(text);
  qr.make();
  const size = qr.getModuleCount();
  let d = '';
  for (let r = 0; r < size; r++) {
    for (let c = 0; c < size; c++) {
      if (qr.isDark(r, c)) d += `M${c + 4} ${r + 4}h1v1h-1z`;
    }
  }
  const box = size + 8;
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${box} ${box}" width="320" height="320" shape-rendering="crispEdges"><rect width="${box}" height="${box}" fill="#fff"/><path d="${d}"/></svg>`;
}

// The installed Google Chrome: WA_CHROME_PATH (set by install.ps1), then PATH,
// then the usual install folders (Windows and macOS do not put Chrome on PATH).
// puppeteer's own download is never used: npm 11 blocks the script that fetches it.
function findChrome() {
  if (process.env.WA_CHROME_PATH) return process.env.WA_CHROME_PATH;
  const names = ['chrome.exe', 'google-chrome', 'google-chrome-stable', 'chromium', 'chromium-browser'];
  const candidates = (process.env.PATH || '')
    .split(path.delimiter)
    .filter(Boolean)
    .flatMap((dir) => names.map((name) => path.join(dir, name)));
  candidates.push('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome');
  for (const base of [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA]) {
    if (base) candidates.push(path.join(base, 'Google', 'Chrome', 'Application', 'chrome.exe'));
  }
  return candidates.find((candidate) => fs.existsSync(candidate)) || null;
}

const chromePath = findChrome();

// ----- WhatsApp ---------------------------------------------------------------

let state = 'starting'; // starting | qr | ready
let lastQr = null;

const client = new Client({
  authStrategy: new LocalAuth({ dataPath: path.join(DATA_DIR, 'wwebjs-auth') }),
  webVersionCache: { type: 'local', path: path.join(DATA_DIR, 'wwebjs-cache') },
  puppeteer: {
    headless: true,
    executablePath: chromePath || undefined,
    // The service runs as LocalSystem, where Chrome's sandbox cannot start.
    args: ['--no-sandbox', '--disable-setuid-sandbox'],
  },
});

client.on('qr', (qr) => {
  state = 'qr';
  lastQr = qr;
  log(`not logged in - scan the QR code at http://127.0.0.1:${PORT}/`);
});

client.on('ready', () => {
  state = 'ready';
  lastQr = null;
  log('WhatsApp is ready');
});

client.on('auth_failure', (message) => log(`auth failure: ${message}`));

// At boot the service often starts before the network is up, so the first
// load of WhatsApp Web fails. Keep retrying instead of exiting.
const RETRY_MS = 30000;
function startWhatsApp() {
  state = 'starting';
  client.initialize().catch(async (err) => {
    log(`initialize failed: ${err.message} - retrying in ${RETRY_MS / 1000} s`);
    try {
      await client.destroy();
    } catch {}
    setTimeout(startWhatsApp, RETRY_MS);
  });
}

client.on('disconnected', async (reason) => {
  log(`disconnected: ${reason} - restarting the WhatsApp session`);
  try {
    await client.destroy();
  } catch {}
  startWhatsApp();
});

async function waitForServerAck(id) {
  const deadline = Date.now() + ACK_TIMEOUT_MS;
  while (Date.now() < deadline) {
    const msg = await client.getMessageById(id);
    if (msg && msg.ack >= 1) return;
    await new Promise((resolve) => setTimeout(resolve, 2000));
  }
  throw new Error('WhatsApp did not confirm the message within 60 seconds');
}

async function sendInvoice({ numbers, pdf, caption }) {
  if (state !== 'ready') {
    throw new Error(
      `WhatsApp is not logged in on this PC. Open http://127.0.0.1:${PORT}/ and scan the QR code, then save the voucher again.`,
    );
  }
  if (!fs.existsSync(pdf)) throw new Error(`the invoice PDF was not found at ${pdf}`);

  const media = MessageMedia.fromFilePath(pdf);
  for (const number of numbers) {
    const wid = await client.getNumberId(number);
    if (!wid) throw new Error(`${number} is not on WhatsApp`);
    const msg = await client.sendMessage(wid._serialized, media, { caption, sendMediaAsDocument: true });
    await waitForServerAck(msg.id._serialized);
    log(`sent ${path.basename(pdf)} to ${number}`);
  }
}

// One send at a time: whatsapp-web.js drives a single browser tab.
let queue = Promise.resolve();
function enqueue(job) {
  const run = queue.then(job, job);
  queue = run.catch(() => {});
  return run;
}

// ----- HTTP -------------------------------------------------------------------

const app = express();

app.use((req, res, next) => (isLocalHost(req.headers.host) ? next() : res.status(403).send('Error: forbidden')));
app.use(express.json());

app.get('/', (req, res) => {
  const body =
    state === 'ready'
      ? '<h2>WhatsApp is linked. Tally can send invoices.</h2>'
      : state === 'qr'
        ? `<h2>Scan with your phone: WhatsApp &gt; Settings &gt; Linked devices &gt; Link a device</h2>${qrSvg(lastQr)}`
        : '<h2>Starting WhatsApp, please wait...</h2>';
  res.send(
    `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Tally WhatsApp</title>` +
      (state === 'ready' ? '' : '<meta http-equiv="refresh" content="5">') +
      `</head><body style="font-family:sans-serif;text-align:center;padding:2em">${body}</body></html>`,
  );
});

app.get('/health', (req, res) => res.json({ state }));

app.post('/send', async (req, res) => {
  let job;
  try {
    job = parseSendRequest(req.body);
  } catch (err) {
    return res.status(400).type('text').send(`Error: ${err.message}`);
  }
  log(`send ${job.pdf} to ${job.numbers.join(', ')}`);
  try {
    await enqueue(() => sendInvoice(job));
    res.type('text').send(`Success: invoice sent on WhatsApp to ${job.numbers.join(', ')}`);
  } catch (err) {
    log(`send failed: ${err.message}`);
    res.status(500).type('text').send(`Error: ${err.message}`);
  }
});

if (require.main === module) {
  // Exit on anything unexpected; the service manager restarts us clean.
  process.on('uncaughtException', (err) => {
    log(`crash: ${err.stack || err}`);
    process.exit(1);
  });
  process.on('unhandledRejection', (err) => {
    log(`crash: ${(err && err.stack) || err}`);
    process.exit(1);
  });
  if (!chromePath) {
    log('Google Chrome not found. Install it, or set WA_CHROME_PATH to chrome.exe.');
    process.exit(1);
  }
  log(`using Chrome at ${chromePath}`);
  fs.mkdirSync(DATA_DIR, { recursive: true });
  // Express 5 hands a listen error (port taken) to this callback.
  app.listen(PORT, '127.0.0.1', (err) => {
    if (err) {
      log(`cannot listen on 127.0.0.1:${PORT}: ${err.message}`);
      process.exit(1);
    }
    log(`listening on http://127.0.0.1:${PORT}/`);
  });

  // Windows service stop and shutdown send Ctrl+C (WinSW). Close Chrome
  // properly so the WhatsApp login it keeps on disk is saved, not cut off.
  let stopping = false;
  const shutdown = async (signal) => {
    if (stopping) return;
    stopping = true;
    log(`${signal} - closing WhatsApp`);
    try {
      await client.destroy();
    } catch {}
    process.exit(0);
  };
  process.on('SIGINT', () => shutdown('SIGINT'));
  process.on('SIGTERM', () => shutdown('SIGTERM'));

  startWhatsApp();
}

module.exports = { parseSendRequest, isLocalHost, qrSvg };
