using AlbionLocal.Photon;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Persistence;

namespace AlbionLocal.Server.Systems;

/// <summary>Local PvE traders. Only touched under the normal World lock. Quotes are regenerated
/// from the location, item and UTC half-hour, with actual fills persisted in the sale transaction.</summary>
public sealed class MarketTraders(World world)
{
    private static readonly DateTime Epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Period = TimeSpan.TicksPerMinute * 30;
    private const long ExtraSeller = 500_000; // positive Int16 item index times 15 fits below this
    private const long Stride = 2 * ExtraSeller;
    private const long Round = 10_000 * Stride;
    private const long MaxSilver = 100_000_000;
    private static readonly string[] Names = ["Alder", "Mira", "Borin", "Alma", "Rook", "Elin", "Rowan", "Tomas", "Orin", "Vera", "Bran", "Kira"];
    private readonly Dictionary<string, Book> books = new(StringComparer.Ordinal);
    private TimeSpan next;
    private ItemTemplate[]? catalog, blackCatalog;
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    public bool Enabled => world.Config.SimulatedMarkets && world.Market != null;
    public bool BlackEnabled => Enabled && world.Config.DynamicBlackMarket && world.Config.BmBuyFactor > 0;
    public static bool Owns(MarketOrder order) => order.Owner == Guid.Empty && order.Id >= Round;
    public static string TraderName(long id)
    {
        bool extra = id % Stride >= ExtraSeller;
        var index = Hash(extra ? id - ExtraSeller : id) % (uint)Names.Length;
        return "NPC " + Names[(index + (extra ? 1u : 0u)) % (uint)Names.Length];
    }

    private sealed class Book(string location, int code, bool black)
    {
        public readonly string Location = location;
        public readonly int Code = code;
        public readonly bool Black = black;
        public long Window = -1;
        public DateTime Starts, Expires, ActiveUntil;
        public TimeSpan Due;
        public readonly Dictionary<long,MarketOrder> Open = [];
        public readonly Dictionary<(int Item,int Q),long> Fair = [];
        public readonly List<long> Samples = [];
        public int Cursor;
    }

    private static uint Hash(long id)
    {
        unchecked
        {
            ulong x = (ulong)id;
            x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
            x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
            return (uint)(x ^ (x >> 31));
        }
    }

    private static bool Flag(ItemTemplate t, string key) =>
        t.Attrs.GetValueOrDefault(key)?.ToLowerInvariant() is "false" or "0";

    private static bool Tradable(ItemTemplate t)
    {
        if (t.Index < 1 || t.Tier is < 1 or > 8 || !t.CanCreate || Flag(t,"tradable") || Flag(t,"showinmarketplace")
            || t.Name.Contains("TUTORIAL",StringComparison.OrdinalIgnoreCase) || t.Name.Contains("QUEST",StringComparison.OrdinalIgnoreCase)
            || t.Name.Contains("EVENT",StringComparison.OrdinalIgnoreCase) || t.Name.Contains("TOKEN",StringComparison.OrdinalIgnoreCase)
            || t.Name.Contains("UNIQUE",StringComparison.OrdinalIgnoreCase) || t.Name.Contains("_SKIN_",StringComparison.OrdinalIgnoreCase)) return false;
        if (!t.Name.StartsWith($"T{t.Tier}_", StringComparison.Ordinal)) return false;
        var suffix = t.BaseName[3..];
        if (t.Kind is "weapon" or "equipmentitem" or "transformationweapon" or "trackingitem")
            return t.Tier >= 2 && (t.Recipes.Count > 0 || t.OwnItemValue > 0 || t.CanHarvest.Count > 0);
        if (t.Kind == "mount") return suffix.StartsWith("MOUNT_HORSE") || suffix.StartsWith("MOUNT_OX") || suffix == "MOUNT_MULE";
        if (!t.IsSimple) return false;
        return suffix.Split('_')[0] is "ORE" or "WOOD" or "ROCK" or "HIDE" or "FIBER" or "CLOTH" or "LEATHER"
            or "METALBAR" or "PLANKS" or "STONEBLOCK" or "RUNE" or "SOUL" or "RELIC" or "MEAL" or "POTION" or "FISH"
            or "ESSENCE" or "SHARD" or "ARTEFACT" or "ARTIFACT" or "MEAT" or "FLOUR" or "WHEAT" or "CARROT"
            or "CABBAGE" or "POTATO" or "CORN" or "BEAN" or "PUMPKIN" or "TURNIP" or "CHICKEN" or "MILK" or "EGG";
    }

    // Wallet silver is a7m raw: one silver is Pricing.A7m (10 000) units.
    private static long Money(double silver) =>
        (long)Math.Clamp(Math.Round(silver, MidpointRounding.AwayFromZero), 2, MaxSilver) * Pricing.A7m;

