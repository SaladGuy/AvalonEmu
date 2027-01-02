using AlbionLocal.Photon;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Bots;

/// <summary>
/// Background and live progression for persistent bots: earns fame and silver over time while logically online,
/// feeds guild XP/fame and leaderboards, levels bots from T1-T2 up through T8, and triggers gear upgrades.
/// Touched only under <see cref="World.Sync"/>.
/// </summary>
public sealed class PersistentBotProgression(World world, PersistentBots persistent)
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(60);

    /// <summary>Cumulative displayed fame thresholds (converted to a7m via * 10_000) to reach each tier 2..8.</summary>
    public static readonly long[] TierFameThresholds =
    [
        0,                  // index 0 (unused)
        0,                  // T1
        0,                  // T2 (starting tier)
        5_000L * 10_000,    // T3
        25_000L * 10_000,   // T4
        100_000L * 10_000,  // T5
        350_000L * 10_000,  // T6
        1_000_000L * 10_000,// T7
        3_000_000L * 10_000,// T8
    ];

    private TimeSpan _nextTick = TimeSpan.Zero;

    public static int TierForFame(long fameA7m)
    {
        for (var t = 8; t >= 2; t--)
            if (fameA7m >= TierFameThresholds[t]) return t;
        return 2;
    }

    /// <summary>Called from <see cref="PersistentBots.Update"/>; simulates 1 minute of activity for online persistent bots.</summary>
    public void Update(TimeSpan now)
    {
        if (!persistent.ActiveMode) return;
        if (_nextTick == TimeSpan.Zero)
        {
            _nextTick = now + TickInterval;
            return;
        }
        if (now < _nextTick) return;
        _nextTick = now + TickInterval;
        SimulateMinute();
    }

    /// <summary>Runs one 60-second progression tick across all logically online persistent bots.</summary>
    public void SimulateMinute()
    {
        var factor = world.Config.Bots.PersistentProgressionFameFactor;
        if (factor <= 0) return;

        foreach (var e in persistent.All)
        {
            if (!e.Active || !e.LogicalOnline) continue;

            var tier = Math.Clamp(e.Record.Tier, 1, 8);
            var (baseFame, baseSilver, source) = e.Kind switch
            {
                BotKind.Gatherer => (2.0 * tier * tier, 15.0 * tier, FameSource.Harvest),
                BotKind.Fighter => (3.0 * tier * tier, 25.0 * tier, FameSource.Kill),
                _ => (1.5 * tier * tier, 20.0 * tier, FameSource.Craft),
            };

            // If a gatherer is visibly active on a map, real ShowStep handles its gathering rewards.
            if (e.Kind == BotKind.Gatherer && e.Visible is not null) continue;

            var fameA7m = (long)Math.Round(baseFame * 10_000 * world.Rates.Fame * factor, MidpointRounding.AwayFromZero);
            var silverA7m = (long)Math.Round(baseSilver * 10_000 * world.Rates.Silver * factor, MidpointRounding.AwayFromZero);
            if (fameA7m <= 0 && silverA7m <= 0) continue;

            AwardProgress(e, fameA7m, silverA7m, source, pvp: false);
        }
    }

    /// <summary>Awards real gathering fame and silver when a visible persistent gatherer completes a harvest step.</summary>
    public void OnGatherStep(Player bot, int resourceTier)
    {
        if (!bot.IsPersistentBot || persistent.Find(bot.Character.Id) is not { } e) return;
        var factor = world.Config.Bots.PersistentProgressionFameFactor;
        if (factor <= 0) return;
        var t = Math.Clamp(resourceTier, 1, 8);
        var fameA7m = (long)Math.Round(3.0 * t * t * 10_000 * world.Rates.Fame * factor, MidpointRounding.AwayFromZero);
        var silverA7m = (long)Math.Round(10.0 * t * 10_000 * world.Rates.Silver * factor, MidpointRounding.AwayFromZero);
        AwardProgress(e, fameA7m, silverA7m, FameSource.Harvest, pvp: false);
    }

    /// <summary>Awards a bonus share of PvE fame to a recruited persistent bot companion without reducing the human's share.</summary>
    public void OnPartyPveFame(Player bot, long humanGainA7m)
    {
        if (!bot.IsPersistentBot || humanGainA7m <= 0 || persistent.Find(bot.Character.Id) is not { } e) return;
        var factor = world.Config.Bots.PersistentProgressionFameFactor;
        var share = (long)Math.Round(humanGainA7m * Math.Clamp(factor, 0.1, 1.0), MidpointRounding.AwayFromZero);
        if (share <= 0) return;
        AwardProgress(e, share, 0, FameSource.Kill, pvp: false);
    }

    /// <summary>
    /// Applies fame and silver to a persistent bot (whether visible on a map or online-not-visible),
    /// feeds guild XP/fame and leaderboards, and checks for tier advancement.
    /// </summary>
    public void AwardProgress(PersistentBotEntry e, long fameA7m, long silverA7m, FameSource source, bool pvp)
    {
        if (fameA7m <= 0 && silverA7m <= 0) return;

        if (e.Visible is { } live)
        {
            if (fameA7m > 0)
            {
                live.Character.Fame += fameA7m;
                e.TotalFame = live.Character.Fame;
                world.Standings.Record(live.Character, fameA7m, source, pvp);
                world.Guilds.OnFame(live, fameA7m);
                world.GuildGoals.OnBotFame(live.Character.Id, fameA7m, source, pvp);
            }
            if (silverA7m > 0) live.Character.Silver += silverA7m;
            world.Saves.MarkChanged(live.Character);
        }
        else
        {
            e.PendingFame += fameA7m;
            e.PendingSilver += silverA7m;
            e.TotalFame += fameA7m;
            if (fameA7m > 0)
            {
                if (pvp) e.PendingPvpFame += fameA7m;
                else if (source == FameSource.Kill) e.PendingPveFame += fameA7m;
                else if (source is FameSource.Harvest or FameSource.Farm or FameSource.Fishing) e.PendingGatheringFame += fameA7m;
                else if (source == FameSource.Craft) e.PendingCraftingFame += fameA7m;
                world.Guilds.OnFameById(e.Record.CharacterId, fameA7m);
                world.GuildGoals.OnBotFame(e.Record.CharacterId, fameA7m, source, pvp);
            }
        }

        // Check tier progression (T1/T2 -> T3 -> ... -> T8).
        var earnedTier = TierForFame(e.TotalFame);
        if (earnedTier > e.Record.Tier)
        {
            e.Record = e.Record with { Tier = earnedTier };
            e.RecordDirty = true;
            e.NeedsGearUpgrade = true;
            Log.Info("bots", $"persistent bot '{e.Name}' leveled up to T{earnedTier} (fame {e.TotalFame / 10_000:N0})");
        }
    }
}
