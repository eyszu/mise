create table blog_posts (
  id bigserial primary key,
  handle text not null unique,
  title text not null,
  excerpt text not null default '',
  body text not null default '',
  category text not null default '',
  tags text[] not null default '{}',
  status text not null default 'draft' check (status in ('draft','published')),
  published_at timestamptz,
  author_id bigint references users(id) on delete set null,
  image_url text not null default '',
  image_alt text not null default '',
  seo_title text not null default '',
  seo_description text not null default '',
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index blog_posts_published_idx on blog_posts (published_at desc) where status = 'published';
create index blog_posts_tags_idx on blog_posts using gin (tags);