    // Silver anchors are local tuning. A normal buy order always sits below the sell offer.
    private double Base(ItemTemplate t)
    {
        var tier = t.Tier - 4;
        var item = world.ItemValues.Of(t);
        var enchant = Math.Pow(2.15, Math.Clamp(t.Enchantment, 0, 4));
        if (t.IsEquipment)
        {
            var floor = t.Kind == "mount" ? 11_000 : t.Slot is "armor" or "mainhand" ? 2_500 : 1_200;
            return Math.Max(item * 9.0, floor * Math.Pow(2.42, tier) * enchant);
        }
        var anchor = t.BaseName[3..].Split('_')[0] switch
        {
            "ORE" or "WOOD" or "ROCK" or "HIDE" or "FIBER" => 62,
            "METALBAR" or "PLANKS" or "STONEBLOCK" or "CLOTH" or "LEATHER" => 163,
            "MEAL" or "POTION" => 520, "ARTEFACT" or "ARTIFACT" => 4500,
            "RUNE" => 15, "SOUL" => 42, "RELIC" => 125, _ => 75
        };
        return Math.Max(item * 4.0, anchor * Math.Pow(2.10, tier) * enchant);
    }

    private long Midpoint(ItemTemplate t, int q, double basePrice, uint draw)
    {
        double quality = q switch { 2 => 1.15, 3 => 1.35, 4 => 1.7, 5 => 2.4, _ => 1 };
        double center = basePrice * quality * (0.95 + draw % 11 / 100.0);
        if (world.Config.BmBuyFactor > 0 && BlackMarket.Buys(world,t))
            center = Math.Max(center, BlackMarket.UnitPrice(world,t,q) / (double)Pricing.A7m * 1.18);
        return Money(Math.Max(4, center));
    }

    // Read the same deterministic fair price without instantiating or activating an order book.
    public long Estimate(string location, ItemTemplate t, int quality = 1)
    {
        if (t.Index < 1 || !t.CanCreate || Flag(t,"tradable") || Flag(t,"showinmarketplace")
            || t.Name.Contains("TUTORIAL",StringComparison.OrdinalIgnoreCase) || t.Name.Contains("QUEST",StringComparison.OrdinalIgnoreCase)) return 0;
        var q = t.IsEquipment ? Math.Clamp(quality,1,5) : 1;
        if (Tradable(t))
        {
            long slot = (UtcNow().Ticks - Epoch.Ticks) / Period;
            int city = location.Length == 4 && location.All(char.IsAsciiDigit) ? int.Parse(location) : 0;
            long code = slot * Round + city * Stride + t.Index * 15L + (q-1)*3 + 1;
            return Midpoint(t,q,Base(t),Hash(code));
        }
        // Some normally tradable items (including starter tools) have no active quotes.
        double basis = world.ItemValues.Of(t);
        if (basis > 0) return Money(basis * (t.IsEquipment ? 9 : 4) * (1 + 0.15 * (q-1)));
        return t.IsEquipment && t.Tier is >= 1 and <= 8 && t.Name.StartsWith($"T{t.Tier}_",StringComparison.Ordinal)
            ? Money(Base(t)) : 0;
    }

    private static long Id(Book book, int item, int q, bool sell) =>
        book.Window * Round + book.Code * Stride + item * 15L + (q - 1) * 3 + (book.Black ? 2 : sell ? 0 : 1);

    // Registration happens only for an ordinary marketplace or the Black Market. Private,
    // tutorial, hideout and smuggler markets cannot share the public traders' inventory.
    public void Visit(string location)
    {
        if (!Enabled) return;
        bool black = BlackMarket.IsLocation(location);
        string cluster = black ? location[3..] : location;
        if (black && !BlackEnabled || cluster.Length != 4 || !cluster.All(char.IsAsciiDigit)
            || cluster is "1008" or "1009" or "1010" or "1011") return;
        var utc = UtcNow();
        if (!books.TryGetValue(location, out var book))
        {
            book = new(location, int.Parse(cluster), black);
            book.Due = world.Clock.Now + TimeSpan.FromSeconds(world.Config.MarketPulseSeconds);
            books.Add(location, book);
        }
        book.ActiveUntil = utc.AddMinutes(10);
        Refresh(book, utc);
    }

