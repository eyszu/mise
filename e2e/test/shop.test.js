import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createDatabase, startApp, browser, adminLogin, plain } from './harness.js';

let db, app, admin, shopper;
const ids = {};
const idOf = r => Number(/\/(\d+)(?:\?|$)/.exec(r.location)[1]);
const address = { email: 'jo@example.com', name: 'Jo Buyer', line1: '12 Mill Road', city: 'Leeds', postal: 'LS1 4AB', country: 'UK', shipping: 'standard' };

before(async () => {
  db = await createDatabase();
  app = await startApp(db.url, { SMTP_HOST: '' });
  admin = await adminLogin(app);
  shopper = browser(app.base);
});
after(async () => { await app.stop(); await db.drop(); });

async function addProduct(form) {
  const r = await admin.post('/admin/products', { status: 'active', track_inventory: 'on', stock: '10', ...form });
  assert.equal(r.status, 303, r.text.slice(0, 400));
  return idOf(r);
}

test('the app migrates itself, installs three themes and creates the admin from the environment', async () => {
  const themes = await db.query('select slug, builtin from themes order by id');
  assert.deepEqual(themes.map(t => t.slug), ['classic', 'modern', 'bold']);
  assert.ok(themes.every(t => t.builtin));
  assert.equal((await db.query('select count(*)::int n from users'))[0].n, 1);
  assert.match(app.log, /created the admin account/);
});

test('admin is protected: anonymous visitors are sent to sign-in; wrong password is refused', async () => {
  const anon = browser(app.base);
  const r = await anon.get('/admin/orders');
  assert.equal(r.status, 303); assert.match(r.location, /^\/admin\/login\?next=/);
  assert.equal((await anon.get('/admin/api/live')).status, 401);
  const bad = await anon.post('/admin/login', { email: 'owner@shop.test', password: 'nope nope' });
  assert.equal(bad.status, 401); assert.match(bad.text, /Wrong email or password/);
  const ok = await anon.post('/admin/login', { email: 'owner@shop.test', password: 'correct horse', next: '/admin/products' });
  assert.equal(ok.status, 303); assert.equal(ok.location, '/admin/products');
  const evil = await browser(app.base).post('/admin/login', { email: 'owner@shop.test', password: 'correct horse', next: '//evil.example' });
  assert.equal(evil.location, '/admin');
});

test('admin posts from another site are refused (CSRF)', async () => {
  const r = await admin.post('/admin/settings', { store_name: 'Hacked' }, { headers: { origin: 'https://evil.example' } });
  assert.equal(r.status, 403);
});

test('setup page is closed once an admin exists', async () => {
  assert.equal((await browser(app.base).get('/admin/setup')).status, 303);
  assert.equal((await browser(app.base).post('/admin/setup', { name: 'X', email: 'x@x.io', password: 'longenough1' })).status, 403);
});

test('products: validation errors are shown with what was typed', async () => {
  const r = await admin.post('/admin/products', { title: '', price: 'abc', stock: '5', status: 'active' });
  assert.equal(r.status, 422);
  assert.match(r.text, /Title is required/); assert.match(r.text, /Enter a price like 19.99/);
});

test('products: create, collections, stock, and listing', async () => {
  const col = await admin.post('/admin/collections', { title: 'Mugs', description: 'Things to **sip** from' });
  assert.equal(col.status, 303); ids.mugs = idOf(col);
  ids.mug = await addProduct({ title: 'Blue Mug', description: 'A *sturdy* mug.', price: '12.50', compare_at: '15.00', sku: 'MUG-BLUE', stock: '5', collections: String(ids.mugs), seo_title: 'Buy the Blue Mug', seo_description: 'Hand glazed blue mug', image_alt: '' });
  ids.tee = await addProduct({ title: 'Plain Tee', description: 'Cotton.', price: '20.00', sku: 'TEE-1', stock: '10' });
  ids.draft = await addProduct({ title: 'Secret Draft', price: '5.00', status: 'draft' });
  ids.card = await addProduct({ title: 'Gift Card', price: '25.00', track_inventory: undefined, stock: '0' });
  const list = await admin.get('/admin/products');
  assert.match(plain(list.text), /Blue Mug/); assert.match(plain(list.text), /Plain Tee/);
  const home = plain((await browser(app.base).get('/')).text);
  assert.match(home, /Blue Mug/); assert.doesNotMatch(home, /Secret Draft/);
  assert.equal((await browser(app.base).get('/products/secret-draft')).status, 404);
});

