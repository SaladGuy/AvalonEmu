using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Network;

namespace AlbionLocal.Server.Systems;

// Local gold store. Item offers resolve against the installed items.bin, vanity offers resolve
// against the installed wardrobe.bin / mountskins.bin (with official goldprice attributes), and
// premium offers match official gamedata.bin <PremiumPackages>. No external payment providers.
public static class LocalStore
{
    public sealed record Offer(
        int Id, int Category, string Title, string Item, int Count, int Quality, int Gold, string Detail,
        int PremiumDays = 0, short VanityId = -1);

    public static readonly string[] Categories =
        ["Featured", "Equipment", "Mounts", "Supplies", "Premium", "Cosmetics"];

    // IDs 1-12 stay stable for .shop buy <id> and the existing tests.
    private static readonly Offer[] BaseStock =
    [
        new(1, 1, "Vanguard sword", "T4_MAIN_SWORD", 1, 3, 6, "T4 sword, outstanding quality"),
        new(2, 1, "Ranger bow", "T4_2H_BOW", 1, 3, 8, "T4 bow, outstanding quality"),
        new(3, 1, "Guardian armor", "T4_ARMOR_PLATE_SET1", 1, 3, 7, "T4 plate chest, outstanding quality"),
        new(4, 1, "Caravan bag", "T5_BAG", 1, 2, 12, "T5 bag, good quality"),
        new(5, 2, "Riding horse", "T3_MOUNT_HORSE", 1, 1, 6, "T3 saddle mount"),
        new(6, 2, "Transport ox", "T5_MOUNT_OX", 1, 1, 25, "T5 cargo mount"),
        new(7, 2, "Direwolf", "T6_MOUNT_DIREWOLF", 1, 1, 120, "T6 swift mount"),
        new(8, 3, "Field medicine", "T4_POTION_HEAL", 10, 1, 4, "10 T4 healing potions"),
        new(9, 3, "Camp provisions", "T6_MEAL_STEW", 10, 1, 12, "10 T6 stews"),
        new(10, 3, "Study pack", "T4_SKILLBOOK_NONTRADABLE", 5, 1, 30, "5 bound T4 tomes of insight"),
        new(11, 3, "Smith's stock", "T4_ORE", 100, 1, 3, "100 T4 ore"),
        new(12, 1, "Master's blade", "T6_MAIN_SWORD", 1, 4, 50, "T6 sword, excellent quality"),
        // Further offers, shown only when the installed items.bin can create them.
        new(13, 1, "Masterwork bag", "T7_BAG", 1, 3, 45, "T7 bag, outstanding quality"),
        new(14, 1, "Grandmaster bag", "T8_BAG", 1, 3, 95, "T8 bag, outstanding quality"),
        new(15, 1, "Royal cape", "T6_CAPE", 1, 3, 28, "T6 cape, outstanding quality"),
        new(16, 2, "Armored horse", "T5_MOUNT_ARMORED_HORSE", 1, 1, 35, "T5 armored warhorse"),
        new(17, 2, "Swiftclaw", "T5_MOUNT_COUGAR_KEEPER", 1, 1, 90, "T5 swiftclaw mount"),
        new(18, 2, "Grandmaster ox", "T8_MOUNT_OX", 1, 1, 140, "T8 heavy transport ox"),
        new(19, 3, "Grand study pack", "T4_SKILLBOOK_NONTRADABLE", 20, 1, 110, "20 bound T4 tomes of insight"),
        new(20, 3, "Major healing pack", "T6_POTION_HEAL", 10, 1, 15, "10 T6 major healing potions"),
        new(21, 3, "Energy elixir pack", "T6_POTION_ENERGY", 10, 1, 12, "10 T6 major energy potions"),
        new(22, 3, "Pork omelette pack", "T7_MEAL_OMELETTE", 10, 1, 18, "10 T7 pork omelettes"),
        // Official gamedata.bin <PremiumPackages> gold prices
        new(23, 4, "30 Days Premium", "T4_SKILLBOOK_NONTRADABLE", 1, 1, 3750, "30 days of Premium status (official gamedata.bin package)", PremiumDays: 30),
        new(24, 4, "90 Days Premium", "T4_SKILLBOOK_NONTRADABLE", 1, 1, 10500, "90 days of Premium status (official gamedata.bin package)", PremiumDays: 90),
        new(25, 4, "180 Days Premium", "T4_SKILLBOOK_NONTRADABLE", 1, 1, 19500, "180 days of Premium status (official gamedata.bin package)", PremiumDays: 180),
        new(26, 4, "360 Days Premium", "T4_SKILLBOOK_NONTRADABLE", 1, 1, 36000, "360 days of Premium status (official gamedata.bin package)", PremiumDays: 360)
    ];

    public static bool Enabled(World w) => w.Config.LocalEconomy && w.Config.LocalShop;

    private static IEnumerable<Offer> VanityOffers(World w)
    {
        var catalog = w.Vanity.Catalog;
        if (catalog.All.Count == 0) yield break;
        int nextId = 100;
        int count = 0;
        foreach (var u in catalog.All)
        {
            if (u.Type is not (VanityCatalog.UnlockType.Mount or VanityCatalog.UnlockType.Skin)) continue;
            if (u.GoldPrice <= 0 || u.State is not ("Buyable" or "Locked")) continue;
            if (w.Items.Find(u.Name) is null) continue;
            string kind = u.Type == VanityCatalog.UnlockType.Mount ? "Mount skin" : "Wardrobe skin";
            string label = PrettyName(u.Name);
            yield return new Offer(nextId++, 5, label, u.Name, 1, 1, u.GoldPrice,
                $"{kind} (official GameData gold price)", VanityId: u.Id);
            if (++count >= 24) yield break;
        }
    }

