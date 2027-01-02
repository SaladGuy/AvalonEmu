using System.Globalization;
using System.Numerics;
using AlbionLocal.Photon;
using AlbionLocal.Server.Content;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Network;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Systems;

namespace AlbionLocal.Server.Bots;

/// <summary>Runtime state for one persistent roster bot in the central registry.</summary>
public sealed class PersistentBotEntry
{
    public required PersistentBotRecord Record { get; set; }

    public string Name { get; set; } = "";

    public string LastCluster { get; set; } = "";

    /// <summary>Whether this bot is within Bots:Persistent:Count and eligible to come online.</summary>
    public bool Active { get; set; }

    /// <summary>Whether this bot is currently inside its scheduled online session.</summary>
    public bool LogicalOnline { get; set; }

    /// <summary>The live Player on a map, in transit or in a party; null when offline or online-not-visible.</summary>
    public Player? Visible { get; set; }

    /// <summary>True while travelling between clusters.</summary>
    public bool InTransit { get; set; }

    /// <summary>Deferred logout deadline when a session ends while in combat.</summary>
    public TimeSpan? CombatGraceUntil { get; set; }

    /// <summary>Deferred logout deadline when a session ends while recruited in a human's party.</summary>
    public TimeSpan? PartyGraceUntil { get; set; }

    /// <summary>World ticks when this bot was last placed on a map.</summary>
    public long LastShownTicks { get; set; }

    /// <summary>Whether metadata in <see cref="Record"/> changed since the last database write.</summary>
    public bool RecordDirty { get; set; }

    public bool NeedsGearUpgrade { get; set; }

    public long TotalFame { get; set; }

    public long PendingFame { get; set; }

    public long PendingSilver { get; set; }

    public long PendingPvpFame { get; set; }

    public long PendingPveFame { get; set; }

    public long PendingGatheringFame { get; set; }

    public long PendingCraftingFame { get; set; }

    public BotKind Kind => (BotKind)Record.Kind;
}

/// <summary>
/// Manages persistent roster bots: initial account/character seeding, central lifecycle registry (preventing duplicate
/// spawns across maps, travel and party recruitment), per-bot daily schedules, online/offline presence notifications,
/// batched saving, and safe wipe/reset operations. Touched only under <see cref="World.Sync"/> except where noted.
/// </summary>
public sealed class PersistentBots(World world, BotManager bots)
{
    private const int SeedBatchSize = 200;
    private const int MaxScheduleTransitionsPerTick = 20;
    private static readonly TimeSpan ScheduleCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CombatGrace = TimeSpan.FromMinutes(2);

    private readonly Dictionary<Guid, PersistentBotEntry> _byId = [];
    private readonly Dictionary<string, PersistentBotEntry> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, PersistentBotEntry> _byRoster = [];
    private readonly Dictionary<BotKind, List<PersistentBotEntry>> _byKind = new()
    {
        [BotKind.City] = [],
        [BotKind.Gatherer] = [],
        [BotKind.Fighter] = [],
    };

    private TimeZoneInfo? _timeZone;
    private TimeSpan _nextScheduleCheck = TimeSpan.MinValue;
    private TimeSpan _nextRecordFlush = TimeSpan.MinValue;
    private int _seed = 1;
    private bool _suspended;
    private bool _blocking;
    private bool _initialized;

    private BotOptions Options => bots.Options;

    private IPersistentBotRepository? Repo => world.Characters as IPersistentBotRepository;

    /// <summary>True when persistent mode is configured, bots are enabled, and not suspended or mid-wipe.</summary>
    public bool ActiveMode => Options.Mode == BotMode.Persistent && bots.Enabled && !_suspended && !_blocking;

    /// <summary>True when persistent mode is configured (even if bots are temporarily toggled off).</summary>
    public bool Configured => Options.Mode == BotMode.Persistent;

    public bool Suspended => _suspended;

    private PersistentBotProgression? _progression;

    public PersistentBotProgression Progression => _progression ??= new PersistentBotProgression(world, this);

    public int TotalCount => _byId.Count;

    public int ActiveCount => _byId.Values.Count(e => e.Active);

    public int OnlineCount { get; private set; }

    public int VisibleCount { get; private set; }

    public IReadOnlyCollection<PersistentBotEntry> All => _byId.Values;

    // ---- O(1) registry lookups ----

    public PersistentBotEntry? Find(Guid id) => _byId.GetValueOrDefault(id);

    public PersistentBotEntry? FindByName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : _byName.GetValueOrDefault(name.Trim());

    public Player? FindVisible(Guid id) => _byId.TryGetValue(id, out var e) ? e.Visible : null;

    public bool IsBotName(string name) => _byName.ContainsKey(name);

    public bool IsBotId(Guid id) => _byId.ContainsKey(id);

    /// <summary>Whether <paramref name="id"/> is a persistent bot that is currently logically online.</summary>
    public bool IsOnline(Guid id) => ActiveMode && _byId.TryGetValue(id, out var e) && e.LogicalOnline;

    public PersistentBotEntry? FindOnline(Guid id) =>
        ActiveMode && _byId.TryGetValue(id, out var e) && e.LogicalOnline ? e : null;

    public PersistentBotEntry? FindOnlineByName(string? name) =>
        ActiveMode && !string.IsNullOrWhiteSpace(name) && _byName.TryGetValue(name.Trim(), out var e) && e.LogicalOnline ? e : null;

    // ---- startup seeding ----