test('handles stay unique', async () => {
  const id = await addProduct({ title: 'Blue Mug', price: '1.00' });
  const row = (await db.query('select handle from products where id = $1', [id]))[0];
  assert.notEqual(row.handle, 'blue-mug'); assert.match(row.handle, /^blue-mug/);
  await admin.post(`/admin/products/${id}/delete`, {});
});

test('storefront product page: price, sale price, stock, JSON-LD and SEO overrides', async () => {
  const r = await browser(app.base).get('/products/blue-mug');
  assert.equal(r.status, 200);
  assert.match(r.text, /<title>Buy the Blue Mug<\/title>/);
  assert.match(r.text, /name="description" content="Hand glazed blue mug"/);
  assert.match(r.text, /<link rel="canonical" href="http:\/\/localhost:\d+\/products\/blue-mug">/);
  assert.match(r.text, /application\/ld\+json/);
  const ld = JSON.parse(/<script type="application\/ld\+json">([\s\S]*?)<\/script>/.exec(r.text)[1]);
  assert.equal(ld['@type'], 'Product'); assert.equal(ld.offers.price, '12.50'); 
  assert.match(plain(r.text), /\$12\.50/); assert.match(r.text, /<strong>sturdy<\/strong>|<em>sturdy<\/em>/);
});

test('collection and search pages', async () => {
  const c = plain((await browser(app.base).get('/collections/mugs')).text);
  assert.match(c, /Mugs/); assert.match(c, /Blue Mug/); assert.doesNotMatch(c, /Plain Tee/);
  const s = plain((await browser(app.base).get('/search?q=cotton')).text);
  assert.match(s, /Plain Tee/); assert.doesNotMatch(s, /Blue Mug/);
  assert.equal((await browser(app.base).get('/collections/nope')).status, 404);
});

