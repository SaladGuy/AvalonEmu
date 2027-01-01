using AlbionLocal.Photon;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Network;

public sealed partial class WorldSession
{
    internal void LocalNotice(string message, bool error = false) => SendCommandReply(message, error);

    private sealed record QuoteStamp(long Amount, long Silver, long Input, long Until);
    private QuoteStamp? _buyQuote, _sellQuote;

    private (long Gold, long Silver, long UnitPrice) PriceGold(bool buy, long input, bool silver = false)
    {
        // A whole-unit initial enquiry and the fixed-point client form both ask for one gold.
        long amount = !silver && input is > 0 and < LocalExchange.Unit ? input * LocalExchange.Unit : input;
        var q = world.Exchange.Quote(buy, amount, silver);
        long unitPrice = world.Exchange.Rate(buy);
        var stamp = new QuoteStamp(q.Gold, q.Silver, input, world.GameNow + TimeSpan.TicksPerMinute * 2);
        if (buy) _buyQuote = stamp; else _sellQuote = stamp;
        Log.Debug("exchange", $"quote {(buy ? "buy" : "sell")} {(silver ? "fromSilver" : "fromGold")} in={input} -> gold={q.Gold} silver={q.Silver} unit={unitPrice}");
        return (q.Gold, q.Silver, unitPrice);
    }

    // GetBuyOffer / GetSellOffer (input = gold): Param(0) is the total silver shown in the silver box
    // and echoed back as o9 / pp in BuyGold / SellGold; Param(1) is the per-gold Current Price.
    [Handles(OperationCodes.GoldMarketGetBuyOffer, Status = SessionStatus.InWorld)]
    private GoldMarketGetBuyOfferResponse GoldBuyPrice(GoldMarketGetBuyOfferRequest r)
    {
        var q = PriceGold(true, r.pk);
        return new() { a5v = q.Silver, a5w = q.UnitPrice };
    }

    [Handles(OperationCodes.GoldMarketGetSellOffer, Status = SessionStatus.InWorld)]
    private GoldMarketGetSellOfferResponse GoldSellPrice(GoldMarketGetSellOfferRequest r)
    {
        var q = PriceGold(false, r.pm);
        return new() { a6c = q.Silver, a6d = q.UnitPrice };
    }

    // GetBuyOfferFromSilver / GetSellOfferFromSilver (input = silver): Param(0) is the gold amount
    // and Param(1) is the per-gold unit price. The client computes the silver box as gold * Param(1)
    // and shows Param(1) as Current Price; returning total silver in Param(1) causes it to compound.
    [Handles(OperationCodes.GoldMarketGetBuyOfferFromSilver, Status = SessionStatus.InWorld)]
    private GoldMarketGetBuyOfferFromSilverResponse GoldForBudget(GoldMarketGetBuyOfferFromSilverRequest r)
    {
        var q = PriceGold(true, r.pl, true);
        return new() { a5t = q.Gold, a5u = q.UnitPrice };
    }

    [Handles(OperationCodes.GoldMarketGetSellOfferFromSilver, Status = SessionStatus.InWorld)]
    private GoldMarketGetSellOfferFromSilverResponse GoldForProceeds(GoldMarketGetSellOfferFromSilverRequest r)
    {
        var q = PriceGold(false, r.pn, true);
        return new() { a6a = q.Gold, a6b = q.UnitPrice };
    }

    [Handles(OperationCodes.GoldMarketGetAverageInfo, Status = SessionStatus.InWorld)]
    private GoldMarketGetAverageInfoResponse GoldGraph(GoldMarketGetAverageInfoRequest r)
    {
        var history = world.Exchange.History(r.pj);
        return new() { a5r = history.Prices, a5s = history.Times };
    }

    [Handles(OperationCodes.GoldMarketGetInfos, Status = SessionStatus.InWorld)]
    private GoldMarketGetInfosResponse GoldInfo(GoldMarketGetInfosRequest r)
    {
        if (!world.Exchange.Enabled || Player is not { } p) return new();
        world.Exchange.Settle(p);
        var bid = p.Character.Goals?.BuyGold;
        var ask = p.Character.Goals?.SellGold;
        return new()
        {
            a5x = bid?.Amount ?? 0, a5y = bid?.Limit ?? 0, a5z = bid?.Until ?? 0,
            a52 = ask?.Amount ?? 0, a53 = ask?.Limit ?? 0, a54 = ask?.Until ?? 0
        };
    }