    /// <summary>
    /// Loads existing persistent bots from the database and, when in persistent mode (or when <paramref name="forceCreate"/>
    /// is set), creates any missing bots up to Bots:Persistent:Count. Runs at startup before the world loop begins.
    /// </summary>
    public int EnsureSeeded(bool forceCreate = false, bool freshGuids = false)
    {
        if (Repo is not { } repo)
        {
            if (Options.Mode == BotMode.Persistent)
                throw new InvalidOperationException("Bots:Mode Persistent requires a repository that implements IPersistentBotRepository.");
            return 0;
        }

        ResolveTimeZone();
        var state = repo.LoadPersistentBotState();
        _suspended = state?.Suspended ?? false;
        _seed = state?.Seed ?? Options.RosterSeed;

        ClearRegistry();
        var existing = repo.LoadPersistentBots();
        foreach (var rec in existing) AddToRegistry(rec);

        if (!forceCreate && (Options.Mode != BotMode.Persistent || !Options.Enabled))
        {
            _initialized = true;
            return 0;
        }

        if (_suspended && !forceCreate)
        {
            Log.Info("bots", "persistent bots are suspended (run 'bot create' to recreate them)");
            _initialized = true;
            return 0;
        }

        if (forceCreate && _suspended)
        {
            _suspended = false;
            _seed = Options.RosterSeed;
            repo.SavePersistentBotState(new PersistentBotState(_seed, Suspended: false));
        }

        if (state is not null && state.Seed != Options.RosterSeed && existing.Count > 0 && !forceCreate)
            Log.Warn("bots", $"Bots:Roster:Seed ({Options.RosterSeed}) differs from stored persistent bot seed ({state.Seed}); keeping existing {existing.Count} bot(s)");

        var roster = bots.Roster ?? throw new InvalidOperationException("Bots:Mode Persistent requires Bots:Roster:Enabled true.");
        var target = Math.Min(Options.PersistentCount, roster.All.Count);
        var created = 0;

        if (_byId.Count < target)
        {
            var takenNames = new HashSet<string>(world.Characters.Names().Select(n => n.Name), StringComparer.OrdinalIgnoreCase);
            var takenIds = new HashSet<Guid>(world.Characters.Names().Select(n => n.Id));
            var selectedIndices = SelectRosterIndices(roster.All.Count, target);
            var batch = new List<(Account, Character, PersistentBotRecord)>(SeedBatchSize);
            var defaultCluster = PickDefaultCluster();
            var now = DateTime.UtcNow;

            foreach (var idx in selectedIndices)
            {
                if (_byId.Count + batch.Count + created >= target) break;
                if (_byRoster.ContainsKey(idx)) continue;
                var identity = roster.All[idx];
                var item = BuildNewPersistentBot(identity, takenNames, takenIds, defaultCluster, now, freshGuids);
                if (item is null) continue;
                takenNames.Add(item.Value.Character.Name);
                takenIds.Add(item.Value.Character.Id);
                batch.Add(item.Value);
                if (batch.Count >= SeedBatchSize)
                {
                    created += CommitSeedBatch(repo, batch);
                    batch.Clear();
                }
            }
            if (batch.Count > 0) created += CommitSeedBatch(repo, batch);
            if (state is null || forceCreate)
                repo.SavePersistentBotState(new PersistentBotState(_seed, Suspended: false));
        }

        ApplyActiveFlags(target);
        InitializeScheduleSilently();
        _initialized = true;
        if (created > 0 || _byId.Count > 0)
            Log.Info("bots", $"persistent bots ready: {_byId.Count} stored ({created} newly created), {ActiveCount} active, {OnlineCount} scheduled online");
        return created;
    }

    private int CommitSeedBatch(IPersistentBotRepository repo, List<(Account Account, Character Character, PersistentBotRecord Record)> batch)
    {
        var n = repo.CreatePersistentBots(batch);
        foreach (var (_, _, rec) in batch)
        {
            AddToRegistry(rec);
            world.Social.ClearNoRow(rec.CharacterId);
        }
        return n;
    }

