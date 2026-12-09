import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createDatabase, startApp, browser, adminLogin, plain } from './harness.js';

let db, app, admin, pub;
const ids = {};
// Child templates only render what is inside their blocks, so extra markup goes just before the last {% endblock %}.
const inContent = (src, extra) => src.replace(/\{% endblock %\}(?![\s\S]*\{% endblock %\})/, extra + '{% endblock %}');
const idOf = r => Number(/\/(\d+)(?:\?|$)/.exec(r.location)[1]);
const css = async () => (await browser(app.base).get('/assets/theme.css')).text;
const themeId = async slug => (await db.query('select id from themes where slug=$1', [slug]))[0].id;
const activate = async slug => assert.equal((await admin.post(`/admin/themes/${await themeId(slug)}/activate`, {})).status, 303);

before(async () => {
  db = await createDatabase();
  app = await startApp(db.url);
  admin = await adminLogin(app);
  pub = browser(app.base);
  await admin.post('/admin/products', { title: 'Lamp', description: 'Bright.', price: '30.00', status: 'active', track_inventory: 'on', stock: '3' });
});
after(async () => { await app.stop(); await db.drop(); });

// ---------------- themes ----------------
test('three built-in themes; Classic is active; each renders a complete storefront', async () => {
  const page = plain((await admin.get('/admin/themes')).text);
  assert.match(page, /Classic/); assert.match(page, /Modern/); assert.match(page, /Bold/); assert.match(page, /in use/);
  for (const slug of ['classic', 'modern', 'bold']) {
    await activate(slug);
    for (const p of ['/', '/products', '/products/lamp', '/cart', '/blog', '/search?q=lamp', '/nothing-here']) {
      const r = await browser(app.base).get(p);
      assert.equal(r.status, p === '/nothing-here' ? 404 : 200, `${slug} ${p}`);
      assert.match(r.text, /<\/html>\s*$/);
    }
  }
});

