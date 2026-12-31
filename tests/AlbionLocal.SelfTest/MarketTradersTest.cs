using System.Text.Json;
using AlbionLocal.Photon;
using AlbionLocal.Photon.Serialization;
using AlbionLocal.Server;
using AlbionLocal.Server.Content;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Network;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;
using static AlbionLocal.SelfTest.AlbionTests;

namespace AlbionLocal.SelfTest;

// A local SQLite save, synthetic item templates and an in-process session. No client files needed.
public static partial class MarketTradersTest
{
    public static IEnumerable<(string, Action)> All =>
    [
        ("traders: presets, switches and original Black Market", Presets),
        ("traders: city stock, names, item filters, purchase, collection, sale and quick sell", Trade),
        ("traders: Caerleon bids, inventory, daily cap and background sellers", Black),
        ("traders: posted Black Market offers, canceled orders and limits", BlackOrders),
        ("traders: player listings, escrowed requests, partial fills and payouts", Passive),
        ("traders: restart, depleted stock, atomic rollback, expiry and city isolation", Refresh),
        ("traders: changing city stock, turnover and pause", Background),
        ("traders: loadout purchase and shared inventory", Loadout),
    ];

    private static void Check(bool cond,string what) => AlbionTests.Check(cond,what);
    const long City = 410001, Dealer = 410002;
    const string Town = "0000", BM = "BM:0000", Ore = "T4_ORE", Sword = "T4_MAIN_SWORD";
    static ItemStore Items() => new([
        new ItemTemplate { Index=1, Name=Ore, Kind="simpleitem", Tier=4, MaxStackSize=999, OwnItemValue=4 },
        new ItemTemplate { Index=2, Name=Sword, Kind="weapon", Tier=4, Slot="mainhand", MaxDurability=13500, OwnItemValue=384 },
        new ItemTemplate { Index=3, Name="T3_MAIN_SWORD", Kind="weapon", Tier=3, Slot="mainhand", OwnItemValue=80 },
        new ItemTemplate { Index=4, Name="T5_ORE", Kind="simpleitem", Tier=5, MaxStackSize=999, Attrs=new Dictionary<string,string>{{"tradable","false"}} },
        new ItemTemplate { Index=5, Name="T4_ORE_TUTORIAL", Kind="simpleitem", Tier=4, MaxStackSize=999 }
    ]);
    static ServerConfig Defaults => new() { JoinByCharacterId=true, SimulatedMarkets=true, BmBuyFactor=5, MarketTradesPerPulse=0, MarketPulseSeconds=10 };

