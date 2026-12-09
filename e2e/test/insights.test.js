import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createDatabase, startApp, browser, adminLogin, plain, cli } from './harness.js';

let db, app, admin;
const ids = {};
const idOf = r => Number(/\/(\d+)(?:\?|$)/.exec(r.location)[1]);
const UA = 'Mozilla/5.0 (X11; Linux x86_64) Chrome/120 Safari/537.36';
const visit = (b, p, headers = {}) => b.get(p, { headers: { 'user-agent': UA, ...headers } });
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function live(minVisitors = 0) {
  for (let i = 0; i < 40; i++) { const l = (await admin.get('/admin/api/live')).json; if (l.visitorsNow >= minVisitors) return l; await sleep(150); }
  return (await admin.get('/admin/api/live')).json;
}

before(async () => {
  db = await createDatabase();
  app = await startApp(db.url);
  admin = await adminLogin(app);
  const col = idOf(await admin.post('/admin/collections', { title: 'Hats' }));
  ids.hat = idOf(await admin.post('/admin/products', { title: 'Red Hat', price: '20.00', status: 'active', track_inventory: 'on', stock: '10', sku: 'HAT-R', collections: String(col) }));
  ids.scarf = idOf(await admin.post('/admin/products', { title: '=HYPERLINK("http://evil")', price: '8.00', status: 'active', track_inventory: 'on', stock: '4', sku: 'SC-1' }));
  await admin.post('/admin/discounts', { title: 'Ten', code: 'TEN', kind: 'percent', value: '10', applies_to: 'all', active: 'on' });
});
after(async () => { await app.stop(); await db.drop(); });

test('visitors are counted with their traffic source (direct, search, social, referral, campaign)', async () => {
  await visit(browser(app.base), '/');
  await visit(browser(app.base), '/products', { referer: 'https://www.google.com/search?q=hats' });
  await visit(browser(app.base), '/', { referer: 'https://t.co/abc' });
  await visit(browser(app.base), '/', { referer: 'https://blog.example.org/post' });
  await visit(browser(app.base), '/?utm_source=Newsletter&utm_medium=email');
  const l = await live(5);
  assert.equal(l.visitorsNow, 5);
  const src = Object.fromEntries(l.sources.map(s => [s.source, s]));
  for (const k of ['direct', 'google', 'twitter', 'blog.example.org', 'newsletter']) assert.ok(src[k], `${k} in ${JSON.stringify(l.sources)}`);
  const rows = await db.query("select source, medium from page_views where source in ('google','twitter','newsletter','blog.example.org') order by source");
  assert.deepEqual(rows.map(r => r.source + ':' + r.medium), ['blog.example.org:referral', 'google:organic', 'newsletter:email', 'twitter:social']);
});

test('what is not counted: bots, the admin, assets, API calls, 404s and own-site referrers', async () => {
  const before = Number((await db.query('select count(*) n from page_views'))[0].n);
  await browser(app.base).get('/', { headers: { 'user-agent': 'Googlebot/2.1' } });
  await browser(app.base).get('/assets/theme.css', { headers: { 'user-agent': UA } });
  await visit(browser(app.base), '/nope-nope');
  await admin.get('/admin');
  await visit(browser(app.base), '/robots.txt');
  await sleep(700);
  assert.equal(Number((await db.query('select count(*) n from page_views'))[0].n), before);
  const b = browser(app.base);
  await visit(b, '/', { referer: app.base + '/products' });
  await sleep(700);
  assert.equal((await db.query("select source from page_views where referrer_host like '127.0.0.1%' or referrer_host like 'localhost%'")).length, 0);
});

test('first-touch source sticks for the visit and is saved on the order', async () => {
  const b = browser(app.base);
  await visit(b, '/?utm_source=spring-mailer&utm_medium=email');
  assert.ok(b.jar.get('mise_vid')); assert.match(decodeURIComponent(b.jar.get('mise_src')), /^spring-mailer\|email\|/);
  await visit(b, '/products'); // later pages with no referrer keep the source
  await b.postFollow('/cart/add', { product_id: ids.hat, qty: '2' });
  const r = await b.post('/checkout', { email: 'src@example.com', name: 'S', line1: '2 Road', city: 'Bath', postal: 'BA1', country: 'UK' });
  assert.equal(r.status, 303);
  assert.equal((await db.query("select source from orders where email='src@example.com'"))[0].source, 'spring-mailer');
  await sleep(500);
  const pv = await db.query("select source from page_views where path = '/products' and visitor = $1", [b.jar.get('mise_vid')]);
  assert.equal(pv[0].source, 'spring-mailer');
});

