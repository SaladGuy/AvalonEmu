using System.Text.Json;
using AlbionLocal.Server.Game;
using Microsoft.Data.Sqlite;

namespace AlbionLocal.Server.Persistence;

public sealed partial class SqliteCharacterRepository : IPersistentBotRepository
{
    public PersistentBotState? LoadPersistentBotState()
    {
        lock (_sync)
        {
            using var select = Command("SELECT seed, suspended FROM persistent_bot_state WHERE id = 1", null);
            using var r = select.ExecuteReader();
            return r.Read() ? new PersistentBotState(r.GetInt32(0), r.GetInt32(1) != 0) : null;
        }
    }

    public void SavePersistentBotState(PersistentBotState state)
    {
        lock (_sync)
        {
            using var tx = Begin();
            WritePersistentBotState(state, tx);
            tx.Commit();
        }
    }

    private void WritePersistentBotState(PersistentBotState state, SqliteTransaction tx)
    {
        using var upsert = Command("""
            INSERT INTO persistent_bot_state (id, seed, suspended)
            VALUES (1, $seed, $suspended)
            ON CONFLICT(id) DO UPDATE SET seed = excluded.seed, suspended = excluded.suspended
            """, tx, ("$seed", state.Seed), ("$suspended", state.Suspended ? 1 : 0));
        upsert.ExecuteNonQuery();
    }

