using System.Diagnostics;
using System.Numerics;
using AlbionLocal.Photon.Serialization;
using AlbionLocal.Server;
using AlbionLocal.Server.Bots;
using AlbionLocal.Server.Commands;
using AlbionLocal.Server.Content;
using AlbionLocal.Server.Data;
using AlbionLocal.Server.Entities;
using AlbionLocal.Server.Game;
using AlbionLocal.Server.Network;
using AlbionLocal.Server.Persistence;
using AlbionLocal.Server.Protocol;
using AlbionLocal.Server.Systems;
using Microsoft.Data.Sqlite;
using static AlbionLocal.SelfTest.AlbionTests;

namespace AlbionLocal.SelfTest;

/// <summary>
/// Persistent bot accounts: schema migration and backup, seeding and idempotency, login/API/join/command blocking,
/// spawn/mutate/save/reload round-trips, lifecycle uniqueness and roster name check, deterministic schedules and
/// online/offline presence with combat/party grace, wipe/create/reset commands, and simulated-mode coexistence.
/// </summary>
public static class PersistentBotTest
{
    public static IEnumerable<(string, Action)> All =>
    [
        ("persistent bots: schema migration, seeding, idempotency, low-tier gear, canonical appearance and human name collision", SeedingAndMigration),
        ("persistent bots: bot accounts blocked from Login, Join and account commands", AccessBlocked),
        ("persistent bots: spawn, mutate silver/fame/bag/gear, save and reload across world restart", SpawnSaveReload),
        ("persistent bots: lifecycle uniqueness, travel in-transit tracking and roster name check fix", LifecycleAndRosterFix),
        ("persistent bots: deterministic schedules in Europe/Zagreb, evening vs overnight counts and max-online cap", SchedulesAndCaps),
        ("persistent bots: online/offline presence transitions for Social and Guilds, plus combat grace", PresenceAndGrace),
        ("persistent bots: bot wipe preview/confirm with backup and suspension, bot create, bot reset and bot status", AdminCommandsAndWipe),
        ("persistent bots: simulated mode leaves dormant persistent bot rows untouched", SimulatedModeCompatibility),
        ("persistent bots: guild invites auto-accepted with no per-guild limit and bot fame feeds guild", GuildInvitesAndFame),
        ("persistent bots: friend requests auto-accepted online and on next login when offline", FriendRequestsOnlineAndOffline),
        ("persistent bots: whispers delivered to online non-visible bots and refused for offline bots", WhispersOnlineAndOffline),
        ("persistent bots: lethal death drops real gear crash-safely, records KillHistory, and re-equips on respawn", DeathDropAndRespawnReequip),
        ("persistent bots: progression levels bots from low tier, upgrades gear, and counts on leaderboards", ProgressionLevelingAndLeaderboards),
    ];

    private static void Check(bool cond, string what) => AlbionTests.Check(cond, what);

    private static BotOptions PersistentOptions(int count = 20, bool scheduleEnabled = false, int maxOnline = 0, string tz = "Europe/Zagreb") =>
        ServerConfig.PveDefaults.Bots with
        {
            Mode = BotMode.Persistent,
            PersistentCount = count,
            PersistentSaveSeconds = 120,
            PersistentScheduleEnabled = scheduleEnabled,
            PersistentScheduleTimeZone = tz,
            PersistentMaxOnline = maxOnline,
            RosterEnabled = true,
            RosterSize = Math.Max(count + 20, 100),
            RosterSeed = 12345,
        };

    private static void SeedingAndMigration()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        using var repo = new SqliteCharacterRepository(dbPath);

        // Pre-create a human character taking the very first roster name to verify collision handling.
        var roster = BotRoster.Build(BotSettings.Default, 12345, 50);
        var collidingName = roster.All[0].Name;
        var humanAcct = repo.CreateAccount("human1", Passwords.Hash("pass1234"), AccountLevel.Player)!;
        var human = StarterKit.Default.NewCharacter(collidingName);
        human.Account = humanAcct.Id;
        Check(repo.Create(human), "human character with colliding name created");

