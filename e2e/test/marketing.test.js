import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createDatabase, startApp, browser, adminLogin, plain, smtpSink, mailText } from './harness.js';

let db, app, admin, sink;
const ids = {};
const idOf = r => Number(/\/(\d+)(?:\?|$)/.exec(r.location)[1]);
const addr = { name: 'Pat', line1: '1 High Street', city: 'York', postal: 'YO1 7HH', country: 'UK' };

before(async () => {
  sink = await smtpSink();
  db = await createDatabase();
  app = await startApp(db.url, { SMTP_HOST: '127.0.0.1', SMTP_PORT: String(sink.port), SMTP_TLS: 'false' });
  admin = await adminLogin(app);
  const col = await admin.post('/admin/collections', { title: 'Sale' }); ids.sale = idOf(col);
  const mk = async f => idOf(await admin.post('/admin/products', { status: 'active', track_inventory: 'on', stock: '50', ...f }));
  ids.alpha = await mk({ title: 'Alpha', price: '40.00' });
  ids.beta = await mk({ title: 'Beta', price: '10.00', collections: String(ids.sale) });
});
after(async () => { await app.stop(); await sink.close(); await db.drop(); });

async function cartWith(items, code, shipping = 'standard') {
  const b = browser(app.base);
  b.jar.set('mise_cart', items.map(([id, q]) => `${id}:${q}`).join(','));
  if (code !== undefined) await b.post('/cart/discount', { code });
  const cart = plain((await b.get('/cart')).text);
  return { b, cart };
}
const total = t => /Total \$([\d,.]+)/.exec(t)?.[1];
async function discount(f) { const r = await admin.post("/admin/discounts", { active: "on", kind: "percent", applies_to: "all", value: "10", ...f }); assert.equal(r.status, 303, plain(r.text).slice(0, 400)); }

test('shipping: standard, express, and free over the threshold', async () => {
  assert.equal(total((await cartWith([[ids.alpha, 1]])).cart), '45.00');
  const { b } = await cartWith([[ids.alpha, 1]]);
  const co = await b.post('/checkout', { ...addr, email: 'x@example.com', shipping: 'express' });
  assert.equal(co.status, 303);
  assert.equal(Number((await db.query('select shipping_cents from orders order by id desc limit 1'))[0].shipping_cents), 1500);
  assert.match((await cartWith([[ids.alpha, 2]])).cart, /Shipping Free/);
  assert.equal(total((await cartWith([[ids.alpha, 2]])).cart), '80.00');
});

test('discount code: percent off, case-insensitive, shown in the cart', async () => {
  await discount({ title: 'Welcome', code: 'welcome10', value: '10' });
  const { cart } = await cartWith([[ids.alpha, 1]], 'Welcome10');
  assert.match(cart, /Welcome\s+-\$4\.00/); assert.equal(total(cart), '41.00');
});

test('discount code: unknown code is explained and costs nothing', async () => {
  const { cart } = await cartWith([[ids.alpha, 1]], 'NOPE');
  assert.match(cart, /discount code was not found/); assert.equal(total(cart), '45.00');
});

test('discount code: fixed amount, never more than the goods', async () => {
  await discount({ title: 'Five off', code: 'FIVEOFF', kind: 'fixed', value: '5.00' });
  assert.equal(total((await cartWith([[ids.alpha, 1]], 'FIVEOFF')).cart), '40.00');
  await discount({ title: 'Huge', code: 'HUGE', kind: 'fixed', value: '500.00' });
  assert.equal(total((await cartWith([[ids.beta, 1]], 'HUGE')).cart), '5.00'); // only shipping left
});

test('offers across shipping: free-shipping code', async () => {
  await discount({ title: 'Ship it', code: 'SHIPFREE', kind: 'free_shipping', value: '0' });
  const { cart } = await cartWith([[ids.alpha, 1]], 'SHIPFREE');
  assert.equal(total(cart), '40.00'); assert.match(cart, /Shipping Free/);
});

test('discount scoped to a collection only discounts those products', async () => {
  await discount({ title: 'Sale half', code: 'HALF', value: '50', applies_to: 'collection', target_id: String(ids.sale) });
  assert.equal(total((await cartWith([[ids.alpha, 1], [ids.beta, 1]], 'HALF')).cart), '50.00'); // 50 - 5 + 5 shipping
  const { cart } = await cartWith([[ids.alpha, 1]], 'HALF');
  assert.equal(total(cart), '45.00');
});