test('themes look different: colours come from the theme settings', async () => {
  await activate('classic'); const classic = await css();
  await activate('modern'); const modern = await css();
  await activate('bold'); const bold = await css();
  assert.notEqual(classic, modern); assert.notEqual(modern, bold);
  assert.match(classic, /--accent:#1f5f5b/i); assert.match(bold, /--accent:#ff3d6e/i); assert.match(bold, /--radius:0px/);
  assert.match((await pub.get('/')).text, /class="header-\w+ cards-bordered"/);
  await activate('classic');
});

test('generate a theme from a brand colour; bad input is refused', async () => {
  const bad = await admin.post('/admin/themes/generate', { name: 'x', brand: 'orange', mode: 'light', style: 'classic' });
  assert.equal(bad.status, 422); assert.match(plain(bad.text), /Brand colour must look like/);
  const r = await admin.post('/admin/themes/generate', { name: 'Sunset', brand: '#ff6600', mode: 'dark', style: 'modern' });
  assert.equal(r.status, 303); ids.sunset = idOf(r);
  const [t] = await db.query('select * from themes where id=$1', [ids.sunset]);
  assert.equal(t.builtin, false); assert.equal(t.config.accent.toLowerCase(), '#ff6600');
  const lum = h => { const n = parseInt(h.slice(1), 16); return ((n >> 16) * 0.299 + ((n >> 8) & 255) * 0.587 + (n & 255) * 0.114) / 255; };
  assert.ok(lum(t.config.bg) < 0.3, 'dark mode has a dark background'); assert.ok(lum(t.config.fg) > 0.7, 'and light text');
  await activate('sunset');
  assert.match(await css(), /--accent:#ff6600/i);
});

test('edit theme settings: saved, applied at once; injection attempts and bad values are refused', async () => {
  const form = { name: 'Sunset', description: 'mine', bg: '#101010', surface: '#181818', fg: '#f0f0f0', muted: '#aaaaaa', border: '#333333', accent: '#00aa88', accent_text: '#ffffff', font: 'Arial, sans-serif', heading_font: 'Georgia, serif', radius: '12', grid_columns: '4', header: 'centered', card_style: 'shadow', hero_text: 'Welcome to the glow' };
  assert.equal((await admin.post(`/admin/themes/${ids.sunset}`, form)).status, 303);
  assert.match(await css(), /--accent:#00aa88/i); assert.match(await css(), /--cols:4/);
  assert.match((await pub.get('/')).text, /class="header-centered cards-shadow"/);
  assert.match(plain((await pub.get('/')).text), /Welcome to the glow/);
  const evil = await admin.post(`/admin/themes/${ids.sunset}`, { ...form, accent: 'red;}body{display:none', font: 'x;}</style><script>alert(1)</script>' });
  assert.equal(evil.status, 422); assert.match(plain(evil.text), /Accent must be a colour/);
  assert.doesNotMatch(await css(), /display:none/);
  assert.equal((await db.query('select config from themes where id=$1', [ids.sunset]))[0].config.accent, '#00aa88');
  assert.equal((await admin.post(`/admin/themes/${ids.sunset}`, { ...form, radius: '999' })).status, 422);
});

test('built-in themes are read-only but can be duplicated', async () => {
  const id = await themeId('classic');
  const r = await admin.postFollow(`/admin/themes/${id}`, { name: 'Hacked' });
  assert.match(plain(r.text), /read-only/);
  assert.equal((await db.query('select name from themes where id=$1', [id]))[0].name, 'Classic');
  const f = await admin.post(`/admin/themes/${id}/file`, { name: 'home.html', content: 'x' });
  assert.equal(f.status, 303);
  assert.notEqual((await db.query('select files from themes where id=$1', [id]))[0].files['home.html'], 'x');
  const dup = await admin.post(`/admin/themes/${id}/clone`, {});
  assert.equal(dup.status, 303); ids.copy = idOf(dup);
  assert.equal((await db.query('select name, builtin from themes where id=$1', [ids.copy]))[0].builtin, false);
  assert.equal((await admin.post(`/admin/themes/${id}/delete`, {})).status, 303);
  assert.equal((await db.query("select count(*)::int n from themes where slug='classic'"))[0].n, 1);
});

test('developers edit templates with Blink: changes show up on the storefront', async () => {
  const file = encodeURIComponent('home.html');
  const edit = plain((await admin.get(`/admin/themes/${ids.copy}/file?name=${file}`)).text);
  assert.match(edit, /extends/);
  const files = (await db.query('select files from themes where id=$1', [ids.copy]))[0].files;
  const mine = inContent(files['home.html'], '<p id="dev-note">{% for p in products %}[{{ p.title|upper }}:{{ p.priceCents|money }}]{% endfor %} {{ store.storeName|upper }}</p>');
  const r = await admin.post(`/admin/themes/${ids.copy}/file`, { name: 'home.html', content: mine });
  assert.equal(r.status, 303, plain(r.text).slice(0, 500));
  await activate((await db.query('select slug from themes where id=$1', [ids.copy]))[0].slug);
  assert.match((await pub.get('/')).text, /<p id="dev-note">\[LAMP:\$30\.00\] MY MISE STORE<\/p>/);
});

test('template mistakes are caught before saving, with a helpful message', async () => {
  const bad = await admin.post(`/admin/themes/${ids.copy}/file`, { name: 'home.html', content: '{% for p in products %}{{ p.title|shout }}{% endfor %}' });
  assert.equal(bad.status, 422);
  assert.match(plain(bad.text), /shout/); assert.match(plain(bad.text), /home\.html/);
  const unclosed = await admin.post(`/admin/themes/${ids.copy}/file`, { name: 'home.html', content: '{% if x %}never closed' });
  assert.equal(unclosed.status, 422); assert.match(plain(unclosed.text), /if/);
  assert.match((await pub.get('/')).text, /dev-note/); // the live theme was not touched
  const name = await admin.post(`/admin/themes/${ids.copy}/file`, { name: '../evil.html', content: 'x' });
  assert.equal(name.status, 422); assert.match(plain(name.text), /not allowed/);
});

test('extra files: add a snippet and use it; required files cannot be removed', async () => {
  assert.equal((await admin.post(`/admin/themes/${ids.copy}/file/new`, { name: 'snippets/banner.html' })).status, 303);
  await admin.post(`/admin/themes/${ids.copy}/file`, { name: 'snippets/banner.html', content: '<aside id="banner">Free returns</aside>' });
  const files = (await db.query('select files from themes where id=$1', [ids.copy]))[0].files;
  await admin.post(`/admin/themes/${ids.copy}/file`, { name: 'home.html', content: inContent(files['home.html'], '{% include "snippets/banner.html" %}') });
  assert.match((await pub.get('/')).text, /<aside id="banner">Free returns<\/aside>/);
  const del = await admin.postFollow(`/admin/themes/${ids.copy}/file/delete`, { name: 'snippets/banner.html' });
  assert.match(plain(del.text), /which is not in the theme/);
  const req = await admin.postFollow(`/admin/themes/${ids.copy}/file/delete`, { name: 'layout.html' });
  assert.match(plain(req.text), /cannot be deleted/);
  assert.equal((await admin.post(`/admin/themes/${ids.copy}/file/new`, { name: 'weird name.exe' })).status, 303);
  assert.ok(!('weird name.exe' in (await db.query('select files from themes where id=$1', [ids.copy]))[0].files));
});

test('export and import: a round trip keeps the look and the templates', async () => {
  const ex = await admin.get(`/admin/themes/${ids.copy}/export`);
  assert.equal(ex.status, 200); assert.match(ex.headers.get('content-disposition'), /attachment; filename=".*\.mise-theme\.json"/);
  const bundle = ex.json; assert.equal(bundle.format, 'mise-theme'); assert.ok(bundle.files['layout.html']); assert.ok(bundle.config.accent);
  const fd = new FormData(); fd.set('bundle', new Blob([ex.text], { type: 'application/json' }), 'theme.json');
  const imp = await admin.req('POST', '/admin/themes/import', { multipart: fd });
  assert.equal(imp.status, 303);
  const id = idOf(imp);
  const [row] = await db.query('select * from themes where id=$1', [id]);
  assert.equal(row.builtin, false); assert.deepEqual(row.files, bundle.files); assert.equal(row.config.accent, bundle.config.accent);
  assert.notEqual(row.slug, (await db.query('select slug from themes where id=$1', [ids.copy]))[0].slug);
});

test('imports are validated: wrong format, broken templates, bad file names and bad colours are refused', async () => {
  const good = (await admin.get(`/admin/themes/${ids.copy}/export`)).json;
  const count = async () => (await db.query('select count(*)::int n from themes'))[0].n;
  const n0 = await count();
  const tryImport = async obj => { const fd = new FormData(); fd.set('bundle', new Blob([typeof obj === 'string' ? obj : JSON.stringify(obj)]), 'x.json'); return admin.req('POST', '/admin/themes/import', { multipart: fd }); };
  let r = await tryImport('this is not json'); assert.equal(r.status, 422); assert.match(plain(r.text), /not valid theme JSON/);
  r = await tryImport({ ...good, format: 'other' }); assert.equal(r.status, 422); assert.match(plain(r.text), /not a Mise theme file/);
  r = await tryImport({ ...good, files: { ...good.files, 'home.html': '{% if %}' } }); assert.equal(r.status, 422);
  r = await tryImport({ ...good, files: { ...good.files, '../../evil.html': 'x' } }); assert.equal(r.status, 422); assert.match(plain(r.text), /not allowed/);
  r = await tryImport({ ...good, files: { ...good.files, 'shell.sh': 'x' } }); assert.equal(r.status, 422);
  const missing = { ...good.files }; delete missing['cart.html'];
  r = await tryImport({ ...good, files: missing }); assert.equal(r.status, 422); assert.match(plain(r.text), /Missing required file: cart\.html/);
  r = await tryImport({ ...good, config: { ...good.config, accent: 'url(javascript:alert(1))' } }); assert.equal(r.status, 422);
  r = await tryImport({ ...good, name: '' }); assert.equal(r.status, 422);
  assert.equal(await count(), n0);
});

test('deleting: not the active theme, not built-ins', async () => {
  const active = (await db.query('select id from themes where slug = $1', [(await db.query("select value from settings where key='active_theme'"))[0].value]))[0].id;
  const r = await admin.postFollow(`/admin/themes/${active}/delete`, {});
  assert.match(plain(r.text), /in use|cannot be deleted/);
  await activate('classic');
  const del = await admin.postFollow(`/admin/themes/${ids.copy}/delete`, {});
  assert.match(plain(del.text), /Theme deleted/);
  assert.equal((await pub.get('/')).status, 200);
});

// ---------------- Google tag ----------------
const settingsForm = over => ({ store_name: 'My Mise Store', tagline: 'Good things', seller_email: 'owner@example.com', currency: 'USD', currency_symbol: '$', shipping_standard: '5.00', shipping_express: '15.00', free_over: '75.00', robots_index: 'on', ...over });

test('Google tag: absent by default', async () => {
  assert.doesNotMatch((await pub.get('/')).text, /googletagmanager/);
});

test('Google tag: a valid ID loads gtag.js on every storefront page, never in the admin', async () => {
  const r = await admin.postFollow('/admin/settings', settingsForm({ gtag_id: 'g-abc123xyz9' }));
  assert.match(plain(r.text), /Settings saved/);
  for (const p of ['/', '/products', '/products/lamp', '/cart', '/blog', '/nothing-here']) {
    const t = (await browser(app.base).get(p)).text;
    assert.match(t, /<script async src="https:\/\/www\.googletagmanager\.com\/gtag\/js\?id=G-ABC123XYZ9"/, p);
    assert.match(t, /gtag\('config','G-ABC123XYZ9'\)/, p);
    assert.ok(t.indexOf('googletagmanager') < t.indexOf('</head>'), 'loads in the head');
    assert.equal(t.split("gtag('config'").length, 2, 'only once');
  }
  assert.doesNotMatch((await admin.get('/admin')).text, /googletagmanager/);
  assert.match(plain((await admin.get('/admin/seo')).text), /On/);
});

test('Google tag: ecommerce events for product view, cart, checkout and purchase', async () => {
  const lamp = (await browser(app.base).get('/products/lamp')).text;
  assert.match(lamp, /gtag\('event','view_item',\{"currency":"USD","value":30,"items":\[\{"item_id":"lamp","item_name":"Lamp","price":30\}\]\}\)/);
  const b = browser(app.base);
  await b.postFollow('/cart/add', { product_id: (await db.query("select id from products where handle='lamp'"))[0].id, qty: '1' });
  assert.match((await b.get('/cart')).text, /gtag\('event','view_cart'/);
  assert.match((await b.get('/checkout')).text, /gtag\('event','begin_checkout'/);
  const loc = (await b.post('/checkout', { email: 'g@example.com', name: 'G', line1: '1 Road', city: 'X', postal: 'AB1', country: 'UK' })).location;
  const done = (await b.get(loc)).text;
  assert.match(done, /gtag\('event','purchase',\{"transaction_id":"\d+","currency":"USD","value":35\b/);
  assert.doesNotMatch(done, /<\/script>[^<]*<\/script>[^]*gtag\('event','purchase'[^]*gtag\('event','purchase'/);
});

test('Google tag: a bad ID is refused (it is printed inside a script, so it must be exact)', async () => {
  for (const bad of ["G-1');alert(1);//", 'not-a-tag', 'G-<b>', 'G-ab']) {
    const r = await admin.post('/admin/settings', settingsForm({ gtag_id: bad }));
    assert.equal(r.status, 422, bad); assert.match(plain(r.text), /does not look like a Google tag ID/);
  }
  assert.equal((await db.query("select value from settings where key='gtag_id'"))[0].value, 'G-ABC123XYZ9');
  await admin.post('/admin/settings', settingsForm({ gtag_id: '' }));
  assert.doesNotMatch((await pub.get('/')).text, /googletagmanager/);
});

test('themes that already include gtag.js do not get a second copy', async () => {
  await admin.post('/admin/settings', settingsForm({ gtag_id: 'G-DOUBLE0001' }));
  const files = (await db.query("select files from themes where slug='classic'"))[0].files;
  const dup = await admin.post(`/admin/themes/${await themeId('classic')}/clone`, {}); const id = idOf(dup);
  await admin.post(`/admin/themes/${id}/file`, { name: 'layout.html', content: files['layout.html'].replace('</head>', '<script async src="https://www.googletagmanager.com/gtag/js?id={{ gtag_id }}" data-mise-gtag></script></head>') });
  await activate((await db.query('select slug from themes where id=$1', [id]))[0].slug);
  assert.equal(((await pub.get('/')).text.match(/gtag\/js\?id=/g) || []).length, 1);
  await activate('classic');
  await admin.post('/admin/settings', settingsForm({ gtag_id: '' }));
});

// ---------------- SEO ----------------
test('SEO: custom title, description, URL and image alt text for products', async () => {
  const [p] = await db.query("select id from products where handle='lamp'");
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
  const fd = new FormData();
  for (const [k, v] of Object.entries({ title: 'Lamp', description: 'Bright.', price: '30.00', status: 'active', stock: '3', track_inventory: 'on', handle: 'reading-lamp', seo_title: 'Best Reading Lamp', seo_description: 'A bright lamp for late nights', image_alt: 'Brass lamp on a desk' })) fd.set(k, v);
  fd.set('image', new Blob([png]), 'lamp.png');
  assert.equal((await admin.req('POST', `/admin/products/${p.id}`, { multipart: fd })).status, 303);
  const page = (await pub.get('/products/reading-lamp')).text;
  assert.match(page, /<title>Best Reading Lamp<\/title>/); assert.match(page, /content="A bright lamp for late nights"/);
  assert.match(page, /alt="Brass lamp on a desk"/); assert.match(page, /og:image" content="http:\/\/localhost:\d+\/uploads\//);
  assert.equal((await pub.get('/products/lamp')).status, 404);
  const tooLong = await admin.post(`/admin/products/${p.id}`, { title: 'Lamp', price: '30', status: 'active', stock: '3', seo_title: 'x'.repeat(80), seo_description: 'y'.repeat(200) });
  assert.equal(tooLong.status, 422); assert.match(plain(tooLong.text), /at most 70/); assert.match(plain(tooLong.text), /at most 160/);
});

test('SEO: default titles when nothing custom is set, escaped properly', async () => {
  const id = idOf(await admin.post('/admin/products', { title: 'Cup "Deluxe" <&>', description: 'Plain **cup**.', price: '4', status: 'active', stock: '1' }));
  const handle = (await db.query('select handle from products where id=$1', [id]))[0].handle;
  const t = (await pub.get('/products/' + handle)).text;
  assert.match(t, /<title>Cup &quot;Deluxe&quot; &lt;&amp;&gt; – My Mise Store<\/title>/);
  assert.match(t, /name="description" content="Plain cup\."/);
});

test('SEO: store-wide title, robots and noindex', async () => {
  await admin.post('/admin/settings', settingsForm({ seo_title: 'Lamps &amp; More', seo_description: 'The home of lamps', robots_index: 'on' }));
  const home = (await pub.get('/')).text;
  assert.match(home, /<title>Lamps &amp;amp; More<\/title>/); assert.match(home, /content="The home of lamps"/);
  assert.match((await pub.get('/robots.txt')).text, /Disallow: \/admin[\s\S]*Sitemap: http:\/\/localhost:\d+\/sitemap\.xml/);
  assert.doesNotMatch(home, /noindex/);
  await admin.post('/admin/settings', settingsForm({ robots_index: undefined }));
  assert.match((await pub.get('/')).text, /name="robots" content="noindex,nofollow"/);
  assert.match((await pub.get('/robots.txt')).text, /Disallow: \/\s*$/m);
  await admin.post('/admin/settings', settingsForm({ robots_index: 'on' }));
});

test('SEO: cart, checkout and order pages are noindex; sitemap lists real pages only', async () => {
  assert.match((await pub.get('/cart')).text, /noindex/);
  await admin.post('/admin/products', { title: 'Hidden Draft', price: '1', status: 'draft', stock: '1' });
  const sm = (await pub.get('/sitemap.xml')).text;
  assert.match(sm, /<urlset/); assert.match(sm, /\/products\/reading-lamp</); assert.doesNotMatch(sm, /hidden-draft/); assert.doesNotMatch(sm, /\/admin/);
});

test('SEO overview lists what is missing', async () => {
  const t = plain((await admin.get('/admin/seo')).text);
  assert.match(t, /Products needing SEO work/); assert.match(t, /reading-lamp/);
});

// ---------------- blog ----------------
test('blog: drafts are private, published posts are public with SEO and structured data', async () => {
  const c = await admin.post('/admin/blog', { title: 'Why lamps matter', body: '# Light\n\nA **good** lamp changes a room.\n\n- warm\n- bright', excerpt: 'On lamps', category: 'Guides', tags: 'Lamps, Home', status: 'draft', seo_title: 'Lamps matter', seo_description: 'All about lamps' });
  assert.equal(c.status, 303); ids.post = idOf(c);
  assert.equal((await pub.get('/blog/why-lamps-matter')).status, 404);
  assert.doesNotMatch(plain((await pub.get('/blog')).text), /Why lamps matter/);
  const upd = await admin.post(`/admin/blog/${ids.post}`, { title: 'Why lamps matter', body: '# Light\n\nA **good** lamp changes a room.\n\n- warm\n- bright\n\n<script>x</script>', excerpt: 'On lamps', category: 'Guides', tags: 'Lamps, Home', status: 'published', seo_title: 'Lamps matter', seo_description: 'All about lamps', image_alt: '' });
  assert.equal(upd.status, 303);
  const post = (await pub.get('/blog/why-lamps-matter')).text;
  assert.match(post, /<title>Lamps matter<\/title>/); assert.match(post, /<h1[^>]*>Light<\/h1>|<h2[^>]*>Light<\/h2>/); assert.match(post, /<strong>good<\/strong>/); assert.match(post, /<li>warm<\/li>/);
  assert.doesNotMatch(post, /<script>x/);
  const ld = JSON.parse(/<script type="application\/ld\+json">([\s\S]*?)<\/script>/.exec(post)[1]);
  assert.equal(ld['@type'], 'BlogPosting'); assert.equal(ld.headline, 'Why lamps matter');
  assert.match(plain((await pub.get('/blog')).text), /Why lamps matter/);
  assert.match((await pub.get('/sitemap.xml')).text, /blog\/why-lamps-matter/);
  assert.match(plain((await pub.get('/')).text), /Why lamps matter/);
});

test('blog: limited taxonomy — one category and up to five tags; filters work', async () => {
  const many = await admin.post('/admin/blog', { title: 'Tag storm', body: 'x', tags: 'a,b,c,d,e,f', status: 'draft' });
  assert.equal(many.status, 422); assert.match(plain(many.text), /at most 5 tags/);
  const longCat = await admin.post('/admin/blog', { title: 'Cat', body: 'x', category: 'c'.repeat(50), status: 'draft' });
  assert.equal(longCat.status, 422);
  await admin.post('/admin/blog', { title: 'News post', body: 'Hello', category: 'News', tags: 'Home', status: 'published' });
  const byCat = plain((await pub.get('/blog?category=Guides')).text);
  assert.match(byCat, /Why lamps matter/); assert.doesNotMatch(byCat, /News post/);
  const byTag = plain((await pub.get('/blog?tag=home')).text);
  assert.match(byTag, /Why lamps matter/); assert.match(byTag, /News post/);
  assert.doesNotMatch(plain((await pub.get('/blog?tag=lamps')).text), /News post/);
  assert.deepEqual((await db.query('select tags from blog_posts where id=$1', [ids.post]))[0].tags, ['lamps', 'home']);
});

test('blog: validation, unpublish and delete', async () => {
  const bad = await admin.post('/admin/blog', { title: '', body: '', status: 'published' });
  assert.equal(bad.status, 422); assert.match(plain(bad.text), /Title is required/); assert.match(plain(bad.text), /Body is required/);
  await admin.post(`/admin/blog/${ids.post}`, { title: 'Why lamps matter', body: 'x', status: 'draft' });
  assert.equal((await pub.get('/blog/why-lamps-matter')).status, 404);
  await admin.post(`/admin/blog/${ids.post}/delete`, {});
  assert.equal((await pub.get('/blog/why-lamps-matter')).status, 404);
  assert.match(plain((await admin.get('/admin/blog')).text), /News post/);
});
