-- Several pictures per product. products.image_url / image_alt stay as the cover (the first picture), so cards, SEO and JSON-LD keep working.
create table product_images (
    id          bigserial primary key,
    product_id  bigint not null references products(id) on delete cascade,
    url         text not null,
    alt         text not null default '',
    position    int not null default 0
);
create index product_images_product_idx on product_images (product_id, position, id);
insert into product_images (product_id, url, alt, position)
    select id, image_url, image_alt, 0 from products where image_url <> '';