test('more orders for the reports: organic, direct with a code, cancelled and refunded', async () => {
  const buy = async ({ id, qty, ref, code, email }) => {
    const b = browser(app.base);
    await visit(b, '/', ref ? { referer: ref } : {});
    await b.postFollow('/cart/add', { product_id: id, qty: String(qty) });
    if (code) await b.post('/cart/discount', { code });
    const r = await b.post('/checkout', { email, name: 'N', line1: '3 Lane', city: 'Ely', postal: 'CB7', country: 'UK' });
    assert.equal(r.status, 303, plain(r.text).slice(0, 300));
    return (await db.query('select id from orders where email=$1', [email]))[0].id;
  };
  ids.o2 = await buy({ id: ids.hat, qty: 1, ref: 'https://duckduckgo.com/', email: 'duck@example.com' });
  ids.o3 = await buy({ id: ids.scarf, qty: 2, code: 'TEN', email: 'ten@example.com' });
  ids.o4 = await buy({ id: ids.hat, qty: 1, email: 'cx@example.com' });
  await admin.post(`/admin/orders/${ids.o2}/paid`, {});
  await admin.post(`/admin/orders/${ids.o2}/refund`, { amount: '5.00', reason: 'late' });
  await admin.post(`/admin/orders/${ids.o4}/cancel`, { reason: 'dup', restock: 'on' });
});

test('dashboard: sales totals, to-do counts and low stock', async () => {
  const l = (await admin.get('/admin/api/live')).json;
  const t = plain((await admin.get('/admin')).text);
  assert.match(t, /Orders waiting to be confirmed/); assert.match(t, /Orders to ship/); assert.match(t, /Open returns/);
  const [{ n, net }] = await db.query("select count(*)::int n, coalesce(sum(total_cents - refunded_cents),0)::int net from orders where status <> 'cancelled'");
  assert.equal(l.ordersToday, n);
  assert.equal(l.netToday, net);
  assert.match(t, new RegExp(`\\$${(net / 100).toFixed(2).replace(/\B(?=(\d{3})+(?!\d))/g, ',')}`));
  assert.match(t, /Low stock[\s\S]*=HYPERLINK/); // scarf stock is 2
  assert.match(t, /Sources[\s\S]*direct/);
  assert.equal(l.perMinute.length, 30); assert.ok(l.viewsLast30 >= 5);
});

const range = '?from=2020-01-01&to=2099-01-01';
test('every report runs and has the expected numbers', async () => {
  for (const key of ['sales', 'products', 'collections', 'order-sources', 'order-status', 'discounts', 'traffic', 'pages', 'customers', 'inventory']) {
    const r = await admin.get(`/admin/reports/${key}${range}`);
    assert.equal(r.status, 200, key); assert.match(plain(r.text), /Download CSV/);
  }
  assert.equal((await admin.get('/admin/reports/nope')).status, 404);
  const sales = plain((await admin.get(`/admin/reports/sales${range}&group=month`)).text);
  assert.match(sales, /Total/);
  const prod = plain((await admin.get(`/admin/reports/products${range}`)).text);
  assert.match(prod, /Red Hat\s+3\s+\$60\.00/); // orders 1 (2) + 2 (1); the cancelled one is excluded
  const coll = plain((await admin.get(`/admin/reports/collections${range}`)).text);
  assert.match(coll, /Hats\s+3\s+\$60\.00/);
  const srcs = plain((await admin.get(`/admin/reports/order-sources${range}`)).text);
  assert.match(srcs, /spring-mailer\s+1/); assert.match(srcs, /duckduckgo\s+1/);
  const disc = plain((await admin.get(`/admin/reports/discounts${range}`)).text);
  assert.match(disc, /TEN\s+1\s+\$1\.60/);
  const traffic = plain((await admin.get(`/admin/reports/traffic${range}`)).text);
  assert.match(traffic, /google/); assert.match(traffic, /newsletter/);
  const cust = plain((await admin.get(`/admin/reports/customers${range}`)).text);
  assert.match(cust, /src@example\.com/); assert.doesNotMatch(cust, /cx@example\.com/);
  const inv = plain((await admin.get('/admin/reports/inventory')).text);
  assert.match(inv, /HAT-R/); assert.match(inv, /SC-1/);
  const st = plain((await admin.get(`/admin/reports/order-status${range}`)).text);
  assert.match(st, /cancelled/); assert.match(st, /pending/);
});

