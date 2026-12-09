namespace Mise;

public sealed record Product(long Id, string Handle, string Title, string Description, long PriceCents, long? CompareAtCents, string? Sku, int Stock,
    bool TrackInventory, string Status, string ImageUrl, string ImageAlt, string SeoTitle, string SeoDescription, DateTimeOffset CreatedAt)
{
    public string Url => "/products/" + Handle;

    public bool InStock => !TrackInventory || Stock > 0;

    public bool OnSale => CompareAtCents is > 0 && CompareAtCents > PriceCents;

    public bool LowStock => TrackInventory && Stock <= 5;
}

public sealed record ProductImage(long Id, long ProductId, string Url, string Alt, int Position);

public sealed record Collection(long Id, string Handle, string Title, string Description, string ImageUrl, string ImageAlt, string SeoTitle, string SeoDescription, int ProductCount)
{
    public string Url => "/collections/" + Handle;
}

public sealed record Customer(long Id, string Email, string Name, bool AcceptsMarketing, string UnsubscribeToken, DateTimeOffset CreatedAt, int OrdersCount, long TotalSpentCents);

public sealed record Discount(long Id, string? Code, string Title, string Kind, long Value, string AppliesTo, long? TargetId, long MinSubtotalCents, bool Automatic,
    DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, int? UsageLimit, int UsedCount, bool Active, DateTimeOffset CreatedAt)
{
    public string Summary => Kind switch
    {
        "percent" => $"{Value}% off",
        "fixed" => $"{Value / 100m:0.00} off",
        _ => "Free shipping",
    };

    public bool IsValidNow(DateTimeOffset now) =>
        Active && (StartsAt == null || StartsAt <= now) && (EndsAt == null || EndsAt > now) && (UsageLimit == null || UsedCount < UsageLimit);
}

public sealed record Order(long Id, long Number, string PublicToken, long? CustomerId, string Email, string Name, string Phone, string ShipLine1, string ShipLine2,
    string ShipCity, string ShipRegion, string ShipPostal, string ShipCountry, string ShippingMethod, long SubtotalCents, long DiscountCents, long ShippingCents,
    long TotalCents, string? DiscountCode, string Status, string PaymentStatus, string FulfillmentStatus, string Carrier, string TrackingNumber, DateTimeOffset? ShippedAt,
    DateTimeOffset? DeliveredAt, DateTimeOffset? CancelledAt, string CancelReason, long RefundedCents, string Note, string Source, DateTimeOffset CreatedAt)
{
    public long RefundableCents => PaymentStatus is "paid" or "partially_refunded" ? TotalCents - RefundedCents : 0;
}

public sealed record OrderItem(long Id, long OrderId, long? ProductId, string Title, string Sku, long PriceCents, int Quantity, int ReturnedQty)
{
    public long LineCents => PriceCents * Quantity;
}

public sealed record OrderEvent(string Kind, string Message, DateTimeOffset CreatedAt);

public sealed record Refund(long Id, long AmountCents, string Reason, DateTimeOffset CreatedAt);

public sealed record ReturnRequest(long Id, long OrderId, string Reason, string Status, bool Restock, DateTimeOffset CreatedAt);

public sealed record BlogPost(long Id, string Handle, string Title, string Excerpt, string Body, string Category, string[] Tags, string Status, DateTimeOffset? PublishedAt,
    string AuthorName, string ImageUrl, string ImageAlt, string SeoTitle, string SeoDescription, DateTimeOffset UpdatedAt)
{
    public string Url => "/blog/" + Handle;
}

public sealed record AdminUser(long Id, string Email, string Name);

public sealed record Facet(string Name, int Count);
