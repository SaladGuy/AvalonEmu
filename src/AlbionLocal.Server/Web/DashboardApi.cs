using System.Net;
using System.Text.Json;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Web;

/// <summary>
/// Read-only JSON for the live dashboard, plus the built static files under /dashboard.
/// Same-origin pages on this panel need no CORS. Cross-origin reads stay off unless
/// <see cref="WebOptions.DashboardCors"/> is true. Nothing here mutates the world, and
/// responses never include passwords, hashes, tokens or session cookies.
/// </summary>
public sealed partial class WebPanel
{
    private static readonly JsonSerializerOptions DashboardJson = new(JsonSerializerDefaults.Web);
    private const string DashboardCsp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self' http: https:; frame-ancestors 'none'; base-uri 'self'";
    private static readonly string[] MarketCities = ["0000", "1000", "2000", "3003", "3004", "4000"];
    private static readonly Dictionary<string, string> CityNames = new(StringComparer.Ordinal)
    {
        ["0000"] = "Thetford", ["1000"] = "Lymhurst", ["2000"] = "Bridgewatch",
        ["3003"] = "Caerleon", ["3004"] = "Martlock", ["4000"] = "Fort Sterling",
    };

    private async Task<WebResponse> Dashboard(WebRequest r)
    {
        if (r.Path == "/dashboard" || r.Path.StartsWith("/dashboard/", StringComparison.Ordinal))
            return DashboardFile(r);

        if (r.Method == "OPTIONS") return DashboardPreflight(r);
        if (r.Method != "GET") return DashboardJsonError(r, 405, "GET only");

        try
        {
            object payload = r.Path switch
            {
                "/api/dashboard" or "/api/dashboard/" or "/api/dashboard/overview" => await OnWorld(Overview),
                "/api/dashboard/status" => await OnWorld(StatusPayload),
                "/api/dashboard/players" => await OnWorld(PlayersPayload),
                "/api/dashboard/characters" => await OnWorld(CharactersPayload),
                "/api/dashboard/exchange" => await OnWorld(ExchangePayload),
                "/api/dashboard/rankings" => await OnWorld(RankingsPayload),
                "/api/dashboard/market" => await OnWorld(MarketPayload),
                "/api/dashboard/shop" => await OnWorld(ShopPayload),
                _ => throw new DashboardMissing(),
            };
            return DashboardOk(r, payload);
        }
        catch (DashboardMissing)
        {
            return DashboardJsonError(r, 404, "not found");
        }
    }

    private sealed class DashboardMissing : Exception;

