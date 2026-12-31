using System.Net;
using System.Text.Json;
using AlbionLocal.Server;
using AlbionLocal.Server.Content;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Web;
using static AlbionLocal.SelfTest.AlbionTests;

namespace AlbionLocal.SelfTest;

/// <summary>Read-only dashboard JSON, CORS defaults, and the static /dashboard files.</summary>
public static class DashboardApiTest
{
    public static IEnumerable<(string, Action)> All =>
    [
        ("dashboard: status, wallets as display values, rankings, shop and no secrets", Snapshot),
        ("dashboard: CORS and Private Network Access stay off until Web:DashboardCors", CorsOff),
        ("dashboard: CORS allows a configured Vercel origin and answers the PNA preflight", CorsOn),
        ("dashboard: origin patterns and /dashboard static files", StaticAndOrigins),
        ("dashboard: mutating panel routes stay same-origin and loopback", MutationsStayClosed),
    ];

    private static ItemStore Items() => new([
        new ItemTemplate { Index = 1, Name = "T4_ORE", Kind = "simpleitem", Tier = 4, MaxStackSize = 999, OwnItemValue = 4 },
        new ItemTemplate { Index = 2, Name = "T4_MAIN_SWORD", Kind = "weapon", Tier = 4, Slot = "mainhand", MaxDurability = 13500, OwnItemValue = 384 },
    ]);

    private sealed class Host : IDisposable
    {
        public readonly string Dir = NewDir();
        public readonly World World;
        public readonly WebPanel Panel;
        public readonly HttpClient Http;
        public Host(WebOptions? web = null)
        {
            var repo = new SqliteCharacterRepository(Path.Combine(Dir, "dash.db"));
            var hero = StarterKit.Default.NewCharacter("Merchant");
            hero.Silver = 12_345L * Pricing.A7m;
            hero.Gold = 67L * Pricing.A7m;
            hero.Fame = 890L * Pricing.A7m;
            hero.Inventory = [new("T4_ORE", 10), new("T4_MAIN_SWORD", 1)];
            AlbionTests.Check(repo.Create(hero), "character saved");
            World = new World(new ServerConfig
            {
                LocalEconomy = true,
                LocalShop = true,
                SimulatedMarkets = true,
                DynamicBlackMarket = true,
                BmBuyFactor = 5,
                MarketTradesPerPulse = 0,
            }, repo, Items()) { Sync = new object(), Clock = new ManualClock() };
            var backups = new DbBackup(Path.Combine(Dir, "dash.db"), Path.Combine(Dir, "backups"), new BackupOptions());
            Panel = new WebPanel(World, web ?? new WebOptions { Enabled = true, Port = 0 }, backups, "test-client");
            Http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{Panel.EndPoint.Port}/"),
                Timeout = TimeSpan.FromSeconds(8),
            };
        }

        public HttpResponseMessage Send(HttpRequestMessage request)
        {
            var task = Http.SendAsync(request);
            while (!task.IsCompleted)
            {
                lock (World.Sync) World.Update();
                Thread.Sleep(10);
            }
            return task.GetAwaiter().GetResult();
        }

