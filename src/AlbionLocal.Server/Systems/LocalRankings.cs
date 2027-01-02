using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Protocol;

namespace AlbionLocal.Server.Systems;

// Personal fame accrues even without guild membership. All-time totals use Character.Fame,
// including progress from before installation. No history is invented for earlier weeks.
public sealed class LocalRankings(World world)
{
    public const int Total=0, Pvp=1, Pve=2, Gathering=3, Crafting=4;
    private int Week => FactionCampaign.Week(new DateTime(world.GameNow,DateTimeKind.Utc));
    public sealed record Row(Guid Id,string Name,long Score,Guid GuildId,string GuildName,
        Guid AllianceId,string AllianceName,string Tag,int Avatar,byte Ring,byte Faction,byte Body);
    private List<Character> _saved=[];
    private TimeSpan _refresh=TimeSpan.MinValue;

    public void Record(Character c,long gain,FameSource source,bool pvp)
    {
        if (gain<=0 || c.Transient) return;
        var goals=c.Goals??=new();
        int week=Week;
        if (goals.Ranking==null)
        {
            var initial=goals.Ranking=new LocalFame{Week=week};
            var log=world.Guilds.Of(c.Id)?.Progress.Logs.GetValueOrDefault(c.Id);
            if (log!=null)
            {
                initial.All[Pvp]=log.All.ElementAtOrDefault(GuildMemberLog.PvpFame);
                initial.All[Pve]=log.All.ElementAtOrDefault(GuildMemberLog.PveFame);
                initial.All[Gathering]=log.All.ElementAtOrDefault(GuildMemberLog.GatheringFame);
                initial.All[Crafting]=log.All.ElementAtOrDefault(GuildMemberLog.CraftingFame);
            }
        }
        var stats=goals.Ranking;
        if (stats.Week!=week)
        {
            stats.Last=stats.Week==week-1?stats.This:new long[5];
            stats.This=new long[5];
            stats.Week=week;
        }
        int index=pvp ? Pvp : source switch {
            FameSource.Kill => Pve, FameSource.Harvest or FameSource.Farm or FameSource.Fishing => Gathering,
            FameSource.Craft => Crafting, _ => -1 };
        stats.This[Total]+=gain;
        if (index>0) {stats.All[index]+=gain; stats.This[index]+=gain;}
    }

    private long Value(Character c,int kind,int frame,int week)
    {
        if (frame==0 && kind==Total) return c.Fame;
        var log=c.Goals?.Ranking;
        if (frame==0)
        {
            if (log!=null) return log.All.ElementAtOrDefault(kind);
            int stat=kind switch {Pvp=>GuildMemberLog.PvpFame,Pve=>GuildMemberLog.PveFame,
                Gathering=>GuildMemberLog.GatheringFame,Crafting=>GuildMemberLog.CraftingFame,_=>-1};
            return world.Guilds.Of(c.Id)?.Progress.Logs.GetValueOrDefault(c.Id)?.All.ElementAtOrDefault(stat)??0;
        }
        if (log==null) return 0;
        int target=week-(frame==2?1:0);
        return (log.Week-target) switch {
            0 => log.This.ElementAtOrDefault(kind), 1 => log.Last.ElementAtOrDefault(kind), _ => 0 };
    }

    public Guid Subject(Player p,int entity) => entity switch {
        1=>world.Guilds.Of(p.Character.Id)?.Id??Guid.Empty,
        2=>world.Alliances.Of(p.Character.Id)?.Id??Guid.Empty,
        _=>p.Character.Id
    };

