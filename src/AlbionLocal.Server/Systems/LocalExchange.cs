using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;

namespace AlbionLocal.Server.Systems;

// All protocol prices and currencies are fixed point (a7m raw: one gold or silver is Pricing.A7m = 10 000 wallet units).
// Only whole gold can be traded. There is never a call to a payment provider. Requests run under World.Sync.
public sealed class LocalExchange(World world)
{
    public const long Unit = Pricing.A7m, MaxAmount = 100_000 * Unit;
    private const long Interval=30*TimeSpan.TicksPerMinute;
    private const int RecentLimit = 24;
    private readonly List<GoldFill> _recent = [];
    public long Clock => world.GameNow;
    public bool Enabled => world.Config.LocalEconomy;

    /// <summary>A completed gold buy or sell, amounts in a7m raw.</summary>
    public sealed record GoldFill(long At, string Character, bool Buy, long Gold, long Silver);

    /// <summary>The newest fills first. In-memory only: a restart starts empty.</summary>
    public IReadOnlyList<GoldFill> Recent => _recent;

    public long Rate(bool buying, long? ticks=null)
    {
        if (!Enabled) return 0;
        var step=(ticks ?? Clock)/Interval;
        // An offline price curve around the configured economy index. The displayed
        // spread includes the entire cost. Historical points use the same curve.
        double phase=(step % 336) * Math.PI / 168;
        double scale=1 + .007*Math.Sin(phase*7) + .003*Math.Cos(phase*21);
        long ask=Math.Max(2,(long)Math.Round(world.Config.GoldPriceIndex*scale));
        return (buying ? ask : Math.Min(ask-1,Math.Max(1,(long)Math.Floor(ask*.98)))) * Unit;
    }

    public (long[] Prices,long[] Times) History(int frame)
    {
        if (!Enabled) return ([],[]);
        var (step,n)=frame switch {
            1 or 7 => (TimeSpan.TicksPerHour*6,28),
            2 or 28 => (TimeSpan.TicksPerDay,28),
            _ => (TimeSpan.TicksPerHour,24)
        };
        long last=Clock/step*step;
        long[] times=[.. Enumerable.Range(0,n).Select(i=>last-(n-1-i)*step)];
        return ([.. times.Select(t=>(Rate(true,t)+Rate(false,t))/2)],times);
    }

    public static bool Valid(long raw) => raw is >= Unit and <= MaxAmount && raw%Unit==0;
    public (long Gold,long Silver) Quote(bool buy,long raw,bool fromSilver=false)
    {
        if (!Enabled || raw<0) return default;
        long price=Rate(buy);
        if (fromSilver)
        {
            long quantity=raw/price;
            if (!buy && raw%price>0) quantity++;
            if (quantity is < 1 or > MaxAmount/Unit) return default;
            raw=quantity*Unit;
        }
        else if (raw==0) raw=Unit; // initial price enquiry
        if (!Valid(raw)) return default;
        return (raw,checked(raw/Unit*price));
    }

    public bool Trade(Player p,bool buy,long amount,long expected,out string msg)
    {
        msg="Quote changed or invalid. Refresh the Gold Market.";
        if (!Enabled || !Valid(amount) || p.IsBot || p.Session.Player!=p) return false;
        long total=Quote(buy,amount).Silver;
        if (total<=0 || expected!=total) return false;
        var c=p.Character;
        if (buy ? c.Silver<total : c.Gold<amount)
        {
            msg=buy ? "Not enough silver." : "Not enough gold.";
            return false;
        }
        if (buy ? c.Gold>long.MaxValue-amount : c.Silver>long.MaxValue-total)
        {
            msg="Balance limit reached.";
            return false;
        }
        // Both wallet fields are updated and notified together. This avoids an intermediate
        // half-paid balance in UpdateMoney or in a scheduled save.
        Wallet.Set(p,buy?c.Silver-total:c.Silver+total,buy?c.Gold+amount:c.Gold-amount);
        world.Saves.SaveNow(c);
        _recent.Insert(0, new GoldFill(Clock, c.Name, buy, amount, total));
        if (_recent.Count > RecentLimit) _recent.RemoveAt(_recent.Count - 1);
        msg=$"{(buy ? "Bought" : "Sold")} {amount/Unit:N0} gold for {total/Unit:N0} silver.";
        return true;
    }