    private (Account Account, Character Character, PersistentBotRecord Record)? BuildNewPersistentBot(
        BotIdentity identity, HashSet<string> takenNames, HashSet<Guid> takenIds, string defaultCluster, DateTime now, bool freshGuids)
    {
        var name = identity.Name;
        if (takenNames.Contains(name))
        {
            name = BotNames.Next(bots.Settings, new Random(identity.LookSeed ^ 0x51a7), n => takenNames.Contains(n) || bots.Settings.ReservedNames.Contains(n), 200);
            if (name is null) return null;
        }

        var charId = !freshGuids && !takenIds.Contains(identity.Id) ? identity.Id : Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var loginName = $"@bot-{charId:N}";
        var account = new Account(accountId, AccountLevel.Player)
        {
            Name = loginName,
            DisplayName = loginName,
            Created = now,
            IsBot = true,
        };

        // Persistent bots start at low tier (T1-T2) and progress upward.
        var startTier = 1 + (Math.Abs(identity.LookSeed) % 2);
        var role = RoleOf(identity.Kind);
        var lookRng = identity.LookRandom();
        var looks = world.GameData?.Looks ?? CharacterLooks.None;
        var bodyTemplate = lookRng.NextDouble() < Options.FemaleShare ? 1 : 0;
        int[] custom = [], clothes = [];
        byte avatar = 0;
        if (Options.Look == BotLook.Presets && looks.Presets.Where(p => p.Template == bodyTemplate).ToList() is { Count: > 0 } presets)
        {
            var preset = presets[lookRng.Next(presets.Count)];
            (custom, clothes, avatar) = ([.. preset.Customization], [.. preset.Clothes], preset.Avatar);
        }
        else if (looks.Items.GetValueOrDefault(bodyTemplate) is { } items)
        {
            custom = [.. items.Select(i => i.FreeMeshes.Length == 0 ? 0 : i.FreeMeshes[lookRng.Next(i.FreeMeshes.Length)])];
            clothes = [.. items.Select(i => i.Colors == 0 ? 0 : lookRng.Next(i.Colors))];
            avatar = bots.Settings.Avatars.Count > 0 ? (byte)bots.Settings.Avatars[lookRng.Next(bots.Settings.Avatars.Count)] : (byte)0;
        }

        string? resource = null;
        if (identity.Kind == BotKind.Gatherer)
        {
            string[] resources = ["WOOD", "ROCK", "ORE", "FIBER", "HIDE"];
            resource = resources[Math.Abs(identity.GearSeed) % resources.Length];
        }

        var character = new Character
        {
            Id = charId,
            Account = accountId,
            Name = name,
            IsBotAccount = true,
            Transient = false,
            Template = avatar,
            Appearance = (byte)bodyTemplate,
            Customization = custom,
            Clothes = clothes,
            Cluster = defaultCluster,
            Created = now,
            Flag = role == BotRole.Patrol ? Pvp.Red : Pvp.Blue,
            Progression = world.GameData?.Board?.FairStart(),
        };

        // Generate starting low-tier gear and save into Character.Equipment / Character.Inventory.
        var gearRng = identity.GearRandom(role, startTier, resource);
        var gear = bots.Factory.Gear(role, startTier, gearRng, resource);
        var session = WorldSession.ForBot(world);
        var inv = new Inventory(character.EquipmentContainer, character.InventoryContainer);
        foreach (var item in gear)
        {
            var slotIndex = Array.IndexOf(Inventory.SlotNames, item.Slot);
            if (slotIndex >= 0) inv.Equipment.Put(slotIndex, session.NewBotItem(item, quality: 1));
        }
        if (role == BotRole.Gatherer && bots.Factory.GathererWeapon(startTier, gearRng) is { } weapon && inv.Bag.FreeSlot() is var free and >= 0)
            inv.Bag.Put(free, session.NewBotItem(weapon, quality: 1));
        inv.SaveTo(character, id => world.Spells?.Name(id));

        var record = new PersistentBotRecord(
            CharacterId: charId,
            AccountId: accountId,
            Name: name,
            Cluster: defaultCluster,
            RosterIndex: identity.Index,
            Kind: (int)identity.Kind,
            Tier: startTier,
            LookSeed: identity.LookSeed,
            GearSeed: identity.GearSeed,
            Resource: resource,
            PatrolPart: 0,
            Elite: false,
            HomeCity: null,
            LastLogin: 0,
            RespawnAt: 0,
            PlayerKills: 0,
            Deaths: 0,
            Knockdowns: 0);

        return (account, character, record);
    }

    /// <summary>Selects <paramref name="target"/> indices evenly spread across 0..<paramref name="rosterSize"/>-1.</summary>
    private static List<int> SelectRosterIndices(int rosterSize, int target)
    {
        if (target >= rosterSize) return [.. Enumerable.Range(0, rosterSize)];
        var result = new List<int>(target);
        var seen = new HashSet<int>();
        for (var i = 0; i < target; i++)
        {
            var idx = (int)((long)i * rosterSize / target);
            while (seen.Contains(idx)) idx = (idx + 1) % rosterSize;
            seen.Add(idx);
            result.Add(idx);
        }
        result.Sort();
        return result;
    }

    private string PickDefaultCluster()
    {
        if (world.Clusters?.WorldIfLoaded is { } info)
        {
            var start = info.Clusters.FirstOrDefault(c => c.Type.StartsWith("PLAYERCITY_", StringComparison.Ordinal) && !c.Type.Contains("PORTALCITY", StringComparison.Ordinal));
            if (start is not null) return start.Id;
            var any = info.Clusters.FirstOrDefault();
            if (any is not null) return any.Id;
        }
        return "0000";
    }

    private static BotRole RoleOf(BotKind kind) => kind switch
    {
        BotKind.City => BotRole.City,
        BotKind.Gatherer => BotRole.Gatherer,
        _ => BotRole.Patrol,
    };

    private void AddToRegistry(PersistentBotRecord rec)
    {
        var entry = new PersistentBotEntry
        {
            Record = rec,
            Name = rec.Name,
            LastCluster = rec.Cluster,
        };
        _byId[rec.CharacterId] = entry;
        _byName[rec.Name] = entry;
        _byRoster[rec.RosterIndex] = entry;
        if (_byKind.TryGetValue(entry.Kind, out var list)) list.Add(entry);
    }

    private void ClearRegistry()
    {
        _byId.Clear();
        _byName.Clear();
        _byRoster.Clear();
        foreach (var list in _byKind.Values) list.Clear();
        OnlineCount = 0;
        VisibleCount = 0;
    }

    private void ApplyActiveFlags(int target)
    {
        var ordered = _byId.Values.OrderBy(e => e.Record.RosterIndex).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Active = i < target;
    }

    // ---- scheduling & presence ----

    private void ResolveTimeZone()
    {
        try { _timeZone = TimeZoneInfo.FindSystemTimeZoneById(Options.PersistentScheduleTimeZone); }
        catch
        {
            Log.Warn("bots", $"Bots:Persistent:Schedule:TimeZone '{Options.PersistentScheduleTimeZone}' not found; falling back to UTC{Options.ScheduleUtcOffsetHours:+0.#;-0.#;+0}");
            _timeZone = null;
        }
    }

    /// <summary>Converts a UTC instant to the configured schedule local time.</summary>
    public DateTime ToScheduleLocal(DateTime utc)
    {
        var u = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return _timeZone is not null ? TimeZoneInfo.ConvertTimeFromUtc(u, _timeZone) : u.AddHours(Options.ScheduleUtcOffsetHours);
    }