    private static string PrettyName(string uniqueName)
    {
        var s = uniqueName.Replace("UNIQUE_", "", StringComparison.OrdinalIgnoreCase)
            .Replace("UNLOCK_", "", StringComparison.OrdinalIgnoreCase)
            .Replace("SKIN_", "", StringComparison.OrdinalIgnoreCase)
            .Replace('_', ' ').Trim();
        return s.Length == 0 ? uniqueName : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
    }

    public static IEnumerable<Offer> Catalog(World w, int category = 0)
    {
        if (!Enabled(w)) yield break;
        foreach (var s in BaseStock)
        {
            if (category != 0 && s.Category != category) continue;
            if (s.PremiumDays > 0)
            {
                // Premium offers need no inventory item; they appear in Featured and the Premium category.
                yield return s;
                continue;
            }
            if (w.Items.Find(s.Item) is { CanCreate: true } t && (!t.IsEquipment || s.Quality <= Math.Max(1, t.MaxQuality)))
                yield return s;
        }
        if (category is 0 or 5)
        {
            foreach (var v in VanityOffers(w)) yield return v;
        }
    }

    public static Offer? Find(World w, int id) => Catalog(w).FirstOrDefault(s => s.Id == id);

    public static bool Buy(Player p, int id, out string result)
    {
        var world = p.World;
        result = "This offer is unavailable.";
        if (!Enabled(world) || p.IsBot || p.Session.Player != p || p.Session.Status != SessionStatus.InWorld
            || Find(world, id) is not { } o) return false;
        if (p.Map?.TutorialOwner != null) { result = "Finish the opening tutorial first."; return false; }

        if (o.PremiumDays > 0)
        {
            if (!Wallet.TrySpendGold(p, o.Gold * Pricing.A7m, "local shop " + o.Title))
            { result = "Not enough local gold."; return false; }
            Premium.GrantDays(p, o.PremiumDays, world.GameNow);
            world.Saves.SaveNow(p.Character);
            result = $"{o.Title} activated for {o.Gold:N0} gold. You have {p.Character.Gold / Pricing.A7m:N0} gold left.";
            return true;
        }

        if (o.VanityId >= 0)
        {
            if (world.Vanity.Catalog.Find(o.VanityId) is not { } u) return false;
            if (world.Vanity.UnlockIds(p.Character).Contains(u.Id))
            { result = "You already own this cosmetic."; return false; }
            if (!Wallet.TrySpendGold(p, o.Gold * Pricing.A7m, "local shop " + o.Title))
            { result = "Not enough local gold."; return false; }
            world.Vanity.Grant(p, u, "local shop");
            world.Saves.SaveNow(p.Character);
            result = $"{o.Title} unlocked for {o.Gold:N0} gold. You have {p.Character.Gold / Pricing.A7m:N0} gold left.";
            return true;
        }

        if (world.Items.Find(o.Item) is not { } t) return false;
        if (!WorldSession.Fits(p.Inventory.Bag, [(t, o.Count)])) { result = "Make room in your bag first."; return false; }
        // Offer.Gold is whole gold; the wallet stores a7m raw (× 10 000).
        if (!Wallet.TrySpendGold(p, o.Gold * Pricing.A7m, "local shop " + o.Title)) { result = "Not enough local gold."; return false; }
        p.Session.GiveItem(p, t, o.Count, o.Quality);
        p.SaveItems();
        world.Saves.SaveNow(p.Character);
        result = $"{o.Title} delivered for {o.Gold:N0} gold. You have {p.Character.Gold / Pricing.A7m:N0} gold left.";
        return true;
    }

    public static bool BuyVanityDirect(Player p, short[] ids, long clientPrice, out string result)
    {
        var world = p.World;
        result = "This cosmetic cannot be purchased.";
        if (!Enabled(world) || p.IsBot || p.Session.Player != p || ids.Length == 0) return false;
        var owned = new HashSet<short>(world.Vanity.UnlockIds(p.Character));
        var picks = new List<VanityCatalog.Unlock>(ids.Length);
        long totalGold = 0;
        foreach (var id in ids.Distinct())
        {
            if (world.Vanity.Catalog.Find(id) is not { } u) { result = $"Unknown vanity unlock {id}."; return false; }
            if (owned.Contains(u.Id)) { result = "You already own this cosmetic."; return false; }
            if (u.GoldPrice <= 0 || u.State is not ("Buyable" or "Locked")) { result = "This cosmetic has no gold price."; return false; }
            picks.Add(u);
            totalGold = checked(totalGold + u.GoldPrice);
        }
        long rawPrice = checked(totalGold * Pricing.A7m);
        if (clientPrice > 0 && clientPrice != rawPrice && clientPrice != totalGold)
        { result = "Price mismatch for this cosmetic."; return false; }
        if (!Wallet.TrySpendGold(p, rawPrice, "vanity store"))
        { result = "Not enough local gold."; return false; }
        foreach (var u in picks) world.Vanity.Grant(p, u, "vanity store");
        world.Saves.SaveNow(p.Character);
        result = $"Unlocked {picks.Count} cosmetic(s) for {totalGold:N0} gold. You have {p.Character.Gold / Pricing.A7m:N0} gold left.";
        return true;
    }
}
