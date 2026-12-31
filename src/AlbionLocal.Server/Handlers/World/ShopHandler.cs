using System.Net;
using System.Security.Cryptography;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Network;

public sealed partial class WorldSession
{
    // One user-selected local offer at a time. Viewing a tile never spends gold.
    private (string Token,int Offer,long Until)? _checkout;
    internal int PendingOffer(string key,bool consume)
    {
        if (_checkout is not {} pending || pending.Token!=key || pending.Until<=world.GameNow
            || Player==null || Status!=SessionStatus.InWorld) return 0;
        if (consume) _checkout=null;
        return pending.Offer;
    }

    private void AnnounceShop()
    {
        if (!LocalStore.Enabled(world)) return;
        var ids=Enumerable.Range(0,LocalStore.Categories.Length).Where(i=>LocalStore.Catalog(world,i).Any()).ToArray();
        if (ids.Length==0) return;
        string[] labels=[..ids.Select(i=>LocalStore.Categories[i])];
        var since=new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc).Ticks;
        var until=new DateTime(2099,1,1,0,0,0,DateTimeKind.Utc).Ticks;
        SendEvent(new ShopUpdateEvent{
            dx2=true,dx3=1,dx4=ids[0],dx5=ids,dx6=labels,
            dx7=[..ids.Select(i=>LocalStore.Catalog(world,i).Select(o=>o.Id).ToArray())],
            dx8=[..ids],dx9=[..ids.Select(i=>LocalStore.Catalog(world,i).Count())],
            dya=[..ids.Select(_=>since)],dyb=[..ids.Select(_=>until)],
            dyc=labels,dyd=[..ids.Select(_=>"Local gold")],dye=[..ids.Select(_=>"")],dyf=[..ids.Select(_=>"")],
            dyg=[..ids.Select(_=>Array.Empty<string>())],dyh=[..ids.Select(_=>"")],dyi=[..ids.Select(_=>true)]
        });
    }

    [Handles(OperationCodes.GetShopTilesForCategory,Status=SessionStatus.InWorld)]
    private GetShopTilesForCategoryResponse ShopTiles(GetShopTilesForCategoryRequest r)
    {
        if (!LocalStore.Enabled(world)) return new(){a4l=[]};
        var category = r.o0>=0 && r.o0<LocalStore.Categories.Length ? r.o0 : 0;
        var offers=LocalStore.Catalog(world,category).ToArray();
        foreach (var o in offers)
        {
            var cost=$"{o.Gold} Gold";
            SendEvent(new ShopTileUpdateEvent{
                dw3=o.Id,dw4=$"local-{o.Id}",dw5=r.o0,dw6=0,dw7=o.Title,dw8=o.Detail,
                dw9=cost,dxa=$".shop buy {o.Id}",dxb="",dxc="",dxd=[o.Item],dxe=[o.Count],
                dxf=true,dxg=false,dxh=o.Gold,dxi=o.Gold,dxj="Gold",dxk=1,dxl=o.Id,
                dxm=new DateTime(2020,1,1).Ticks,dxn=new DateTime(2099,1,1).Ticks,
                dxp=o.Title,dxq=o.Detail,dxr=cost,dxs="",dxt=[],dxu="",dxv=[],dxw=[],dxx=[],dxy=[],dxz=[],dx0=[],dx1=true
            }.FillEmpty());
        }
        return new(){a4k=r.o0,a4l=[..offers.Select(o=>o.Id)],a4m=offers.Length};
    }

    [Handles(OperationCodes.GetShopPurchaseUrl,Status=SessionStatus.InWorld)]
    private GetShopPurchaseUrlResponse ShopLink(GetShopPurchaseUrlRequest r)
    {
        if (LocalStore.Find(world,r.oy) is not {} offer) return new(){a4j="",ReturnCode=1};
        var web=world.Config.Web;
        LocalNotice($"{offer.Title} costs {offer.Gold} local gold. Type .shop buy {offer.Id} to purchase in game.");
        if (!web.Enabled || !web.BindAddress.Equals(IPAddress.Loopback)) return new(){a4j="",ReturnCode=1};
        string ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _checkout=(ticket,offer.Id,world.GameNow+2*TimeSpan.TicksPerMinute);
        return new(){a4j=$"http://127.0.0.1:{web.Port}/shop?ticket={ticket}"};
    }
}
