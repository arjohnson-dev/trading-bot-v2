// Reference receiver for your other project. Requires Node.js 20+; no third-party packages.
import http from 'node:http';
import { createHmac, timingSafeEqual } from 'node:crypto';

const secret = process.env.TICKER_WEBHOOK_SECRET;
if (secret && secret.length < 32) throw new Error('An optional TICKER_WEBHOOK_SECRET must contain at least 32 characters.');
const seen = new Map();
const server = http.createServer(async (request, response) => {
  if (request.method !== 'POST' || request.url !== '/webhooks/ticker') {
    response.writeHead(404).end(); return;
  }
  try {
    let length = 0;
    const chunks = [];
    for await (const chunk of request) {
      length += chunk.length;
      if (length > 131072) { response.writeHead(413).end(); return; }
      chunks.push(chunk);
    }
    const raw = Buffer.concat(chunks);
    const timestamp = request.headers['x-ticker-timestamp'];
    const signature = request.headers['x-ticker-signature'];
    const eventId = request.headers['x-ticker-event-id'];
    if (typeof timestamp !== 'string' || !/^\d+$/.test(timestamp)
      || Math.abs(Date.now() / 1000 - Number(timestamp)) > 300
      || typeof eventId !== 'string' || !/^[0-9a-f]{32}$/.test(eventId)) {
      response.writeHead(401).end(); return;
    }
    if (secret) {
      if (typeof signature !== 'string' || !/^sha256=[0-9a-f]{64}$/.test(signature)) {
        response.writeHead(401).end(); return;
      }
      const expected = createHmac('sha256', secret).update(timestamp + '.').update(raw).digest();
      if (!timingSafeEqual(expected, Buffer.from(signature.slice(7), 'hex'))) {
        response.writeHead(401).end(); return;
      }
    }
    const event = JSON.parse(raw.toString('utf8'));
    if (event.id !== eventId) {
      response.writeHead(400).end(); return;
    }
    if (event.type === 'webhook.verification') {
      // Compatibility for older signed senders; new subscriptions do not issue challenges.
      if (!secret) { response.writeHead(400).end(); return; }
      if (typeof event.challenge !== 'string' || !/^[0-9a-f]{64}$/.test(event.challenge)) {
        response.writeHead(400).end(); return;
      }
      response.writeHead(200, { 'Content-Type': 'text/plain', 'Cache-Control': 'no-store' }).end(event.challenge);
      return;
    }
    if (event.type !== 'ticker.updated' || !Array.isArray(event.data)) {
      response.writeHead(400).end(); return;
    }
    for (const [id, expires] of seen) if (expires < Date.now()) seen.delete(id);
    if (!seen.has(eventId)) {
      // Replace this log with your application's update processing or fan-out to browsers.
      console.log(JSON.stringify(event));
      seen.set(eventId, Date.now() + 600000);
    }
    response.writeHead(204).end();
  } catch {
    response.writeHead(400).end();
  }
});
server.listen(Number(process.env.PORT ?? 5099), process.env.HOST ?? '127.0.0.1', () => console.log('Receiver listening on /webhooks/ticker'));