    /// <summary>Determines whether roster index <paramref name="rosterIndex"/> is scheduled online at <paramref name="utcNow"/>.</summary>
    public bool ShouldBeOnlineAt(int rosterIndex, DateTime utcNow)
    {
        if (!Options.PersistentScheduleEnabled) return true;
        var local = ToScheduleLocal(utcNow);
        var today = local.Date;
        var minutesToday = (local - today).TotalMinutes;
        if (InSessionsForDate(rosterIndex, today, minutesToday)) return true;
        // Check yesterday's sessions that crossed midnight into today.
        var yesterday = today.AddDays(-1);
        return InSessionsForDate(rosterIndex, yesterday, minutesToday + 1440.0);
    }

    private bool InSessionsForDate(int rosterIndex, DateTime localDate, double minutesSinceMidnight)
    {
        var sessions = Math.Clamp(Options.PersistentSessionsPerDay, 1, 6);
        var (minLen, maxLen) = Options.PersistentSessionMinutes;
        var rng = new Random(ScheduleHash(_seed, rosterIndex, localDate.Year, localDate.Month, localDate.Day));
        for (var s = 0; s < sessions; s++)
        {
            var start = PickWeightedStartMinute(rng);
            var len = minLen + rng.NextDouble() * Math.Max(0, maxLen - minLen);
            if (minutesSinceMidnight >= start && minutesSinceMidnight < start + len) return true;
        }
        return false;
    }

