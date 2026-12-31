using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Network;
using AlbionLocal.Server.Game;

namespace AlbionLocal.Server.Systems;

// All deliveries resolve against the installed item catalog. No product receipts,
// official store identifiers, client assets or external transactions are involved.
public static class LocalStore
{
    public sealed record Offer(int Id,int Category,string Title,string Item,int Count,int Quality,int Gold,string Detail);
    public static readonly string[] Categories=["Featured","Equipment","Mounts","Supplies"];
    private static readonly Offer[] Stock=[
        new(1,1,"Vanguard sword","T4_MAIN_SWORD",1,3,6,"T4 sword, outstanding quality"),
        new(2,1,"Ranger bow","T4_2H_BOW",1,3,8,"T4 bow, outstanding quality"),
        new(3,1,"Guardian armor","T4_ARMOR_PLATE_SET1",1,3,7,"T4 plate chest, outstanding quality"),
        new(4,1,"Caravan bag","T5_BAG",1,2,12,"T5 bag, good quality"),
        new(5,2,"Riding horse","T3_MOUNT_HORSE",1,1,6,"T3 saddle mount"),
        new(6,2,"Transport ox","T5_MOUNT_OX",1,1,25,"T5 cargo mount"),
        new(7,2,"Direwolf","T6_MOUNT_DIREWOLF",1,1,120,"T6 swift mount"),
        new(8,3,"Field medicine","T4_POTION_HEAL",10,1,4,"10 T4 healing potions"),
        new(9,3,"Camp provisions","T6_MEAL_STEW",10,1,12,"10 T6 stews"),
        new(10,3,"Study pack","T4_SKILLBOOK_NONTRADABLE",5,1,30,"5 bound T4 tomes of insight"),
        new(11,3,"Smith's stock","T4_ORE",100,1,3,"100 T4 ore"),
        new(12,1,"Master's blade","T6_MAIN_SWORD",1,4,50,"T6 sword, excellent quality")
    ];

    public static bool Enabled(World w) => w.Config.LocalEconomy && w.Config.LocalShop;
    public static IEnumerable<Offer> Catalog(World w,int category=0) => !Enabled(w)? [] :
        Stock.Where(s=>(category==0 || s.Category==category) && w.Items.Find(s.Item) is { CanCreate:true } t
            && (!t.IsEquipment || s.Quality<=Math.Max(1,t.MaxQuality)));
    public static Offer? Find(World w,int id) => Catalog(w).FirstOrDefault(s=>s.Id==id);

    public static bool Buy(Player p,int id,out string result)
    {
        var world=p.World;
        result="This offer is unavailable.";
        if (!Enabled(world) || p.IsBot || p.Session.Player!=p || p.Session.Status!=SessionStatus.InWorld
            || Find(world,id) is not {} o || world.Items.Find(o.Item) is not {} t) return false;
        if (p.Map?.TutorialOwner!=null) { result="Finish the opening tutorial first."; return false; }
        if (!WorldSession.Fits(p.Inventory.Bag,[(t,o.Count)])) { result="Make room in your bag first."; return false; }
        // Offer.Gold is whole gold; the wallet stores a7m raw (× 10 000).
        if (!Wallet.TrySpendGold(p,o.Gold*Pricing.A7m,"local shop "+o.Title)) { result="Not enough local gold."; return false; }
        p.Session.GiveItem(p,t,o.Count,o.Quality);
        p.SaveItems();
        world.Saves.SaveNow(p.Character);
        result=$"{o.Title} delivered for {o.Gold} gold. You have {p.Character.Gold/Pricing.A7m:N0} gold left.";
        return true;
    }
}
