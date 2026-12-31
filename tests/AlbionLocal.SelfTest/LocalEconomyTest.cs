using System.Net;
using AlbionLocal.Photon;
using AlbionLocal.Photon.Serialization;
using AlbionLocal.Server;
using AlbionLocal.Server.Commands;
using AlbionLocal.Server.Content;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Network;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;
using AlbionLocal.Server.Web;
using static AlbionLocal.SelfTest.AlbionTests;

namespace AlbionLocal.SelfTest;

public static partial class MarketTradersTest
{
    public static IEnumerable<(string,Action)> EconomyChecks =>
    [
        ("local economy: PvE defaults, opt out and legacy content loading",Content),
        ("local economy: inventory and explicit quality estimates on wire",InventoryValues),
        ("local economy: lowest prices match real city stock, value for newly added items",Minimum),
        ("local economy: two-way gold quotes, history, settlement and saved balances",GoldTrade),
        ("local economy: insufficient balance, stale prices, repeats and overflow prevention",GoldFailures),
        ("local economy: limit order cancellation, execution and expiry",Orders),
        ("local economy: live and offline fame, paging, filters, own rank, date and week rollover",Ranks),
        ("local economy: shop tile serialization, disabled offers, full bag and delivery",BuyLocal),
        ("local economy: player commands with normal permissions",PlayerCommands),
        ("local economy: local HTTP catalog and single-use checkout confirmation",ShopHttp)
    ];
    const long U=Pricing.A7m;
    static TestCity Market() => new(Defaults with{LocalEconomy=true,Web=new WebOptions { Enabled=true }});
    static EventData Event(TestCity t,EventCodes code)=>t.Peer.Events.Last(e=>Convert.ToInt32(e.Parameters[ReservedKeys.EventCode])==(int)code);
    static T Wire<T>(object packet) where T:class,new()
    {
        var w=new ByteWriter();
        if (packet is EventData e) Protocol18.WriteEventData(w,e);
        else Protocol18.WriteOperationResponse(w,(OperationResponse)packet);
        var r=new ByteReader(w.ToArray());
        var obj=new T();
        AlbionSerializer.FillFields(obj,packet is EventData?Protocol18.ReadEventData(r).Parameters:Protocol18.ReadOperationResponse(r).Parameters);
        return obj;
    }
    static void Content()
    {
        var path=Path.Combine(NewDir(),"none.json");
        Check(LoadTestConfig(path,["--Preset=pve"]) is { LocalEconomy:true, LocalShop:true } && !LoadTestConfig(path,["--Preset=official"]).LocalEconomy
            && !LoadTestConfig(path,["--Preset=pve","--LocalEconomy:Enabled=false"]).LocalEconomy,"profile switches");
        OpcodeTable.Build(typeof(LoginSession),typeof(WorldSession),typeof(ChatSession));
        var table=OpcodeTable.For(typeof(WorldSession));
        var stubs=OpcodeStubs.Load(Path.Combine(DataDir(),"..","content","opcode-stubs.json"),code=>table.Find(code)?.Method);
        foreach (var code in new[]{ OperationCodes.RequestEstimatedMarketValue,OperationCodes.GoldMarketGetInfos,OperationCodes.GoldMarketGetAverageInfo,
            OperationCodes.GoldMarketGetBuyOffer,OperationCodes.GoldMarketGetSellOffer,OperationCodes.GetRank,OperationCodes.GetShopTilesForCategory,OperationCodes.AuctionGetLowestOfferPrices })
            Check(table.Find(code)!=null && stubs.KindOf(code)==null,$"active handler {code}");
        using var t=new TestCity();
        Check(t.W.Exchange.Rate(true)==0 && !LocalStore.Enabled(t.W) && t.W.Standings.Rows(t.P).Count==0,"standard profile unaffected");
    }
    static void InventoryValues()
    {
        using var t=Market();
        var values=Wire<EstimatedMarketValueUpdateEvent>(Event(t,EventCodes.EstimatedMarketValueUpdate));
        Check(values.b5l is {Length:2} && values.b5m is {Length:2} && values.b5m.All(x=>x>U),"bag values on join");
        long ore=t.M.Estimate(Town,t.W.Items[1]!);
        Check(values.b5m![Array.IndexOf(values.b5l!,1)]==ore && values.b5m[Array.IndexOf(values.b5l!,2)]==t.M.Estimate(Town,t.W.Items[2]!),"unit price and stack total");
        t.P.Inventory.Bag[1]!.Quality=3;
        int n=t.Peer.Responses.Count;
        t.Session.OnRequest(Request(new RequestEstimatedMarketValueRequest { zv=2,zw=1,zx=true },5),false);
        var update=Wire<EstimatedMarketValueUpdateEvent>(Event(t,EventCodes.EstimatedMarketValueUpdate));
        Check(t.Peer.Responses.Count==n && update.b5n!.Length==update.b5o!.Length && update.b5p![Array.IndexOf(update.b5o!,(byte)3)]==t.M.Estimate(Town,t.W.Items[2]!,3)
            && !update.b5l!.Contains(4),"item and quality arrays, no fake response");
    }
    static void Minimum()
    {
        using var t=Market();
        var result=Wire<AuctionGetLowestOfferPricesResponse>(t.Call(new AuctionGetLowestOfferPricesRequest{bqs=City,bo0=[1,4,0]}));
        long mid=t.M.Estimate(Town,t.W.Items[1]!);
        Check(result.am0 is [1] && result.am1![0]==t.Get(MarketOrder.Offer).UnitPrice && mid<result.am1[0] && mid>t.Get(MarketOrder.Request).UnitPrice,"the same book");
        int events=t.Peer.Events.Count;
        t.P.Inventory.Bag.Put(3,new(99999,t.W.Items[3]!,1,1,10000,[],[]));
        t.P.SaveItems();
        lock(t.W.Sync) t.W.Update();
        Check(t.Peer.Events.Count>events && Wire<EstimatedMarketValueUpdateEvent>(Event(t,EventCodes.EstimatedMarketValueUpdate)).b5l!.Contains(3),"added item refreshed");
    }
    static void GoldTrade()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Gold=240*U;c.Silver=30433*U;
        long ask=t.W.Exchange.Rate(true), bid=t.W.Exchange.Rate(false);
        var price=Wire<GoldMarketGetBuyOfferResponse>(t.Call(new GoldMarketGetBuyOfferRequest { pk=2*U }));
        Check(price.a5v==2*U && price.a5w==ask*2 && bid<ask && bid>0,"two gold quote and spread");
        var bought=Wire<GoldMarketBuyGoldResponse>(t.Call(new GoldMarketBuyGoldRequest {o8=2*U,o9=price.a5w}));
        Check(bought.a5d==2*U && bought.a5f==ask*2 && c.Silver==30433*U-ask*2 && c.Gold==242*U,"debited exactly once");
        var sell=Wire<GoldMarketGetSellOfferResponse>(t.Call(new GoldMarketGetSellOfferRequest{pm=U}));
        Check(sell.a6d==bid && t.Call(new GoldMarketSellGoldRequest{po=U,pp=bid}).ReturnCode==0 && c.Gold==241*U,"sell");
        var wallet=Wire<UpdateMoneyEvent>(Event(t,EventCodes.UpdateMoney));
        Check(wallet.d5h==c.Silver && wallet.d5i==c.Gold && c.Silver==30433*U-ask*2+bid,"client sees both balances");
        t.W.Saves.Flush();
        var copy=t.Repo.Find(c.Id)!;
        Check(copy.Gold==c.Gold && copy.Silver==c.Silver,"saved");
        var budget=Wire<GoldMarketGetBuyOfferFromSilverResponse>(t.Call(new GoldMarketGetBuyOfferFromSilverRequest{pl=ask*3+100}));
        var proceeds=Wire<GoldMarketGetSellOfferFromSilverResponse>(t.Call(new GoldMarketGetSellOfferFromSilverRequest{pn=bid+100}));
        Check(budget.a5t==3*U && budget.a5u==ask*3 && proceeds.a6a==2*U && proceeds.a6b==2*bid,"budget rounds down, proceeds round up");
        var graph=Wire<GoldMarketGetAverageInfoResponse>(t.Call(new GoldMarketGetAverageInfoRequest {pj=0}));
        Check(graph.a5r is {Length:24} && graph.a5s is {Length:24} && graph.a5s.SequenceEqual(graph.a5s.Order()) && graph.a5r.All(x=>x>0),"graph");
    }
    static void GoldFailures()
    {
        using var t=Market();
        var c=t.P.Character;
        long ask=t.W.Exchange.Rate(true);
        var buy=new GoldMarketBuyGoldRequest{o8=U,o9=ask};
        c.Silver=2*ask;c.Gold=0;
        Check(t.Call(buy).ReturnCode!=0 && c.Gold==0,"no unseen fill");
        void Quote()=>t.Call(new GoldMarketGetBuyOfferRequest{pk=U});
        Quote();t.EconomyTime=t.EconomyTime.AddMinutes(3);
        Check(t.Call(buy).ReturnCode!=0 && c.Silver==2*ask,"stale");
        Quote();
        Check(t.Call(buy).ReturnCode==0 && t.Call(buy).ReturnCode!=0 && c.Silver==ask,"repeat refused");
        Quote();
        Check(t.Call(new GoldMarketBuyGoldRequest{o8=U,o9=1}).ReturnCode!=0 && c.Silver==ask,"wrong total");
        c.Silver=0;
        Quote();
        Check(t.Call(buy).ReturnCode!=0 && c.Gold==U && !t.W.Exchange.Trade(t.P,false,long.MaxValue,1,out _),"insufficient or overflow");
        Check(!t.W.Exchange.Trade(t.P,false,2*U,2*t.W.Exchange.Rate(false),out _) && c.Silver==0,"no oversell");
    }
    static void Orders()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Gold=3*U;
        long ask=t.W.Exchange.Rate(true);
        var bid=new GoldMarketCreateBuyOrderRequest{pc=U,pd=ask-20*U};
        Check(t.Call(bid).ReturnCode==0 && t.Call(bid).ReturnCode!=0 && c.Goals?.BuyGold!=null,"one per side");
        t.W.Saves.Flush();
        Check(t.Repo.Find(c.Id)?.Goals?.BuyGold==c.Goals?.BuyGold && t.Call(new GoldMarketCancelOrderRequest{pb=true}).ReturnCode==0 && c.Goals?.BuyGold==null,"saved and canceled");
        Check(t.Call(new GoldMarketCreateSellOrderRequest{pg=U,ph=ask*2}).ReturnCode==0,"sell order");
        t.EconomyTime=t.EconomyTime.AddDays(2);
        t.W.Exchange.Settle(t.P);
        Check(c.Goals?.SellGold==null && c.Gold==3*U,"expired without debit");
        var rate=t.W.Exchange.Rate(true);
        Check(t.W.Exchange.Place(t.P,true,U,rate,out _) && c.Gold==4*U,"marketable bid");
    }
    static void Ranks()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Fame=31*U;
        var rival=StarterKit.Default.NewCharacter("Rival");
        rival.Fame=70*U;
        t.Repo.Create(rival);
        var page=Wire<GetRankingsResponse>(t.Call(new GetRankingsRequest{ov=1,os=0,op=0,oq=""}));
        Check(page.a3z==2 && page.a31==2 && page.a30>0 && page.a34 is ["Rival"] && page.a4f is [70*U] && page.a35!.Single()==rival.Id,"total fame date, names and page");
        var me=Wire<GetRankingsResponse>(t.Call(new GetRankingsRequest{ou=1,ov=10}));
        Check(me.a3y==1 && me.a34 is ["Merchant"] && me.a4b!.Length==1,"second page");
        var mine=Wire<GetRankResponse>(t.Call(new GetRankRequest{oo=c.Name}));
        Check(mine.a4g==2,"position");
        var searched=Wire<GetRankingsResponse>(t.Call(new GetRankingsRequest{oq="MeRcH",ov=20}));
        Check(searched.a3u=="MeRcH" && searched.a34 is ["Merchant"],"search");
        Destiny.Award(t.P,52*U,new FameContext(FameSource.Harvest,4,[]),journals:false,guild:false);
        Check(t.W.Standings.Rows(t.P).First().Id==c.Id && t.W.Standings.Rows(t.P,3,1).First().Score==52*U,"live harvest and new position");
        t.EconomyTime=t.EconomyTime.AddDays(7);
        Check(t.W.Standings.Rows(t.P,0,2).First().Score==52*U && t.W.Standings.Rows(t.P,0,1).First().Score==0,"weekly rollover");
        Destiny.Award(t.P,11*U,new FameContext(FameSource.Kill,4,[]),journals:false,guild:false);
        t.W.Saves.SaveNow(c);
        t.W.Saves.Flush();
        var saved=t.Repo.Find(c.Id)!.Goals!.Ranking!;
        Check(saved.Last[3]==52*U && saved.This[0]==11*U && saved.All[2]==11*U,"stored weekly history");
    }
    static void BuyLocal()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Gold=0;
        var menu=Wire<ShopUpdateEvent>(Event(t,EventCodes.ShopUpdate));
        Check(menu.dx5!.Length>1 && menu.dx7!.Length==menu.dx5.Length,"categories");
        var category=Wire<GetShopTilesForCategoryResponse>(t.Call(new GetShopTilesForCategoryRequest{o0=1}));
        var tile=Wire<ShopTileUpdateEvent>(Event(t,EventCodes.ShopTileUpdate));
        Check(category.a4l is [1] && tile.dw3==1 && tile.dxd is [Sword] && tile.dxe is [1],"only installed offers");
        Check(!LocalStore.Buy(t.P,1,out _) && t.P.Inventory.Bag.Count==3,"no free purchase");
        c.Gold=240*U;
        Check(!LocalStore.Buy(t.P,999,out _) && LocalStore.Buy(t.P,1,out _) && c.Gold==234*U && t.P.Inventory.Bag[3]!.Quality==3,"one correct delivery and charge");
        t.W.Saves.Flush();
        var saved=t.Repo.Find(c.Id)!;
        Check(saved.Gold==234*U && saved.Inventory[3]?.Quality==3,"saved purchase");
        var bag=t.P.Inventory.Bag;
        for(int i=4;i<bag.Size;i++) bag.Put(i,new(62000+i,t.W.Items[2]!,1,1,10000,[],[]));
        Check(!LocalStore.Buy(t.P,1,out _) && c.Gold==234*U,"no payment if full");
    }
    static void PlayerCommands()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Gold=10*U;
        var lines=new List<string>();
        var context=new CommandContext(t.W,t.P,AccountLevel.Player,(line,error)=>lines.Add((error?"ERR":"")+line));
        foreach (var cmd in new[]{".value",".ranking",".exchange",".exchange buy 1",".exchange sell 1",".shop",".shop buy 11"})
            t.W.Commands.Execute(context,cmd);
        decimal expected=(250*t.M.Estimate(Town,t.W.Items[1]!)+2*t.M.Estimate(Town,t.W.Items[2]!))/(decimal)U;
        Check(lines[0].Contains(expected.ToString("N0")),"stack total matches");
        Check(!lines.Any(x=>x.StartsWith("ERR")) && lines.Count>=7 && c.Gold==7*U && t.P.Inventory.Bag[0]!.Count==350,string.Join(" / ",lines));
    }
    static void ShopHttp()
    {
        using var t=Market();
        var c=t.P.Character;
        c.Gold=240*U;
        var backups=new DbBackup(Path.Combine(t.Dir,"market.db"),Path.Combine(t.Dir,"backups"),new BackupOptions());
        using var panel=new WebPanel(t.W,new WebOptions{Enabled=true,Port=0},backups,null);
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false}) {BaseAddress=new Uri($"http://127.0.0.1:{panel.EndPoint.Port}/"),Timeout=TimeSpan.FromSeconds(8)};
        HttpResponseMessage Drive(Task<HttpResponseMessage> task)
        {
            while(!task.IsCompleted)
            {
                lock(t.W.Sync) t.W.Update();
                Thread.Sleep(10);
            }
            return task.GetAwaiter().GetResult();
        }
        string Catalog(string path)
        {
            using var resp=Drive(http.GetAsync(path));
            return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        Check(Catalog("/shop").Contains(".shop buy 1") && c.Gold==240*U,"read only");
        var url=Wire<GetShopPurchaseUrlResponse>(t.Call(new GetShopPurchaseUrlRequest{oy=1})).a4j!;
        var uri=new Uri(url);
        Check(uri.Host=="127.0.0.1" && Catalog(uri.PathAndQuery).Contains("Confirm for 6 gold") && c.Gold==240*U,"loopback checkout");
        Task<HttpResponseMessage> Post() => http.PostAsync("/shop/confirm",new FormUrlEncodedContent(new Dictionary<string,string>{{"ticket",uri.Query.Split('=').Last()}}));
        Check(Drive(Post()).IsSuccessStatusCode && c.Gold==234*U && !Drive(Post()).IsSuccessStatusCode && c.Gold==234*U,"one time confirmation");
    }
}