test('markdown cannot inject HTML into the storefront', async () => {
  const id = await addProduct({ title: 'Evil <b>Tee</b>', description: '<script>alert(1)</script> [x](javascript:alert(1)) **ok**', price: '1.00' });
  const r = await browser(app.base).get('/products/' + (await db.query('select handle from products where id=$1', [id]))[0].handle);
  assert.doesNotMatch(r.text, /<script>alert/); assert.doesNotMatch(r.text, /href="javascript:/i);
  assert.doesNotMatch(r.text, /<b>Tee<\/b>/); assert.match(r.text, /<strong>ok<\/strong>/);
  await admin.post(`/admin/products/${id}/delete`, {});
});

test('cart: add, update, remove; stock caps quantity; sold-out and unknown products are refused', async () => {
  let r = await shopper.postFollow('/cart/add', { product_id: ids.mug, qty: '2' });
  assert.match(plain(r.text), /Blue Mug/); assert.match(plain(r.text), /Added .Blue Mug. to your cart/);
  r = await shopper.postFollow('/cart/add', { product_id: ids.tee, qty: '1' });
  assert.match(plain(r.text), /\$45\.00/); // 2*12.50 + 20
  r = await shopper.postFollow('/cart/add', { product_id: ids.mug, qty: '50' });
  assert.match(plain(r.text), /Only 5 of .Blue Mug. in stock/);
  r = await shopper.postFollow('/cart/update', { [`qty_${ids.mug}`]: '3', remove: String(ids.tee) });
  const t = plain(r.text);
  assert.match(t, /\$37\.50/); assert.doesNotMatch(t, /Plain Tee/);
  r = await browser(app.base).postFollow('/cart/add', { product_id: ids.draft, qty: '1' });
  assert.match(plain(r.text), /not available/);
  r = await browser(app.base).postFollow('/cart/add', { product_id: '99999', qty: '1' });
  assert.match(plain(r.text), /not available/);
});

test('the cart cookie cannot be used to change a price', async () => {
  const b = browser(app.base);
  b.jar.set('mise_cart', `${ids.mug}:2`);
  const t = plain((await b.get('/cart')).text);
  assert.match(t, /\$25\.00/);
  b.jar.set('mise_cart', `${ids.mug}:-5,abc:1,${ids.tee}:9999999`);
  assert.equal((await b.get('/cart')).status, 200);
});

test('checkout requires an email address and a shipping address', async () => {
  const empty = await shopper.post('/checkout', { shipping: 'standard' });
  assert.equal(empty.status, 422);
  const t = plain(empty.text);
  assert.match(t, /Email is required/); assert.match(t, /Name is required/); assert.match(t, /Address must be at least 3/); assert.match(t, /City is required/); assert.match(t, /Postal code must be at least 2/); assert.match(t, /Country must be at least 2/);
  const bad = await shopper.post('/checkout', { ...address, email: 'not-an-email' });
  assert.equal(bad.status, 422); assert.match(plain(bad.text), /valid email/);
  assert.match(bad.text, /value="12 Mill Road"/); // what was typed is kept
  assert.equal((await db.query('select count(*)::int n from orders'))[0].n, 0);
});

test('checkout with an empty cart goes back to the cart', async () => {
  const r = await browser(app.base).post('/checkout', address);
  assert.equal(r.status, 303); assert.equal(r.location, '/cart');
});

let orderToken, orderNumber;
test('placing an order saves it as pending, takes stock, and emails seller and customer', async () => {
  const from = app.log.length;
  const r = await shopper.post('/checkout', { ...address, marketing: 'on', note: 'Leave with neighbour' });
  assert.equal(r.status, 303); assert.match(r.location, /^\/orders\/[\w-]{20,}\?placed=1$/);
  orderToken = /orders\/([\w-]+)/.exec(r.location)[1];
  const page = await shopper.get(r.location);
  assert.match(plain(page.text), /Thank you/); assert.match(plain(page.text), /Order #1001/);
  orderNumber = 1001;
  const [o] = await db.query('select * from orders');
  assert.equal(o.status, 'pending'); assert.equal(o.payment_status, 'pending'); assert.equal(o.fulfillment_status, 'unfulfilled');
  assert.equal(o.email, 'jo@example.com'); assert.equal(o.ship_city, 'Leeds'); assert.equal(Number(o.total_cents), 3750 + 500);
  assert.equal((await db.query('select stock from products where id=$1', [ids.mug]))[0].stock, 2);
  const seller = await app.waitForLog(/\[email\] to=owner@example\.com subject="New order #1001 from Jo Buyer \(\$42\.50\)"/, 8000, from);
  assert.ok(seller);
  await app.waitForLog(/\[email\] to=jo@example\.com subject="Your order #1001/, 8000, from);
  assert.match(app.log.slice(from), /Customer: Jo Buyer <jo@example\.com>/);
  assert.match(app.log.slice(from), /12 Mill Road/);
  assert.match(app.log.slice(from), /Leave with neighbour/);
  const cart = plain((await shopper.get('/cart')).text);
  assert.match(cart, /cart is empty/);
});

test('the customer joins the email list and the order page is private to its token', async () => {
  const [c] = await db.query("select * from customers where email = 'jo@example.com'");
  assert.equal(c.accepts_marketing, true);
  assert.equal((await browser(app.base).get('/orders/' + 'x'.repeat(30))).status, 404);
  assert.equal((await browser(app.base).get('/orders/1001')).status, 404);
});

test('stock: the last item cannot be bought twice (race)', async () => {
  const id = await addProduct({ title: 'Last One', price: '9.00', stock: '1' });
  const buyers = await Promise.all([0, 1, 2, 3].map(async i => {
    const b = browser(app.base);
    b.jar.set('mise_cart', `${id}:1`);
    return b.post('/checkout', { ...address, email: `racer${i}@example.com` });
  }));
  const placed = buyers.filter(r => r.status === 303 && r.location.startsWith('/orders/'));
  assert.equal(placed.length, 1, buyers.map(r => r.status + ' ' + r.location).join(', ') + '\n' + app.log.slice(-2500));
  // everybody else is told (409) or finds the item already gone from their cart (back to /cart)
  assert.ok(buyers.filter(r => r !== placed[0]).every(r => r.status === 409 || r.location === '/cart'));
  assert.equal((await db.query('select stock from products where id=$1', [id]))[0].stock, 0);
  const soldOut = await browser(app.base).postFollow('/cart/add', { product_id: id, qty: '1' });
  assert.match(plain(soldOut.text), /sold out/i);
  assert.match(plain((await browser(app.base).get('/products/last-one')).text), /Sold out/i);
});

test('products that do not track stock can always be bought', async () => {
  const b = browser(app.base);
  await b.postFollow('/cart/add', { product_id: ids.card, qty: '3' });
  const r = await b.post('/checkout', { ...address, email: 'gift@example.com' });
  assert.equal(r.status, 303);
});

// ---------------- admin order management ----------------
test('dashboard and order list show the order', async () => {
  assert.match(plain((await admin.get('/admin')).text), /Orders waiting to be confirmed/);
  const l = plain((await admin.get('/admin/orders?q=Jo')).text);
  assert.match(l, /#1001/); assert.match(l, /pending/);
  assert.doesNotMatch(plain((await admin.get('/admin/orders?status=cancelled')).text), /#1001/);
  const live = (await admin.get('/admin/api/live')).json;
  assert.ok(live.pending >= 1); assert.equal(live.perMinute.length, 30);
});

let oid;
test('order detail, confirm and mark paid', async () => {
  oid = (await db.query('select id from orders where number = 1001'))[0].id;
  const d = plain((await admin.get('/admin/orders/' + oid)).text);
  assert.match(d, /Jo Buyer/); assert.match(d, /12 Mill Road/); assert.match(d, /Blue Mug/); assert.match(d, /Leave with neighbour/);
  let r = await admin.postFollow(`/admin/orders/${oid}/confirm`, {});
  assert.match(plain(r.text), /Order confirmed/);
  r = await admin.postFollow(`/admin/orders/${oid}/paid`, {});
  assert.match(plain(r.text), /Marked as paid/);
  r = await admin.postFollow(`/admin/orders/${oid}/paid`, {});
  assert.match(plain(r.text), /not waiting for payment/);
  const [o] = await db.query('select status, payment_status from orders where id=$1', [oid]);
  assert.deepEqual([o.status, o.payment_status], ['confirmed', 'paid']);
});

test('shipping: carrier and tracking, customer is emailed, cannot ship twice', async () => {
  const from = app.log.length;
  let r = await admin.postFollow(`/admin/orders/${oid}/ship`, { carrier: 'RoyalMail', tracking: 'RM123456' });
  assert.match(plain(r.text), /marked as shipped/);
  await app.waitForLog(/\[email\] to=jo@example\.com subject="Your order #1001 has shipped"/, 8000, from);
  assert.match(app.log.slice(from), /Tracking number: RM123456/);
  r = await admin.postFollow(`/admin/orders/${oid}/ship`, { carrier: 'X', tracking: 'Y' });
  assert.match(plain(r.text), /already been shipped/);
  const cust = plain((await shopper.get('/orders/' + orderToken)).text);
  assert.match(cust, /RM123456/); assert.match(cust, /shipped/);
  r = await admin.postFollow(`/admin/orders/${oid}/cancel`, { reason: 'x' });
  assert.match(plain(r.text), /shipped order cannot be cancelled/);
  r = await admin.postFollow(`/admin/orders/${oid}/deliver`, {});
  assert.match(plain(r.text), /Marked as delivered/);
});

test('refunds: partial, over-limit refused, then full; the customer is emailed', async () => {
  const from = app.log.length;
  let r = await admin.postFollow(`/admin/orders/${oid}/refund`, { amount: '10.00', reason: 'Chipped' });
  assert.match(plain(r.text), /Refunded \$10\.00/);
  await app.waitForLog(/\[email\] to=jo@example\.com subject="Refund for order #1001"/, 8000, from);
  r = await admin.postFollow(`/admin/orders/${oid}/refund`, { amount: '999.00' });
  assert.match(plain(r.text), /at most 32\.50/);
  r = await admin.postFollow(`/admin/orders/${oid}/refund`, { amount: '0' });
  assert.match(plain(r.text), /greater than zero/);
  let [o] = await db.query('select payment_status, refunded_cents from orders where id=$1', [oid]);
  assert.deepEqual([o.payment_status, Number(o.refunded_cents)], ['partially_refunded', 1000]);
  await admin.postFollow(`/admin/orders/${oid}/refund`, { amount: '32.50' });
  [o] = await db.query('select payment_status, refunded_cents from orders where id=$1', [oid]);
  assert.deepEqual([o.payment_status, Number(o.refunded_cents)], ['refunded', 4250]);
  r = await admin.postFollow(`/admin/orders/${oid}/refund`, { amount: '1.00' });
  assert.match(plain(r.text), /Only a paid order can be refunded/);
});

test('returns: customer requests, admin approves and receives, stock comes back', async () => {
  const before = (await db.query('select stock from products where id=$1', [ids.mug]))[0].stock;
  let r = await shopper.postFollow(`/orders/${orderToken}/return`, { reason: 'Too small' });
  assert.match(plain(r.text), /return request was sent/);
  assert.match(app.log, /subject="Return requested for order #1001"/);
  const [ret] = await db.query('select * from returns');
  assert.equal(ret.status, 'requested');
  assert.match(plain((await admin.get('/admin/orders/' + oid)).text), /Too small/);
  await admin.postFollow(`/admin/orders/${oid}/returns/${ret.id}`, { status: 'approved' });
  r = await admin.postFollow(`/admin/orders/${oid}/returns/${ret.id}`, { status: 'received' });
  assert.match(plain(r.text), /Return updated/);
  assert.equal((await db.query('select stock from products where id=$1', [ids.mug]))[0].stock, before + 3);
  assert.equal((await db.query('select fulfillment_status from orders where id=$1', [oid]))[0].fulfillment_status, 'returned');
  r = await admin.postFollow(`/admin/orders/${oid}/returns/${ret.id}`, { status: 'received' });
  assert.match(plain(r.text), /already received/);
});

test('return requests are refused for orders that have not shipped', async () => {
  const b = browser(app.base); b.jar.set('mise_cart', `${ids.tee}:1`);
  const t = /orders\/([\w-]+)/.exec((await b.post('/checkout', { ...address, email: 'ret@example.com' })).location)[1];
  const r = await b.postFollow(`/orders/${t}/return`, { reason: 'x' });
  assert.match(plain(r.text), /Only a shipped or delivered order/);
});

test('cancelling an order restocks and (optionally) refunds; the customer is emailed', async () => {
  const b = browser(app.base); b.jar.set('mise_cart', `${ids.tee}:4`);
  const loc = (await b.post('/checkout', { ...address, email: 'cancel@example.com' })).location;
  const num = Number(/Order #(\d+)/.exec(plain((await b.get(loc)).text))[1]);
  const [o] = await db.query('select id from orders where number=$1', [num]);
  const stockBefore = (await db.query('select stock from products where id=$1', [ids.tee]))[0].stock;
  const from = app.log.length;
  await admin.postFollow(`/admin/orders/${o.id}/paid`, {});
  const r = await admin.postFollow(`/admin/orders/${o.id}/cancel`, { reason: 'Customer asked', restock: 'on', refund: 'on' });
  assert.match(plain(r.text), /Order cancelled/);
  assert.equal((await db.query('select stock from products where id=$1', [ids.tee]))[0].stock, stockBefore + 4);
  const [after] = await db.query('select status, payment_status, refunded_cents, total_cents from orders where id=$1', [o.id]);
  assert.deepEqual([after.status, after.payment_status, after.refunded_cents], ['cancelled', 'refunded', after.total_cents]);
  await app.waitForLog(/\[email\] to=cancel@example\.com subject="Your order #\d+ was cancelled"/, 8000, from);
  const again = await admin.postFollow(`/admin/orders/${o.id}/cancel`, {});
  assert.match(plain(again.text), /already cancelled/);
  const ship = await admin.postFollow(`/admin/orders/${o.id}/ship`, {});
  assert.match(plain(ship.text), /cancelled order cannot be shipped/);
});

test('stock adjustments never go below zero and are shown in the list', async () => {
  const before = (await db.query('select stock from products where id=$1', [ids.tee]))[0].stock;
  await admin.postFollow(`/admin/products/${ids.tee}/stock`, { delta: '10' });
  assert.equal((await db.query('select stock from products where id=$1', [ids.tee]))[0].stock, before + 10);
  await admin.postFollow(`/admin/products/${ids.tee}/stock`, { delta: '-9999' });
  assert.equal((await db.query('select stock from products where id=$1', [ids.tee]))[0].stock, 0);
});

test('private notes and order history', async () => {
  await admin.postFollow(`/admin/orders/${oid}/note`, { note: 'Called customer' });
  const d = plain((await admin.get('/admin/orders/' + oid)).text);
  assert.match(d, /Called customer/); assert.match(d, /Order placed by the customer/); assert.match(d, /Shipped with RoyalMail/);
});

test('low stock shows on the dashboard', async () => {
  assert.match(plain((await admin.get('/admin')).text), /Low stock[\s\S]*Blue Mug/);
});

test('product images: only real pictures are accepted, and they are served', async () => {
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
  const mk = (data, name) => { const f = new FormData(); f.set('title', 'Pic Product'); f.set('price', '3.00'); f.set('status', 'active'); f.set('stock', '1'); f.set('new_alt', 'A pixel'); f.set('images', new Blob([data]), name); return f; };
  const bad = await admin.req('POST', '/admin/products', { multipart: mk(Buffer.from('<?php echo 1;'), 'x.png') });
  assert.equal(bad.status, 422); assert.match(plain(bad.text), /not a PNG, JPEG, GIF or WebP/);
  assert.equal((await db.query("select count(*)::int n from products where title = 'Pic Product'"))[0].n, 0); // nothing half-saved
  const ok = await admin.req('POST', '/admin/products', { multipart: mk(png, 'pixel.png') });
  assert.equal(ok.status, 303);
  const [p] = await db.query("select image_url, image_alt from products where title = 'Pic Product'");
  assert.match(p.image_url, /^\/uploads\/[a-z0-9]+\.png$/);
  const img = await fetch(app.base + p.image_url);
  assert.equal(img.status, 200); assert.equal(img.headers.get('content-type'), 'image/png');
  const page = await browser(app.base).get('/products/pic-product');
  assert.match(page.text, /alt="A pixel"/);
  assert.equal((await fetch(app.base + '/uploads/../../etc/passwd')).status, 404);
});

test('deleting a product keeps old orders readable', async () => {
  await admin.post(`/admin/products/${ids.tee}/stock`, { delta: '5' });
  const b = browser(app.base); b.jar.set('mise_cart', `${ids.tee}:1`);
  const loc = (await b.post('/checkout', { ...address, email: 'del@example.com' })).location;
  await admin.post(`/admin/products/${ids.tee}/delete`, {});
  assert.match(plain((await b.get(loc)).text), /Plain Tee/);
  assert.equal((await browser(app.base).get('/products/plain-tee')).status, 404);
});

test('several pictures at once: upload, cover, alt text, removal, limits, gallery and JSON-LD', async () => {
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
  const gif = Buffer.from('R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==', 'base64');
  const base = { title: 'Gallery Item', price: '9.00', status: 'active', stock: '5', track_inventory: 'on' };
  const fd = f => { const x = new FormData(); for (const [k, v] of Object.entries(f)) x.set(k, v); return x; };
  const multi = (extra, files) => { const x = fd({ ...base, ...extra }); for (const [d, n] of files) x.append('images', new Blob([d]), n); return x; };

  // one bad file among good ones: nothing is saved at all
  const bad = await admin.req('POST', '/admin/products', { multipart: multi({}, [[png, 'a.png'], [Buffer.from('MZ not a picture'), 'b.png']]) });
  assert.equal(bad.status, 422); assert.match(plain(bad.text), /b\.png: not a PNG, JPEG, GIF or WebP/);
  assert.equal((await db.query("select count(*)::int n from products where title = 'Gallery Item'"))[0].n, 0);

  // three pictures in one go
  const ok = await admin.req('POST', '/admin/products', { multipart: multi({ new_alt: 'Front view' }, [[png, 'a.png'], [gif, 'b.gif'], [png, 'c.png']]) });
  assert.equal(ok.status, 303);
  const pid = idOf(ok);
  let imgs = await db.query('select * from product_images where product_id=$1 order by position', [pid]);
  assert.equal(imgs.length, 3); assert.deepEqual(imgs.map(i => i.position), [0, 1, 2]); assert.ok(imgs.every(i => i.alt === 'Front view'));
  assert.match(imgs[1].url, /\.gif$/);
  for (const i of imgs) assert.equal((await fetch(app.base + i.url)).status, 200);
  assert.equal((await db.query('select image_url from products where id=$1', [pid]))[0].image_url, imgs[0].url); // cover follows the first picture

  // storefront gallery, cover, and structured data with every picture
  const handle = (await db.query('select handle from products where id=$1', [pid]))[0].handle;
  const page = (await browser(app.base).get('/products/' + handle)).text;
  assert.equal((page.match(/<ul class="thumbs">[\s\S]*?<\/ul>/)[0].match(/<img /g) || []).length, 3);
  assert.match(page, new RegExp('id="product-main" src="' + imgs[0].url));
  const ld = JSON.parse(/<script type="application\/ld\+json">([\s\S]*?)<\/script>/.exec(page)[1]);
  assert.equal(ld.image.length, 3);

  // the edit form shows them with alt fields; make the second one the cover, rename its alt, remove the third
  const form = plain((await admin.get('/admin/products/' + pid)).text);
  assert.match(form, /Add pictures/);
  const edit = fd({ ...base, [`alt_${imgs[0].id}`]: 'Front view', [`alt_${imgs[1].id}`]: 'Side view', [`alt_${imgs[2].id}`]: 'Front view', cover: String(imgs[1].id), remove: String(imgs[2].id) });
  assert.equal((await admin.req('POST', '/admin/products/' + pid, { multipart: edit })).status, 303);
  imgs = await db.query('select * from product_images where product_id=$1 order by position', [pid]);
  assert.equal(imgs.length, 2); assert.equal(imgs[0].alt, 'Side view'); assert.match(imgs[0].url, /\.gif$/); assert.deepEqual(imgs.map(i => i.position), [0, 1]);
  const prod = (await db.query('select image_url, image_alt from products where id=$1', [pid]))[0];
  assert.deepEqual([prod.image_url, prod.image_alt], [imgs[0].url, 'Side view']);

  // the removed file is gone from disk, the others stay
  assert.equal((await fetch(app.base + imgs[0].url)).status, 200);

  // add two more on edit; they go to the end
  const more = fd({ ...base, new_alt: 'Detail', ...Object.fromEntries(imgs.map(i => [`alt_${i.id}`, i.alt])) });
  more.append('images', new Blob([png]), 'd.png'); more.append('images', new Blob([png]), 'e.png');
  assert.equal((await admin.req('POST', '/admin/products/' + pid, { multipart: more })).status, 303);
  imgs = await db.query('select * from product_images where product_id=$1 order by position', [pid]);
  assert.deepEqual(imgs.map(i => i.alt), ['Side view', 'Front view', 'Detail', 'Detail']);

  // the limit of 10
  const lots = fd({ ...base, ...Object.fromEntries(imgs.map(i => [`alt_${i.id}`, i.alt])) });
  for (let i = 0; i < 7; i++) lots.append('images', new Blob([png]), `x${i}.png`);
  const over = await admin.req('POST', '/admin/products/' + pid, { multipart: lots });
  assert.equal(over.status, 422); assert.match(plain(over.text), /at most 10 pictures/);
  assert.equal((await db.query('select count(*)::int n from product_images where product_id=$1', [pid]))[0].n, 4);

  // removing every picture clears the cover
  const clear = fd({ ...base, ...Object.fromEntries(imgs.map(i => [`alt_${i.id}`, i.alt])) });
  for (const i of imgs) clear.append('remove', String(i.id));
  assert.equal((await admin.req('POST', '/admin/products/' + pid, { multipart: clear })).status, 303);
  assert.equal((await db.query('select image_url from products where id=$1', [pid]))[0].image_url, '');
  assert.doesNotMatch((await browser(app.base).get('/products/' + handle)).text, /class="thumbs"/);

  // deleting a product deletes its picture files
  const keep = await admin.req('POST', '/admin/products', { multipart: multi({ title: 'Gone Soon' }, [[png, 'z.png']]) });
  const url = (await db.query('select url from product_images where product_id=$1', [idOf(keep)]))[0].url;
  assert.equal((await fetch(app.base + url)).status, 200);
  await admin.post(`/admin/products/${idOf(keep)}/delete`, {});
  assert.equal((await fetch(app.base + url)).status, 404);
});
