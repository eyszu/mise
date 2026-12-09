using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Threading.Channels;

namespace Mise;

public sealed record EmailMessage(string To, string Subject, string Text, string Html);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

/// <summary>Prints the email to the console. This is the default, so you can develop without a mail server.</summary>
public sealed class ConsoleEmailSender : IEmailSender
{
    public Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[email] to={m.To} subject=\"{m.Subject}\"");
        sb.AppendLine("┌──────────────── EMAIL (console, not sent) ────────────────");
        sb.AppendLine($"│ To:      {m.To}");
        sb.AppendLine($"│ Subject: {m.Subject}");
        sb.AppendLine("│");
        foreach (string line in m.Text.Split('\n'))
        {
            sb.AppendLine("│ " + line.TrimEnd('\r'));
        }

        sb.AppendLine("└────────────────────────────────────────────────────────────");
        Console.Out.Write(sb.ToString());
        return Task.CompletedTask;
    }
}

/// <summary>Sends through an SMTP server (STARTTLS when SMTP_TLS is true). Port 465 implicit TLS is not supported by SmtpClient.</summary>
public sealed class SmtpEmailSender(SmtpConfig config, string from) : IEmailSender
{
    public async Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        using var client = new SmtpClient(config.Host, config.Port) { EnableSsl = config.UseTls, Timeout = 15_000 };
        if (config.User != null)
        {
            client.Credentials = new NetworkCredential(config.User, config.Password);
        }

        using var mail = new MailMessage { From = new MailAddress(from), Subject = m.Subject, SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8 };
        mail.To.Add(m.To);
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(m.Text, Encoding.UTF8, MediaTypeNames.Text.Plain));
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(m.Html, Encoding.UTF8, MediaTypeNames.Text.Html));
        await client.SendMailAsync(mail, ct);
    }
}

/// <summary>
/// Sends email in the background so a slow or broken mail server never delays or fails a request.
/// Failed sends are retried, then logged. (It is in memory: use a durable outbox table if you must not lose mail on a crash.)
/// </summary>
public sealed class EmailQueue : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];
    private readonly Channel<EmailMessage> _queue = Channel.CreateUnbounded<EmailMessage>();
    private readonly IEmailSender _sender;
    private readonly Task _worker;
    private readonly CancellationTokenSource _stop = new();

    public EmailQueue(IEmailSender sender)
    {
        _sender = sender;
        _worker = Task.Run(RunAsync);
    }

    public string SenderName => _sender.GetType().Name;

    public void Enqueue(EmailMessage message) => _queue.Writer.TryWrite(message);

    private async Task RunAsync()
    {
        await foreach (EmailMessage m in _queue.Reader.ReadAllAsync())
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await _sender.SendAsync(m, _stop.Token);
                    break;
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    if (attempt >= Backoff.Length)
                    {
                        Console.Error.WriteLine($"[email] FAILED to send \"{m.Subject}\" to {m.To} after {attempt + 1} attempts: {ex.Message}");
                        break;
                    }

                    Console.Error.WriteLine($"[email] attempt {attempt + 1} to {m.To} failed ({ex.Message}); retrying in {Backoff[attempt].TotalSeconds:0}s");
                    await Task.Delay(Backoff[attempt]);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.Complete();
        await Task.WhenAny(_worker, Task.Delay(3000));
        _stop.Cancel();
    }
}

public static class Emails
{
    private static string H(string s) => WebUtility.HtmlEncode(s);

    private static string Money(long cents, StoreSettings st) => Mise.Money.Format(cents, st.CurrencySymbol);

    private static string Address(Order o) =>
        string.Join("\n", new[] { o.Name, o.ShipLine1, o.ShipLine2, $"{o.ShipCity} {o.ShipRegion} {o.ShipPostal}".Trim(), o.ShipCountry }.Where(x => !string.IsNullOrWhiteSpace(x)));

    private static string ItemsText(List<OrderItem> items, StoreSettings st) =>
        string.Join("\n", items.Select(i => $"  {i.Quantity} x {i.Title}  {Money(i.LineCents, st)}"));

