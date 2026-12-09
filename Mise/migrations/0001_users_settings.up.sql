create table users (
  id bigserial primary key,
  email text not null,
  password_hash text not null,
  name text not null,
  created_at timestamptz not null default now()
);
create unique index users_email_key on users (lower(email));

create table admin_sessions (
  token_hash text primary key,
  user_id bigint not null references users(id) on delete cascade,
  expires_at timestamptz not null,
  created_at timestamptz not null default now()
);

create table settings (
  key text primary key,
  value text not null,
  updated_at timestamptz not null default now()
);
