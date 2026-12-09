// Starts a real Mise against a throwaway Postgres database; gives tests a browser-like client (cookie jar, forms, multipart).
import { spawn, spawnSync } from 'node:child_process';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomBytes } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import pg from 'pg';

const here = path.dirname(fileURLToPath(import.meta.url));
export const appDir = path.resolve(here, '../../Mise');
export const dll = process.env.MISE_DLL || path.join(appDir, 'bin/Release/net8.0/Mise.dll');
export const adminUrl = process.env.PG_ADMIN_URL || 'postgres://postgres:postgres@localhost:5432/postgres';

function isolatedCwd() { return fs.mkdtempSync(path.join(os.tmpdir(), 'mise-e2e-')); }

export function freePort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer().listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => resolve(p)); });
    s.on('error', reject);
  });
}

export async function createDatabase() {
  const name = 'mise_e2e_' + randomBytes(4).toString('hex');
  const admin = new pg.Client({ connectionString: adminUrl });
  await admin.connect(); await admin.query(`create database ${name}`); await admin.end();
  const url = new URL(adminUrl); url.pathname = '/' + name;
  return {
    name, url: url.toString(),
    async query(sql, params) { const c = new pg.Client({ connectionString: url.toString() }); await c.connect(); try { return (await c.query(sql, params)).rows; } finally { await c.end(); } },
    async drop() { const a = new pg.Client({ connectionString: adminUrl }); await a.connect(); await a.query(`drop database if exists ${name} with (force)`); await a.end(); },
  };
}

export function cli(dbUrl, ...args) {
  const r = spawnSync('dotnet', [dll, 'migrate', ...args], { env: { ...process.env, DATABASE_URL: dbUrl }, encoding: 'utf8', cwd: isolatedCwd() });
  return { code: r.status, out: (r.stdout || '') + (r.stderr || '') };
}

export async function startApp(dbUrl, extraEnv = {}) {
  const port = await freePort();
  const env = { ...process.env, PORT: String(port), DATABASE_URL: dbUrl, PBKDF2_ITERATIONS: '1000', MIGRATE_ON_START: 'true', UPLOADS_DIR: path.join(isolatedCwd(), 'uploads'),
    RATE_LIMIT_PER_MINUTE: '1000', ADMIN_EMAIL: 'owner@shop.test', ADMIN_PASSWORD: 'correct horse', ...extraEnv };
  const child = spawn('dotnet', [dll], { env, cwd: isolatedCwd() });
  let log = '';
  const listeners = new Set();
  const onData = d => { log += d; listeners.forEach(f => f()); };
  child.stdout.on('data', onData); child.stderr.on('data', onData);
  const base = `http://127.0.0.1:${port}`;
  const app = {
    base, port, get log() { return log; },
    waitForLog(re, ms = 8000, from = 0) {
      return new Promise((resolve, reject) => {
        const check = () => { const m = re.exec(log.slice(from)); if (m) { listeners.delete(check); clearTimeout(t); resolve(m); } };
        const t = setTimeout(() => { listeners.delete(check); reject(new Error(`timed out waiting for ${re}\n--- app log ---\n${log}`)); }, ms);
        listeners.add(check); check();
      });
    },
    async stop() { child.kill('SIGTERM'); await new Promise(r => { child.on('exit', r); setTimeout(r, 3000); }); },
  };
  const deadline = Date.now() + 20000;
  for (;;) {
    try { if ((await fetch(base + '/health')).ok) break; } catch {}
    if (child.exitCode !== null) throw new Error('app exited early:\n' + log);
    if (Date.now() > deadline) throw new Error('app did not start:\n' + log);
    await new Promise(r => setTimeout(r, 100));
  }
  return app;
}

