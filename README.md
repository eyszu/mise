<img width="300" height="300" alt="Chibi Saleswoman with Growth Clipboard" src="https://github.com/user-attachments/assets/a44b1564-1fc7-4328-98d7-4e1e76531656" />

# Mise

A online shop in one .NET 10 project, built on 
**[Enigma](https://github.com/eyszu/enigma)** (web), 
**[Enigma.Postgres](https://github.com/eyszu/enigma-postgres)** (async SQL, no ORM) and 
**[Blink](https://github.com/eyszu/enigma-blink)** (templates). Server-side rendered, single store.

```bash
cd starters/mise/Mise
cp ../.env.example .env        # set ADMIN_EMAIL / ADMIN_PASSWORD, DATABASE_URL
createdb mise                  # an empty database; tables are created on start
dotnet run -c Release
# storefront  http://localhost:3000     admin  http://localhost:3000/admin
```

Emails (new order to the seller, order receipt, shipping, cancellation, refund, campaigns) are printed to the console until `SMTP_HOST` is set.

## What is in it

| Area | Features |
|---|---|
| Storefront | 3 built-in themes (Classic, Modern, Bold), generate a theme from a brand colour, theme settings editor, template editor, export/import, search, collections, product pages with JSON-LD, blog |
| Checkout | Cart in a cookie (prices and stock always re-read from the database), customer email + shipping address required, order saved as **pending**, seller and customer emailed, no real payment yet |
| Inventory | Products, collections, stock counts (+/- buttons, sold out, race-safe), low-stock list, pictures (type checked) |
| Orders | Confirm, mark paid, ship with tracking (customer emailed), deliver, cancel (restock/refund), partial/full refunds, returns (customer can request, admin approves/receives, restock), notes and history |
| Marketing | Discount codes and automatic offers (percent, fixed, free shipping; all/collection/product; minimum, dates, usage limit), newsletter box, campaigns to opted-in customers with unsubscribe links |
| Analytics | Live visitors, sales today/7/30 days, traffic sources (direct, search, social, referral, UTM) saved first-touch on orders, 10 reports with date range, CSV export |
| SEO | Title, meta description, URL and image alt text for products, collections and posts; canonical, Open Graph, JSON-LD, sitemap.xml, robots.txt, noindex switch |
| Google tag | Settings > Google tag ID (`G-...`) loads gtag.js on storefront pages (never the admin) and sends `view_item`, `view_cart`, `begin_checkout`, `purchase` |

## Theme development (Blink)

A theme is a set of Blink templates stored in the database; edit them in **Admin > Themes** (duplicate a built-in theme first). Errors are reported with file, line and a hint before anything is saved, and a theme that includes a missing file is refused.

Files: `layout.html home.html collection.html product.html cart.html checkout.html order.html blog.html post.html 404.html message.html assets/theme.css` plus any `snippets/*.html` or `assets/*.css|js`. Pages `{% extends "layout.html" %}` and fill `{% block content %}`.

Variables in every template: `store` (storeName, tagline, announcement, currencySymbol, ...), `nav` (collections), `cart_count`, `theme` (colours, fonts, radius...), `seo`, `path`, `notice`, `gtag_id`.
Per page: home `products, posts` · collection/search `title, description, products, sort, q, page, totalPages, base` · product `product, related` · cart `cart` · checkout `cart, f, errors` · order `order, items, returns, justPlaced, canReturn` · blog `posts, categories, tags, category, tag, page, totalPages, base` · post `post` · message `title, text`.
Filters added by Mise: `money`, `cents`, `markdown`, `plain`, `ago`, `slug`. Forms post to `/cart/add`, `/cart/update`, `/cart/discount`, `/checkout`, `/subscribe`.
`assets/theme.css` is itself a Blink template, so `{{ theme.accent }}` etc. work in it.

Export gives one `*.mise-theme.json` file (`format: "mise-theme"`, name, config, files). Import validates the config, every file name and every template.

## Tests

```bash
dotnet build -c Release                       # in starters/mise/Mise
cd ../e2e && npm install && npm test          # needs PostgreSQL on localhost (PG_ADMIN_URL to change)
```
The suite starts the real app against a throw-away database per file (checkout and stock races, discounts, order lifecycle, real SMTP to a local sink, themes, import/export, gtag, SEO, blog, analytics, reports, CSRF, rate limiting, migrations).

## Limits (on purpose, for now)

- One store, one currency, one admin role (no staff accounts or permissions). 
- No online payment: orders are saved as pending and the seller handles payment; "refund" records the refund and emails the customer but does not move money. 
- Themes export as a JSON bundle, not a zip, and have no image upload of their own. 
- The email queue is in memory (a crash can lose queued mail). - Product variants, taxes and shipping zones are not modelled.
- Linux only (Enigma is epoll). On Windows use WSL2, on macOS use Docker. IPv4 only.

---

MIT License
