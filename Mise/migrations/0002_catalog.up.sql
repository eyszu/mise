create table products (
  id bigserial primary key,
  handle text not null unique,
  title text not null,
  description text not null default '',
  price_cents bigint not null check (price_cents >= 0),
  compare_at_cents bigint check (compare_at_cents is null or compare_at_cents >= 0),
  sku text,
  stock int not null default 0 check (stock >= 0),
  track_inventory boolean not null default true,
  status text not null default 'draft' check (status in ('draft','active','archived')),
  image_url text not null default '',
  image_alt text not null default '',
  seo_title text not null default '',
  seo_description text not null default '',
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index products_status_idx on products (status);
create index products_search_idx on products using gin (to_tsvector('english', title || ' ' || description));

create table collections (
  id bigserial primary key,
  handle text not null unique,
  title text not null,
  description text not null default '',
  image_url text not null default '',
  image_alt text not null default '',
  seo_title text not null default '',
  seo_description text not null default '',
  created_at timestamptz not null default now()
);

create table collection_products (
  collection_id bigint not null references collections(id) on delete cascade,
  product_id bigint not null references products(id) on delete cascade,
  position int not null default 0,
  primary key (collection_id, product_id)
);
create index collection_products_product_idx on collection_products (product_id);