    // One limit per side. Resting orders reserve their required silver (buy) or gold (sell)
    // immediately so settlement cannot fail from later spending; cancel/expiry refunds the escrow.
    public bool Place(Player p,bool buy,long amount,long limit,out string msg)
    {
        msg="Use whole gold and a positive silver price per gold.";
        if (!Enabled || !Valid(amount) || limit is < Unit or > 5_000_000*Unit || limit%Unit!=0 || p.IsBot || p.Session.Player!=p) return false;
        var c=p.Character;
        var g=c.Goals ??= new();
        if ((buy?g.BuyGold:g.SellGold)!=null) { msg="Cancel the existing order on this side first."; return false; }
        long rate=Rate(buy);
        if (buy ? rate<=limit : rate>=limit) return Trade(p,buy,amount,checked(amount/Unit*rate),out msg);
        long reserved = buy ? checked(amount / Unit * limit) : amount;
        if (buy ? c.Silver < reserved : c.Gold < reserved) { msg="Insufficient balance for this order."; return false; }
        Wallet.Set(p, buy ? c.Silver - reserved : c.Silver, buy ? c.Gold : c.Gold - reserved);
        var order=new LocalGoldOrder(amount,limit,Clock+TimeSpan.TicksPerDay,reserved);
        if (buy) g.BuyGold=order; else g.SellGold=order;
        world.Saves.SaveNow(c);
        string held = buy ? $"{reserved/Unit:N0} silver" : $"{reserved/Unit:N0} gold";
        msg=$"Gold {(buy?"buy":"sell")} order open for 24 hours ({held} reserved). Use .exchange to check.";
        return true;
    }

    public bool Cancel(Player p,bool buy)
    {
        var g=p.Character.Goals;
        var order = g == null ? null : (buy ? g.BuyGold : g.SellGold);
        if (!Enabled || g==null || order==null) return false;
        if (buy) g.BuyGold=null; else g.SellGold=null;
        if (order.Reserved > 0)
        {
            var c = p.Character;
            Wallet.Set(p, buy ? c.Silver + order.Reserved : c.Silver, buy ? c.Gold : c.Gold + order.Reserved);
        }
        world.Saves.SaveNow(p.Character);
        return true;
    }

    public void Settle(Player p)
    {
        if (!Enabled || p.Character.Goals is not {} g) return;
        Check(true,g.BuyGold);
        Check(false,g.SellGold);
        void Check(bool buy,LocalGoldOrder? order)
        {
            if (order==null) return;
            long rate=Rate(buy);
            bool expired=Clock>=order.Until || !Valid(order.Amount);
            if (!expired && (buy?rate>order.Limit:rate<order.Limit)) return;
            if (buy) g.BuyGold=null; else g.SellGold=null;
            var c = p.Character;
            // Release escrowed funds before executing or refunding so Trade always sees the reserved balance
            // and any price improvement stays in the player's wallet.
            if (order.Reserved > 0)
            {
                if (buy) c.Silver += order.Reserved; else c.Gold += order.Reserved;
            }
            string msg="Your gold order expired.";
            bool ok=!expired && Trade(p,buy,order.Amount,checked(order.Amount/Unit*rate),out msg);
            if (!ok)
            {
                if (order.Reserved > 0) Wallet.Set(p, c.Silver, c.Gold);
                world.Saves.SaveNow(c);
            }
            p.Session.LocalNotice(msg,!ok);
        }
    }

    public string Describe(Player p)
    {
        var g=p.Character.Goals;
        string Line(string side,LocalGoldOrder? o) => o==null ? "" : $"  {side} {o.Amount/Unit} at {o.Limit/Unit}.";
        return $"1 gold costs {Rate(true)/Unit:N0} silver. Sell for {Rate(false)/Unit:N0} silver."
            +Line("Buying",g?.BuyGold)+Line("Selling",g?.SellGold);
    }
}
