create table page_views (
  id bigserial primary key,
  at timestamptz not null default now(),
  visitor text not null,
  path text not null,
  referrer_host text not null default '',
  source text not null default 'direct',
  medium text not null default ''
);
create index page_views_at_idx on page_views (at desc);

create table campaigns (
  id bigserial primary key,
  subject text not null,
  body text not null,
  recipients int not null default 0,
  created_at timestamptz not null default now()
);