    private sealed class TestCity : IDisposable
    {
        public readonly string Dir = NewDir();
        public readonly SqliteCharacterRepository Repo;
        public readonly World W;
        public readonly FakePeer Peer = new();
        public readonly WorldSession Session;
        public readonly Player P;
        public DateTime Now = DateTime.UtcNow.AddMinutes(30 - DateTime.UtcNow.Minute % 30);
        public DateTime EconomyTime = new(2026,12,31,15,0,0,DateTimeKind.Utc);
        public MarketTraders M => W.Traders;
        public TestCity(ServerConfig? config=null)
        {
            Repo = new(Path.Combine(Dir,"market.db"));
            var c = StarterKit.Default.NewCharacter("Merchant");
            c.Silver = 1000000L * Pricing.A7m;
            c.Cluster = Town;
            c.Equipment = new InventoryItem?[10];
            c.Inventory = [new(Ore,250),new(Sword,1),new(Sword,1)];
            Check(Repo.Create(c),"starter saved");
            W = new World(config ?? Defaults,Repo,Items()) { Sync=new object(), Clock=new ManualClock(), GameTicks=()=>EconomyTime.Ticks };
            M.UtcNow = () => Now;
            Session = new(Peer,W);
            Peer.Disconnected = Session.OnDisconnected;
            lock (W.Sync) Session.OnRequest(Request(new JoinRequest { ss=c.Id },1),encrypted:false);
            P = Session.Player!;
            // A minimal building lookup for MarketAt. No grid or map assets are loaded.
            var objects = (IDictionary<long,WorldObject>)P.Map!.Objects;
            void Station(long id,string kind)
            {
                objects.Add(id,new Building(id,new BuildingSpawn {
                    Key=new(Town,"test",(int)id), Tile="test", Position=default, Component=new("test"), Guid=Guid.NewGuid(),
                    Template=new() { Id=1, Kind=kind, Name=kind, Element=new(kind) } },0,0));
            }
            Station(City,"marketplacebuilding");
            Station(Dealer,"blackmarketbuilding");
        }
        public OperationResponse Call(AlbionRequest r)
        {
            int before = Peer.Responses.Count;
            lock (W.Sync) Session.OnRequest(Request(r,3),encrypted:false);
            return Peer.Responses.Skip(before).Last();
        }
        public void Pulse(int seconds=11)
        {
            Now=Now.AddSeconds(seconds);
            var clock=(ManualClock)W.Clock;
            clock.Advance(TimeSpan.FromSeconds(seconds));
            lock (W.Sync) M.Update(clock.Now);
        }
        public MarketOrder Get(string side) => M.List(Town,side).Where(o=>o.ItemName==Ore).OrderBy(o=>o.UnitPrice).First();
        public void Dispose()
        {
            lock(W.Sync) Peer.Disconnect();
            W.Dispose();
            Repo.Dispose();
            try { Directory.Delete(Dir,true); } catch (IOException) { }
        }
    }

    static void Presets()
    {
        string path=Path.Combine(NewDir(),"empty.json");
        var pve=LoadTestConfig(path,["--Preset=pve"]);
        Check(pve.SimulatedMarkets && pve.MatchPlayerOrders && pve.DynamicBlackMarket && pve.MarketPulseSeconds==60,"PvE defaults");
        Check(!LoadTestConfig(path,["--Preset=official"]).SimulatedMarkets,"official defaults");
        Check(!LoadTestConfig(path,["--Preset=pve","--MarketSimulation:Enabled=false"]).SimulatedMarkets,"opt out");
        using var t=new TestCity(Defaults with { SimulatedMarkets=false });
        t.M.Visit(Town);
        Check(!t.M.List(Town,MarketOrder.Offer).Any(),"no traders");
        var order=BlackMarket.Orders(t.W,t.P.Character,BM,MarketOrder.Request).Single(o=>o.Quality==1);
        Check(!MarketTraders.Owns(order) && order.UnitPrice==1920*Pricing.A7m && order.Amount==Math.Min(BlackMarket.Stock, t.W.Config.BmDailyLimit/1920),"original fixed bids");
    }

