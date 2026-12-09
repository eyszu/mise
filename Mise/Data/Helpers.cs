using Enigma.Postgres;

namespace Mise;

public static class Handles
{
    /// <summary>Returns <paramref name="desired"/> (slugified), or the same with a numeric suffix if another row already uses it.</summary>
    public static async Task<string> UniqueAsync(IPgExecutor db, string table, string desired, long exceptId = 0)
    {
        if (table is not ("products" or "collections" or "blog_posts")) { throw new ArgumentException("unknown table", nameof(table)); }
        string baseHandle = Slugs.From(desired), handle = baseHandle;
        for (int i = 2; ; i++)
        {
            bool taken = await db.ScalarAsync<bool>($"select exists(select 1 from {table} where handle = $1 and id <> $2)", handle, exceptId);
            if (!taken) { return handle; }
            handle = $"{baseHandle}-{i}";
        }
    }
}

public static class Money
{
    public static string Format(long cents, string symbol) => (cents < 0 ? "-" : "") + symbol + (Math.Abs(cents) / 100m).ToString("#,##0.00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Parses "12.50" or "12" into cents. Returns null when it is not a valid non-negative amount.</summary>
    public static long? ParseCents(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        string t = text.Trim().Replace(",", "");
        return decimal.TryParse(t, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out decimal d) && d >= 0 && d < 100_000_000
            ? (long)Math.Round(d * 100, MidpointRounding.AwayFromZero) : null;
    }
}
