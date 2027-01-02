using AlbionLocal.Photon;
using System.Net;
using System.Security.Cryptography;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Network;

public sealed partial class WorldSession
{
    // One user-selected local offer at a time. Viewing a tile never spends gold.
    private (string Token, int Offer, long Until)? _checkout;
    internal int PendingOffer(string key, bool consume)
    {
        if (_checkout is not { } pending || pending.Token != key || pending.Until <= world.GameNow
            || Player == null || Status != SessionStatus.InWorld) return 0;
        if (consume) _checkout = null;
        return pending.Offer;
    }

    internal static ShopUpdateEvent? BuildShopUpdate(World world)
    {
        if (!LocalStore.Enabled(world)) return null;
        var ids = Enumerable.Range(0, LocalStore.Categories.Length)
            .Where(i => LocalStore.Catalog(world, i).Any()).ToArray();
        if (ids.Length == 0) return null;
        string[] labels = [.. ids.Select(i => LocalStore.Categories[i])];
        var since = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var until = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        return new ShopUpdateEvent
        {
            dx2 = true, dx3 = 1, dx4 = ids[0], dx5 = ids, dx6 = labels,
            dx7 = [.. ids.Select(i => LocalStore.Catalog(world, i).Select(o => o.Id).ToArray())],
            dx8 = [.. ids], dx9 = [.. ids.Select(i => LocalStore.Catalog(world, i).Count())],
            dya = [.. ids.Select(_ => since)], dyb = [.. ids.Select(_ => until)],
            dyc = labels, dyd = [.. ids.Select(_ => "Local gold")],
            dye = [.. ids.Select(_ => "")], dyf = [.. ids.Select(_ => "")],
            dyg = [.. ids.Select(_ => Array.Empty<string>())],
            dyh = [.. ids.Select(_ => "")], dyi = [.. ids.Select(_ => true)]
        };
    }

    internal static (GetShopTilesForCategoryResponse Response, ShopTileUpdateEvent[] Events) BuildShopTiles(World world, int requestedCategory)
    {
        if (!LocalStore.Enabled(world))
            return (new GetShopTilesForCategoryResponse { a4k = requestedCategory, a4l = [], a4m = 0 }, []);
        var category = requestedCategory >= 0 && requestedCategory < LocalStore.Categories.Length ? requestedCategory : 0;
        var offers = LocalStore.Catalog(world, category).ToArray();
        // If the client asks for a category ID that has no dedicated offers (e.g. a native Premium/Featured tab ID),
        // fall back to Featured (all offers) so the tab is never blank.
        if (offers.Length == 0 && category != 0)
            offers = LocalStore.Catalog(world, 0).ToArray();
        var web = world.Config.Web;
        string? localBase = web.Enabled && IPAddress.IsLoopback(web.BindAddress)
            ? $"http://127.0.0.1:{web.Port}"
            : null;
        var events = new ShopTileUpdateEvent[offers.Length];
        for (int i = 0; i < offers.Length; i++)
        {
            var o = offers[i];
            var cost = $"{o.Gold:N0} Gold";
            string imgUrl = localBase is not null ? $"{localBase}/shop/img/{o.Id}.png" : "";
            // Per-tile link to the local site, naming this offer so the page can open on it.
            string shopUrl = localBase is not null ? $"{localBase}/shop?offer={o.Id}" : "";
            string info = $"{o.Detail}\nPrice: {cost}\nChat command: .shop buy {o.Id}";
            events[i] = (ShopTileUpdateEvent)new ShopTileUpdateEvent
            {
                // dw6 = 1 requests full-column tiles instead of half-height slots that overlap in the 3-column grid.
                dw3 = o.Id, dw4 = $"local-{o.Id}", dw5 = requestedCategory, dw6 = 1,
                dw7 = o.Title, dw8 = o.Detail, dw9 = cost, dxa = info,
                dxb = imgUrl, dxc = imgUrl, dxd = [o.Item], dxe = [o.Count],
                dxf = true, dxg = false, dxh = o.Gold, dxi = o.Gold, dxj = "Gold", dxk = 0, dxl = o.Id,
                dxm = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                dxn = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                // dxu, dxv and dxw stay empty, as they were when the detail view showed the clicked tile's own title.
                dxp = o.Title, dxq = o.Detail, dxr = cost, dxs = shopUrl,
                dxt = imgUrl.Length > 0 ? [imgUrl] : [], dxu = "",
                dxv = [], dxw = [], dxx = [], dxy = [], dxz = [], dx0 = [], dx1 = true
            }.FillEmpty();
        }
        var resp = new GetShopTilesForCategoryResponse
        {
            a4k = requestedCategory,
            a4l = [.. offers.Select(o => o.Id)],
            a4m = offers.Length
        };
        return (resp, events);
    }

    internal GetShopPurchaseUrlResponse IssueCheckoutUrl(int offerId)
    {
        if (LocalStore.Find(world, offerId) is not { } offer) return new() { a4j = "", ReturnCode = 1 };
        var web = world.Config.Web;
        LocalNotice($"{offer.Title} costs {offer.Gold:N0} local gold. Type .shop buy {offer.Id} to purchase in game.");
        if (!web.Enabled || !web.BindAddress.Equals(IPAddress.Loopback)) return new() { a4j = "", ReturnCode = 1 };
        string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _checkout = (ticket, offer.Id, world.GameNow + 2 * TimeSpan.TicksPerMinute);
        Log.Info("shop", $"issued checkout ticket for offer {offer.Id} ({offer.Title})");
        return new() { a4j = $"http://127.0.0.1:{web.Port}/shop?ticket={ticket}" };
    }

    private void AnnounceShop()
    {
        if (BuildShopUpdate(world) is { } ev) SendEvent(ev);
    }

    [Handles(OperationCodes.GetShopTilesForCategory, Status = SessionStatus.InWorld)]
    private GetShopTilesForCategoryResponse ShopTiles(GetShopTilesForCategoryRequest r)
    {
        var (resp, events) = BuildShopTiles(world, r.o0);
        foreach (var ev in events) SendEvent(ev);
        return resp;
    }

    [Handles(OperationCodes.GetShopPurchaseUrl, Status = SessionStatus.InWorld)]
    private GetShopPurchaseUrlResponse ShopLink(GetShopPurchaseUrlRequest r) => IssueCheckoutUrl(r.oy);
}