    private WebResponse DashboardFile(WebRequest r)
    {
        if (r.Method is not ("GET" or "HEAD")) return Text(405, "GET only");
        if (r.Path == "/dashboard") return WebResponse.Redirect("/dashboard/");
        var root = DashboardRoot();
        if (root is null)
        {
            return new WebResponse(503, "<!doctype html><html lang=en><meta charset=utf-8><title>Dashboard</title>"
                + "<body style=\"font:16px system-ui;background:#0b0e13;color:#e8edf5;padding:2rem\">"
                + "<h1>Dashboard files are missing</h1><p>Build the dashboard (<code>npm ci &amp;&amp; npm run build</code> in <code>dashboard/</code>) "
                + "and publish again, or copy <code>dashboard/dist</code> to <code>wwwroot/dashboard</code> next to the server.</p></body></html>");
        }
        var rel = r.Path.Length <= "/dashboard/".Length ? "index.html" : r.Path["/dashboard/".Length..];
        if (rel.Length == 0) rel = "index.html";
        if (rel.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return Text(404, "not found");
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(full, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            return Text(404, "not found");
        if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
        if (!File.Exists(full)) return Text(404, "not found");
        var bytes = File.ReadAllBytes(full);
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var hashed = rel.StartsWith("assets/", StringComparison.Ordinal);
        return new WebResponse(200, "", Mime(ext))
        {
            Bytes = bytes,
            ContentSecurityPolicy = DashboardCsp,
            CacheControl = hashed ? "public, max-age=31536000, immutable" : "no-store",
        };
    }

    public static string? DashboardRoot()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "wwwroot", "dashboard");
        if (File.Exists(Path.Combine(beside, "index.html"))) return beside;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var dist = Path.Combine(dir.FullName, "dashboard", "dist");
            if (File.Exists(Path.Combine(dist, "index.html"))) return dist;
            var www = Path.Combine(dir.FullName, "wwwroot", "dashboard");
            if (File.Exists(Path.Combine(www, "index.html"))) return www;
            dir = dir.Parent;
        }
        return null;
    }

    private static string Mime(string ext) => ext switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".json" => "application/json; charset=utf-8",
        ".map" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    private WebResponse DashboardPreflight(WebRequest r)
    {
        if (!TryCors(r, out var origin)) return DashboardJsonError(r, 403, "cross-origin dashboard access is off");
        var response = new WebResponse(204, "", "text/plain; charset=utf-8");
        AddCors(response, origin, r);
        return response;
    }

    private WebResponse DashboardOk(WebRequest r, object payload)
    {
        var response = new WebResponse(200, JsonSerializer.Serialize(payload, DashboardJson), "application/json; charset=utf-8");
        if (TryCors(r, out var origin)) AddCors(response, origin, r);
        return response;
    }

    private WebResponse DashboardJsonError(WebRequest r, int status, string error)
    {
        var response = new WebResponse(status, JsonSerializer.Serialize(new { error }, DashboardJson), "application/json; charset=utf-8");
        if (TryCors(r, out var origin)) AddCors(response, origin, r);
        return response;
    }

    private bool TryCors(WebRequest r, out string origin)
    {
        origin = "";
        if (!_options.DashboardCors) return false;
        if (!r.Headers.TryGetValue("Origin", out var sent) || sent.Length == 0) return false;
        if (!OriginAllowed(sent, _options.DashboardOrigins)) return false;
        origin = sent;
        return true;
    }

    private static void AddCors(WebResponse response, string origin, WebRequest r)
    {
        response.Headers.Add(("Access-Control-Allow-Origin", origin));
        response.Headers.Add(("Vary", "Origin"));
        response.Headers.Add(("Access-Control-Allow-Methods", "GET, OPTIONS"));
        response.Headers.Add(("Access-Control-Allow-Headers", "Accept, Content-Type, Access-Control-Request-Private-Network"));
        response.Headers.Add(("Access-Control-Max-Age", "600"));
        if (r.Headers.TryGetValue("Access-Control-Request-Private-Network", out var pna) && pna.Equals("true", StringComparison.OrdinalIgnoreCase)
            || r.Method == "OPTIONS")
            response.Headers.Add(("Access-Control-Allow-Private-Network", "true"));
    }

    /// <summary>Exact origin, <c>*.vercel.app</c>, or <c>http://localhost:*</c> / <c>http://127.0.0.1:*</c>.</summary>
    public static bool OriginAllowed(string origin, string patterns)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        foreach (var raw in SplitOrigins(patterns))
        {
            if (raw.Equals(origin, StringComparison.OrdinalIgnoreCase)) return true;
            if (raw.Equals("*.vercel.app", StringComparison.OrdinalIgnoreCase)
                && uri.Scheme == "https" && uri.Host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase)
                && uri.Host.Count(ch => ch == '.') >= 2) return true;
            if (HostPortPattern(raw, uri)) return true;
        }
        return false;
    }

    private static IEnumerable<string> SplitOrigins(string patterns)
    {
        var text = patterns.Trim();
        if (text.StartsWith('['))
        {
            string[]? parsed = null;
            try { parsed = JsonSerializer.Deserialize<string[]>(text); } catch (JsonException) { }
            if (parsed is not null) return parsed.Select(s => s.Trim()).Where(s => s.Length > 0);
        }
        return text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool HostPortPattern(string pattern, Uri uri)
    {
        var star = pattern.IndexOf(":*", StringComparison.Ordinal);
        if (star < 0) return false;
        if (!Uri.TryCreate(pattern[..star], UriKind.Absolute, out var want)) return false;
        return uri.Scheme.Equals(want.Scheme, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals(want.Host, StringComparison.OrdinalIgnoreCase);
    }

    private object Overview() => new
    {
        status = StatusPayload(),
        players = PlayersPayload(),
        characters = CharactersPayload(),
        exchange = ExchangePayload(),
        rankings = RankingsPayload(),
        market = MarketPayload(),
        shop = ShopPayload(),
    };

    private object StatusPayload()
    {
        var players = _world.Maps.Maps.SelectMany(m => m.Players.Values).ToList();
        var up = DateTime.UtcNow - _started;
        return new
        {
            online = true,
            brandHint = "AvalonEmu",
            playersOnline = players.Count(p => !p.IsBot),
            bots = _world.Bots.Count,
            persistentBots = new
            {
                mode = _world.Config.Bots.Mode.ToString(),
                stored = _world.Bots.Persistent.TotalCount,
                active = _world.Bots.Persistent.ActiveCount,
                online = _world.Bots.Persistent.OnlineCount,
                visible = _world.Bots.Persistent.VisibleCount,
            },
            maps = _world.Maps.Maps.Count(),
            uptimeSeconds = (long)up.TotalSeconds,
            startedUtc = _started,
            serverBuild = ServerBuild,
            clientBuild = _clientBuild ?? "unknown",
            rules = _world.Config.Preset.ToString(),
            localEconomy = _world.Config.LocalEconomy,
            localShop = LocalStore.Enabled(_world),
            simulatedMarkets = _world.Traders.Enabled,
            blackMarket = _world.Traders.BlackEnabled,
        };
    }

    private object PlayersPayload()
    {
        var rows = _world.Maps.Maps
            .SelectMany(m => m.Players.Values.Where(p => !p.IsBot).Select(p => new
            {
                name = p.Character.Name,
                cluster = m.Cluster,
                silver = Display(p.Character.Silver),
                gold = Display(p.Character.Gold),
                fame = Display(p.Character.Fame),
            }))
            .OrderBy(p => p.name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new { count = rows.Count, players = rows };
    }

    private object CharactersPayload()
    {
        var live = new Dictionary<Guid, Player>();
        foreach (var map in _world.Maps.Maps)
            foreach (var p in map.Players.Values)
                if (!p.IsBot) live.TryAdd(p.Character.Id, p);

        var rows = new List<object>();
        foreach (var saved in _world.Characters.List().Where(c => !c.Transient))
        {
            var character = live.TryGetValue(saved.Id, out var player) ? player.Character
                : _world.Saves.Queued(saved.Id) ?? saved;
            var online = live.ContainsKey(saved.Id);
            rows.Add(new
            {
                name = character.Name,
                cluster = character.Cluster,
                online,
                silver = Display(character.Silver),
                gold = Display(character.Gold),
                fame = Display(character.Fame),
                inventoryValue = InventoryValue(character, player),
            });
        }
        return new { unit = 10_000, characters = rows };
    }

    private double InventoryValue(Character character, Player? live)
    {
        var location = PriceLocation(character);
        if (live is not null)
            return (double)live.Inventory.Bag.Items.Sum(i => (decimal)_world.Traders.Estimate(location, i.Template, i.Quality) * i.Count / Pricing.A7m);
        decimal total = 0;
        foreach (var entry in character.Inventory)
        {
            if (entry is null || _world.Items.Find(entry.Name) is not { } template) continue;
            total += (decimal)_world.Traders.Estimate(location, template, entry.Quality) * entry.Count / Pricing.A7m;
        }
        return (double)total;
    }

    private static string PriceLocation(Character c) =>
        c.Cluster.Length == 4 && c.Cluster.All(char.IsAsciiDigit) ? c.Cluster : c.LastCity ?? "";

    private object ExchangePayload()
    {
        var (prices, times) = _world.Exchange.History(0);
        var history = prices.Zip(times, (price, at) => new { at, price = Display(price) }).ToList();
        return new
        {
            enabled = _world.Exchange.Enabled,
            buyPrice = Display(_world.Exchange.Rate(true)),
            sellPrice = Display(_world.Exchange.Rate(false)),
            history,
            recent = _world.Exchange.Recent.Select(t => new
            {
                at = t.At,
                character = t.Character,
                side = t.Buy ? "buy" : "sell",
                gold = Display(t.Gold),
                silver = Display(t.Silver),
            }).ToList(),
        };
    }

    private object RankingsPayload()
    {
        var rows = _world.Standings.Board(25);
        return new
        {
            enabled = _world.Config.LocalEconomy,
            rankings = rows.Select((r, i) => new { rank = i + 1, name = r.Name, fame = Display(r.Score), guild = r.GuildName }).ToList(),
        };
    }

    private object MarketPayload()
    {
        var rows = new List<object>();
        if (_world.Traders.Enabled)
        {
            foreach (var city in MarketCities)
            {
                _world.Traders.Visit(city);
                foreach (var order in _world.Traders.List(city, Persistence.MarketOrder.Offer).Concat(_world.Traders.List(city, Persistence.MarketOrder.Request)))
                {
                    rows.Add(MarketRow(city, CityNames.GetValueOrDefault(city, city), order));
                    if (rows.Count >= 80) break;
                }
                if (rows.Count >= 80) break;
            }
        }
        var black = new List<object>();
        if (_world.Traders.BlackEnabled)
        {
            var location = BlackMarket.Location("3003");
            _world.Traders.Visit(location);
            foreach (var order in _world.Traders.List(location, Persistence.MarketOrder.Request).Take(40))
                black.Add(MarketRow(location, "Black Market", order));
        }
        else if (_world.Config.BmBuyFactor > 0)
        {
            foreach (var item in _world.Items.All.Where(t => BlackMarket.Buys(_world, t)).Take(20))
            {
                black.Add(new
                {
                    location = "BM:3003",
                    market = "Black Market",
                    item = item.Name,
                    quality = 1,
                    side = "buy",
                    price = Display(BlackMarket.UnitPrice(_world, item)),
                    amount = BlackMarket.Stock,
                });
            }
        }
        return new { simulated = _world.Traders.Enabled, cities = rows, blackMarket = black };
    }

    private static object MarketRow(string location, string market, Persistence.MarketOrder order) => new
    {
        location,
        market,
        item = order.ItemName,
        quality = order.Quality,
        side = order.Type == Persistence.MarketOrder.Offer ? "sell" : "buy",
        price = Display(order.UnitPrice),
        amount = order.Amount,
        trader = MarketTraders.Owns(order) ? MarketTraders.TraderName(order.Id) : "player",
    };

    private object ShopPayload()
    {
        var offers = LocalStore.Catalog(_world).Select(o => new
        {
            id = o.Id,
            category = LocalStore.Categories[Math.Clamp(o.Category, 0, LocalStore.Categories.Length - 1)],
            title = o.Title,
            item = o.Item,
            count = o.Count,
            quality = o.Quality,
            gold = o.Gold,
            detail = o.Detail,
        }).ToList();
        return new { enabled = LocalStore.Enabled(_world), categories = LocalStore.Categories, offers };
    }

    private static double Display(long raw) => raw / (double)Pricing.A7m;
}
