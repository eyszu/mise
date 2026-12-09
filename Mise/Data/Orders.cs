using Enigma.Postgres;

namespace Mise;

public sealed record Checkout(string Email, string Name, string Phone, string Line1, string Line2, string City, string Region, string Postal, string Country,
    bool AcceptsMarketing, string Note);

public sealed class StockException(string product) : Exception($"\"{product}\" does not have enough stock left.")
{
    public string Product { get; } = product;
}

public sealed class OrderStateException(string message) : Exception(message);

public sealed record OrderFilter(string? Status, string? Fulfillment, string? Search);

public static class Orders
{
    private const string Cols = @"id, number, public_token, customer_id, email, name, phone, ship_line1, ship_line2, ship_city, ship_region, ship_postal, ship_country, shipping_method,
        subtotal_cents, discount_cents, shipping_cents, total_cents, discount_code, status, payment_status, fulfillment_status, carrier, tracking_number, shipped_at, delivered_at,
        cancelled_at, cancel_reason, refunded_cents, note, source, created_at";

    private static Order Map(PgRow r) => new(r.GetLong("id"), r.GetLong("number"), r.GetString("public_token"), r.GetLongOrNull("customer_id"), r.GetString("email"), r.GetString("name"),
        r.GetString("phone"), r.GetString("ship_line1"), r.GetString("ship_line2"), r.GetString("ship_city"), r.GetString("ship_region"), r.GetString("ship_postal"), r.GetString("ship_country"),
        r.GetString("shipping_method"), r.GetLong("subtotal_cents"), r.GetLong("discount_cents"), r.GetLong("shipping_cents"), r.GetLong("total_cents"), r.GetStringOrNull("discount_code"),
        r.GetString("status"), r.GetString("payment_status"), r.GetString("fulfillment_status"), r.GetString("carrier"), r.GetString("tracking_number"),
        r.GetDateTimeOffsetOrNull("shipped_at"), r.GetDateTimeOffsetOrNull("delivered_at"), r.GetDateTimeOffsetOrNull("cancelled_at"), r.GetString("cancel_reason"),
        r.GetLong("refunded_cents"), r.GetString("note"), r.GetString("source"), r.GetDateTimeOffset("created_at"));

    private static OrderItem MapItem(PgRow r) => new(r.GetLong("id"), r.GetLong("order_id"), r.GetLongOrNull("product_id"), r.GetString("title"), r.GetString("sku"), r.GetLong("price_cents"),
        r.GetInt("quantity"), r.GetInt("returned_qty"));

    // ---- reads --------------------------------------------------------------------------------------------

    public static async Task<(List<Order> Items, long Total)> ListAsync(IPgExecutor db, OrderFilter f, int page, int pageSize)
    {
        var where = new List<string> { "true" };
        var args = new List<object?>();
        if (!string.IsNullOrEmpty(f.Status)) { args.Add(f.Status); where.Add($"status = ${args.Count}"); }
        if (!string.IsNullOrEmpty(f.Fulfillment)) { args.Add(f.Fulfillment); where.Add($"fulfillment_status = ${args.Count}"); }
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            args.Add(f.Search.Trim().TrimStart('#'));
            where.Add($"(email ilike '%' || ${args.Count} || '%' or name ilike '%' || ${args.Count} || '%' or number::text = ${args.Count})");
        }

