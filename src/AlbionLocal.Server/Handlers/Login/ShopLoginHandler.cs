using AlbionLocal.Photon;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Network;

/// <summary>
/// The client sends GetShopTilesForCategory (op 21) and GetShopPurchaseUrl (op 18) on the login connection, which
/// stays open for the session, not on the game connection. Checkout tickets are issued on the active WorldSession.
/// </summary>
public sealed partial class LoginSession
{
    private WorldSession? ActiveGameSession() =>
        World?.Accounts.Sessions(_account.Id).OfType<WorldSession>()
            .FirstOrDefault(s => s.Player is not null && s.Status == SessionStatus.InWorld);

    internal void AnnounceShop()
    {
        if (World is { } w && WorldSession.BuildShopUpdate(w) is { } ev) SendEvent(ev);
    }

    [Handles(OperationCodes.GetShopTilesForCategory, Status = SessionStatus.Authed)]
    private GetShopTilesForCategoryResponse ShopTiles(GetShopTilesForCategoryRequest r)
    {
        if (World is not { } w || !LocalStore.Enabled(w))
            return new() { a4k = r.o0, a4l = [], a4m = 0 };
        var (resp, events) = WorldSession.BuildShopTiles(w, r.o0);
        var game = ActiveGameSession();
        foreach (var ev in events)
        {
            SendEvent(ev);
            game?.Send(ev);
        }
        Log.Debug(Name, $"shop tiles category={r.o0} -> {events.Length} offer(s)");
        return resp;
    }

    [Handles(OperationCodes.GetShopPurchaseUrl, Status = SessionStatus.Authed)]
    private GetShopPurchaseUrlResponse ShopLink(GetShopPurchaseUrlRequest r)
    {
        Log.Info(Name, $"shop purchase url: offer={r.oy} product={r.oz}");
        if (World is not { } w || !LocalStore.Enabled(w)) return new() { a4j = "", ReturnCode = 1 };
        if (ActiveGameSession() is { } game) return game.IssueCheckoutUrl(r.oy);
        // No in-world session yet (character select): still point at the read-only local catalog.
        var web = w.Config.Web;
        if (!web.Enabled || !System.Net.IPAddress.IsLoopback(web.BindAddress))
            return new() { a4j = "", ReturnCode = 1 };
        return new() { a4j = $"http://127.0.0.1:{web.Port}/shop" };
    }
}