test('reports honour the date range', async () => {
  const empty = plain((await admin.get('/admin/reports/products?from=2020-01-01&to=2020-01-31')).text);
  assert.match(empty, /No data in this range/);
  const today = new Date().toISOString().slice(0, 10);
  assert.doesNotMatch(plain((await admin.get(`/admin/reports/products?from=${today}&to=${today}`)).text), /No data in this range/); // "to" is inclusive
  assert.equal((await admin.get('/admin/reports/sales?from=garbage&to=garbage')).status, 200);
});

test('CSV export: headers, money as plain decimals, and spreadsheet-formula protection', async () => {
  const r = await admin.get(`/admin/reports/products${range}&format=csv`);
  assert.equal(r.status, 200); assert.match(r.headers.get('content-type'), /text\/csv/); assert.match(r.headers.get('content-disposition'), /attachment; filename="products-/);
  const lines = r.text.replace(/^﻿/, '').trim().split(/\r?\n/);
  assert.equal(lines[0], '"Product","Units sold","Revenue"');
  assert.ok(lines.includes('"Red Hat","3",60.00'), lines.join('\n'));
  const evil = lines.find(l => l.includes('HYPERLINK'));
  assert.ok(evil.startsWith('"\'=HYPERLINK('), evil);
  const sales = (await admin.get(`/admin/reports/sales${range}&format=csv`)).text;
  assert.match(sales, /"Period","Orders"/);
});

test('reports need a signed-in admin', async () => {
  const anon = browser(app.base);
  assert.equal((await anon.get('/admin/reports/sales')).status, 303);
  assert.equal((await anon.get('/admin/reports/sales?format=csv')).status, 303);
});

test('admin lists paginate', async () => {
  for (let i = 0; i < 22; i++) await admin.post('/admin/blog', { title: `Post ${i}`, body: 'x', status: 'draft' });
  const p1 = plain((await admin.get('/admin/blog')).text);
  assert.match(p1, /Page 1 of 2/); assert.match(p1, /Next/);
  const p2 = plain((await admin.get('/admin/blog?page=2')).text);
  assert.match(p2, /Page 2 of 2/); assert.match(p2, /Previous/);
  assert.equal((await admin.get('/admin/blog?page=999')).status, 200);
});

test('rate limiting: sign-in attempts are throttled', async () => {
  const limited = await startApp(db.url, { RATE_LIMIT_PER_MINUTE: '1000' });
  try {
    const b = browser(limited.base);
    const codes = [];
    for (let i = 0; i < 12; i++) codes.push((await b.post('/admin/login', { email: 'owner@shop.test', password: 'wrong wrong' })).status);
    assert.ok(codes.slice(0, 10).every(c => c === 401), codes.join());
    assert.ok(codes.slice(10).every(c => c === 429), codes.join());
  } finally { await limited.stop(); }
});

test('migrations: status, down and up again through the CLI', async () => {
  const fresh = await createDatabase();
  try {
    assert.equal(cli(fresh.url, 'up').code, 0);
    assert.match(cli(fresh.url, 'status').out, /0006/);
    assert.equal(cli(fresh.url, 'down', '6').code, 0);
    assert.equal((await fresh.query("select count(*)::int n from information_schema.tables where table_name in ('orders','products','themes')"))[0].n, 0);
    assert.equal(cli(fresh.url, 'up').code, 0);
    assert.equal((await fresh.query("select count(*)::int n from information_schema.tables where table_name in ('orders','products','themes')"))[0].n, 3);
  } finally { await fresh.drop(); }
});

test('first-run setup: with no admin yet, the setup page creates one', async () => {
  const fresh = await createDatabase();
  const a = await startApp(fresh.url, { ADMIN_EMAIL: '', ADMIN_PASSWORD: '' });
  try {
    const b = browser(a.base);
    assert.match(plain((await b.get('/admin/login')).text), /Create the first one/);
    const bad = await b.post('/admin/setup', { name: '', email: 'bad', password: 'short' });
    assert.equal(bad.status, 422);
    const ok = await b.post('/admin/setup', { name: 'Owner', email: 'me@shop.test', password: 'long enough pw' });
    assert.equal(ok.status, 303);
    assert.match(plain((await b.get('/admin')).text), /Dashboard/);
    await b.post('/admin/logout', {});
    assert.equal((await b.get('/admin')).status, 303);
  } finally { await a.stop(); await fresh.drop(); }
});