    private static string Totals(Order o, StoreSettings st) =>
        $"  Subtotal: {Money(o.SubtotalCents, st)}\n" + (o.DiscountCents > 0 ? $"  Discount{(o.DiscountCode != null ? " (" + o.DiscountCode + ")" : "")}: -{Money(o.DiscountCents, st)}\n" : "") +
        $"  Shipping ({o.ShippingMethod}): {Money(o.ShippingCents, st)}\n  Total: {Money(o.TotalCents, st)}";

    private static string Wrap(string textBody) =>
        "<div style=\"font-family:system-ui,sans-serif;line-height:1.5\">" + string.Join("", textBody.Split("\n\n").Select(p => "<p>" + H(p).Replace("\n", "<br>") + "</p>")) + "</div>";

    /// <summary>The email to the seller: a new order is waiting.</summary>
    public static EmailMessage OrderToSeller(Order o, List<OrderItem> items, StoreSettings st, string adminUrl)
    {
        string text = $"New order #{o.Number} (payment pending)\n\nCustomer: {o.Name} <{o.Email}>{(o.Phone != "" ? "\nPhone: " + o.Phone : "")}\n\nShip to:\n{Address(o)}\n\nItems:\n{ItemsText(items, st)}\n{Totals(o, st)}" +
                      (o.Note != "" ? $"\n\nCustomer note: {o.Note}" : "") + $"\n\nManage this order: {adminUrl}";
        return new EmailMessage(st.SellerEmail, $"New order #{o.Number} from {o.Name} ({Money(o.TotalCents, st)})", text, Wrap(text));
    }

    public static EmailMessage OrderToCustomer(Order o, List<OrderItem> items, StoreSettings st, string orderUrl)
    {
        string text = $"Hi {o.Name},\n\nThank you for your order #{o.Number} at {st.StoreName}. We have received it and it is waiting for confirmation. We will email you about payment and shipping.\n\nItems:\n{ItemsText(items, st)}\n{Totals(o, st)}\n\nShipping to:\n{Address(o)}\n\nYou can look at your order any time: {orderUrl}";
        return new EmailMessage(o.Email, $"Your order #{o.Number} at {st.StoreName}", text, Wrap(text));
    }

    public static EmailMessage Shipped(Order o, StoreSettings st, string orderUrl)
    {
        string text = $"Hi {o.Name},\n\nGood news: your order #{o.Number} is on its way." + (o.TrackingNumber != "" ? $"\n\nCarrier: {o.Carrier}\nTracking number: {o.TrackingNumber}" : "") + $"\n\nOrder details: {orderUrl}";
        return new EmailMessage(o.Email, $"Your order #{o.Number} has shipped", text, Wrap(text));
    }

    public static EmailMessage Cancelled(Order o, StoreSettings st)
    {
        string text = $"Hi {o.Name},\n\nYour order #{o.Number} at {st.StoreName} was cancelled." + (o.CancelReason != "" ? $"\nReason: {o.CancelReason}" : "") + "\n\nIf you paid already, the refund will follow.";
        return new EmailMessage(o.Email, $"Your order #{o.Number} was cancelled", text, Wrap(text));
    }

    public static EmailMessage Refunded(Order o, long amountCents, StoreSettings st)
    {
        string text = $"Hi {o.Name},\n\nWe refunded {Money(amountCents, st)} for your order #{o.Number}.";
        return new EmailMessage(o.Email, $"Refund for order #{o.Number}", text, Wrap(text));
    }

    /// <summary>A marketing email. {{name}} and {{store}} in the text are replaced. Every message carries an unsubscribe link.</summary>
    public static EmailMessage Campaign(Customer c, string subject, string body, StoreSettings st, string unsubscribeUrl)
    {
        string personal = body.Replace("{{name}}", string.IsNullOrWhiteSpace(c.Name) ? "there" : c.Name).Replace("{{store}}", st.StoreName);
        string text = personal + $"\n\n--\nYou get this because you signed up at {st.StoreName}. Unsubscribe: {unsubscribeUrl}";
        return new EmailMessage(c.Email, subject, text, Wrap(text));
    }
}