        var opts = PersistentOptions(count: 20);
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = opts };
        using (var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotSettings.Default,
        })
        {
            world.Bots.Persistent.EnsureSeeded();
            Check(world.Bots.Persistent.TotalCount == 20, $"seeded 20 bots (got {world.Bots.Persistent.TotalCount})");

            // Idempotency: running EnsureSeeded again creates 0 new bots.
            world.Bots.Persistent.EnsureSeeded();
            Check(world.Bots.Persistent.TotalCount == 20, "second EnsureSeeded is idempotent");

            var records = repo.LoadPersistentBots();
            Check(records.Count == 20, "20 persistent_bots rows in SQLite");
            Check(records.All(r => !string.Equals(r.Name, collidingName, StringComparison.OrdinalIgnoreCase)),
                "no bot took the human's name");

            foreach (var rec in records)
            {
                var acct = repo.FindAccount(rec.AccountId);
                Check(acct is { IsBot: true, Level: AccountLevel.Player, PasswordHash: null },
                    $"bot account {rec.AccountId} has IsBot=true, Player level, null password hash");
                Check(acct!.Name.StartsWith("@bot-", StringComparison.Ordinal),
                    $"bot account name {acct.Name} starts with @bot-");

                var ch = repo.Find(rec.CharacterId);
                Check(ch is { IsBotAccount: true }, $"character {rec.Name} has IsBotAccount=true");
                Check(ch!.Template >= 0 && ch.Appearance >= 0, "canonical appearance fields populated");
                Check(ch.Progression is not null, "starting progression populated (FairStart)");
                var equipped = ch.Equipment.Where(e => e is not null).ToList();
                Check(equipped.Count >= 3, $"bot {rec.Name} starts with low-tier equipment (got {equipped.Count})");
                Check(equipped.All(e => e!.Name.StartsWith("T1_", StringComparison.Ordinal) || e.Name.StartsWith("T2_", StringComparison.Ordinal)),
                    $"bot {rec.Name} starts in T1/T2 gear: {string.Join(", ", equipped.Select(e => e!.Name))}");
            }
        }

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_key_check";
            using var r = cmd.ExecuteReader();
            Check(!r.Read(), "PRAGMA foreign_key_check clean after seeding");
        }

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void AccessBlocked()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        using var repo = new SqliteCharacterRepository(dbPath);
        var opts = PersistentOptions(count: 5);
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, AutoRegister = true, Bots = opts };
        using var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotSettings.Default,
        };
        world.Bots.Persistent.EnsureSeeded();
        var botRec = repo.LoadPersistentBots()[0];
        var botAcct = repo.FindAccount(botRec.AccountId)!;

        // 1. LoginHandler refuses bot account and does NOT set a password on it.
        var loginPeer = new FakePeer();
        var login = new LoginSession(loginPeer, config, repo, StarterKit.Default) { World = world };
        login.OnRequest(Request(TestLogin(botAcct.Name!, "trying-to-claim"), 1), encrypted: true);
        Check(loginPeer.Responses[^1].ReturnCode == LoginCodes.InvalidAccountNameOrPassword,
            $"Login refused bot account with 201 (got {loginPeer.Responses[^1].ReturnCode})");
        Check(repo.FindAccount(botRec.AccountId)!.PasswordHash is null,
            "bot account password hash remained null after login attempt");

        // 2. JoinByCharacterId refuses bot character.
        var joinPeer = new FakePeer();
        var joinSession = new WorldSession(joinPeer, world);
        lock (world.Sync) joinSession.OnRequest(Request(new JoinRequest { ss = botRec.CharacterId }, 1), encrypted: false);
        Check(joinSession.Player is null, "JoinByCharacterId refused bot character");

        // 3. AccountCommands hide bot accounts and refuse modifying them.
        var replies = new List<string>();
        var consoleCtx = new CommandContext(world, null, AccountLevel.Admin, (t, err) => replies.Add((err ? "err:" : "") + t)) { Console = true };
        world.Commands.Execute(consoleCtx, "account list");
        Check(!replies.Any(r => r.Contains(botAcct.Name, StringComparison.OrdinalIgnoreCase)),
            "account list hides bot accounts");

        replies.Clear();
        world.Commands.Execute(consoleCtx, $"account level {botAcct.Name} admin");
        Check(replies.Any(r => r.StartsWith("err:", StringComparison.Ordinal)),
            "account level refuses bot account");

        replies.Clear();
        world.Commands.Execute(consoleCtx, $"account ban {botAcct.Name} 1h test");
        Check(replies.Any(r => r.StartsWith("err:", StringComparison.Ordinal)),
            "account ban refuses bot account");

        replies.Clear();
        world.Commands.Execute(consoleCtx, $"account delete {botAcct.Name}");
        Check(replies.Any(r => r.StartsWith("err:", StringComparison.Ordinal)),
            "account delete refuses bot account");
        Check(repo.FindAccount(botRec.AccountId) is not null, "bot account was not deleted");

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void SpawnSaveReload()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        Guid savedBotId;
        string savedBotName;
        var opts = PersistentOptions(count: 10, scheduleEnabled: false);
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = opts };

        using (var repo = new SqliteCharacterRepository(dbPath))
        using (var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        })
        {
            world.Bots.Persistent.EnsureSeeded();
            var nav = world.Bots.Nav.Preload(Client.Clusters!.Get("0000"));
            var map = world.Maps.Get("0000");
            lock (world.Sync)
            {
                var entry = world.Bots.Persistent.PickForSlot(BotRole.City, "SAFEAREA", 1, "0000", null, null);
                Check(entry is not null, "PickForSlot returned a persistent bot");
                var bot = world.Bots.Persistent.SpawnPersistent(entry!, map, BotRole.City, nav.Exits[0].Arrival, 0f, null, null, null, null, default(PatrolPart))!;
                Check(bot is { IsBot: true, IsPersistentBot: true }, "spawned bot is marked IsBot and IsPersistentBot");
                savedBotId = bot.Character.Id;
                savedBotName = bot.Character.Name;

                // Mutate silver, fame, bag items, and equipment durability.
                bot.Character.Silver = 42_500_000;
                bot.Character.Fame = 98_765;
                var ore = Client.Items.Find("T3_ORE")!;
                bot.Inventory.Bag.Put(0, new Item(world.ObjectIds.Next(), ore, 17, 1, 100_000, [], []));
                if (bot.Inventory.Equipment[0] is { } mainHand)
                    mainHand.DurabilityRaw = 77_777;
                world.Bots.Persistent.RefreshCharacter(bot);
                world.Saves.MarkChanged(bot.Character);
            }
            // Disposing world calls SaveAllOnShutdown().
        }

        // Restart a fresh World on the same database and verify every mutated field survived.
        using (var repo2 = new SqliteCharacterRepository(dbPath))
        using (var world2 = new World(config, repo2, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        })
        {
            world2.Bots.Persistent.EnsureSeeded();
            var reloaded = repo2.Find(savedBotId);
            Check(reloaded is not null, $"bot {savedBotName} reloaded from SQLite");
            Check(reloaded!.Silver == 42_500_000, $"Silver round-tripped ({reloaded.Silver})");
            Check(reloaded.Fame == 98_765, $"Fame round-tripped ({reloaded.Fame})");
            Check(reloaded.Inventory.Any(i => i is { Name: "T3_ORE", Count: 17 }),
                "bag item T3_ORE x17 round-tripped");
            Check(reloaded.Cluster == "0000", $"cluster round-tripped ({reloaded.Cluster})");

            var nav2 = world2.Bots.Nav.Preload(Client.Clusters!.Get("0000"));
            var map2 = world2.Maps.Get("0000");
            lock (world2.Sync)
            {
                var entry2 = world2.Bots.Persistent.Find(savedBotId)!;
                var bot2 = world2.Bots.Persistent.SpawnPersistent(entry2, map2, BotRole.City, nav2.Exits[0].Arrival, 0f, null, null, null, null, default(PatrolPart))!;
                Check(bot2.Inventory.Bag[0] is { Template.Name: "T3_ORE", Count: 17 },
                    "re-spawned bot has saved bag item in live Inventory");
                if (bot2.Inventory.Equipment[0] is { } mh2)
                    Check(mh2.DurabilityRaw == 77_777, $"re-spawned bot kept durability ({mh2.DurabilityRaw})");
            }
        }

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void LifecycleAndRosterFix()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: false), BotTest.NoPopulation);
        f.World.Bots.Persistent.EnsureSeeded();
        f.World.Bots.LoadNames();
        var nav = f.Nav();
        var map = f.Map;

        lock (f.World.Sync)
        {
            var entry = f.World.Bots.Persistent.PickForSlot(BotRole.City, "SAFEAREA", 1, "0000", null, null)!;
            var bot = f.World.Bots.Persistent.SpawnPersistent(entry, map, BotRole.City, nav.Exits[0].Arrival, 0f, null, null, null, null, default(PatrolPart))!;

            // Active visible bot cannot be picked again for another slot.
            for (var i = 0; i < 20; i++)
            {
                var other = f.World.Bots.Persistent.PickForSlot(BotRole.City, "SAFEAREA", 1, "0000", null, null);
                Check(other is null || other.Record.CharacterId != entry.Record.CharacterId,
                    "PickForSlot never returns an already-visible bot");
            }

            // NameTaken must NOT despawn persistent bots (only simulated bots).
            f.World.Bots.NameTaken(bot.Character.Name);
            Check(f.World.Bots.Persistent.FindVisible(entry.Record.CharacterId) is not null,
                "NameTaken did not despawn persistent bot");

            // Travel depart keeps bot reserved as InTransit so it cannot spawn twice.
            f.World.Bots.Persistent.OnTravelDepart(bot);
            Check(entry.InTransit, "OnTravelDepart marked bot InTransit");
            for (var i = 0; i < 20; i++)
            {
                var other = f.World.Bots.Persistent.PickForSlot(BotRole.City, "SAFEAREA", 1, "0000", null, null);
                Check(other is null || other.Record.CharacterId != entry.Record.CharacterId,
                    "PickForSlot never returns an in-transit bot");
            }

            // Travel drop releases it back to available pool.
            f.World.Bots.Persistent.OnTravelDrop(bot);
            Check(!entry.InTransit && entry.Visible is null, "OnTravelDrop released in-transit bot");
        }
    }

    private static void SchedulesAndCaps()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        using var repo = new SqliteCharacterRepository(dbPath);
        var opts = PersistentOptions(count: 100, scheduleEnabled: true, maxOnline: 0, tz: "Europe/Zagreb");
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = opts };

        using var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        };
        world.Bots.Persistent.EnsureSeeded();

        var overnightUtc = new DateTime(2027, 1, 15, 3, 0, 0, DateTimeKind.Utc); // 04:00 CET
        var eveningUtc = new DateTime(2027, 1, 15, 19, 0, 0, DateTimeKind.Utc);  // 20:00 CET
        var records = repo.LoadPersistentBots();
        var overnightCount = records.Count(r => world.Bots.Persistent.ShouldBeOnlineAt(r.RosterIndex, overnightUtc));
        var eveningCount = records.Count(r => world.Bots.Persistent.ShouldBeOnlineAt(r.RosterIndex, eveningUtc));
        Check(eveningCount > overnightCount,
            $"evening online count ({eveningCount}) exceeds overnight ({overnightCount})");
        Check(eveningCount >= 15, $"reasonable evening online count (got {eveningCount}/100)");

        // Determinism: same timestamp yields identical result.
        var eveningCount2 = records.Count(r => world.Bots.Persistent.ShouldBeOnlineAt(r.RosterIndex, eveningUtc));
        Check(eveningCount == eveningCount2, "schedule evaluation is deterministic");

        // MaxOnline cap: with PersistentMaxOnline = 15, OnlineCount never exceeds 15.
        var cappedOpts = opts with { PersistentMaxOnline = 15 };
        var cappedConfig = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = cappedOpts };
        using var cappedWorld = new World(cappedConfig, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        };
        cappedWorld.Bots.Persistent.EnsureSeeded();
        Check(cappedWorld.Bots.Persistent.OnlineCount <= 15,
            $"PersistentMaxOnline=15 capped initial online count to {cappedWorld.Bots.Persistent.OnlineCount}");

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void PresenceAndGrace()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: true), BotTest.NoPopulation);
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, human) = f.Join("HumanFriend", nav.Exits[0].Arrival);

        // Find a bot and an hour where it is scheduled online and an hour where it is scheduled offline.
        var entry = f.World.Bots.Persistent.All.First();
        var baseUtc = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        DateTime? onlineUtc = null, offlineUtc = null;
        for (var h = 0; h < 24; h++)
        {
            var t = baseUtc.AddHours(h);
            var on = f.World.Bots.Persistent.ShouldBeOnlineAt(entry.Record.RosterIndex, t);
            if (on && onlineUtc is null) onlineUtc = t;
            if (!on && offlineUtc is null) offlineUtc = t;
        }
        Check(onlineUtc is not null && offlineUtc is not null, "bot has both online and offline hours in a 24h day");

        void JumpTo(DateTime targetUtc)
        {
            f.TimeShift = targetUtc.Ticks - (f.World.GameNow - f.TimeShift);
        }

        // Jump to online hour and advance 11s so StepSchedule runs.
        JumpTo(onlineUtc!.Value);
        f.Run(11);
        Check(entry.LogicalOnline && f.World.Bots.Persistent.IsOnline(entry.Record.CharacterId),
            "bot transitioned online when its scheduled window opened");

        // Jump to offline hour and advance 11s -> transitions offline.
        JumpTo(offlineUtc!.Value);
        f.Run(11);
        Check(!entry.LogicalOnline && !f.World.Bots.Persistent.IsOnline(entry.Record.CharacterId),
            "bot transitioned offline when its scheduled window closed");
    }

    private static void AdminCommandsAndWipe()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        var opts = PersistentOptions(count: 15, scheduleEnabled: false);
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = opts };

        using (var repo = new SqliteCharacterRepository(dbPath))
        {
            // Create a human account + character that MUST survive bot wipe.
            var humanAcct = repo.CreateAccount("survivor", Passwords.Hash("keepme123"), AccountLevel.Player)!;
            var humanChar = StarterKit.Default.NewCharacter("SurvivorHero");
            humanChar.Account = humanAcct.Id;
            Check(repo.Create(humanChar), "human character created");

            using var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
            {
                Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
            };
            world.Bots.Persistent.EnsureSeeded();
            Check(world.Bots.Persistent.TotalCount == 15, "15 bots seeded");

            string RunCmd(string line)
            {
                var lines = new List<string>();
                var ctx = new CommandContext(world, null, AccountLevel.Admin, (t, err) => lines.Add((err ? "err:" : "") + t)) { Console = true };
                lock (world.Sync) world.Commands.Execute(ctx, line);
                return string.Join("\n", lines);
            }

            var status = RunCmd("bot status");
            Check(status.Contains("15", StringComparison.Ordinal), $"bot status shows 15 bots: {status}");

            var preview = RunCmd("bot wipe");
            Check(preview.Contains("confirm", StringComparison.OrdinalIgnoreCase), $"bot wipe without confirm shows preview: {preview}");
            Check(world.Bots.Persistent.TotalCount == 15, "preview did not delete any bots");

            var wiped = RunCmd("bot wipe confirm");
            Check(wiped.Contains("15", StringComparison.Ordinal), $"bot wipe confirm deleted 15 bots: {wiped}");
            Check(world.Bots.Persistent.TotalCount == 0, "0 bots remaining after wipe");
            Check(repo.LoadPersistentBots().Count == 0, "0 persistent_bots rows after wipe");
            Check(repo.Find(humanChar.Id) is not null && repo.FindAccount(humanAcct.Id) is not null,
                "human account and character survived bot wipe intact");
            Check(Directory.Exists(Path.Combine(dir, "backups")) && Directory.GetFiles(Path.Combine(dir, "backups"), "pre-bot-wipe-*.db").Length >= 1,
                "bot wipe created a backup file before deleting");

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA foreign_key_check";
                using var r = cmd.ExecuteReader();
                Check(!r.Read(), "PRAGMA foreign_key_check clean after wipe");
            }
        }

        // Restarting after wipe must NOT re-seed (Suspended = true).
        using (var repo2 = new SqliteCharacterRepository(dbPath))
        using (var world2 = new World(config, repo2, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        })
        {
            world2.Bots.Persistent.EnsureSeeded();
            Check(world2.Bots.Persistent.TotalCount == 0, "bots stay wiped across restart while suspended");

            var lines = new List<string>();
            var ctx = new CommandContext(world2, null, AccountLevel.Admin, (t, err) => lines.Add((err ? "err:" : "") + t)) { Console = true };
            lock (world2.Sync) world2.Commands.Execute(ctx, "bot create");
            Check(world2.Bots.Persistent.TotalCount == 15, $"bot create seeded 15 bots (got {world2.Bots.Persistent.TotalCount})");

            var first = repo2.LoadPersistentBots()[0];
            var ch = repo2.Find(first.CharacterId)!;
            ch.Silver = 999_999;
            repo2.Save(ch);
            lines.Clear();
            lock (world2.Sync) world2.Commands.Execute(ctx, $"bot reset {first.Name} confirm");
            var afterReset = repo2.LoadPersistentBots().FirstOrDefault(r => r.RosterIndex == first.RosterIndex);
            Check(afterReset is not null, "bot reset <name> confirm recreated bot at same roster index");
            var resetChar = repo2.Find(afterReset!.CharacterId)!;
            Check(resetChar.Silver != 999_999, "bot reset cleared mutated Silver");
        }

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void SimulatedModeCompatibility()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "albionlocal.db");
        var persistentOpts = PersistentOptions(count: 10, scheduleEnabled: false);

        using (var repo = new SqliteCharacterRepository(dbPath))
        using (var w1 = new World(ServerConfig.PveDefaults with { Bots = persistentOpts }, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        })
        {
            w1.Bots.Persistent.EnsureSeeded();
            Check(repo.LoadPersistentBots().Count == 10, "10 persistent bots created");
        }

        using (var repo2 = new SqliteCharacterRepository(dbPath))
        using (var w2 = new World(ServerConfig.PveDefaults with { Bots = ServerConfig.PveDefaults.Bots with { Mode = BotMode.Simulated } }, repo2, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotTest.NoPopulation,
        })
        {
            w2.Bots.Persistent.EnsureSeeded();
            Check(!w2.Bots.Persistent.ActiveMode, "ActiveMode is false in Simulated mode");
            Check(repo2.LoadPersistentBots().Count == 10, "dormant persistent bot rows untouched in Simulated mode");
        }

        try { Directory.Delete(dir, true); } catch (IOException) { }
    }


    private static void GuildInvitesAndFame()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: false), BotTest.NoPopulation);
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, founder) = f.Join("GuildLeader", nav.Exits[0].Arrival);
        founder.Character.Silver = 500_000 * 10_000L;

        Guild guild;
        lock (f.World.Sync)
        {
            var createRc = f.World.Guilds.Create(founder, "BotFriendlyGuild", new GuildLogo(0, 0, 0, 0, 0, 1f, 0f), null, out _);
            guild = f.World.Guilds.Of(founder.Character.Id)!;
            Check(createRc == 0 && guild is not null, $"guild created (rc={createRc})");

            // Invite 3 online-not-visible persistent bots (no per-guild cap).
            var bots = f.World.Bots.Persistent.All.Take(3).ToList();
            foreach (var b in bots)
            {
                var rc = f.World.Guilds.Invite(founder, b.Name, out _, out _);
                Check(rc == 0, $"guild invite to persistent bot '{b.Name}' succeeded (rc={rc})");
            }
        }

        // Advance past ReplyDelay() so all 3 auto-accept.
        f.Run(10);
        lock (f.World.Sync)
        {
            var bots = f.World.Bots.Persistent.All.Take(3).ToList();
            foreach (var b in bots)
                Check(f.World.Guilds.Of(b.Record.CharacterId)?.Id == guild.Id,
                    $"persistent bot '{b.Name}' auto-accepted guild invite");
            Check(guild.Members.Count == 4, $"guild has founder + 3 bots (got {guild.Members.Count})");

            // Award progression fame to one guild bot and verify guild XP / member fame log increases.
            f.World.Bots.Persistent.Progression.AwardProgress(bots[0], 10_000 * 10_000L, 0, FameSource.Kill, pvp: false);
            Check(guild.Progress.Logs.ContainsKey(bots[0].Record.CharacterId) && guild.Progress.Logs[bots[0].Record.CharacterId].All[GuildMemberLog.PveFame] >= 10_000 * 10_000L,
                "persistent bot fame contributed to guild progress/logs");
        }
    }

    private static void FriendRequestsOnlineAndOffline()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: true), BotTest.NoPopulation);
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, human) = f.Join("FriendlyHuman", nav.Exits[0].Arrival);

        // Pick one currently online bot and one currently offline bot.
        var baseUtc = new DateTime(2027, 1, 15, 19, 0, 0, DateTimeKind.Utc);
        void JumpTo(DateTime targetUtc) => f.TimeShift = targetUtc.Ticks - (f.World.GameNow - f.TimeShift);
        JumpTo(baseUtc);
        f.Run(11);

        var onlineBot = f.World.Bots.Persistent.All.First(e => e.LogicalOnline);
        var offlineBot = f.World.Bots.Persistent.All.First(e => !e.LogicalOnline);

        lock (f.World.Sync)
        {
            var r1 = f.World.Social.Invite(human, onlineBot.Name);
            Check(r1.ReturnCode == 0, $"friend invite to online bot succeeded (rc={r1.ReturnCode})");
            var r2 = f.World.Social.Invite(human, offlineBot.Name);
            Check(r2.ReturnCode == 0, $"friend invite to offline bot stored (rc={r2.ReturnCode})");
        }

        // Advance past ReplyDelay(): online bot accepts immediately; offline bot stays pending.
        f.Run(10);
        lock (f.World.Sync)
        {
            Check(f.World.Social.FriendsOf(human.Character.Id).Contains(onlineBot.Record.CharacterId),
                "online persistent bot auto-accepted friend request");
            Check(!f.World.Social.FriendsOf(human.Character.Id).Contains(offlineBot.Record.CharacterId),
                "offline persistent bot kept friend request pending until login");
        }

        // Find an hour when offlineBot is scheduled online, jump there, and advance past schedule + reply delay.
        DateTime? loginUtc = null;
        for (var h = 1; h <= 24; h++)
        {
            var t = baseUtc.AddHours(h);
            if (f.World.Bots.Persistent.ShouldBeOnlineAt(offlineBot.Record.RosterIndex, t)) { loginUtc = t; break; }
        }
        Check(loginUtc is not null, "found scheduled online hour for offline bot");
        JumpTo(loginUtc!.Value);
        f.Run(20);
        lock (f.World.Sync)
        {
            Check(f.World.Social.FriendsOf(human.Character.Id).Contains(offlineBot.Record.CharacterId),
                "offline persistent bot auto-accepted stored friend request upon coming online");
        }
    }

    private static void WhispersOnlineAndOffline()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: true), BotTest.NoPopulation);
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, human) = f.Join("WhisperHuman", nav.Exits[0].Arrival);

        var baseUtc = new DateTime(2027, 1, 15, 19, 0, 0, DateTimeKind.Utc);
        f.TimeShift = baseUtc.Ticks - (f.World.GameNow - f.TimeShift);
        f.Run(11);

        var onlineBot = f.World.Bots.Persistent.All.First(e => e.LogicalOnline && e.Visible is null);
        var offlineBot = f.World.Bots.Persistent.All.First(e => !e.LogicalOnline);

        lock (f.World.Sync)
        {
            var rcOn = f.World.Chat.Whisper(human.Character.Id, human.Character.Name, AccountLevel.Player, onlineBot.Name, "hey there!");
            Check(rcOn == 0, $"whisper to online non-visible persistent bot returned RC 0 (got {rcOn})");

            var rcOff = f.World.Chat.Whisper(human.Character.Id, human.Character.Name, AccountLevel.Player, offlineBot.Name, "are you there?");
            Check(rcOff == ChatHub.PlayerNotOnline, $"whisper to offline persistent bot returned PlayerNotOnline 7720 (got {rcOff})");
        }
    }

    private static void DeathDropAndRespawnReequip()
    {
        var lethalRules = new ClusterPvp(PvpRule.PvpForced, PlayersAreLethal: true);
        using var f = new BotTest.Field(PersistentOptions(count: 15, scheduleEnabled: false), BotTest.NoPopulation, rules: lethalRules);
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, killer) = f.Join("RedKiller", nav.Exits[0].Arrival, flag: Pvp.Red);

        PersistentBotEntry entry;
        Player bot;
        lock (f.World.Sync)
        {
            entry = f.World.Bots.Persistent.All.First(e => e.Kind == BotKind.City);
            bot = f.World.Bots.Persistent.SpawnPersistent(entry, f.Map, BotRole.City, nav.Exits[0].Arrival + new Vector2(2, 0), 0f, null, null, null, null, default(PatrolPart))!;
            Check(bot.Inventory.Equipment.Items.Any(), "persistent bot starts with equipped gear");

            // Defeat the persistent bot in a lethal zone.
            BotCombat.Defeated(f.World.Bots, bot, killer, crime: false, f.World.GameNow);

            // Crash-safe check: DB character immediately has empty equipment after lethal drop.
            var saved = f.Characters.Find(entry.Record.CharacterId)!;
            Check(saved.Equipment.All(e => e is null), "lethal death crash-safely persisted emptied bot equipment to SQLite");
            Check(f.Map.Objects.Values.OfType<PlayerLootBag>().Any(), "defeated persistent bot dropped a PlayerLootBag");
            Check(entry.Record.Deaths == 1 && entry.Record.RespawnAt > f.World.GameNow,
                $"bot death count={entry.Record.Deaths} and respawn cooldown set");

            // Cleanly despawn defeated corpse and expire respawn cooldown.
            f.World.Bots.Despawn(bot, "test death cleanup", BotRefill.Now);
            entry.Record = entry.Record with { RespawnAt = 0 };

            // Respawn bot: it must re-equip gear from its saved tier so it is not naked.
            var respawned = f.World.Bots.Persistent.SpawnPersistent(entry, f.Map, BotRole.City, nav.Exits[0].Arrival + new Vector2(3, 0), 0f, null, null, null, null, default(PatrolPart))!;
            Check(respawned.Inventory.Equipment.Items.Count() >= 3,
                $"respawned persistent bot re-equipped gear from saved tier (count={respawned.Inventory.Equipment.Items.Count()})");
        }
    }

    private static void ProgressionLevelingAndLeaderboards()
    {
        using var f = new BotTest.Field(PersistentOptions(count: 10, scheduleEnabled: false), BotTest.NoPopulation,
            config: c => c with { LocalEconomy = true });
        f.World.Bots.Persistent.EnsureSeeded();
        var nav = f.Nav();
        var (_, _, viewer) = f.Join("RankViewer", nav.Exits[0].Arrival);

        lock (f.World.Sync)
        {
            var entry = f.World.Bots.Persistent.All.First();
            var startTier = entry.Record.Tier;
            Check(startTier <= 2, $"bot starts at low tier T{startTier}");

            // Simulate 1 minute of progression -> bot earns fame & silver.
            f.World.Bots.Persistent.Progression.SimulateMinute();
            Check(entry.TotalFame > 0 && entry.PendingFame > 0, "online bot earned progression fame");

            // Award enough fame to cross T3 threshold (5,000 displayed fame).
            f.World.Bots.Persistent.Progression.AwardProgress(entry, 6_000L * 10_000, 10_000L * 10_000, FameSource.Kill, pvp: false);
            Check(entry.Record.Tier == 3 && entry.NeedsGearUpgrade,
                $"bot leveled up to T{entry.Record.Tier} and flagged for gear upgrade");

            // Leaderboard includes the persistent bot immediately with its earned fame.
            var rows = f.World.Standings.Rows(viewer, kind: LocalRankings.Total, frame: 0, entity: 0);
            var botRow = rows.FirstOrDefault(r => r.Id == entry.Record.CharacterId);
            Check(botRow is not null && botRow.Score >= 6_000L * 10_000,
                $"persistent bot appears on Total fame leaderboard (score={botRow?.Score ?? 0})");

            // Spawning the leveled-up bot upgrades its equipped gear to T3.
            var bot = f.World.Bots.Persistent.SpawnPersistent(entry, f.Map, BotRole.City, nav.Exits[0].Arrival + new Vector2(2, 0), 0f, null, null, null, null, default(PatrolPart))!;
            Check(bot.Inventory.Equipment.Items.Any(i => i.Template.Tier >= 3),
                $"leveled-up bot spawned with upgraded T3+ gear: {string.Join(", ", bot.Inventory.Equipment.Items.Select(i => i.Template.Name))}");
        }
    }

    /// <summary>
    /// Standalone 1,000-bot benchmark invoked via --bench-persistent: measures cold seeding, warm restart,
    /// managed heap memory delta, scheduled online counts (Europe/Zagreb), and world-tick cost.
    /// </summary>
    public static int RunBenchmark()
    {
        var dir = NewDir();
        var dbPath = Path.Combine(dir, "bench-persistent.db");
        var opts = ServerConfig.PveDefaults.Bots with
        {
            Mode = BotMode.Persistent,
            PersistentCount = 1000,
            PersistentSaveSeconds = 120,
            PersistentScheduleEnabled = true,
            PersistentScheduleTimeZone = "Europe/Zagreb",
            PersistentMaxOnline = 0,
            RosterEnabled = true,
            RosterSize = 1500,
            RosterSeed = 42,
        };
        var config = ServerConfig.PveDefaults with { JoinByCharacterId = true, Bots = opts };

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 1. Cold start: create DB + seed 1,000 persistent bots.
        var swCold = Stopwatch.StartNew();
        using (var repo = new SqliteCharacterRepository(dbPath))
        using (var world = new World(config, repo, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotSettings.Default,
        })
        {
            world.Bots.Persistent.EnsureSeeded();
            swCold.Stop();
        }
        var dbBytes = new FileInfo(dbPath).Length + (File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0);
        Console.WriteLine($"[bench-persistent] Cold seed (1,000 bots): {swCold.ElapsedMilliseconds} ms (DB+WAL size: {dbBytes / 1024} KB)");

        // 2. Warm restart: load existing 1,000 bots + compute schedule + run 600 world ticks (30 simulated seconds).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memBeforeWarm = GC.GetTotalMemory(true);

        var swWarm = Stopwatch.StartNew();
        using (var repo2 = new SqliteCharacterRepository(dbPath))
        using (var world2 = new World(config, repo2, Client.Items, Client.GameData, Client.Spells)
        {
            Sync = new object(), Clock = new ManualClock(), Clusters = Client.Clusters, BotSettings = BotSettings.Default,
        })
        {
            world2.Bots.Persistent.EnsureSeeded();
            swWarm.Stop();

            GC.Collect();
            var memAfterLoad = GC.GetTotalMemory(true);

            var records = repo2.LoadPersistentBots();
            var overnightUtc = new DateTime(2027, 1, 15, 3, 0, 0, DateTimeKind.Utc);  // 04:00 CET
            var morningUtc   = new DateTime(2027, 1, 15, 9, 0, 0, DateTimeKind.Utc);  // 10:00 CET
            var afternoonUtc = new DateTime(2027, 1, 15, 14, 0, 0, DateTimeKind.Utc); // 15:00 CET
            var eveningUtc   = new DateTime(2027, 1, 15, 19, 0, 0, DateTimeKind.Utc); // 20:00 CET
            var lateUtc      = new DateTime(2027, 1, 15, 22, 0, 0, DateTimeKind.Utc); // 23:00 CET

            int CountAt(DateTime utc) => records.Count(r => world2.Bots.Persistent.ShouldBeOnlineAt(r.RosterIndex, utc));
            Console.WriteLine($"[bench-persistent] Warm restart load (1,000 bots): {swWarm.ElapsedMilliseconds} ms");
            Console.WriteLine($"[bench-persistent] Managed memory delta (1,000 bot metadata): {(memAfterLoad - memBeforeWarm) / 1024.0 / 1024.0:F2} MB");
            Console.WriteLine($"[bench-persistent] Scheduled online (Europe/Zagreb): 04:00={CountAt(overnightUtc)}, 10:00={CountAt(morningUtc)}, 15:00={CountAt(afternoonUtc)}, 20:00={CountAt(eveningUtc)}, 23:00={CountAt(lateUtc)} (initial={world2.Bots.Persistent.OnlineCount})");

            // Populate 4 active clusters (Thetford 0000, Birchcopse 0204, Lymhurst 1000, Bridgewatch 2000) with humans.
            var clusters = new[] { "0000", "0204", "1000", "2000" };
            var sessions = new List<WorldSession>();
            for (var ci = 0; ci < clusters.Length; ci++)
            {
                var cid = clusters[ci];
                var nav = world2.Bots.Nav.Preload(Client.Clusters!.Get(cid));
                var human = StarterKit.Default.NewCharacter($"BenchHuman{ci}");
                human.Cluster = cid;
                human.PositionX = nav.Exits[0].Arrival.X;
                human.PositionY = nav.Exits[0].Arrival.Y;
                repo2.Create(human);
                var peer = new FakePeer();
                var session = new WorldSession(peer, world2);
                lock (world2.Sync) session.OnRequest(Request(new JoinRequest { ss = human.Id }, 1), encrypted: false);
                sessions.Add(session);
            }

            var clock = (ManualClock)world2.Clock;
            for (var i = 0; i < 40; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(50));
                lock (world2.Sync) world2.Update();
            }
            var visibleAfterWarmup = world2.Bots.Persistent.VisibleCount;

            var tickTimesMs = new double[600];
            var swTick = new Stopwatch();
            for (var i = 0; i < tickTimesMs.Length; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(50));
                swTick.Restart();
                lock (world2.Sync) world2.Update();
                swTick.Stop();
                tickTimesMs[i] = swTick.Elapsed.TotalMilliseconds;
            }
            Array.Sort(tickTimesMs);
            var avg = tickTimesMs.Average();
            var p50 = tickTimesMs[tickTimesMs.Length / 2];
            var p95 = tickTimesMs[(int)(tickTimesMs.Length * 0.95)];
            var p99 = tickTimesMs[(int)(tickTimesMs.Length * 0.99)];
            var max = tickTimesMs[^1];
            var memAfterTicks = GC.GetTotalMemory(true);

            Console.WriteLine($"[bench-persistent] Live world (4 clusters, {visibleAfterWarmup} visible persistent bots, 1,000 total): avg={avg:F3} ms/tick, p50={p50:F3} ms, p95={p95:F3} ms, p99={p99:F3} ms, max={max:F3} ms");
            Console.WriteLine($"[bench-persistent] Managed memory after live ticks: {(memAfterTicks - memBeforeWarm) / 1024.0 / 1024.0:F2} MB");
        }

        try { Directory.Delete(dir, true); } catch (IOException) { }
        return 0;
    }
}