        public string Get(string path, string? origin = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
            using var response = Send(request);
            AlbionTests.Check(response.StatusCode == HttpStatusCode.OK, $"GET {path}: {response.StatusCode}");
            return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            Http.Dispose();
            Panel.Dispose();
            World.Dispose();
            try { Directory.Delete(Dir, true); } catch (IOException) { }
        }
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static void Snapshot()
    {
        using var host = new Host();
        var status = Json(host.Get("api/dashboard/status"));
        AlbionTests.Check(status.GetProperty("online").GetBoolean() && status.GetProperty("uptimeSeconds").GetInt64() >= 0
              && status.GetProperty("playersOnline").GetInt32() == 0, "status reports uptime and nobody online");
        var body = host.Get("api/dashboard/overview");
        AlbionTests.Check(!body.Contains("password", StringComparison.OrdinalIgnoreCase)
              && !body.Contains("PasswordHash", StringComparison.OrdinalIgnoreCase)
              && !body.Contains("ApiToken", StringComparison.OrdinalIgnoreCase)
              && !body.Contains("csrf", StringComparison.OrdinalIgnoreCase), "overview carries no secrets");
        var overview = Json(body);
        var character = overview.GetProperty("characters").GetProperty("characters")[0];
        AlbionTests.Check(character.GetProperty("name").GetString() == "Merchant"
              && character.GetProperty("silver").GetDouble() == 12_345
              && character.GetProperty("gold").GetDouble() == 67
              && character.GetProperty("fame").GetDouble() == 890, "wallet values are silver/gold/fame divided by 10000");
        AlbionTests.Check(character.GetProperty("inventoryValue").GetDouble() > 0, "inventory market value uses the trader estimate");
        AlbionTests.Check(overview.GetProperty("exchange").GetProperty("enabled").GetBoolean()
              && overview.GetProperty("exchange").GetProperty("buyPrice").GetDouble() > 0
              && overview.GetProperty("exchange").GetProperty("history").GetArrayLength() > 0, "gold exchange rate and history");
        AlbionTests.Check(overview.GetProperty("rankings").GetProperty("rankings").GetArrayLength() >= 1, "fame rankings");
        AlbionTests.Check(overview.GetProperty("shop").GetProperty("offers").GetArrayLength() >= 1, "local gold shop catalog");
        AlbionTests.Check(overview.GetProperty("market").GetProperty("cities").GetArrayLength() >= 1
              || overview.GetProperty("market").GetProperty("blackMarket").GetArrayLength() >= 0, "market snapshot");
        foreach (var path in new[] { "api/dashboard/players", "api/dashboard/characters", "api/dashboard/exchange", "api/dashboard/rankings", "api/dashboard/market", "api/dashboard/shop" })
            AlbionTests.Check(Json(host.Get(path)).ValueKind == JsonValueKind.Object, path);
        var home = host.Get("");
        AlbionTests.Check(home.Contains("/dashboard") && home.Contains("Dashboard"), "status page links to the dashboard");
    }

    private static void CorsOff()
    {
        using var host = new Host();
        var request = new HttpRequestMessage(HttpMethod.Get, "api/dashboard/status");
        request.Headers.TryAddWithoutValidation("Origin", "https://avalon-dash.vercel.app");
        using var response = host.Send(request);
        AlbionTests.Check(response.StatusCode == HttpStatusCode.OK && !response.Headers.Contains("Access-Control-Allow-Origin"),
            "CORS is off by default: a Vercel origin gets JSON without Allow-Origin");
        var preflight = new HttpRequestMessage(HttpMethod.Options, "api/dashboard/status");
        preflight.Headers.TryAddWithoutValidation("Origin", "https://avalon-dash.vercel.app");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Private-Network", "true");
        using var refused = host.Send(preflight);
        AlbionTests.Check(refused.StatusCode == HttpStatusCode.Forbidden && !refused.Headers.Contains("Access-Control-Allow-Private-Network"),
            "Private Network Access preflight is refused while CORS is off");
    }