    private void Refresh(Book book, DateTime utc)
    {
        long window = (utc.Ticks - Epoch.Ticks) / Period;
        if (window == book.Window) return;
        var used = world.Market!.QuoteUsage(book.Location, utc);
        book.Open.Clear();
        book.Fair.Clear();
        book.Samples.Clear();
        book.Window = window;
        book.Starts = Epoch.AddTicks(window * Period);
        book.Expires = book.Starts.AddTicks(Period);
        var items = book.Black
            ? blackCatalog ??= [.. world.Items.All.Where(t => t.Index > 0 && BlackMarket.Buys(world,t))]
            : catalog ??= [.. world.Items.All.Where(Tradable)];
        foreach (var t in items)
        {
            var basePrice = book.Black ? 0 : Base(t);
            var max = t.IsEquipment ? Math.Clamp(t.MaxQuality, 1, 5) : 1;
            for (int q = 1; q <= max; q++)
            {
                long code = Id(book, t.Index, q, false);
                uint draw = Hash(code);
                if (book.Black)
                {
                    var anchor = BlackMarket.UnitPrice(world, t, q) / (double)Pricing.A7m;
                    if (anchor > 0) Add(t,q,false,Money(anchor * (0.85 + draw % 31 / 100.0)), (int)(3 + Hash(code + 41) % 10));
                    continue;
                }
                // Normal goods and one rotating premium quality per equipment type.
                if (q > 1 && q != 2 + Hash(Id(book,t.Index,1,false)) % (max-1)) continue;
                long mid = Midpoint(t,q,basePrice,draw);
                book.Fair[(t.Index,q)] = mid;
                int cap = t.IsEquipment ? Math.Max(1, 10 - t.Tier - q) : Math.Clamp(t.MaxStackSize, 1, 300);
                var bid = Math.Min(mid - Pricing.A7m, Money(mid / (double)Pricing.A7m * (0.84 + Hash(code + 13) % 5 / 100.0)));
                var ask = Math.Max(mid + Pricing.A7m, Money(mid / (double)Pricing.A7m * (1.12 + Hash(code + 31) % 5 / 100.0)));
                Add(t,q,false,bid,Count(cap, Hash(code + 4)));
                Add(t,q,true,ask,Count(cap, Hash(code + 7)));
                // Ordinary goods have a second independent seller. When the cheap lot sells
                // out, the next buyer sees a more expensive offer until restock.
                if (q == 1 && (!t.IsEquipment || t.Tier <= 4 || Hash(code + 9) % 3 == 0))
                {
                    long nextPrice = Math.Max(ask + Pricing.A7m, Money(ask / (double)Pricing.A7m * (1.03 + Hash(code + 91) % 8 / 100.0)));
                    Add(t,q,true,nextPrice,Count(Math.Max(1,cap/2),Hash(code+101)),ExtraSeller);
                }
            }
        }
        book.Cursor = (int)(Hash(window + book.Code) % (uint)Math.Max(book.Samples.Count, 1));
        Log.Info("traders",$"{book.Location} | {book.Open.Count} open NPC orders | next restock {book.Expires:HH:mm} UTC");

        static int Count(int limit, uint seed) => limit - (int)(seed % (uint)Math.Max(1, limit * 2 / 3));

        void Add(ItemTemplate t, int q, bool sell, long unit, int initial, long offset=0)
        {
            long id = Id(book,t.Index,q,sell) + offset;
            int left = initial - used.GetValueOrDefault(id);
            if (left <= 0) return;
            var reference = new Guid((int)id, (short)(id >> 32), (short)(id >> 48), [0x41,0x56,0x54,0x52,0x41,0x44,0x45,0x52]);
            book.Open[id] = new(id, Guid.Empty, sell ? MarketOrder.Offer : MarketOrder.Request,
                book.Location, t.Name, q, left, unit, book.Starts, book.Expires, reference, null, initial);
            book.Samples.Add(id);
        }
    }

    private Book? Current(string location)
    {
        if (!Enabled || !books.TryGetValue(location,out var book)) return null;
        Refresh(book, UtcNow());
        return book;
    }

    public IEnumerable<MarketOrder> List(string location, string type) =>
        Current(location) is { } book ? book.Open.Values.Where(o => o.Type == type) : [];

    public MarketOrder? Find(string location, long id) =>
        id >= Round ? Current(location)?.Open.GetValueOrDefault(id) : null;

    // Call only after the transaction succeeds. No client can reuse a depleted order.
    public void Commit(MarketOrder o, int amount)
    {
        if (!Owns(o)) return;
        var book = books[o.Location];
        if (book.Open.TryGetValue(o.Id,out var prior))
        {
            if (amount >= prior.Amount) book.Open.Remove(o.Id);
            else book.Open[o.Id] = prior with { Amount = prior.Amount - amount };
        }
    }

    public void Update(TimeSpan now)
    {
        if (!Enabled || books.Count == 0 || now < next) return;
        next = now + TimeSpan.FromSeconds(1);
        // Stagger the cities so their SQLite work does not all land on the same game tick.
        var book = books.Values.FirstOrDefault(b => b.Due <= now);
        if (book == null) return;
        book.Due = now + TimeSpan.FromSeconds(world.Config.MarketPulseSeconds);
        try { Pulse(book,UtcNow()); }
        catch (Exception e)
        {
            book.Window = -1;
            Log.Warn("traders",$"{book.Location} paused for this interval: {e.Message}");
        }
    }

