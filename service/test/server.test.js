const test = require('node:test');
const assert = require('node:assert');
const { parseSendRequest, isLocalHost, qrSvg } = require('../server');

test('accepts a normal request', () => {
  const job = parseSendRequest({ numbers: ['919876543210'], pdf: 'C:\\Export\\WhatsApp_Invoice.pdf', caption: 'hi' });
  assert.deepStrictEqual(job.numbers, ['919876543210']);
});

test('rejects bad numbers, missing numbers and non-pdf files', () => {
  assert.throws(() => parseSendRequest({ numbers: ['98765'], pdf: 'a.pdf' }), /invalid mobile/);
  assert.throws(() => parseSendRequest({ numbers: [], pdf: 'a.pdf' }), /no mobile/);
  assert.throws(() => parseSendRequest({ numbers: ['919876543210'], pdf: 'C:\\secret.txt' }), /\.pdf/);
  assert.throws(() => parseSendRequest(undefined), /JSON/);
});

test('only answers to localhost names', () => {
  assert.ok(isLocalHost('127.0.0.1:9340'));
  assert.ok(isLocalHost('localhost:9340'));
  assert.ok(!isLocalHost('evil.example:9340'));
  assert.ok(!isLocalHost(undefined));
});

test('draws a QR code for a WhatsApp-sized payload', () => {
  const svg = qrSvg('2@' + 'x'.repeat(230));
  assert.match(svg, /^<svg[\s\S]*<path d="M/);
});