    static void Trade()
    {
        using var t=new TestCity();
        var rows=(string[])t.Call(new AuctionGetOffersRequest{bqs=City,bpl=[1]}).Parameters[0]!;
        Check(rows.Length==2,"two competing sellers");
        using var dto=JsonDocument.Parse(rows[0]);
        using var second=JsonDocument.Parse(rows[1]);
        Check(second.RootElement.GetProperty("UnitPriceSilver").GetInt64()>dto.RootElement.GetProperty("UnitPriceSilver").GetInt64()
            && second.RootElement.GetProperty("SellerName").GetString()!=dto.RootElement.GetProperty("SellerName").GetString(),"different names and prices");
        var ask=t.Get(MarketOrder.Offer);
        var bid=t.Get(MarketOrder.Request);
        Check(ask.UnitPrice>bid.UnitPrice && bid.UnitPrice>Pricing.A7m && dto.RootElement.GetProperty("Id").GetInt64()==ask.Id
            && dto.RootElement.GetProperty("SellerName").GetString()!.StartsWith("NPC "),"a filtered offer and spread");
        Check(t.M.List(Town,MarketOrder.Offer).All(o=>o.ItemName is Ore or Sword or "T3_MAIN_SWORD"),"no hidden or tutorial goods");
        var c=t.P.Character;
        long before=c.Silver;
        Check(t.Call(new AuctionBuyOfferRequest { bqs=City,bn3=ask.Id,bn2=ask.Amount+1 }).ReturnCode==WorldSession.MarketRefused
            && c.Silver==before,"no overbuy");
        Check(t.Call(new AuctionBuyOfferRequest { bqs=City,bn3=ask.Id,bn2=2 }).ReturnCode==0
            && c.Silver==before-2*ask.UnitPrice && t.Get(MarketOrder.Offer).Amount==ask.Amount-2,"paid once");
        var entry=t.Repo.FinishedOf(c.Id).Single();
        Check(t.Call(new AuctionFetchAuctionRequest { bqs=City,boe=entry.Id }).ReturnCode==0
            && t.P.Inventory.Bag[0]!.Count==252,"two items claimed");
        before=c.Silver;
        Check(t.Call(new AuctionSellSpecificItemRequestRequest { bqs=City,bqe=bid.Id,bqf=1,bqg=0,bqh=1 }).ReturnCode==0
            && c.Silver>before && c.Silver<before+bid.UnitPrice,"sale tax");
        t.Call(new QuickSellAuctionSellActionRequest { bqs=City,bqu=[t.P.Inventory.Bag[0]!.Id],bqv=[bid.Id],bqw=[3] });
        Check(t.P.Inventory.Bag[0]!.Count==248 && t.Get(MarketOrder.Request).Amount==bid.Amount-4
            && t.Repo.FinishedOf(Guid.Empty).Count==0 && t.Repo.Sales(Town,Ore,1,DateTime.MinValue).Count==3,"shared stock and sales history");
    }

    static void Black()
    {
        using var t=new TestCity(Defaults with { BmDailyLimit=2300, MarketTradesPerPulse=3 });
        var c=t.P.Character;
        var bids=(string[])t.Call(new AuctionGetRequestsRequest { bqs=Dealer }).Parameters[0]!;
        using var dto=JsonDocument.Parse(bids.Single());
        var bid=t.M.List(BM,MarketOrder.Request).Single(o=>o.Quality==1);
        Check(bid.ItemName==Sword && bid.Amount>=3 && bid.UnitPrice>=1632*Pricing.A7m && bid.UnitPrice<=2208*Pricing.A7m
            && dto.RootElement.GetProperty("Amount").GetInt32()==1 && dto.RootElement.GetProperty("BuyerName").GetString()!.StartsWith("NPC "),"dynamic and daily-limited bid");
        Check(!t.M.List(BM,MarketOrder.Offer).Any() && t.M.List(BM,MarketOrder.Request).All(o=>o.ItemName==Sword),"gear only and no resale");
        long old=c.Silver;
        t.Call(new QuickSellAuctionSellActionRequest { bqs=Dealer, bqu=[t.P.Inventory.Bag[1]!.Id,t.P.Inventory.Bag[2]!.Id],
            bqv=[bid.Id,bid.Id],bqw=[1,1] });
        Check(c.Silver>old && t.P.Inventory.Bag[1]==null && t.P.Inventory.Bag[2]!=null && c.BlackMarket?.Sold==bid.UnitPrice
            && !BlackMarket.Orders(t.W,c,BM,MarketOrder.Request).Any(),"only one sale allowed even across quick sell lines");
        t.Pulse();
        Check(t.Repo.Sales(BM,Sword,0,DateTime.MinValue).Count==4 && c.BlackMarket?.Sold==bid.UnitPrice,"NPC sales do not spend the player's quota");
    }
    static void BlackOrders()
    {
        using var t=new TestCity(Defaults with { BmDailyLimit=2300 });
        var c=t.P.Character;
        t.M.Visit(BM);
        var bid=t.M.List(BM,MarketOrder.Request).Single(o=>o.Quality==1);
        bool Post(int slot,long price) => t.Call(new AuctionCreateOfferRequest {
            bqs=Dealer,bn5=1,bn6=t.P.Inventory.Bag[slot]!.Id,bn7=price,bn8=24 }).ReturnCode==0;
        Check(!Post(0,bid.UnitPrice) && t.P.Inventory.Bag[0]!.Count==250 && Post(1,bid.UnitPrice) && Post(2,bid.UnitPrice),"only eligible items posted");
        Check(t.Call(new AuctionGetOffersRequest { bqs=Dealer }).Parameters[0] is string[] { Length:0 },"private listings, no public resale");
        long old=c.Silver;
        t.Pulse();
        var remaining=t.Repo.OrdersOf(c.Id).Single();
        Check(c.Silver>old && c.BlackMarket?.Sold==bid.UnitPrice && t.M.Find(BM,bid.Id)!.Amount==bid.Amount-1,"one unit paid and counted");
        t.Pulse();
        Check(t.Repo.OrdersOf(c.Id).Single().Id==remaining.Id,"daily limit holds on subsequent pulses");
        Check(t.Call(new AuctionAbortAuctionRequest { bny=remaining.Id }).ReturnCode==0 && t.Repo.FinishedOf(c.Id).Single().ItemName==Sword,"unsold gear can be reclaimed");
    }