    private void Pulse(Book book, DateTime utc)
    {
        var market = world.Market!;
        if (world.Config.MatchPlayerOrders)
        {
            foreach (string side in new[] {MarketOrder.Offer, MarketOrder.Request})
            {
                if (book.Black && side != MarketOrder.Offer) continue;
                var orders = market.Orders(book.Location, side);
                if (orders.Count == 0) continue;
                Refresh(book,utc);
                int budget = 4;
                foreach (var order in orders)
                    if (Match(book,order,utc) && --budget == 0) break;
            }
        }
        if (book.ActiveUntil <= utc || world.Config.MarketTradesPerPulse == 0) return;
        Refresh(book,utc);
        // Small, bounded background trades. Each sale consumes a specific open listing.
        var moves = new List<(MarketOrder Quote,int Count)>();
        for (int i=0; i<book.Samples.Count && moves.Count < world.Config.MarketTradesPerPulse; i++)
        {
            if (book.Cursor >= book.Samples.Count) book.Cursor = 0;
            if (!book.Open.TryGetValue(book.Samples[book.Cursor++], out var order)) continue;
            int units = Math.Min(order.Amount, Math.Max(1, order.Initial / 12));
            moves.Add((order,units));
        }
        if (moves.Count == 0) return;
        market.Batch(b =>
        {
            foreach (var (quote,n) in moves)
            {
                b.UseQuote(quote,n);
                b.AddSale(new(book.Location,quote.ItemName,quote.Quality,n,quote.UnitPrice,utc));
            }
        });
        foreach (var (quote,n) in moves) Commit(quote,n);
    }

    // Resting player offers sell to a virtual buyer, and player requests receive a virtual
    // seller's item. Only prices reasonably near the local midpoint are eligible.
    private bool Match(Book book, MarketOrder o, DateTime utc)
    {
        if (o.Owner == Guid.Empty || o.Amount < 1 || o.Quality is < 1 or > 5 || o.UnitPrice <= 0 || o.Expires <= utc
            || o.Created > utc.AddSeconds(-10) || world.Items.Find(o.ItemName) is not { } item) return false;
        bool sells = o.Type == MarketOrder.Offer;
        long key = Id(book,item.Index,o.Quality,!sells);
        if (!book.Open.TryGetValue(key,out var other)
            && (sells || book.Black || !book.Open.TryGetValue(key+ExtraSeller,out other))) return false;
        if (book.Black)
        {
            if (!sells || o.UnitPrice > other.UnitPrice) return false;
        }
        else
        {
            if (!book.Fair.TryGetValue((item.Index,o.Quality),out var mid)) return false;
            if (sells ? o.UnitPrice > mid || o.UnitPrice < mid * 80 / 100
                      : o.UnitPrice < mid || o.UnitPrice > mid * 120 / 100) return false;
        }
        int n = Math.Min(o.Amount,Math.Min(other.Amount, Math.Max(1,other.Initial / 4)));
        var online = sells ? world.Maps.Maps.SelectMany(m => m.Players.Values).FirstOrDefault(p => p.Character.Id == o.Owner) : null;
        if (book.Black)
        {
            // The daily allowance belongs to the live character. Never settle these sales
            // through offline credits, which would bypass the character's daily counter.
            if (online == null) return false;
            n = (int)Math.Min(n, BlackMarket.Left(world,online.Character,utc) / o.UnitPrice);
            if (n == 0) return false;
        }
        long price = checked(o.UnitPrice * n);
        long net = sells ? price - Pricing.MarketTax(price,world.Economy,Premium.TaxFactor(world,o.Owner)) : 0;
        world.Market!.Batch(b =>
        {
            b.UseQuote(other,n);
            b.SetAmount(o.Id,o.Amount-n);
            if (!sells)
                b.AddFinished(new(0,o.Owner,o.Id,o.Type,o.Location,o.ItemName,o.Quality,n,o.UnitPrice,0,utc,o.Expires,o.Reference,null));
            else if (online == null) b.Credit(o.Owner,net);
            b.AddSale(new(o.Location,o.ItemName,o.Quality,n,o.UnitPrice,utc));
        });
        Commit(other,n);
        if (online != null)
        {
            if (book.Black) BlackMarket.Record(online.Character,price,utc);
            Wallet.Credit(online,net,$"trader bought {n} x {o.ItemName}");
            world.Saves.SaveNow(online.Character);
        }
        if (n == o.Amount) Mailer.MarketNotice(world,o with { Amount = 0 },finished:true);
        Log.Info("traders",$"{book.Location} | {o.Type} {o.Id} | filled {n} x {o.ItemName} at {o.UnitPrice/(double)Pricing.A7m:0.##} silver");
        return true;
    }
}
