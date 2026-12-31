using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Network;

public sealed partial class WorldSession
{
    internal bool RefreshPrices { get; set; }
    private long _estimateWindow;
    private TimeSpan _nextMarketCheck;
    private readonly HashSet<(short Type,int Quality)> _priced = [];

    private void OpenEconomy(Player p)
    {
        _priced.Clear();
        _estimateWindow = world.Traders.UtcNow().Ticks / TimeSpan.TicksPerMinute / 30;
        SendEstimates(p,force:true);
        if (world.Config.LocalShop && !p.IsBot) AnnounceShop();
    }

    internal void UpdateEconomy(TimeSpan now)
    {
        if (now < _nextMarketCheck || Player is not { IsBot:false } p || Status != SessionStatus.InWorld) return;
        _nextMarketCheck = now + TimeSpan.FromSeconds(1);
        long slot = world.Traders.UtcNow().Ticks / TimeSpan.TicksPerMinute / 30;
        if (_estimateWindow != slot)
        {
            _estimateWindow = slot;
            _priced.Clear();
            RefreshPrices = true;
        }
        if (RefreshPrices) SendEstimates(p,false);
        if (p.Character.Goals is { } g && (g.BuyGold != null || g.SellGold != null))
            world.Exchange.Settle(p);
    }

    private static string PriceLocation(Player p)
    {
        var c = p.Character;
        return c.Cluster.Length == 4 && c.Cluster.All(char.IsAsciiDigit) ? c.Cluster : c.LastCity ?? "";
    }

    // One price per unit. The client multiplies by quantity and sums the bag.
    internal decimal BagEstimate(Player p) =>
        p.Inventory.Bag.Items.Sum(i => (decimal)world.Traders.Estimate(PriceLocation(p),i.Template,i.Quality) * i.Count / Pricing.A7m);

    private void SendEstimates(Player p,bool force,int key=0,int other=0)
    {
        RefreshPrices = false;
        var normal = new Dictionary<int,long>();
        var grades = new Dictionary<(int Type,byte Quality),long>();
        var location = PriceLocation(p);
        if (_priced.Count > 8192) _priced.Clear();

        void Add(ItemTemplate t,int q)
        {
            q = Math.Clamp(q,1,5);
            if (!_priced.Add((t.Index,q)) && !force) return;
            long price = world.Traders.Estimate(location,t,q);
            if (price <= 0) return;
            if (q == 1) normal[t.Index]=price;
            else grades[(t.Index,(byte)q)]=price;
        }
        void AddType(int id)
        {
            if (id<=0 || world.Items[id] is not { } t) return;
            int max=t.IsEquipment ? Math.Clamp(t.MaxQuality,1,5) : 1;
            for (int q=1; q<=max; q++) Add(t,q);
        }
        foreach (var item in p.Inventory.Bag.Items.Concat(p.Inventory.Equipment.Items))
        {
            Add(item.Template,1);
            if (item.Quality>1) Add(item.Template,item.Quality);
        }
        // Support both a specific type lookup and a full inventory refresh.
        AddType(key);
        if (other != key) AddType(other);
        if (normal.Count+grades.Count==0 && !force) return;
        SendEvent(new EstimatedMarketValueUpdateEvent {
            b5l=[.. normal.Keys], b5m=[.. normal.Values],
            b5n=[.. grades.Keys.Select(x=>x.Type)], b5o=[.. grades.Keys.Select(x=>x.Quality)], b5p=[.. grades.Values],
            b5q=[], b5r=[], b5s=[], b5t=[], b5u=[]
        });
    }

    [Handles(OperationCodes.RequestEstimatedMarketValue,Status=SessionStatus.InWorld,Quiet=true)]
    private AlbionResponse? RequestEstimatedMarketValue(RequestEstimatedMarketValueRequest req)
    {
        if (world.Config.LocalEconomy && Player is { } p) SendEstimates(p,true,req.zv,req.zw);
        return null;
    }

    [Handles(OperationCodes.AuctionGetLowestOfferPrices,Status=SessionStatus.InWorld)]
    private AuctionGetLowestOfferPricesResponse LowestMarketPrices(AuctionGetLowestOfferPricesRequest req)
    {
        var result=new AuctionGetLowestOfferPricesResponse{am0=[],am1=[]};
        if (!world.Config.LocalEconomy || Player is not { } p || MarketAt(p,req.bqs) is not { } location
            || BlackMarket.IsLocation(location) || req.bo0 is not {Length:>0} types) return result;
        var wanted=types.Take(512).Distinct().Where(id=>world.Items[id]!=null).ToHashSet();
        var prices=new Dictionary<short,long>();
        foreach(var o in world.Market!.Orders(location,MarketOrder.Offer)
            .Concat(world.Traders.List(location,MarketOrder.Offer))
            .Concat(JournalMerchant.Orders(world,location,MarketOrder.Offer))
            .Concat(TutorialMerchant.Orders(p,location,MarketOrder.Offer)))
        {
            if (o.Amount<=0 || o.Expires<=DateTime.UtcNow || world.Items.Find(o.ItemName) is not { } t || !wanted.Contains(t.Index)) continue;
            prices[t.Index]=Math.Min(o.UnitPrice,prices.GetValueOrDefault(t.Index,long.MaxValue));
        }
        result.am0=[.. wanted.Where(prices.ContainsKey)];
        result.am1=[.. result.am0.Select(id=>prices[id])];
        return result;
    }
}
