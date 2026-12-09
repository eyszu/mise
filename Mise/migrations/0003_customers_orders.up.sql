create table customers (
  id bigserial primary key,
  email text not null,
  name text not null default '',
  accepts_marketing boolean not null default false,
  unsubscribe_token text not null unique,
  created_at timestamptz not null default now()
);
create unique index customers_email_key on customers (lower(email));

create table discounts (
  id bigserial primary key,
  code text,
  title text not null,
  kind text not null check (kind in ('percent','fixed','free_shipping')),
  value bigint not null default 0 check (value >= 0),
  applies_to text not null default 'all' check (applies_to in ('all','collection','product')),
  target_id bigint,
  min_subtotal_cents bigint not null default 0,
  automatic boolean not null default false,
  starts_at timestamptz,
  ends_at timestamptz,
  usage_limit int,
  used_count int not null default 0,
  active boolean not null default true,
  created_at timestamptz not null default now(),
  check (automatic or code is not null)
);
create unique index discounts_code_key on discounts (lower(code)) where code is not null;

create sequence order_number_seq start 1001;

create table orders (
  id bigserial primary key,
  number bigint not null unique default nextval('order_number_seq'),
  public_token text not null unique,
  customer_id bigint references customers(id) on delete set null,
  email text not null,
  name text not null,
  phone text not null default '',
  ship_line1 text not null,
  ship_line2 text not null default '',
  ship_city text not null,
  ship_region text not null default '',
  ship_postal text not null,
  ship_country text not null,
  shipping_method text not null default 'standard',
  subtotal_cents bigint not null,
  discount_cents bigint not null default 0,
  shipping_cents bigint not null default 0,
  total_cents bigint not null,
  discount_code text,
  discount_id bigint references discounts(id) on delete set null,
  status text not null default 'pending' check (status in ('pending','confirmed','cancelled')),
  payment_status text not null default 'pending' check (payment_status in ('pending','paid','partially_refunded','refunded')),
  fulfillment_status text not null default 'unfulfilled' check (fulfillment_status in ('unfulfilled','shipped','delivered','returned')),
  carrier text not null default '',
  tracking_number text not null default '',
  shipped_at timestamptz,
  delivered_at timestamptz,
  cancelled_at timestamptz,
  cancel_reason text not null default '',
  refunded_cents bigint not null default 0,
  note text not null default '',
  source text not null default 'direct',
  referrer text not null default '',
  created_at timestamptz not null default now()
);
create index orders_created_idx on orders (created_at desc);
create index orders_status_idx on orders (status);

create table order_items (
  id bigserial primary key,
  order_id bigint not null references orders(id) on delete cascade,
  product_id bigint references products(id) on delete set null,
  title text not null,
  sku text not null default '',
  price_cents bigint not null,
  quantity int not null check (quantity > 0),
  returned_qty int not null default 0
);
create index order_items_order_idx on order_items (order_id);

create table order_events (
  id bigserial primary key,
  order_id bigint not null references orders(id) on delete cascade,
  kind text not null,
  message text not null,
  created_at timestamptz not null default now()
);
create index order_events_order_idx on order_events (order_id);

create table refunds (
  id bigserial primary key,
  order_id bigint not null references orders(id) on delete cascade,
  amount_cents bigint not null check (amount_cents > 0),
  reason text not null default '',
  created_at timestamptz not null default now()
);

create table returns (
  id bigserial primary key,
  order_id bigint not null references orders(id) on delete cascade,
  reason text not null default '',
  status text not null default 'requested' check (status in ('requested','approved','received','rejected')),
  restock boolean not null default true,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