test('minimum subtotal, expiry and inactive codes are refused with a reason', async () => {
  await discount({ title: 'Big spender', code: 'MIN50', min_subtotal: '50.00' });
  assert.match((await cartWith([[ids.alpha, 1]], 'MIN50')).cart, /subtotal of at least \$50\.00/);
  assert.equal(total((await cartWith([[ids.alpha, 2]], 'MIN50')).cart), '77.00');
  const yesterday = new Date(Date.now() - 2 * 86400e3).toISOString().slice(0, 10);
  await discount({ title: 'Old', code: 'OLD', ends_at: yesterday });
  assert.match((await cartWith([[ids.alpha, 1]], 'OLD')).cart, /not valid right now/);
  await discount({ title: 'Off', code: 'OFF', active: undefined });
  assert.match((await cartWith([[ids.alpha, 1]], 'OFF')).cart, /not valid right now/);
});

test('usage limit: counted per order and then closed', async () => {
  await discount({ title: 'Once', code: 'ONCE', usage_limit: '1' });
  const a = await cartWith([[ids.alpha, 1]], 'ONCE');
  const r = await a.b.post('/checkout', { ...addr, email: 'once@example.com' });
  assert.equal(r.status, 303);
  assert.equal((await db.query("select used_count from discounts where code = 'ONCE'"))[0].used_count, 1);
  assert.equal((await db.query("select discount_code from orders where email = 'once@example.com'"))[0].discount_code, 'ONCE');
  assert.match((await cartWith([[ids.alpha, 1]], 'ONCE')).cart, /not valid right now/);
});

test('automatic offers apply on their own; the best money-off wins (no stacking)', async () => {
  await discount({ title: 'Autumn 15', automatic: 'on', value: '15' });
  let { cart } = await cartWith([[ids.alpha, 1]]);
  assert.match(cart, /Autumn 15\s+-\$6\.00/); assert.equal(total(cart), '39.00');
  ({ cart } = await cartWith([[ids.alpha, 1]], 'WELCOME10')); // 10% < 15%
  assert.equal(total(cart), '39.00');
  ({ cart } = await cartWith([[ids.alpha, 1]], 'FIVEOFF')); // $5 < $6
  assert.equal(total(cart), '39.00');
  ({ cart } = await cartWith([[ids.alpha, 1]], 'HUGE')); // bigger wins
  assert.equal(total(cart), '5.00');
});

test('discount form validation', async () => {
  const r = await admin.post('/admin/discounts', { title: '', kind: 'percent', value: '150', applies_to: 'product', active: 'on' });
  assert.equal(r.status, 422);
  const t = plain(r.text);
  assert.match(t, /Title is required/); assert.match(t, /Percent must be between 1 and 100/); assert.match(t, /Choose which product/); assert.match(t, /needs at least 3 characters/);
  const dup = await admin.post('/admin/discounts', { title: 'Dup', code: 'ONCE', kind: 'percent', value: '5', applies_to: 'all', active: 'on' });
  assert.equal(dup.status, 422); assert.match(plain(dup.text), /already used/);
  assert.match(plain((await admin.get('/admin/discounts')).text), /WELCOME10/);
});

test('editing and deleting a discount', async () => {
  const [d] = await db.query("select id from discounts where code = 'FIVEOFF'");
  const r = await admin.post(`/admin/discounts/${d.id}`, { title: 'Five off', code: 'FIVEOFF', kind: 'fixed', value: '3.00', applies_to: 'all', active: 'on' });
  assert.equal(r.status, 303);
  assert.equal(Number((await db.query('select value from discounts where id=$1', [d.id]))[0].value), 300);
  assert.match((await admin.get(`/admin/discounts/${d.id}`)).text, /value="3\.00"/);
  await admin.post(`/admin/discounts/${d.id}/delete`, {});
  assert.equal((await db.query('select count(*)::int n from discounts where id=$1', [d.id]))[0].n, 0);
});