    public IReadOnlyList<PersistentBotRecord> LoadPersistentBots()
    {
        lock (_sync)
        {
            var list = new List<PersistentBotRecord>();
            using var select = Command("""
                SELECT p.character, c.account, c.name, c.cluster, p.roster_index, p.kind, p.tier, p.look_seed, p.gear_seed,
                       p.resource, p.patrol_part, p.elite, p.home_city, p.last_login, p.respawn_at,
                       p.player_kills, p.deaths, p.knockdowns
                FROM persistent_bots p
                JOIN characters c ON c.id = p.character
                JOIN accounts a ON a.id = c.account
                WHERE a.is_bot = 1
                ORDER BY p.roster_index
                """, null);
            using var r = select.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PersistentBotRecord(
                    CharacterId: Guid.Parse(r.GetString(0)),
                    AccountId: Guid.Parse(r.GetString(1)),
                    Name: r.GetString(2),
                    Cluster: r.GetString(3),
                    RosterIndex: r.GetInt32(4),
                    Kind: r.GetInt32(5),
                    Tier: r.GetInt32(6),
                    LookSeed: r.GetInt32(7),
                    GearSeed: r.GetInt32(8),
                    Resource: r.IsDBNull(9) ? null : r.GetString(9),
                    PatrolPart: r.GetInt32(10),
                    Elite: r.GetInt32(11) != 0,
                    HomeCity: r.IsDBNull(12) ? null : r.GetString(12),
                    LastLogin: r.GetInt64(13),
                    RespawnAt: r.GetInt64(14),
                    PlayerKills: r.GetInt32(15),
                    Deaths: r.GetInt32(16),
                    Knockdowns: r.GetInt32(17)));
            }
            return list;
        }
    }

    public int CreatePersistentBots(IReadOnlyList<(Account Account, Character Character, PersistentBotRecord Record)> batch)
    {
        if (batch.Count == 0) return 0;
        lock (_sync)
        {
            using var tx = Begin();
            var created = 0;
            foreach (var (account, c, record) in batch)
            {
                if (!account.IsBot || account.Id == Guid.Empty || account.Id == LocalAccountId || c.Account != account.Id)
                    throw new InvalidOperationException("Persistent bot creation requires a dedicated bot account.");
                var key = Account.KeyOf(account.Name ?? "");
                if (key.Length == 0) continue;
                using (var taken = Command("SELECT count(*) FROM accounts WHERE id = $aid OR name = $aname", tx,
                           ("$aid", account.Id.ToString()), ("$aname", key)))
                    if (Convert.ToInt64(taken.ExecuteScalar()) > 0) continue;
                using (var taken = Command("SELECT count(*) FROM characters WHERE id = $cid OR name = $cname", tx,
                           ("$cid", c.Id.ToString()), ("$cname", c.Name)))
                    if (Convert.ToInt64(taken.ExecuteScalar()) > 0) continue;
                using (var taken = Command("SELECT count(*) FROM persistent_bots WHERE roster_index = $idx", tx,
                           ("$idx", record.RosterIndex)))
                    if (Convert.ToInt64(taken.ExecuteScalar()) > 0) continue;

                using (var insAcc = Command("""
                    INSERT INTO accounts (id, level, name, display_name, password, created, is_bot)
                    VALUES ($id, $level, $name, $display, NULL, $created, 1)
                    """, tx,
                    ("$id", account.Id.ToString()), ("$level", (int)AccountLevel.Player), ("$name", key),
                    ("$display", (account.DisplayName ?? account.Name ?? key).Trim()),
                    ("$created", (account.Created == default ? DateTime.UtcNow : account.Created).Ticks)))
                    insAcc.ExecuteNonQuery();

                using (var insChar = Command($"""
                    INSERT INTO characters (account, {CharacterColumns})
                    VALUES ($account, $id, $name, $template, $appearance, $customization, $clothes, $cluster, $x, $y, $created, $eq, $inv,
                        $direction, $previous, $left, $city, $transfer, $fame, $silver, $gold, $effects, $cooldowns, $focus, $mounted, $mountcd,
                        $flag, $faction, $reputation, $reputationat, $dungeon, $journal, $expeditions, $goals, $bm,
                        $focusstamp, $lp, $lpstamp, $useflags, $autolearn, $infamy, $miststanding, $mistfavor, $loadouts,
                        $fstanding, $fpoints, $fchanged, $vanity, $played, $tutorial, $portal, $ring, $safeportal, $overcharge, $famecredits, $statement,
                        $townportal)
                    """, tx, [("$account", account.Id.ToString()), .. CharacterValues(c)]))
                    insChar.ExecuteNonQuery();

                WriteContents(c, tx);
                WritePersistentBotRow(record, tx);
                created++;
            }
            tx.Commit();
            return created;
        }
    }

    public int UpdatePersistentBots(IReadOnlyList<PersistentBotRecord> records)
    {
        if (records.Count == 0) return 0;
        lock (_sync)
        {
            using var tx = Begin();
            var updated = 0;
            foreach (var r in records) updated += UpdatePersistentBotRow(r, tx);
            tx.Commit();
            return updated;
        }
    }

    public void ApplyPersistentBotProgress(IReadOnlyList<PersistentBotProgressDelta> deltas, int week)
    {
        if (deltas.Count == 0) return;
        lock (_sync)
        {
            using var tx = Begin();
            foreach (var d in deltas)
            {
                if (d.FameDelta == 0 && d.SilverDelta == 0) continue;
                string? goalsJson = null;
                if (d.FameDelta > 0)
                {
                    using var sel = Command("SELECT goals FROM characters WHERE id = $id", tx, ("$id", d.CharacterId.ToString()));
                    var raw = sel.ExecuteScalar() as string;
                    var goals = string.IsNullOrEmpty(raw)
                        ? new GoalLog()
                        : JsonSerializer.Deserialize<GoalLog>(raw) ?? new GoalLog();
                    var stats = goals.Ranking ??= new LocalFame { Week = week };
                    if (stats.Week != week)
                    {
                        stats.Last = stats.Week == week - 1 ? stats.This : new long[5];
                        stats.This = new long[5];
                        stats.Week = week;
                    }
                    stats.This[Systems.LocalRankings.Total] += d.FameDelta;
                    if (d.PvpFame > 0) { stats.All[Systems.LocalRankings.Pvp] += d.PvpFame; stats.This[Systems.LocalRankings.Pvp] += d.PvpFame; }
                    if (d.PveFame > 0) { stats.All[Systems.LocalRankings.Pve] += d.PveFame; stats.This[Systems.LocalRankings.Pve] += d.PveFame; }
                    if (d.GatheringFame > 0) { stats.All[Systems.LocalRankings.Gathering] += d.GatheringFame; stats.This[Systems.LocalRankings.Gathering] += d.GatheringFame; }
                    if (d.CraftingFame > 0) { stats.All[Systems.LocalRankings.Crafting] += d.CraftingFame; stats.This[Systems.LocalRankings.Crafting] += d.CraftingFame; }
                    goalsJson = JsonSerializer.Serialize(goals);
                }

                using var upd = Command(
                    goalsJson is not null
                        ? "UPDATE characters SET fame = fame + $fame, silver = silver + $silver, goals = $goals WHERE id = $id"
                        : "UPDATE characters SET fame = fame + $fame, silver = silver + $silver WHERE id = $id",
                    tx,
                    goalsJson is not null
                        ? [("$id", d.CharacterId.ToString()), ("$fame", d.FameDelta), ("$silver", d.SilverDelta), ("$goals", goalsJson)]
                        : [("$id", d.CharacterId.ToString()), ("$fame", d.FameDelta), ("$silver", d.SilverDelta)]);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public int SavePersistentBots(IReadOnlyList<(Character Character, PersistentBotRecord Record)> batch)
    {
        if (batch.Count == 0) return 0;
        lock (_saveSync)
        {
            int stored;
            try
            {
                using var tx = BeginSave();
                stored = 0;
                foreach (var (c, r) in batch)
                {
                    if (!Write(c, tx)) continue;
                    UpdatePersistentBotRow(r, tx);
                    stored++;
                }
                tx.Commit();
            }
            finally { _saveIdle.Set(); }
            Checkpoint();
            return stored;
        }
    }

    public PersistentBotWipePreview PreviewPersistentBotWipe()
    {
        lock (_sync)
        {
            int Count(string sql)
            {
                using var cmd = Command(sql, null);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            const string botChars = "SELECT id FROM characters WHERE account IN (SELECT id FROM accounts WHERE is_bot = 1)";
            var bots = Count($"SELECT count(*) FROM characters WHERE account IN (SELECT id FROM accounts WHERE is_bot = 1)");
            var guilds = Count($"SELECT count(*) FROM guild_members WHERE character IN ({botChars})");
            var friends = Count($"SELECT count(*) FROM friends WHERE a IN ({botChars}) OR b IN ({botChars})");
            var reqs = Count($"SELECT count(*) FROM friend_requests WHERE from_char IN ({botChars}) OR to_char IN ({botChars})");
            var kills = Count($"SELECT count(*) FROM kill_history WHERE killer IN ({botChars}) OR victim IN ({botChars})");
            return new PersistentBotWipePreview(bots, guilds, friends, reqs, kills);
        }
    }

    public PersistentBotWipeResult WipePersistentBots(bool suspend)
    {
        lock (_sync)
        {
            using var tx = Begin();
            var ids = new List<Guid>();
            using (var sel = Command("SELECT id FROM characters WHERE account IN (SELECT id FROM accounts WHERE is_bot = 1)", tx))
            using (var r = sel.ExecuteReader())
                while (r.Read()) ids.Add(Guid.Parse(r.GetString(0)));

            const string botChars = "SELECT id FROM characters WHERE account IN (SELECT id FROM accounts WHERE is_bot = 1)";
            using (var cmd = Command($"DELETE FROM kill_history WHERE killer IN ({botChars}) OR victim IN ({botChars})", tx)) cmd.ExecuteNonQuery();
            using (var cmd = Command($"DELETE FROM guild_applications WHERE character IN ({botChars})", tx)) cmd.ExecuteNonQuery();
            using (var cmd = Command($"DELETE FROM ratings WHERE character_id IN ({botChars})", tx)) cmd.ExecuteNonQuery();
            using (var cmd = Command($"DELETE FROM arena_ranks WHERE character_id IN ({botChars})", tx)) cmd.ExecuteNonQuery();

            int charsDeleted;
            using (var delChars = Command("DELETE FROM characters WHERE account IN (SELECT id FROM accounts WHERE is_bot = 1)", tx))
                charsDeleted = delChars.ExecuteNonQuery();
            int accsDeleted;
            using (var delAccs = Command("DELETE FROM accounts WHERE is_bot = 1", tx))
                accsDeleted = delAccs.ExecuteNonQuery();

            if (suspend)
            {
                var seed = 1;
                using (var getSeed = Command("SELECT seed FROM persistent_bot_state WHERE id = 1", tx))
                    if (getSeed.ExecuteScalar() is long s) seed = (int)s;
                WritePersistentBotState(new PersistentBotState(seed, Suspended: true), tx);
            }

            tx.Commit();
            return new PersistentBotWipeResult(accsDeleted, charsDeleted, ids);
        }
    }

    public bool DeletePersistentBot(Guid characterId)
    {
        lock (_sync)
        {
            using var tx = Begin();
            string? accountId;
            using (var sel = Command("""
                SELECT c.account FROM characters c
                JOIN accounts a ON a.id = c.account
                WHERE c.id = $id AND a.is_bot = 1
                """, tx, ("$id", characterId.ToString())))
                accountId = sel.ExecuteScalar() as string;
            if (accountId is null) return false;

            var cid = characterId.ToString();
            using (var cmd = Command("DELETE FROM kill_history WHERE killer = $id OR victim = $id", tx, ("$id", cid))) cmd.ExecuteNonQuery();
            using (var cmd = Command("DELETE FROM guild_applications WHERE character = $id", tx, ("$id", cid))) cmd.ExecuteNonQuery();
            using (var cmd = Command("DELETE FROM ratings WHERE character_id = $id", tx, ("$id", cid))) cmd.ExecuteNonQuery();
            using (var cmd = Command("DELETE FROM arena_ranks WHERE character_id = $id", tx, ("$id", cid))) cmd.ExecuteNonQuery();
            using (var delChar = Command("DELETE FROM characters WHERE id = $id", tx, ("$id", cid))) delChar.ExecuteNonQuery();
            using (var delAcc = Command("DELETE FROM accounts WHERE id = $aid AND is_bot = 1", tx, ("$aid", accountId))) delAcc.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }

    public void BackupTo(string backupPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(backupPath))!);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "VACUUM INTO $path";
        cmd.Parameters.AddWithValue("$path", backupPath);
        cmd.CommandTimeout = 60;
        cmd.ExecuteNonQuery();
    }

    private void WritePersistentBotRow(PersistentBotRecord r, SqliteTransaction tx)
    {
        using var insert = Command("""
            INSERT INTO persistent_bots (character, roster_index, kind, tier, look_seed, gear_seed, resource, patrol_part,
                elite, home_city, last_login, respawn_at, player_kills, deaths, knockdowns)
            VALUES ($char, $idx, $kind, $tier, $look, $gear, $res, $part, $elite, $home, $login, $respawn, $kills, $deaths, $kds)
            """, tx,
            ("$char", r.CharacterId.ToString()), ("$idx", r.RosterIndex), ("$kind", r.Kind), ("$tier", r.Tier),
            ("$look", r.LookSeed), ("$gear", r.GearSeed), ("$res", (object?)r.Resource ?? DBNull.Value),
            ("$part", r.PatrolPart), ("$elite", r.Elite ? 1 : 0), ("$home", (object?)r.HomeCity ?? DBNull.Value),
            ("$login", r.LastLogin), ("$respawn", r.RespawnAt), ("$kills", r.PlayerKills), ("$deaths", r.Deaths), ("$kds", r.Knockdowns));
        insert.ExecuteNonQuery();
    }

    private int UpdatePersistentBotRow(PersistentBotRecord r, SqliteTransaction tx)
    {
        using var update = Command("""
            UPDATE persistent_bots SET tier = $tier, resource = $res, patrol_part = $part, elite = $elite,
                home_city = $home, last_login = $login, respawn_at = $respawn,
                player_kills = $kills, deaths = $deaths, knockdowns = $kds
            WHERE character = $char
            """, tx,
            ("$char", r.CharacterId.ToString()), ("$tier", r.Tier), ("$res", (object?)r.Resource ?? DBNull.Value),
            ("$part", r.PatrolPart), ("$elite", r.Elite ? 1 : 0), ("$home", (object?)r.HomeCity ?? DBNull.Value),
            ("$login", r.LastLogin), ("$respawn", r.RespawnAt), ("$kills", r.PlayerKills), ("$deaths", r.Deaths), ("$kds", r.Knockdowns));
        return update.ExecuteNonQuery();
    }
}