    /// <summary>All-time character fame, highest first, without a viewer's friend or guild filter.</summary>
    public List<Row> Board(int take = 25)
    {
        if (!world.Config.LocalEconomy) return [];
        RefreshSaved();
        var players = Snapshot();
        int week = Week;
        var results = new List<Row>();
        foreach (var c in players.Values)
        {
            var g = world.Guilds.Of(c.Id);
            var a = world.Alliances.Of(c.Id);
            results.Add(new(c.Id, c.Name, Math.Max(0, Value(c, Total, 0, week)), g?.Id ?? Guid.Empty, g?.Name ?? "",
                a?.Id ?? Guid.Empty, a?.Name ?? "", a?.Tag ?? "", c.Template,
                (byte)Math.Clamp(c.AvatarRing, 0, 255), c.Faction, c.Appearance));
        }
        return [.. results.OrderByDescending(r => r.Score).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id).Take(Math.Clamp(take, 1, 100))];
    }

    /// <summary>Forces the next leaderboard read to reload saved ranking rows (called after bot seeding/wipe/reset).</summary>
    public void Invalidate() => _refresh = TimeSpan.MinValue;

    private void RefreshSaved()
    {
        if (world.Clock.Now < _refresh) return;
        _saved = [.. world.Characters.RankingCharacters().Where(c => !c.Transient)];
        _refresh = world.Clock.Now + TimeSpan.FromSeconds(15);
    }

    private Dictionary<Guid, Character> Snapshot()
    {
        var players = _saved.ToDictionary(c => c.Id);
        foreach (var map in world.Maps.Maps)
        {
            foreach (var p in map.Players.Values)
                if (!p.IsBot && !p.Character.Transient) players[p.Character.Id] = p.Character;
            foreach (var b in map.Bots.Values)
                if (b.IsPersistentBot && !b.Character.Transient) players[b.Character.Id] = b.Character;
        }
        // Overlay unflushed in-memory progression for online-not-visible persistent bots.
        if (world.Bots.Persistent.ActiveMode)
        {
            int week = Week;
            foreach (var e in world.Bots.Persistent.All)
            {
                if (e.Visible is not null || e.PendingFame <= 0) continue;
                if (!players.TryGetValue(e.Record.CharacterId, out var c)) continue;
                var copy = new Character
                {
                    Id = c.Id, Name = c.Name, Fame = c.Fame + e.PendingFame,
                    Template = c.Template, AvatarRing = c.AvatarRing, Faction = c.Faction, Appearance = c.Appearance,
                    Goals = c.Goals is null ? new GoalLog() : new GoalLog { Ranking = c.Goals.Ranking is null ? null : new LocalFame { Week = c.Goals.Ranking.Week, All = [.. c.Goals.Ranking.All], This = [.. c.Goals.Ranking.This], Last = [.. c.Goals.Ranking.Last] } },
                };
                if (e.PendingPvpFame > 0) Record(copy, e.PendingPvpFame, FameSource.Kill, pvp: true);
                if (e.PendingPveFame > 0) Record(copy, e.PendingPveFame, FameSource.Kill, pvp: false);
                if (e.PendingGatheringFame > 0) Record(copy, e.PendingGatheringFame, FameSource.Harvest, pvp: false);
                if (e.PendingCraftingFame > 0) Record(copy, e.PendingCraftingFame, FameSource.Craft, pvp: false);
                players[copy.Id] = copy;
            }
        }
        return players;
    }

    public List<Row> Rows(Player viewer, int kind=0,int frame=0,int entity=0,int filter=0,string? query=null)
    {
        if (!world.Config.LocalEconomy || entity is <0 or >2 || kind is <0 or >4 || frame is <0 or >2) return [];
        // Never load all character inventories once per GUI page. The cached snapshot
        // is overlaid with live characters to reflect newly earned fame immediately.
        RefreshSaved();
        var players = Snapshot();
        var mine=viewer.Character.Id;
        var friends=world.Social.FriendsOf(mine);
        var myGuild=world.Guilds.Of(mine);
        var myAlliance=world.Alliances.Of(mine);
        var results=new Dictionary<Guid,Row>();
        int week=Week;
        foreach (var c in players.Values)
        {
            var g=world.Guilds.Of(c.Id);
            var a=world.Alliances.Of(c.Id);
            if (entity==0 && c.Id!=mine && filter switch {
                1 => !friends.Contains(c.Id), 2 => g==null || g!=myGuild,
                3 => a==null || a!=myAlliance,_=>false}) continue;
            if (entity==1 && g==null || entity==2 && a==null) continue;
            Guid key=entity==1?g!.Id:entity==2?a!.Id:c.Id;
            string name=entity==1?g!.Name:entity==2?a!.Name:c.Name;
            if (!string.IsNullOrWhiteSpace(query) && !name.Contains(query.Trim(),StringComparison.OrdinalIgnoreCase)) continue;
            long score=Math.Max(0,Value(c,kind,frame,week));
            if (results.TryGetValue(key,out var row))
                results[key]=row with {Score=(long)Math.Min(long.MaxValue,(decimal)row.Score+score)};
            else results[key]=new(key,name,score,entity==2?Guid.Empty:g?.Id??Guid.Empty,entity==2?"":g?.Name??"",
                a?.Id??Guid.Empty,a?.Name??"",a?.Tag??"",entity==0?c.Template:0,
                entity==0?(byte)Math.Clamp(c.AvatarRing,0,255):(byte)0,entity==0?c.Faction:(byte)0,entity==0?c.Appearance:(byte)0);
        }
        return [..results.Values.OrderByDescending(r=>r.Score).ThenBy(r=>r.Name,StringComparer.OrdinalIgnoreCase).ThenBy(r=>r.Id)];
    }

    public GetRankingsResponse Page(Player p, GetRankingsRequest r)
    {
        var list=Rows(p,r.op,r.or,r.os,r.ot,r.oq);
        var id=Subject(p,r.os);
        int start=Math.Clamp(r.ou,0,list.Count);
        int take=r.ov<=0 ? 10 : Math.Min(100,r.ov);
        var page=list.Skip(start).Take(take).ToArray();
        return new GetRankingsResponse{
            a3t=r.op,a3u=r.oq??"",a3v=r.or,a3w=r.os,a3x=r.ot,
            a3y=start,a3z=list.Count,a30=world.GameNow,a31=list.FindIndex(i=>i.Id==id)+1,
            a34=[..page.Select(i=>i.Name)],a35=[..page.Select(i=>i.Id)],a36=[..page.Select(i=>i.Avatar)],
            a37=[..page.Select(i=>i.Ring)],a38=[..page.Select(i=>i.Faction)],a39=[..page.Select(i=>i.Body)],
            a4a=[..page.Select(i=>i.GuildName)],a4b=[..page.Select(i=>i.GuildId)],
            a4c=[..page.Select(i=>i.AllianceName)],a4d=[..page.Select(i=>i.Tag)],a4e=[..page.Select(i=>i.AllianceId)],
            a4f=[..page.Select(i=>i.Score)]
        };
    }

    public int Position(Player p,GetRankRequest r)
    {
        var list=Rows(p,r.ok,r.om,r.on,0,r.ol);
        var id=Subject(p,r.on);
        return list.FindIndex(x=>string.IsNullOrWhiteSpace(r.oo)?x.Id==id:x.Name.Equals(r.oo.Trim(),StringComparison.OrdinalIgnoreCase))+1;
    }
}