// ---------------- real SMTP + email marketing ----------------
test('order emails are really sent over SMTP to the seller (and the customer)', async () => {
  await admin.postFollow('/admin/settings', { store_name: 'Mise Test Shop', seller_email: 'boss@shop.test', currency: 'USD', currency_symbol: '$', shipping_standard: '5.00', shipping_express: '15.00', free_over: '75.00', robots_index: 'on' });
  const before = sink.mails.length;
  const { b } = await cartWith([[ids.beta, 2]]);
  assert.equal((await b.post('/checkout', { ...addr, email: 'smtp@example.com', marketing: 'on' })).status, 303);
  for (let i = 0; i < 50 && sink.mails.length < before + 2; i++) await new Promise(r => setTimeout(r, 100));
  const got = sink.mails.slice(before);
  assert.deepEqual(got.map(m => m.to[0]).sort(), ['boss@shop.test', 'smtp@example.com']);
  const seller = got.find(m => m.to[0] === 'boss@shop.test');
  assert.match(seller.raw, /Subject: New order #\d+ from Pat/);
  assert.match(mailText(seller), /1 High Street/); assert.match(mailText(seller), /Customer: Pat <smtp@example\.com>/);
});

test('newsletter sign-up: validates, stores once, and appears in customers', async () => {
  const b = browser(app.base);
  let r = await b.postFollow('/subscribe', { email: 'nope' });
  assert.match(plain(r.text), /valid email/);
  r = await b.post('/subscribe', { email: 'Fan@Example.com' }); assert.equal(r.status, 303);
  await b.post('/subscribe', { email: 'fan@example.com' });
  assert.equal((await db.query("select count(*)::int n from customers where lower(email) = 'fan@example.com'"))[0].n, 1);
  assert.match(plain((await admin.get('/admin/customers?marketing=1')).text), /fan@example\.com/);
  assert.match(plain((await admin.get('/admin/customers')).text), /smtp@example\.com/);
});

test('campaign: goes only to subscribers, personalised, with an unsubscribe link that works', async () => {
  const subscribers = (await db.query('select email from customers where accepts_marketing order by email')).map(r => r.email);
  assert.ok(subscribers.includes('fan@example.com') && subscribers.includes('smtp@example.com'));
  const nonSub = (await db.query('select email from customers where not accepts_marketing limit 1'))[0];
  assert.ok(nonSub, 'there is at least one customer who did not opt in');
  const before = sink.mails.length;
  const r = await admin.postFollow('/admin/marketing', { subject: 'Autumn news', body: 'Hi {{name}}, welcome to {{store}}.' });
  assert.match(plain(r.text), new RegExp(`queued for ${subscribers.length} customers`));
  for (let i = 0; i < 80 && sink.mails.length < before + subscribers.length; i++) await new Promise(r => setTimeout(r, 100));
  const got = sink.mails.slice(before);
  assert.deepEqual(got.map(m => m.to[0]).sort(), subscribers);
  assert.ok(!got.some(m => m.to[0] === nonSub.email));
  const fan = got.find(m => m.to[0] === 'fan@example.com');
  assert.match(fan.raw, /Subject: Autumn news/); assert.match(mailText(fan), /Hi there, welcome to Mise Test Shop\./);
  const link = /\/unsubscribe\/([A-Za-z0-9_-]+)/.exec(mailText(fan))[1];
  assert.match(plain((await browser(app.base).get('/unsubscribe/' + link)).text), /unsubscribed/);
  assert.equal((await db.query("select accepts_marketing from customers where email = 'fan@example.com'"))[0].accepts_marketing, false);
  assert.match(plain((await browser(app.base).get('/unsubscribe/bogus')).text), /not valid/);
  assert.match(plain((await admin.get('/admin/marketing')).text), /Autumn news/);
});

test('campaign validation and test send', async () => {
  const bad = await admin.post('/admin/marketing', { subject: '', body: '' });
  assert.equal(bad.status, 422);
  const before = sink.mails.length;
  await admin.postFollow('/admin/marketing', { subject: 'Draft', body: 'Hello', test: '1' });
  for (let i = 0; i < 50 && sink.mails.length < before + 1; i++) await new Promise(r => setTimeout(r, 100));
  assert.equal(sink.mails[before].to[0], 'owner@shop.test');
  assert.match(sink.mails[before].raw, /Subject: \[Test\] Draft/);
});
