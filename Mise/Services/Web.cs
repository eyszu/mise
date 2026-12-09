using System.Collections.Concurrent;
using Enigma;
using Enigma.Postgres;

namespace Mise;

/// <summary>Reads a submitted form (url-encoded or multipart) with typed helpers.</summary>
public sealed class FormInput
{
    private readonly FormData _d;

    private FormInput(FormData d) => _d = d;

    public static FormInput Of(Request req) => new(req.Form());

    /// <summary>Everything that was typed (first value of each field, never passwords), for re-showing a form after an error.</summary>
    public Dictionary<string, object?> Echo()
    {
        var d = new Dictionary<string, object?>();
        foreach (FormField f in _d.Fields)
        {
            if (f.Name.Contains("password", StringComparison.OrdinalIgnoreCase) || d.ContainsKey(f.Name)) { continue; }
            d[f.Name] = f.Value;
        }

        return d;
    }

    public string Str(string name, int max = 500)
    {
        string v = (_d[name] ?? "").Trim();
        return v.Length > max ? v[..max] : v;
    }

    /// <summary>Text where leading/trailing spaces and line breaks are kept as typed (long bodies).</summary>
    public string Body(string name, int max = 200_000)
    {
        string v = (_d[name] ?? "").Replace("\r\n", "\n");
        return v.Length > max ? v[..max] : v;
    }

    public bool Bool(string name) => _d[name] is "on" or "true" or "1" or "yes";

    public long? Cents(string name) => Money.ParseCents(_d[name]);

    public int Int(string name, int fallback = 0) => int.TryParse(_d[name]?.Trim(), out int n) ? n : fallback;

    public long? Long(string name) => long.TryParse(_d[name]?.Trim(), out long n) ? n : null;

    public long[] Longs(string name) => [.. _d.GetAll(name).Select(x => long.TryParse(x, out long n) ? n : -1).Where(n => n > 0).Distinct()];

    public string[] Many(string name) => _d.GetAll(name);

    public UploadedFile? File(string name) => _d.File(name) is { Length: > 0 } f ? f : null;

    public List<UploadedFile> Files(string name) => [.. _d.FilesNamed(name).Where(f => f.Length > 0)];

    public DateTimeOffset? Date(string name) =>
        DateTime.TryParse(_d[name], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime d) ? new DateTimeOffset(d, TimeSpan.Zero) : null;
}

public static class Uploads
{
    private static string? Sniff(ReadOnlySpan<byte> b) =>
b.Length > 12 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? ".png"
            : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? ".jpg"
            : b.Length > 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8' ? ".gif"
            : b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' ? ".webp" : null;

    /// <summary>Throws a 422 unless the file is a PNG, JPEG, GIF or WebP up to 5 MB (the type is read from the first bytes, not the file name). Returns the extension.</summary>
    public static string Check(UploadedFile file)
    {
        if (file.Length > 5 * 1024 * 1024) { throw new ApiException(422, "image_too_large", $"{file.SafeFileName}: pictures can be at most 5 MB.", new Dictionary<string, string> { ["images"] = $"{file.SafeFileName}: pictures can be at most 5 MB." }); }
        return Sniff(file.Data.Span) ?? throw new ApiException(422, "image_type", $"{file.SafeFileName}: not a PNG, JPEG, GIF or WebP picture.", new Dictionary<string, string> { ["images"] = $"{file.SafeFileName}: not a PNG, JPEG, GIF or WebP picture." });
    }

    /// <summary>Deletes an uploaded file given its public URL. Only files inside the uploads folder can be touched.</summary>
    public static void Delete(string url, string directory)
    {
        if (!url.StartsWith("/uploads/", StringComparison.Ordinal)) { return; }
        string name = Path.GetFileName(url);
        string path = Path.Combine(directory, name);
        try { if (name.Length > 0 && File.Exists(path)) { File.Delete(path); } } catch (IOException) { }
    }

    /// <summary>Saves an uploaded picture (png, jpg, gif, webp up to 5 MB) and returns its public URL. The type is checked from the file's first bytes.</summary>
    public static async Task<string> SaveImageAsync(UploadedFile file, string directory)
    {
        string ext = Check(file);
        Directory.CreateDirectory(directory);
        string name = Tokens.New()[..20].Replace('-', 'a').Replace('_', 'b').ToLowerInvariant() + ext;
        await file.SaveToAsync(Path.Combine(directory, name));
        return "/uploads/" + name;
    }
}

/// <summary>Fixed-window in-memory rate limiter by client IP and bucket.</summary>
public sealed class RateLimiter(int perMinute, bool trustProxy)
{
    private readonly ConcurrentDictionary<string, (long Window, int Count)> _hits = new();
    private long _lastSweep;

    public string ClientIp(Request req) => trustProxy && req.Header("X-Forwarded-For") is { Length: > 0 } xff ? xff.Split(',')[0].Trim() : req.Ip;

    public Middleware For(string bucket, int? limit = null) => (req, res, next) =>
    {
        int max = limit ?? perMinute;
        if (max <= 0) { return next(); }
        long window = Environment.TickCount64 / 60_000;
        var entry = _hits.AddOrUpdate($"{bucket}|{ClientIp(req)}", (window, 1), (_, old) => old.Window == window ? (window, old.Count + 1) : (window, 1));
        if (Interlocked.Exchange(ref _lastSweep, window) != window)
        {
            foreach (var kv in _hits) { if (kv.Value.Window < window) { _hits.TryRemove(kv.Key, out _); } }
        }

        if (entry.Count > max)
        {
            var ex = new ApiException(429, "rate_limited", "Too many requests. Please wait a minute and try again.");
            ex.Headers["Retry-After"] = (60 - Environment.TickCount64 / 1000 % 60).ToString();
            throw ex;
        }

        return next();
    };
}