        string w = string.Join(" and ", where);
        int n = args.Count;
        object?[] listArgs = [.. args, pageSize, (Math.Max(1, page) - 1) * pageSize];
        Task<List<Order>> items = db.QueryAsync($"select {Cols} from orders where {w} order by created_at desc, id desc limit ${n + 1} offset ${n + 2}", Map, listArgs);
        Task<long> total = db.ScalarAsync<long>($"select count(*) from orders where {w}", [.. args]);
        await Task.WhenAll(items, total);
        return (items.Result, total.Result);
    }

    public static Task<Order?> ByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {Cols} from orders where id = $1", Map, id);

    public static Task<Order?> ByTokenAsync(IPgExecutor db, string token) => db.QueryFirstOrDefaultAsync($"select {Cols} from orders where public_token = $1", Map, token);

    public static Task<List<OrderItem>> ItemsAsync(IPgExecutor db, long orderId) =>
        db.QueryAsync("select id, order_id, product_id, title, sku, price_cents, quantity, returned_qty from order_items where order_id = $1 order by id", MapItem, orderId);

    public static Task<List<OrderEvent>> EventsAsync(IPgExecutor db, long orderId) =>
        db.QueryAsync("select kind, message, created_at from order_events where order_id = $1 order by id desc", r => new OrderEvent(r.GetString(0), r.GetString(1), r.GetDateTimeOffset(2)), orderId);

    public static Task<List<Refund>> RefundsAsync(IPgExecutor db, long orderId) =>
        db.QueryAsync("select id, amount_cents, reason, created_at from refunds where order_id = $1 order by id desc", r => new Refund(r.GetLong(0), r.GetLong(1), r.GetString(2), r.GetDateTimeOffset(3)), orderId);

    public static Task<List<ReturnRequest>> ReturnsAsync(IPgExecutor db, long orderId) =>
        db.QueryAsync("select id, order_id, reason, status, restock, created_at from returns where order_id = $1 order by id desc",
            r => new ReturnRequest(r.GetLong(0), r.GetLong(1), r.GetString(2), r.GetString(3), r.GetBool(4), r.GetDateTimeOffset(5)), orderId);

    // ---- placing an order ---------------------------------------------------------------------------------

    /// <summary>
    /// Saves the order as pending, takes stock and counts the discount use, all in one transaction. Stock is taken with a conditional
    /// UPDATE so two shoppers can never buy the last item at the same time.
    /// </summary>
    public static async Task<Order> PlaceAsync(PgPool db, Checkout c, PricedCart cart, string source, string referrer)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        foreach (CartLine line in cart.Lines)
        {
            int taken = await tx.ExecuteAsync(
                "update products set stock = case when track_inventory then stock - $2 else stock end, updated_at = now() where id = $1 and status = 'active' and (not track_inventory or stock >= $2)", line.Product.Id, line.Quantity);
            if (taken == 0) { throw new StockException(line.Product.Title); }
        }

        long? discountId = null;
        string? discountCode = null;
        if (cart.CodeDiscount != null && cart.Offers.Any(o => o.Title == cart.CodeDiscount.Title))
        {
            discountId = cart.CodeDiscount.Id;
            discountCode = cart.CodeDiscount.Code;
            int used = await tx.ExecuteAsync("update discounts set used_count = used_count + 1 where id = $1 and active and (usage_limit is null or used_count < usage_limit)", discountId);
            if (used == 0) { throw new OrderStateException("That discount code has just reached its usage limit."); }
        }

        long customerId = await tx.ScalarAsync<long>(
            "insert into customers (email, name, accepts_marketing, unsubscribe_token) values ($1, $2, $3, $4) on conflict (lower(email)) do update set name = excluded.name, accepts_marketing = customers.accepts_marketing or excluded.accepts_marketing returning id",
            c.Email, c.Name, c.AcceptsMarketing, Tokens.New());
        long orderId = await tx.ScalarAsync<long>(
            @"insert into orders (public_token, customer_id, email, name, phone, ship_line1, ship_line2, ship_city, ship_region, ship_postal, ship_country, shipping_method,
                subtotal_cents, discount_cents, shipping_cents, total_cents, discount_code, discount_id, note, source, referrer)
              values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21) returning id",
            Tokens.New(), customerId, c.Email, c.Name, c.Phone, c.Line1, c.Line2, c.City, c.Region, c.Postal, c.Country, cart.ShippingMethod,
            cart.SubtotalCents, cart.DiscountCents, cart.ShippingCents, cart.TotalCents, discountCode, discountId, c.Note, source, referrer);
        foreach (CartLine line in cart.Lines)
        {
            await tx.ExecuteAsync("insert into order_items (order_id, product_id, title, sku, price_cents, quantity) values ($1,$2,$3,$4,$5,$6)",
                orderId, line.Product.Id, line.Product.Title, line.Product.Sku ?? "", line.Product.PriceCents, line.Quantity);
        }

        await tx.ExecuteAsync("insert into order_events (order_id, kind, message) values ($1, 'created', 'Order placed by the customer. Payment is pending.')", orderId);
        await tx.CommitAsync();
        return (await ByIdAsync(db, orderId))!;
    }

    // ---- state changes (each locks the order row first) --------------------------------------------------

    private static async Task<T> WithOrderAsync<T>(PgPool db, long id, Func<PgTransaction, Order, Task<T>> action)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        Order? o = await tx.QueryFirstOrDefaultAsync($"select {Cols} from orders where id = $1 for update", Map, id) ?? throw new OrderStateException("Order not found.");
        T result = await action(tx, o);
        await tx.CommitAsync();
        return result;
    }

    private static Task Log(PgTransaction tx, long orderId, string kind, string message) =>
        tx.ExecuteAsync("insert into order_events (order_id, kind, message) values ($1,$2,$3)", orderId, kind, message);

    public static Task<bool> ConfirmAsync(PgPool db, long id, bool markPaid) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.Status == "cancelled") { throw new OrderStateException("A cancelled order cannot be confirmed."); }
        await tx.ExecuteAsync("update orders set status = 'confirmed', payment_status = case when $2 and payment_status = 'pending' then 'paid' else payment_status end where id = $1", id, markPaid);
        await Log(tx, id, "confirmed", markPaid ? "Order confirmed and marked as paid." : "Order confirmed.");
        return true;
    });

    public static Task<bool> MarkPaidAsync(PgPool db, long id) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.Status == "cancelled") { throw new OrderStateException("A cancelled order cannot be paid."); }
        if (o.PaymentStatus != "pending") { throw new OrderStateException("This order is not waiting for payment."); }
        await tx.ExecuteAsync("update orders set payment_status = 'paid', status = 'confirmed' where id = $1", id);
        await Log(tx, id, "paid", "Payment received.");
        return true;
    });

    public static Task<bool> ShipAsync(PgPool db, long id, string carrier, string tracking) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.Status == "cancelled") { throw new OrderStateException("A cancelled order cannot be shipped."); }
        if (o.FulfillmentStatus != "unfulfilled") { throw new OrderStateException("This order has already been shipped."); }
        await tx.ExecuteAsync("update orders set fulfillment_status = 'shipped', shipped_at = now(), carrier = $2, tracking_number = $3, status = 'confirmed' where id = $1", id, carrier, tracking);
        await Log(tx, id, "shipped", string.IsNullOrEmpty(tracking) ? "Marked as shipped." : $"Shipped with {(carrier == "" ? "carrier" : carrier)}, tracking {tracking}.");
        return true;
    });

    public static Task<bool> DeliverAsync(PgPool db, long id) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.FulfillmentStatus != "shipped") { throw new OrderStateException("Only a shipped order can be marked as delivered."); }
        await tx.ExecuteAsync("update orders set fulfillment_status = 'delivered', delivered_at = now() where id = $1", id);
        await Log(tx, id, "delivered", "Marked as delivered.");
        return true;
    });

    public static Task<bool> CancelAsync(PgPool db, long id, string reason, bool restock, bool refundPayment) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.Status == "cancelled") { throw new OrderStateException("This order is already cancelled."); }
        if (o.FulfillmentStatus is "shipped" or "delivered") { throw new OrderStateException("A shipped order cannot be cancelled. Record a return instead."); }
        await tx.ExecuteAsync("update orders set status = 'cancelled', cancelled_at = now(), cancel_reason = $2 where id = $1", id, reason);
        if (restock)
        {
            await tx.ExecuteAsync("update products p set stock = p.stock + i.quantity - i.returned_qty, updated_at = now() from order_items i where i.order_id = $1 and i.product_id = p.id and p.track_inventory", id);
        }

        string msg = "Order cancelled" + (string.IsNullOrEmpty(reason) ? "." : $": {reason}") + (restock ? " Stock was returned to inventory." : "");
        await Log(tx, id, "cancelled", msg);
        if (refundPayment && o.RefundableCents > 0)
        {
            await tx.ExecuteAsync("insert into refunds (order_id, amount_cents, reason) values ($1, $2, 'Order cancelled')", id, o.RefundableCents);
            await tx.ExecuteAsync("update orders set refunded_cents = total_cents, payment_status = 'refunded' where id = $1", id);
            await Log(tx, id, "refunded", $"Refunded the remaining {o.RefundableCents / 100m:0.00}.");
        }

        return true;
    });

    public static Task<long> RefundAsync(PgPool db, long id, long amountCents, string reason) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.PaymentStatus is not ("paid" or "partially_refunded")) { throw new OrderStateException("Only a paid order can be refunded. Mark it as paid first, or cancel it."); }
        if (amountCents <= 0) { throw new OrderStateException("Enter an amount greater than zero."); }
        if (amountCents > o.RefundableCents) { throw new OrderStateException($"You can refund at most {o.RefundableCents / 100m:0.00} on this order."); }
        await tx.ExecuteAsync("insert into refunds (order_id, amount_cents, reason) values ($1,$2,$3)", id, amountCents, reason);
        bool full = o.RefundedCents + amountCents >= o.TotalCents;
        await tx.ExecuteAsync("update orders set refunded_cents = refunded_cents + $2, payment_status = $3 where id = $1", id, amountCents, full ? "refunded" : "partially_refunded");
        await Log(tx, id, "refunded", $"Refunded {amountCents / 100m:0.00}{(string.IsNullOrEmpty(reason) ? "" : ": " + reason)}.");
        return o.RefundableCents - amountCents;
    });

    public static Task<bool> RequestReturnAsync(PgPool db, long id, string reason, bool restock) => WithOrderAsync(db, id, async (tx, o) =>
    {
        if (o.FulfillmentStatus is not ("shipped" or "delivered")) { throw new OrderStateException("Only a shipped or delivered order can be returned."); }
        await tx.ExecuteAsync("insert into returns (order_id, reason, restock) values ($1,$2,$3)", id, reason, restock);
        await Log(tx, id, "return", "Return requested" + (string.IsNullOrEmpty(reason) ? "." : $": {reason}"));
        return true;
    });

    public static Task<bool> UpdateReturnAsync(PgPool db, long orderId, long returnId, string status) => WithOrderAsync(db, orderId, async (tx, o) =>
    {
        if (status is not ("approved" or "received" or "rejected")) { throw new OrderStateException("Unknown return status."); }
        ReturnRequest? r = await tx.QueryFirstOrDefaultAsync("select id, order_id, reason, status, restock, created_at from returns where id = $1 and order_id = $2 for update",
            x => new ReturnRequest(x.GetLong(0), x.GetLong(1), x.GetString(2), x.GetString(3), x.GetBool(4), x.GetDateTimeOffset(5)), returnId, orderId);
        if (r == null) { throw new OrderStateException("Return not found."); }
        if (r.Status is "received" or "rejected") { throw new OrderStateException($"This return is already {r.Status}."); }
        await tx.ExecuteAsync("update returns set status = $2, updated_at = now() where id = $1", returnId, status);
        if (status == "received")
        {
            if (r.Restock)
            {
                await tx.ExecuteAsync("update products p set stock = p.stock + (i.quantity - i.returned_qty), updated_at = now() from order_items i where i.order_id = $1 and i.product_id = p.id and p.track_inventory", orderId);
            }

            await tx.ExecuteAsync("update order_items set returned_qty = quantity where order_id = $1", orderId);
            await tx.ExecuteAsync("update orders set fulfillment_status = 'returned' where id = $1", orderId);
        }

        await Log(tx, orderId, "return", $"Return {status}" + (status == "received" && r.Restock ? "; items were restocked." : "."));
        return true;
    });

    public static Task AddNoteAsync(IPgExecutor db, long id, string note) =>
        db.ExecuteAsync("insert into order_events (order_id, kind, message) values ($1, 'note', $2)", id, note);
}