    static void Passive()
    {
        using var t=new TestCity();
        t.M.Visit(Town);
        var c=t.P.Character;
        var bid=t.Get(MarketOrder.Request);
        var ask=t.Get(MarketOrder.Offer);
        int n=bid.Initial/4+1;
        Check(t.Call(new AuctionCreateOfferRequest{ bqs=City,bn5=n,bn6=t.P.Inventory.Bag[0]!.Id,bn7=bid.UnitPrice,bn8=24 }).ReturnCode==0,"listed items");
        Check(t.Call(new AuctionCreateRequestRequest { bqs=City,bn9=1,boa=4,bob=1,bod=ask.UnitPrice }).ReturnCode==0,"paid for a buy order");
        var before=c.Silver;
        t.Pulse();
        Check(t.Repo.OrdersOf(c.Id).Single() is { Amount:1, Type:MarketOrder.Offer } && c.Silver>before && c.Silver<before+n*bid.UnitPrice,"partial sale at listed price, net of tax");
        var entry=t.Repo.FinishedOf(c.Id).Single();
        Check(entry is {Amount:4,Type:MarketOrder.Request} && t.Call(new AuctionFetchAuctionRequest { bqs=City,boe=entry.Id }).ReturnCode==0
            && t.P.Inventory.Bag[0]!.Count==250-n+4,"NPC delivery to Completed Transactions");
        var offline=StarterKit.Default.NewCharacter("Farmer");
        offline.Silver=10*Pricing.A7m;
        Check(t.Repo.Create(offline),"offline seller");

        t.Repo.Batch(b=>{
            foreach(var price in new[]{ bid.UnitPrice,ask.UnitPrice*3 })
                b.AddOrder(new(0,offline.Id,MarketOrder.Offer,Town,Ore,1,1,price,t.Now.AddMinutes(-1),t.Now.AddDays(1),Guid.NewGuid(),new InventoryItem(Ore,1)));
        });
        t.Pulse();
        Check(t.Repo.TakeCredits(offline.Id)>0 && t.Repo.TakeCredits(offline.Id)==0 && t.Repo.OrdersOf(offline.Id).Single().UnitPrice==ask.UnitPrice*3
            && !t.Repo.OrdersOf(c.Id).Any(),"offline pay, high listings skipped, remainder sold");
    }
    static void Refresh()
    {
        using var t=new TestCity();
        t.M.Visit(Town);
        var ask=t.Get(MarketOrder.Offer);
        t.M.Visit("1000");
        t.M.Visit("1008");
        t.M.Visit("island:1000");
        Check(t.M.Find("1000",ask.Id)==null && t.M.List("1000",MarketOrder.Offer).Any()
            && !t.M.List("1008",MarketOrder.Offer).Any() && !t.M.List("island:1000",MarketOrder.Offer).Any(),"markets isolated");
        try { t.Repo.Batch(b=>{b.UseQuote(ask,ask.Amount); b.UseQuote(ask,1);}); throw new Exception("allowed overfill"); }
        catch(InvalidOperationException) {}
        Check(t.Repo.QuoteUsage(Town,t.Now).Count==0,"failed batch rolled back");
        t.Call(new AuctionBuyOfferRequest { bqs=City,bn3=ask.Id,bn2=ask.Amount });
        Check(t.M.Find(Town,ask.Id)==null,"depleted");
        using var second=new SqliteCharacterRepository(Path.Combine(t.Dir,"market.db"));
        using var again=new World(Defaults,second,Items()){Sync=new object()};
        again.Traders.UtcNow=()=>t.Now;
        again.Traders.Visit(Town);
        Check(again.Traders.Find(Town,ask.Id)==null && again.Traders.List(Town,MarketOrder.Offer).Single(o=>o.ItemName==Ore).UnitPrice>ask.UnitPrice,
            "reopening SQLite preserves fills and leaves only the dearer seller");
        t.Now=t.Now.AddMinutes(30);
        var before=t.P.Character.Silver;
        Check(t.Get(MarketOrder.Offer).Id!=ask.Id && t.Call(new AuctionBuyOfferRequest { bqs=City,bn3=ask.Id,bn2=1 }).ReturnCode==WorldSession.MarketRefused
            && t.P.Character.Silver==before && t.Repo.QuoteUsage(Town,t.Now).Count==0,"restocked and stale ID refused");
    }
    static void Background()
    {
        using var t=new TestCity(Defaults with { MarketTradesPerPulse=3,MatchPlayerOrders=false });
        t.M.Visit(Town);
        var bid=t.Get(MarketOrder.Request);
        t.Call(new AuctionCreateOfferRequest { bqs=City,bn5=2,bn6=t.P.Inventory.Bag[0]!.Id,bn7=bid.UnitPrice,bn8=24 });
        int Sum() => new[]{MarketOrder.Offer,MarketOrder.Request}.Sum(side=>t.M.List(Town,side).Sum(o=>o.Amount));
        int before=Sum();
        t.Pulse();
        Check(Sum()<before && t.Repo.QuoteUsage(Town,t.Now).Count==3,"background consumption");
        Check(t.Repo.OrdersOf(t.P.Character.Id).Single().Amount==2,"no automatic fills with matching off");
        int after=Sum();
        t.Pulse(610);
        Check(Sum()==after,"quiet when inactive");
    }
    static void Loadout()
    {
        using var t=new TestCity();
        var c=t.P.Character;
        var id=(string)t.Call(new LoadoutCreateRequest { tw=c.Id,tx="Trader",ty=1,tz=1 }).Parameters[0]!;
        var names=Enumerable.Repeat("",10).ToArray();
        names[0]=Sword;
        t.Call(new LoadoutUpdateRequest { ud=c.Id,ue=id,uf=0,ug="Trader",uh=1,ui=1,uj=names,uk=[1,0,0,0,0,0,0,0,0,0],uo=[2,2,2,2,2,2,2,2,2,2],us=[Ore],ut=[0],uu=[5] });
        var offers=t.Call(new AuctionGetLoadoutOffersRequest { bqs=City,box=c.Id,boy=id,boz=1 });
        var ids=((string[][])offers.Parameters[1]!).SelectMany(a=>a).Select(json=>JsonDocument.Parse(json).RootElement.GetProperty("Id").GetInt64()).ToArray();
        var ask=t.Get(MarketOrder.Offer);
        long old=c.Silver;
        Check(ids.Length==2 && ids.Contains(ask.Id),"two trader offers");
        var result=t.Call(new AuctionBuyLoadoutOfferRequest { bqs=City,bnz=ids,bn0=[0,10],bn1=true });
        Check(result.Parameters[3] is long[] {Length:2} && t.Get(MarketOrder.Offer).Amount==ask.Amount-5 && c.Silver<old
            && t.P.Inventory.Bag[0]!.Count==255 && t.P.Inventory.Bag.Items.Count(i=>i.Template.Name==Sword)==3,"loadout delivered once");
    }
}
