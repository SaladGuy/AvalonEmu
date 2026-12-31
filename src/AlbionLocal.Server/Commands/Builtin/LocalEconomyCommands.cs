using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Commands.Builtin;

public static class LocalEconomyCommands
{
    private static Player Require(CommandContext ctx)
    {
        if (!ctx.World.Config.LocalEconomy) throw new CommandError("Local economy is disabled in this profile.");
        return ctx.RequirePlayer();
    }
    [Command("value",Level=AccountLevel.Player,Help="estimated value of the items in your bag")]
    public static void Value(CommandContext ctx)
    {
        var p=Require(ctx);
        ctx.Reply($"Bag estimate  {p.Session.BagEstimate(p):N0} silver. Equipped items excluded.");
    }

    [Command("ranking",Level=AccountLevel.Player,Help="top ten and your position, optionally pve, pvp, gather or craft and week or last")]
    public static void Ranking(CommandContext ctx,string category="total",string period="all")
    {
        var p=Require(ctx);
        int kind=category.ToLowerInvariant() switch { "total"=>0,"pvp"=>1,"pve"=>2,"gather"=>3,"craft"=>4,
            _=>throw new CommandError(".ranking total|pve|pvp|gather|craft [week|last]") };
        int frame=period.ToLowerInvariant() switch { "all"=>0,"week"=>1,"last"=>2,_=>throw new CommandError("Choose all, week or last.") };
        var rows=p.World.Standings.Rows(p,kind,frame);
        int pos=rows.FindIndex(row=>row.Id==p.Character.Id);
        var lines=rows.Take(10).Select((r,n)=>$"#{n+1}  {r.Name}   {r.Score/(decimal)Pricing.A7m:N0} fame");
        ctx.Reply($"{category} / {period}   Your rank {(pos<0?"unranked":(pos+1).ToString())} of {rows.Count}\n"+string.Join("\n",lines));
    }

    [Command("exchange",Level=AccountLevel.Player,Help="local gold rates, buy or sell <gold>, bid or ask <gold> <price>, cancel buy or sell")]
    public static void Exchange(CommandContext ctx,string action="",string? amount=null,long? limit=null)
    {
        var p=Require(ctx);
        var ex=p.World.Exchange;
        action=action.ToLowerInvariant();
        if (action=="")
        {
            ctx.Reply(ex.Describe(p)+"\n.exchange buy 1   /   .exchange sell 1");
            return;
        }
        if (action=="cancel" && amount is "buy" or "sell" && limit==null)
        {
            ctx.Reply(ex.Cancel(p,amount=="buy")?"Order canceled.":"No order on that side.");
            return;
        }
        if (!long.TryParse(amount,out var n) || n<1 || n>LocalExchange.MaxAmount/LocalExchange.Unit)
            throw new CommandError("Enter 1 to 100000 whole gold.");
        long gold=n*LocalExchange.Unit;
        bool buy=action is "buy" or "bid";
        string result;
        if (action is "buy" or "sell" && limit==null)
        {
            if (!ex.Trade(p,buy,gold,ex.Quote(buy,gold).Silver,out result)) throw new CommandError(result);
        }
        else if (action is "bid" or "ask" && limit is >=1 and <=5000000)
        {
            if (!ex.Place(p,buy,gold,limit.Value*LocalExchange.Unit,out result)) throw new CommandError(result);
        }
        else throw new CommandError(".exchange buy|sell <gold>   or   .exchange bid|ask <gold> <silver per gold>");
        ctx.Reply(result);
    }

    [Command("shop",Level=AccountLevel.Player,Help="browse the local gold store or use .shop buy <number>")]
    public static void Shop(CommandContext ctx,string action="",int? number=null)
    {
        var p=Require(ctx);
        if (!LocalStore.Enabled(p.World)) throw new CommandError("The local shop is disabled.");
        if (action=="buy" && number.HasValue)
        {
            if (!LocalStore.Buy(p,number.Value,out var result)) throw new CommandError(result);
            ctx.Reply(result);
            return;
        }
        if (action!="" && action!="list") throw new CommandError("Use .shop to browse or .shop buy <number>.");
        var catalog=LocalStore.Catalog(p.World).Select(o=>$"{o.Id}  {o.Title}  /  {o.Gold} gold");
        ctx.Reply($"Local store   {p.Character.Gold/Pricing.A7m:N0} gold   /   .shop buy <number>\n"+string.Join("\n",catalog));
    }
}
