create table themes (
  id bigserial primary key,
  slug text not null unique,
  name text not null,
  description text not null default '',
  builtin boolean not null default false,
  config jsonb not null default '{}',
  files jsonb not null default '{}',
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
