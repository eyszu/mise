using System.Text.Json;
using System.Text.Json.Serialization;
using Enigma;
using Enigma.Postgres;
using Mise;

string? envFile = DotEnv.Load();
AppConfig cfg = AppConfig.FromEnvironment();
if (envFile != null) { Console.WriteLine($"[mise] loaded settings from {envFile}"); }

if (args.Length > 0 && args[0] == "migrate") { return await MigrateCli.RunAsync(cfg, args[1..]); }

// ---- compose ----------------------------------------------------------------------------------------------------
bool development = !(Environment.GetEnvironmentVariable("ENIGMA_ENV")?.Equals("production", StringComparison.OrdinalIgnoreCase) ?? false);
var db = new PgPool(PgOptions.Parse(cfg.DatabaseUrl));
if (cfg.MigrateOnStart) { await new Migrator(db, cfg.MigrationsDir, Console.Out).UpAsync(); }

var settings = new SettingsStore(db);
await settings.LoadAsync();
var hasher = new PasswordHasher(cfg.Pbkdf2Iterations);
IEmailSender sender = cfg.Smtp != null ? new SmtpEmailSender(cfg.Smtp, cfg.EmailFrom) : new ConsoleEmailSender();
await using var mail = new EmailQueue(sender);
await using var pageViews = new PageViewWriter(db);
var limiter = new RateLimiter(cfg.RateLimitPerMinute, cfg.TrustProxy);
var views = new Views(Path.Combine(AppContext.BaseDirectory, "views", "admin"), settings, development);
var shop = new Shop(db, cfg, settings, views, mail, hasher, pageViews, limiter, development);

await Seed.ThemesAsync(db, Path.Combine(AppContext.BaseDirectory, "themes", "base"));
await Seed.AdminAsync(db, cfg, hasher);

var app = new EnigmaApp(new EnigmaOptions
{
    MaxBodySize = 1024 * 1024,
    Json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull },
});

Console.WriteLine($"[mise] emails: {mail.SenderName}{(cfg.Smtp != null ? $" via {cfg.Smtp.Host}:{cfg.Smtp.Port}" : " (printed to this console; set SMTP_HOST to really send)")}");

// ---- middleware -------------------------------------------------------------------------------------------------
app.Use(Middlewares.Logger());
app.Use(Middlewares.RequestId());
app.Use((req, res, next) =>
{
    res.Header("X-Content-Type-Options", "nosniff");
    res.Header("Referrer-Policy", "strict-origin-when-cross-origin");
    return next();
});
app.Use("/uploads", Middlewares.Static(cfg.UploadsDir, "/uploads"));
app.Use(Tracking.Middleware(shop));

// ---- errors -----------------------------------------------------------------------------------------------------
app.OnError((ex, req, res) =>
{
    if (ex is ApiException api && (req.PreferJson || req.Path.StartsWith("/admin/api/", StringComparison.Ordinal)))
    {
        res.Status(api.Status);
        foreach (var h in api.Headers) { res.Header(h.Key, h.Value); }
        _ = res.Json(new { error = true, status = api.Status, code = api.Code, message = api.Message, fields = api.Fields, requestId = req.Id });
        return;
    }

    if (ex is ApiException a && !req.Path.StartsWith("/admin", StringComparison.Ordinal) && a.Status is 422 or 429)
    {
        res.Status(a.Status);
        foreach (var h in a.Headers) { res.Header(h.Key, h.Value); }
        _ = shop.Message(req, res, a.Status == 429 ? "Slow down" : "That did not work", a.Message);
        return;
    }

    app.DefaultErrorHandler(ex, req, res);
});

// ---- routes -----------------------------------------------------------------------------------------------------
app.Get("/health", async (req, res) =>
{
    long one = await db.ScalarAsync<long>("select 1");
    await res.Json(new { status = one == 1 ? "ok" : "bad", time = DateTimeOffset.UtcNow });
});

AdminRoutes.Map(app, shop);
Storefront.Map(app, shop);

app.NotFound(async (req, res) =>
{
    if (req.Path.StartsWith("/admin", StringComparison.Ordinal) || req.PreferJson) { throw new ApiException(404, "not_found", $"No route for {req.Method} {req.Path}"); }
    res.Status(404);
    await shop.Render(req, res, "404.html", null, Seo.Build(shop.Store, shop.BaseUrl, req.Path, null, "Page not found", null, null));
});

Console.WriteLine($"[mise] storefront {cfg.BaseUrl}  admin {cfg.BaseUrl}/admin  (port {cfg.Port})");
app.Listen(cfg.Port);
return 0;

static class Seed
{
    public static async Task ThemesAsync(PgPool db, string dir)
    {
        var files = new Dictionary<string, string>();
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            files[Path.GetRelativePath(dir, f).Replace('\\', '/')] = await File.ReadAllTextAsync(f);
        }

        (string Slug, string Name, string Desc, ThemeConfig Cfg)[] builtins =
        [
            ("classic", "Classic", "Calm and bookish: serif type, soft paper background, teal accent.", ThemeGen.Classic),
            ("modern", "Modern", "Dark, sleek and rounded, with a violet accent and card shadows.", ThemeGen.Modern),
            ("bold", "Bold", "Loud and playful: yellow background, hard borders, square corners.", ThemeGen.Bold),
        ];
        foreach (var b in builtins)
        {
            if (await Themes.BySlugAsync(db, b.Slug) == null) { await Themes.InsertAsync(db, b.Slug, b.Name, b.Desc, true, b.Cfg, files); }
            else { await Themes.RefreshBuiltinAsync(db, b.Slug, b.Name, b.Desc, b.Cfg, files); }
        }
    }

    public static async Task AdminAsync(PgPool db, AppConfig cfg, PasswordHasher hasher)
    {
        if (await AdminUsers.CountAsync(db) > 0 || cfg.AdminEmail == null || cfg.AdminPassword == null) { return; }
        await AdminUsers.CreateAsync(db, cfg.AdminEmail.ToLowerInvariant(), await hasher.HashAsync(cfg.AdminPassword), "Owner");
        Console.WriteLine($"[mise] created the admin account {cfg.AdminEmail}");
    }
}

static class MigrateCli
{
    public static async Task<int> RunAsync(AppConfig cfg, string[] a)
    {
        string cmd = a.Length > 0 ? a[0] : "status";
        try
        {
            if (cmd == "new")
            {
                if (a.Length < 2) { Console.Error.WriteLine("usage: migrate new <name>"); return 2; }
                Console.WriteLine("created " + Migrator.New(Path.Combine(Directory.GetCurrentDirectory(), "migrations"), a[1]));
                return 0;
            }

            await using var db = new PgPool(PgOptions.Parse(cfg.DatabaseUrl));
            var m = new Migrator(db, cfg.MigrationsDir, Console.Out);
            switch (cmd)
            {
                case "up": await m.UpAsync(); break;
                case "down": await m.DownAsync(a.Length > 1 ? int.Parse(a[1]) : 1); break;
                case "status": await m.StatusAsync(); break;
                default: Console.Error.WriteLine("usage: migrate up | down [n] | status | new <name>"); return 2;
            }

            return 0;
        }
        catch (Exception ex) when (ex is MigrationException or PgException)
        {
            Console.Error.WriteLine("migration failed: " + ex.Message);
            return 1;
        }
    }
}