    /// <summary>
    /// Picks a session start minute in [0, 1440), weighted toward afternoon and evening (16:00-23:00 local)
    /// while keeping some activity overnight so roughly 40-60% are online in the evening and 15-25% overnight.
    /// </summary>
    private static double PickWeightedStartMinute(Random rng)
    {
        // Hourly weights for hours 0..23 (evening peak 16-22, quieter 01-07).
        ReadOnlySpan<int> weights = [2, 1, 1, 1, 1, 1, 2, 2, 3, 4, 4, 5, 5, 6, 7, 8, 10, 12, 13, 13, 11, 8, 5, 3];
        var total = 0;
        for (var i = 0; i < weights.Length; i++) total += weights[i];
        var roll = rng.Next(total);
        var hour = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            roll -= weights[i];
            if (roll < 0) { hour = i; break; }
        }
        return hour * 60.0 + rng.NextDouble() * 60.0;
    }

    private static int ScheduleHash(int seed, int rosterIndex, int year, int month, int day)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)seed) * 16777619u;
            h = (h ^ (uint)rosterIndex) * 16777619u;
            h = (h ^ (uint)year) * 16777619u;
            h = (h ^ (uint)month) * 16777619u;
            h = (h ^ (uint)day) * 16777619u;
            return (int)(h & 0x7fffffff);
        }
    }

    private void InitializeScheduleSilently()
    {
        OnlineCount = 0;
        var utc = bots.Time;
        var cap = Options.PersistentMaxOnline > 0 ? Options.PersistentMaxOnline : int.MaxValue;
        foreach (var e in _byId.Values.OrderBy(x => x.Record.RosterIndex))
        {
            var on = e.Active && ActiveMode && OnlineCount < cap && ShouldBeOnlineAt(e.Record.RosterIndex, utc);
            e.LogicalOnline = on;
            if (on) OnlineCount++;
        }
        _nextScheduleCheck = world.Clock.Now + ScheduleCheckInterval;
        _nextRecordFlush = world.Clock.Now + TimeSpan.FromSeconds(Options.PersistentSaveSeconds);
    }

    /// <summary>Called on each world tick from <see cref="BotManager.Update"/>.</summary>
    public void Update(TimeSpan now)
    {
        if (!_initialized || !ActiveMode || _byId.Count == 0) return;

        if (now >= _nextScheduleCheck)
        {
            _nextScheduleCheck = now + ScheduleCheckInterval;
            StepSchedule(now);
        }

        this.Progression.Update(now);

        if (now >= _nextRecordFlush)
        {
            _nextRecordFlush = now + TimeSpan.FromSeconds(Options.PersistentSaveSeconds);
            FlushDirtyRecords();
        }
    }

    private void StepSchedule(TimeSpan now)
    {
        var utc = bots.Time;
        var cap = Options.PersistentMaxOnline > 0 ? Options.PersistentMaxOnline : int.MaxValue;
        var transitions = 0;

        foreach (var e in _byId.Values)
        {
            if (transitions >= MaxScheduleTransitionsPerTick) break;

            var wantOnline = e.Active && ShouldBeOnlineAt(e.Record.RosterIndex, utc);

            if (wantOnline && !e.LogicalOnline)
            {
                if (OnlineCount >= cap) continue;
                TransitionOnline(e);
                transitions++;
            }
            else if (!wantOnline && e.LogicalOnline)
            {
                if (TryTransitionOffline(e, now)) transitions++;
            }
            else if (wantOnline && e.LogicalOnline)
            {
                e.CombatGraceUntil = null;
                e.PartyGraceUntil = null;
            }
        }
    }

    private void TransitionOnline(PersistentBotEntry e)
    {
        e.LogicalOnline = true;
        e.CombatGraceUntil = null;
        e.PartyGraceUntil = null;
        OnlineCount++;
        e.Record = e.Record with { LastLogin = world.GameNow };
        e.RecordDirty = true;
        world.Social.BotOnline(e.Record.CharacterId, e.Name);
        world.Social.ProcessPendingBotRequests(e.Record.CharacterId);
        world.Guilds.BotOnline(e.Record.CharacterId);
    }

    private bool TryTransitionOffline(PersistentBotEntry e, TimeSpan now)
    {
        if (e.Visible is { } live)
        {
            // Defer logout while fighting (up to CombatGrace).
            if (live.Bot is { Fight.Active: true })
            {
                e.CombatGraceUntil ??= now + CombatGrace;
                if (now < e.CombatGraceUntil) return false;
            }

            // Defer logout while recruited in a human's party (up to PartyGraceMinutes).
            if (live.IsCompanion && world.Parties.Of(live.Character.Id) is not null)
            {
                var grace = TimeSpan.FromMinutes(Options.PersistentPartyGraceMinutes);
                if (grace > TimeSpan.Zero)
                {
                    e.PartyGraceUntil ??= now + grace;
                    if (now < e.PartyGraceUntil) return false;
                }
            }

            // Remove from map (saving character state).
            if (live.Map is not null)
                bots.Despawn(live, "scheduled logout", BotRefill.Arrival);
            else if (e.InTransit)
                bots.DropTravellerFor(live.Character.Id, "scheduled logout");
        }

        e.LogicalOnline = false;
        e.CombatGraceUntil = null;
        e.PartyGraceUntil = null;
        if (OnlineCount > 0) OnlineCount--;

        world.Social.BotOffline(e.Record.CharacterId, e.Name, world.GameNow);
        world.Guilds.BotOffline(e.Record.CharacterId);
        return true;
    }

    /// <summary>Called when bots are toggled off at runtime (.bot off).</summary>
    public void OnDisabled()
    {
        foreach (var e in _byId.Values)
        {
            if (!e.LogicalOnline) continue;
            e.LogicalOnline = false;
            world.Social.BotOffline(e.Record.CharacterId, e.Name, world.GameNow);
            world.Guilds.BotOffline(e.Record.CharacterId);
        }
        OnlineCount = 0;
        FlushDirtyRecords();
    }

    // ---- slot selection, spawning and despawning ----

    /// <summary>
    /// Picks an eligible, logically online, non-visible persistent bot for a map slot of <paramref name="role"/>.
    /// Prefers bots already in <paramref name="cluster"/>, then nearest tier, then least recently shown.
    /// Returns null if none are available (slot stays empty; no temporary filler is created).
    /// </summary>
    public PersistentBotEntry? PickForSlot(BotRole role, string zone, int mapTier, string cluster, int? keepRosterIndex, int? exceptRosterIndex)
    {
        if (!ActiveMode || BotRoster.KindOf(role) is not { } kind) return null;
        var nowTicks = world.GameNow;

        if (keepRosterIndex is { } keep && _byRoster.TryGetValue(keep, out var kept)
            && IsEligibleForSlot(kept, kind, nowTicks))
            return kept;

        var candidates = _byKind[kind];
        PersistentBotEntry? best = null;
        PersistentBotEntry? fallback = null;
        var bestScore = long.MaxValue;
        var targetTier = mapTier > 0 ? mapTier : 4;

        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            if (!IsEligibleForSlot(e, kind, nowTicks)) continue;
            if (exceptRosterIndex is { } ex && e.Record.RosterIndex == ex)
            {
                fallback = e;
                continue;
            }
            var sameCluster = string.Equals(e.LastCluster, cluster, StringComparison.Ordinal) ? 0L : 1L;
            var tierDiff = (long)Math.Abs(e.Record.Tier - targetTier);
            // Primary: same cluster, secondary: nearest tier, tertiary: least recently shown.
            var score = (sameCluster << 48) | (tierDiff << 40) | ((e.LastShownTicks / TimeSpan.TicksPerSecond) & 0xFFFFFFFFFFL);
            if (score < bestScore)
            {
                bestScore = score;
                best = e;
            }
        }
        return best ?? fallback;
    }

    private static bool IsEligibleForSlot(PersistentBotEntry e, BotKind kind, long nowTicks) =>
        e.Active && e.LogicalOnline && e.Visible is null && !e.InTransit && e.Kind == kind && e.Record.RespawnAt <= nowTicks;

    /// <summary>Loads the saved character for <paramref name="entry"/> and places it on <paramref name="map"/>.</summary>
    public Player? SpawnPersistent(
        PersistentBotEntry entry, Map map, BotRole role, Vector2 at, float facing, BotSlot? slot,
        BotPoi? poi, GatherProfile? profile, BotGroup? group, PatrolPart part)
    {
        if (!ActiveMode || entry.Visible is not null || entry.InTransit) return null;

        var character = world.Saves.Load(entry.Record.CharacterId);
        if (character is null)
        {
            Log.Warn("bots", $"persistent bot '{entry.Name}' ({entry.Record.CharacterId}) missing from database; skipping spawn");
            return null;
        }

        character.IsBotAccount = true;
        // Apply any unflushed background progression deltas directly onto the loaded character.
        if (entry.PendingFame > 0 || entry.PendingSilver > 0)
        {
            character.Fame += entry.PendingFame;
            character.Silver += entry.PendingSilver;
            if (entry.PendingPvpFame > 0) world.Standings.Record(character, entry.PendingPvpFame, FameSource.Kill, pvp: true);
            if (entry.PendingPveFame > 0) world.Standings.Record(character, entry.PendingPveFame, FameSource.Kill, pvp: false);
            if (entry.PendingGatheringFame > 0) world.Standings.Record(character, entry.PendingGatheringFame, FameSource.Harvest, pvp: false);
            if (entry.PendingCraftingFame > 0) world.Standings.Record(character, entry.PendingCraftingFame, FameSource.Craft, pvp: false);
            entry.TotalFame = character.Fame;
            entry.PendingFame = entry.PendingSilver = entry.PendingPvpFame = entry.PendingPveFame = entry.PendingGatheringFame = entry.PendingCraftingFame = 0;
            world.Saves.MarkChanged(character);
        }
        // Re-equip after lethal death (empty weapon/armor) or upgrade gear after leveling up to a higher tier.
        var missingGear = character.Equipment[0] is null && character.Equipment[2] is null && character.Equipment[3] is null;
        if (missingGear || entry.NeedsGearUpgrade)
        {
            ReequipCharacter(character, entry.Record);
            entry.NeedsGearUpgrade = false;
            world.Saves.MarkChanged(character);
        }
        character.Cluster = map.Cluster;
        character.PositionX = at.X;
        character.PositionY = at.Y;
        character.Direction = facing;
        character.Flag = role == BotRole.Gatherer ? bots.GathererFlagOf(map) : (BotManager.Patrols(role) ? Pvp.Red : Pvp.Blue);

        var session = WorldSession.ForBot(world);
        var inventory = session.LoadBotInventory(character);

        // If a gatherer was saved with its weapon equipped, track Armed state accurately.
        var armed = false;
        if (role == BotRole.Gatherer && inventory.Equipment[0] is { } mainHand)
            armed = !IsGatheringTool(mainHand);

        var now = world.Clock.Now;
        var id = world.ObjectIds.Next();
        var tier = entry.Record.Tier;
        if (role == BotRole.Gatherer && profile is null && (profile = bots.ProfileFor(map, tier, entry.Record.Resource)) is null)
            return null;

        IBotBrain brain = role switch
        {
            BotRole.Gatherer => new GathererBrain(bots, profile!, (int)Math.Round(Options.GathererNodes.Min + bots.Random.NextDouble() * (Options.GathererNodes.Max - Options.GathererNodes.Min))),
            BotRole.Patrol or BotRole.Drifter => new PatrolBrain(bots, group!),
            _ => new CityBrain(bots),
        };

        var stay = now + TimeSpan.FromMinutes(Options.StayMinutes.Min + bots.Random.NextDouble() * (Options.StayMinutes.Max - Options.StayMinutes.Min));
        if (group is not null && slot is not null)
        {
            if (group.StayUntil == TimeSpan.MaxValue) group.StayUntil = stay;
            stay = group.StayUntil;
        }

        var info = new BotInfo
        {
            Role = role,
            Tier = tier,
            PersonaId = slot?.PersonaId ?? $"persistent:{entry.Record.RosterIndex}",
            Brain = brain,
            Avatar = (byte)Math.Clamp(character.Template, 0, 255),
            Home = at,
            Slot = slot,
            SpawnedAt = now,
            StayUntil = slot is null ? TimeSpan.MaxValue : stay,
            Group = group,
            Elite = entry.Record.Elite,
            Part = part,
            Armed = armed,
            NextThink = now + TimeSpan.FromSeconds(bots.Random.NextDouble() * Options.ThinkSeconds.Max),
            Identity = entry.Record.RosterIndex,
        };
        if (role == BotRole.Gatherer && slot is not null)
            (info.HomeCity, info.TripUntil) = (entry.Record.HomeCity ?? bots.HomeCityOf(map.Cluster), now + TimeSpan.FromMinutes(Options.GathererTripMinutes));

        var bot = new Player(session, world, id, character, inventory, bots.GearProgression())
        {
            Bot = info,
            Facing = facing,
            MoveStamp = world.GameNow,
        };
        session.AttachBot(bot);
        group?.Members.Add(bot);
        Flagging.Arrive(bot, Pvp.RulesOf(world, map));
        map.AddBot(bot);
        if (character.Mounted) Mounts.Restore(bot);
        bot.RecalculateStats(world.GameNow);

        entry.Visible = bot;
        entry.LastCluster = map.Cluster;
        entry.LastShownTicks = world.GameNow;
        VisibleCount++;

        bots.RegisterPersistentSpawn(bot, slot, entry.Record.RosterIndex, poi, now);
        return bot;
    }

    private bool IsGatheringTool(Item item) =>
        bots.Settings.Tools.Values.Any(t => Enumerable.Range(1, 8).Any(tier => t.Replace("{t}", tier.ToString(CultureInfo.InvariantCulture)) == item.Template.Name));

    /// <summary>Snapshots a live persistent bot's position, played time and inventory into its Character before saving.</summary>
    public void RefreshCharacter(Player bot)
    {
        if (!bot.IsPersistentBot) return;
        bot.StorePlayedTime();
        if (bot.Map is { } map)
        {
            bot.Character.Cluster = map.Cluster;
            var pos = bot.PositionAt(bots.Time);
            bot.Character.PositionX = pos.X;
            bot.Character.PositionY = pos.Y;
            bot.Character.Direction = bot.Facing;
        }
        bot.Inventory.SaveTo(bot.Character, id => world.Spells?.Name(id));
    }

    public void OnTravelDepart(Player bot)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        RefreshCharacter(bot);
        e.InTransit = true;
    }

    public void OnCompanionMoved(Player bot, string cluster)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        e.LastCluster = cluster;
        e.LastShownTicks = world.GameNow;
    }

    public void OnTravelArrive(Player bot, string cluster)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        e.InTransit = false;
        e.LastCluster = cluster;
        e.LastShownTicks = world.GameNow;
    }

    public void OnTravelDrop(Player bot)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        e.InTransit = false;
        RefreshCharacter(bot);
        bot.StopPlayedTime();
        bot.Character.LastLeftAt = world.GameNow;
        world.Saves.SaveNow(bot.Character);
        if (e.Visible == bot)
        {
            e.Visible = null;
            if (VisibleCount > 0) VisibleCount--;
        }
    }

    public void OnDespawn(Player bot, string why, BotRefill refill)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        RefreshCharacter(bot);
        bot.StopPlayedTime();
        bot.Character.LastLeftAt = world.GameNow;
        e.LastCluster = bot.Character.Cluster;
        if (refill == BotRefill.Respawn)
        {
            var wait = Options.RespawnSeconds.Min + bots.Random.NextDouble() * (Options.RespawnSeconds.Max - Options.RespawnSeconds.Min);
            e.Record = e.Record with { RespawnAt = world.GameNow + (long)(wait * TimeSpan.TicksPerSecond) };
            e.RecordDirty = true;
        }
        world.Saves.SaveNow(bot.Character);
        if (e.Visible == bot)
        {
            e.Visible = null;
            if (VisibleCount > 0) VisibleCount--;
        }
    }

    /// <summary>Saves every visible persistent bot, traveller and dirty metadata row on server shutdown.</summary>
    public void SaveAllOnShutdown()
    {
        foreach (var e in _byId.Values)
        {
            if (e.Visible is { } live)
            {
                RefreshCharacter(live);
                live.StopPlayedTime();
                live.Character.LastLeftAt = world.GameNow;
                world.Saves.MarkUrgent(live.Character);
            }
        }
        FlushDirtyRecords();
    }

    public int SaveAllNow()
    {
        var saved = 0;
        foreach (var e in _byId.Values)
        {
            if (e.Visible is { } live)
            {
                RefreshCharacter(live);
                world.Saves.SaveNow(live.Character);
                saved++;
            }
        }
        FlushDirtyRecords();
        return saved;
    }

    /// <summary>Records a persistent bot's death or knockdown and sets a respawn cooldown on lethal death.</summary>
    public void OnDefeated(Player bot, bool lethal)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        if (lethal)
        {
            var respawnTicks = world.GameNow + TimeSpan.FromSeconds(60).Ticks;
            e.Record = e.Record with { Deaths = e.Record.Deaths + 1, RespawnAt = respawnTicks };
        }
        else
        {
            e.Record = e.Record with { Knockdowns = e.Record.Knockdowns + 1 };
        }
        e.RecordDirty = true;
    }

    /// <summary>Records a persistent bot killing a human player.</summary>
    public void OnPlayerKill(Player bot, bool knockdown)
    {
        if (!bot.IsPersistentBot || !_byId.TryGetValue(bot.Character.Id, out var e)) return;
        if (!knockdown)
        {
            e.Record = e.Record with { PlayerKills = e.Record.PlayerKills + 1 };
            e.RecordDirty = true;
        }
    }

    private void ReequipCharacter(Character c, PersistentBotRecord rec)
    {
        var tier = Math.Clamp(rec.Tier, 1, 8);
        var role = RoleOf((BotKind)rec.Kind);
        var rng = new Random(rec.GearSeed ^ (tier * 397));
        var kit = bots.Factory.Gear(role, tier, rng, rec.Resource, null, (PatrolPart)rec.PatrolPart);
        var session = WorldSession.ForBot(world);
        var inv = new Inventory(c.EquipmentContainer, c.InventoryContainer);
        foreach (var item in kit)
        {
            var slotIndex = Array.IndexOf(Inventory.SlotNames, item.Slot);
            if (slotIndex >= 0) inv.Equipment.Put(slotIndex, session.NewBotItem(item, quality: 1));
        }
        if (role == BotRole.Gatherer && bots.Factory.GathererWeapon(tier, rng) is { } weapon && inv.Bag.FreeSlot() is var free and >= 0)
            inv.Bag.Put(free, session.NewBotItem(weapon, quality: 1));
        inv.SaveTo(c, id => world.Spells?.Name(id));
        // Deduct a modest regear silver cost down to 0 (never blocks respawning).
        var regearCost = tier * 500L * 10_000L;
        c.Silver = Math.Max(0, c.Silver - Math.Min(c.Silver, regearCost));
    }

    private void FlushDirtyRecords()
    {
        if (Repo is not { } repo) return;
        var dirty = _byId.Values.Where(e => e.RecordDirty).ToList();
        if (dirty.Count > 0)
        {
            repo.UpdatePersistentBots([.. dirty.Select(e => e.Record)]);
            foreach (var e in dirty) e.RecordDirty = false;
        }

        var deltas = new List<PersistentBotProgressDelta>();
        foreach (var e in _byId.Values)
        {
            if (e.Visible is not null || (e.PendingFame == 0 && e.PendingSilver == 0)) continue;
            deltas.Add(new PersistentBotProgressDelta(e.Record.CharacterId, e.PendingFame, e.PendingSilver,
                e.PendingPvpFame, e.PendingPveFame, e.PendingGatheringFame, e.PendingCraftingFame));
            e.PendingFame = e.PendingSilver = e.PendingPvpFame = e.PendingPveFame = e.PendingGatheringFame = e.PendingCraftingFame = 0;
        }
        if (deltas.Count > 0)
        {
            var week = FactionCampaign.Week(new DateTime(world.GameNow, DateTimeKind.Utc));
            repo.ApplyPersistentBotProgress(deltas, week);
        }
    }

    // ---- wipe, create, reset and status ----

    public PersistentBotWipePreview PreviewWipe() =>
        Repo?.PreviewPersistentBotWipe() ?? new PersistentBotWipePreview(0, 0, 0, 0, 0);

    /// <summary>
    /// Safely wipes every persistent bot account and character in both Simulated and Persistent modes.
    /// Takes a consistent database backup before deleting anything.
    /// </summary>
    public (PersistentBotWipeResult Result, string? BackupPath) Wipe(bool suspend = true, bool takeBackup = true)
    {
        if (Repo is not { } repo)
            throw new InvalidOperationException("This repository does not support persistent bots.");

        string? backupPath = null;
        if (takeBackup && !string.Equals(repo.DatabasePath, ":memory:", StringComparison.OrdinalIgnoreCase) && File.Exists(repo.DatabasePath))
        {
            var dir = Path.Combine(Path.GetDirectoryName(repo.DatabasePath)!, "backups");
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            backupPath = Path.Combine(dir, $"pre-bot-wipe-{stamp}.db");
            for (var n = 2; File.Exists(backupPath); n++)
                backupPath = Path.Combine(dir, $"pre-bot-wipe-{stamp}-{n}.db");
            repo.BackupTo(backupPath);
        }

        _blocking = true;
        try
        {
            // Despawn all live persistent bots and travellers without loot drops.
            bots.ClearPersistentForWipe();

            var idsToDrop = _byId.Keys.ToList();
            world.Saves.DropPending(idsToDrop);
            // Wait for any in-flight writer transaction so no stale snapshot can write after deletion.
            world.Saves.Flush();

            var result = repo.WipePersistentBots(suspend);
            if (suspend) _suspended = true;

            foreach (var id in result.CharacterIds)
            {
                world.Social.CharacterDeleted(id);
                world.Guilds.CharacterDeleted(id);
                world.Islands.CharacterDeleted(id);
                world.RealEstates.CharacterDeleted(id);
            }

            ClearRegistry();
            bots.LoadNames();
            return (result, backupPath);
        }
        finally
        {
            _blocking = false;
        }
    }

    /// <summary>Clears suspension and creates the configured persistent bot population with fresh Guids.</summary>
    public int Create()
    {
        var created = EnsureSeeded(forceCreate: true, freshGuids: true);
        bots.LoadNames();
        return created;
    }

    /// <summary>Wipes all persistent bots and immediately recreates a fresh population.</summary>
    public (PersistentBotWipeResult Wiped, int Created, string? BackupPath) ResetAll()
    {
        var (wiped, backup) = Wipe(suspend: false, takeBackup: true);
        var created = Create();
        return (wiped, created, backup);
    }

    /// <summary>Deletes and recreates a single persistent bot by name.</summary>
    public string ResetOne(string name)
    {
        if (Repo is not { } repo)
            throw new InvalidOperationException("This repository does not support persistent bots.");
        var entry = FindByName(name) ?? throw new InvalidOperationException($"No persistent bot named '{name}'.");
        var rosterIndex = entry.Record.RosterIndex;
        var oldId = entry.Record.CharacterId;

        if (entry.Visible is { } live)
        {
            if (live.Map is not null) bots.DespawnWithoutLoot(live, "bot reset");
            else if (entry.InTransit) bots.DropTravellerFor(oldId, "bot reset");
        }
        if (entry.LogicalOnline)
        {
            entry.LogicalOnline = false;
            if (OnlineCount > 0) OnlineCount--;
            world.Social.BotOffline(oldId, entry.Name, world.GameNow);
            world.Guilds.BotOffline(oldId);
        }

        world.Saves.DropPending([oldId]);
        world.Saves.Flush();
        repo.DeletePersistentBot(oldId);
        world.Social.CharacterDeleted(oldId);
        world.Guilds.CharacterDeleted(oldId);
        world.Islands.CharacterDeleted(oldId);
        world.RealEstates.CharacterDeleted(oldId);

        _byId.Remove(oldId);
        _byName.Remove(entry.Name);
        _byRoster.Remove(rosterIndex);
        _byKind[entry.Kind].Remove(entry);

        var roster = bots.Roster ?? throw new InvalidOperationException("Bots:Roster:Enabled is false.");
        var identity = roster.All[rosterIndex];
        var takenNames = new HashSet<string>(world.Characters.Names().Select(n => n.Name), StringComparer.OrdinalIgnoreCase);
        var takenIds = new HashSet<Guid>(world.Characters.Names().Select(n => n.Id));
        var fresh = BuildNewPersistentBot(identity, takenNames, takenIds, PickDefaultCluster(), DateTime.UtcNow, freshGuids: true)
            ?? throw new InvalidOperationException("Could not find a free name for the recreated bot.");
        repo.CreatePersistentBots([fresh]);
        AddToRegistry(fresh.Record);
        world.Social.ClearNoRow(fresh.Record.CharacterId);
        ApplyActiveFlags(Math.Min(Options.PersistentCount, roster.All.Count));
        if (ActiveMode && _byId.TryGetValue(fresh.Record.CharacterId, out var created) && created.Active && ShouldBeOnlineAt(rosterIndex, bots.Time))
            TransitionOnline(created);
        bots.LoadNames();
        return fresh.Record.Name;
    }

    public string StatusSummary()
    {
        var state = _suspended ? "suspended" : ActiveMode ? "active" : Configured ? "configured (bots off)" : "dormant (Simulated mode)";
        return $"mode: {Options.Mode}, state: {state}, stored: {TotalCount}, active: {ActiveCount}, scheduled online: {OnlineCount}, visible on maps: {VisibleCount}";
    }

    public string StatusOf(string name)
    {
        var e = FindByName(name) ?? throw new InvalidOperationException($"No persistent bot named '{name}'.");
        var state = e.Visible is not null ? (e.InTransit ? "travelling" : $"visible on {e.Visible.Map?.Cluster ?? "?"}")
            : e.LogicalOnline ? "online (not visible)"
            : e.Active ? "offline" : "inactive (above count)";
        var guild = world.Guilds.Of(e.Record.CharacterId)?.Name ?? "none";
        return $"'{e.Name}' (roster #{e.Record.RosterIndex}, {e.Kind}, T{e.Record.Tier}, id {e.Record.CharacterId}): {state}, last cluster {e.LastCluster}, guild: {guild}, kills/deaths/kd: {e.Record.PlayerKills}/{e.Record.Deaths}/{e.Record.Knockdowns}";
    }
}