    private bool FillGold(bool buy, long requested, long total, long additional, out long amount, out long price)
    {
        amount = price = 0;
        if (Player is not { } p || !world.Exchange.Enabled) return false;
        var stamp = buy ? _buyQuote : _sellQuote;
        // Each quote is single-use: clear it before the fill so a repeated BuyGold / SellGold cannot spend it twice.
        if (buy) _buyQuote = null; else _sellQuote = null;
        string why = "Quote expired or price changed. Refresh the offer or use .exchange.";
        if (stamp != null && world.GameNow <= stamp.Until)
        {
            long normalized = requested is > 0 and < LocalExchange.Unit ? requested * LocalExchange.Unit : requested;
            bool exactStamp = LocalExchange.Valid(stamp.Amount)
                && (requested == stamp.Amount || (requested == stamp.Input && requested == stamp.Amount / LocalExchange.Unit))
                && (total == stamp.Silver || total == stamp.Silver / (stamp.Amount / LocalExchange.Unit))
                && (additional == 0 || additional == stamp.Silver);
            long tradeGold = exactStamp ? stamp.Amount : normalized;
            long liveSilver = LocalExchange.Valid(tradeGold) ? world.Exchange.Quote(buy, tradeGold).Silver : 0;
            long liveUnit = LocalExchange.Valid(tradeGold) ? liveSilver / (tradeGold / LocalExchange.Unit) : 0;
            // A later 1-gold refresh replaces the stamp; still accept the fill when the echoed price matches the live quote.
            bool liveMatch = liveSilver > 0 && (total == liveSilver || total == liveUnit) && (additional == 0 || additional == liveSilver);
            if ((exactStamp || liveMatch) && world.Exchange.Trade(p, buy, tradeGold, liveSilver, out why))
            {
                amount = tradeGold;
                price = liveSilver;
                LocalNotice(why);
                return true;
            }
        }
        Log.Info("exchange", $"declined {(buy ? "buy" : "sell")} | input={requested} price={total} extra={additional} quote={stamp?.Amount}/{stamp?.Silver}");
        LocalNotice(why, true);
        return false;
    }

    [Handles(OperationCodes.GoldMarketBuyGold, Status = SessionStatus.InWorld)]
    private GoldMarketBuyGoldResponse BuyGold(GoldMarketBuyGoldRequest r)
    {
        bool ok = FillGold(true, r.o8, r.o9, r.pa, out long gold, out long silver);
        return new() { a5d = gold, a5e = silver, a5f = silver, a5g = 0, ReturnCode = (short)(ok ? 0 : 1) };
    }

    [Handles(OperationCodes.GoldMarketSellGold, Status = SessionStatus.InWorld)]
    private GoldMarketSellGoldResponse SellGold(GoldMarketSellGoldRequest r)
    {
        bool ok = FillGold(false, r.po, r.pp, 0, out long gold, out long silver);
        return new() { a6e = gold, a6f = silver, a6g = silver, a6h = 0, ReturnCode = (short)(ok ? 0 : 1) };
    }

    private bool PostLimit(bool buy, long amount, long limit, long extra)
    {
        string msg = "Invalid price or fee. Use .exchange for local order controls.";
        bool ok = Player is { } p && extra == 0 && world.Exchange.Place(p, buy, amount, limit, out msg);
        if (world.Exchange.Enabled) LocalNotice(msg, !ok);
        return ok;
    }

    [Handles(OperationCodes.GoldMarketCreateBuyOrder, Status = SessionStatus.InWorld)]
    private GoldMarketCreateBuyOrderResponse BuyGoldOrder(GoldMarketCreateBuyOrderRequest r) =>
        PostLimit(true, r.pc, r.pd, r.pe) ? new() { a5h = r.pc, a5i = r.pd } : new() { ReturnCode = 1 };

    [Handles(OperationCodes.GoldMarketCreateSellOrder, Status = SessionStatus.InWorld)]
    private GoldMarketCreateSellOrderResponse SellGoldOrder(GoldMarketCreateSellOrderRequest r) =>
        PostLimit(false, r.pg, r.ph, 0) ? new() { a5m = r.pg, a5n = r.ph } : new() { ReturnCode = 1 };

    [Handles(OperationCodes.GoldMarketCancelOrder, Status = SessionStatus.InWorld)]
    private GenericResponse CancelGoldOrder(GoldMarketCancelOrderRequest r)
    {
        bool ok = Player is { } p && world.Exchange.Cancel(p, r.pb);
        if (world.Exchange.Enabled) LocalNotice(ok ? "Order canceled." : "No order on that side. Use .exchange to check.", !ok);
        return new() { ReturnCode = (short)(ok ? 0 : 1) };
    }
}