/** A tiny browser: keeps cookies, never follows redirects on its own (tests look at them), posts forms. */
export function browser(base) {
  const jar = new Map();
  const b = {
    jar,
    async req(method, p, { form, multipart, headers = {} } = {}) {
      const h = { ...headers };
      if (jar.size) h.cookie = [...jar].map(([k, v]) => `${k}=${v}`).join('; ');
      let body;
      if (form) { body = new URLSearchParams(Object.entries(form).flatMap(([k, v]) => Array.isArray(v) ? v.map(x => [k, x]) : [[k, v]])); h['content-type'] = 'application/x-www-form-urlencoded'; }
      if (multipart) body = multipart;
      const res = await fetch(base + p, { method, headers: h, body, redirect: 'manual' });
      for (const sc of res.headers.getSetCookie()) {
        const [pair, ...attrs] = sc.split('; ');
        const i = pair.indexOf('='); const name = pair.slice(0, i), val = pair.slice(i + 1);
        if (val === '' || attrs.some(a => /^Max-Age=0$/i.test(a))) jar.delete(name); else jar.set(name, val);
      }
      const text = await res.text();
      let json; try { json = JSON.parse(text); } catch {}
      return { status: res.status, text, json, headers: res.headers, location: res.headers.get('location') };
    },
    get: (p, o) => b.req('GET', p, o),
    post: (p, form, o) => b.req('POST', p, { form, ...o }),
    /** Follows redirects (like a browser) and returns the final response. */
    async follow(r, max = 5) { while (r.location && max-- > 0) r = await b.get(r.location); return r; },
    async postFollow(p, form) { return b.follow(await b.post(p, form)); },
  };
  return b;
}

export async function adminLogin(app, email = 'owner@shop.test', password = 'correct horse') {
  const b = browser(app.base);
  const r = await b.post('/admin/login', { email, password });
  if (r.status !== 303) throw new Error('admin login failed: ' + r.status + r.text.slice(0, 300));
  return b;
}

export const plain = html => html.replace(/<script[\s\S]*?<\/script>/g, '').replace(/<style[\s\S]*?<\/style>/g, '').replace(/<[^>]+>/g, ' ').replace(/&amp;/g, '&').replace(/&quot;/g, '"').replace(/&#39;|&#x27;/g, "'").replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/\s+/g, ' ');

/** Minimal SMTP sink: accepts any mail and keeps the messages. */
export async function smtpSink() {
  const port = await freePort(); const mails = [];
  const server = net.createServer(sock => {
    let data = false, cur = { to: [], raw: '' }; let buf = '';
    sock.write('220 sink ready\r\n');
    sock.on('data', d => {
      buf += d.toString('utf8');
      for (;;) {
        if (data) { const i = buf.indexOf('\r\n.\r\n'); if (i < 0) { return; } cur.raw = buf.slice(0, i); buf = buf.slice(i + 5); data = false; mails.push(cur); cur = { to: [], raw: '' }; sock.write('250 queued\r\n'); continue; }
        const i = buf.indexOf('\r\n'); if (i < 0) return; const line = buf.slice(0, i); buf = buf.slice(i + 2);
        if (/^EHLO|^HELO/i.test(line)) sock.write('250 sink\r\n');
        else if (/^MAIL FROM/i.test(line)) sock.write('250 ok\r\n');
        else if (/^RCPT TO:/i.test(line)) { cur.to.push(/<([^>]+)>/.exec(line)[1]); sock.write('250 ok\r\n'); }
        else if (/^DATA/i.test(line)) { data = true; sock.write('354 go\r\n'); }
        else if (/^QUIT/i.test(line)) { sock.write('221 bye\r\n'); sock.end(); }
        else sock.write('250 ok\r\n');
      }
    });
    sock.on('error', () => {});
  });
  await new Promise(r => server.listen(port, '127.0.0.1', r));
  return { port, mails, close: () => new Promise(r => server.close(r)) };
}

/** The readable text of a mail captured by the SMTP sink (decodes the base64 text/plain part). */
export function mailText(m) {
  const part = /Content-Type: text\/plain[^\r\n]*\r\n(?:Content-Transfer-Encoding: (\w+)\r\n)?\r\n([\s\S]*?)\r\n--/.exec(m.raw);
  if (!part) return m.raw;
  return part[1] === 'base64' ? Buffer.from(part[2].replace(/\r\n/g, ''), 'base64').toString('utf8') : part[2];
}