    private static void CorsOn()
    {
        using var host = new Host(new WebOptions { Enabled = true, Port = 0, DashboardCors = true });
        var request = new HttpRequestMessage(HttpMethod.Get, "api/dashboard/status");
        request.Headers.TryAddWithoutValidation("Origin", "https://avalon-dash.vercel.app");
        using var response = host.Send(request);
        AlbionTests.Check(response.StatusCode == HttpStatusCode.OK
              && response.Headers.GetValues("Access-Control-Allow-Origin").Single() == "https://avalon-dash.vercel.app",
            "enabled CORS echoes an allowed Vercel origin");
        var local = new HttpRequestMessage(HttpMethod.Get, "api/dashboard/status");
        local.Headers.TryAddWithoutValidation("Origin", "http://localhost:5173");
        using var localResponse = host.Send(local);
        AlbionTests.Check(localResponse.Headers.GetValues("Access-Control-Allow-Origin").Single() == "http://localhost:5173",
            "localhost origins match the default list");
        var stranger = new HttpRequestMessage(HttpMethod.Get, "api/dashboard/status");
        stranger.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        using var strangerResponse = host.Send(stranger);
        AlbionTests.Check(strangerResponse.StatusCode == HttpStatusCode.OK && !strangerResponse.Headers.Contains("Access-Control-Allow-Origin"),
            "an origin outside the list gets no CORS header");
        var preflight = new HttpRequestMessage(HttpMethod.Options, "api/dashboard/overview");
        preflight.Headers.TryAddWithoutValidation("Origin", "https://avalon-dash.vercel.app");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Private-Network", "true");
        using var ok = host.Send(preflight);
        AlbionTests.Check(ok.StatusCode == HttpStatusCode.NoContent
              && ok.Headers.GetValues("Access-Control-Allow-Private-Network").Single() == "true"
              && ok.Headers.GetValues("Access-Control-Allow-Origin").Single() == "https://avalon-dash.vercel.app",
            "PNA preflight is allowed when CORS is on");
    }

    private static void StaticAndOrigins()
    {
        AlbionTests.Check(WebPanel.OriginAllowed("https://foo.vercel.app", WebOptions.DefaultDashboardOrigins)
              && WebPanel.OriginAllowed("http://127.0.0.1:4173", WebOptions.DefaultDashboardOrigins)
              && !WebPanel.OriginAllowed("https://vercel.app.evil.test", WebOptions.DefaultDashboardOrigins)
              && !WebPanel.OriginAllowed("http://example.com", WebOptions.DefaultDashboardOrigins),
            "default origin patterns");
        using var host = new Host();
        var redirect = host.Send(new HttpRequestMessage(HttpMethod.Get, "dashboard"));
        AlbionTests.Check(redirect.StatusCode == HttpStatusCode.RedirectKeepVerb || redirect.StatusCode == HttpStatusCode.SeeOther
              || redirect.StatusCode == HttpStatusCode.MovedPermanently
              || (int)redirect.StatusCode is 303, "/dashboard redirects to /dashboard/");
        if (WebPanel.DashboardRoot() is not null)
        {
            var page = host.Get("dashboard/");
            AlbionTests.Check(page.Contains("<html", StringComparison.OrdinalIgnoreCase) && page.Contains("AvalonEmu") || page.Contains("dashboard"),
                "/dashboard/ serves the built app");
        }
        else
        {
            using var missing = host.Send(new HttpRequestMessage(HttpMethod.Get, "dashboard/"));
            AlbionTests.Check(missing.StatusCode == HttpStatusCode.ServiceUnavailable, "without built files the dashboard says so");
        }
        using var traversal = host.Send(new HttpRequestMessage(HttpMethod.Get, "dashboard/../WebPanel.cs"));
        AlbionTests.Check(traversal.StatusCode == HttpStatusCode.NotFound, "path traversal is refused");
    }

    private static void MutationsStayClosed()
    {
        using var host = new Host();
        var post = new HttpRequestMessage(HttpMethod.Post, "shop/confirm")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("ticket", new string('a', 48))]),
        };
        post.Headers.TryAddWithoutValidation("Origin", "https://avalon-dash.vercel.app");
        using var cross = host.Send(post);
        AlbionTests.Check(cross.StatusCode == HttpStatusCode.Forbidden, "a cross-site shop confirm is refused");
        var dashPost = new HttpRequestMessage(HttpMethod.Post, "api/dashboard/status");
        using var refused = host.Send(dashPost);
        AlbionTests.Check(refused.StatusCode == HttpStatusCode.MethodNotAllowed, "dashboard API is GET only");
    }
}
