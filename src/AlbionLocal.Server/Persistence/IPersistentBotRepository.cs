using AlbionLocal.Server.Game;

namespace AlbionLocal.Server.Persistence;

/// <summary>Stored metadata for one persistent roster bot, paired 1:1 with its character row.</summary>
public sealed record PersistentBotRecord(
    Guid CharacterId,
    Guid AccountId,
    string Name,
    string Cluster,
    int RosterIndex,
    int Kind,
    int Tier,
    int LookSeed,
    int GearSeed,
    string? Resource,
    int PatrolPart,
    bool Elite,
    string? HomeCity,
    long LastLogin,
    long RespawnAt,
    int PlayerKills,
    int Deaths,
    int Knockdowns);

/// <summary>Global persistent-bot tracking row: which roster seed created the population and whether creation is suspended after a wipe.</summary>
public sealed record PersistentBotState(int Seed, bool Suspended);

/// <summary>Summary of what a persistent-bot wipe would remove.</summary>
public sealed record PersistentBotProgressDelta(
    Guid CharacterId,
    long FameDelta,
    long SilverDelta,
    long PvpFame,
    long PveFame,
    long GatheringFame,
    long CraftingFame);

public sealed record PersistentBotWipePreview(int BotCount, int GuildMemberships, int Friendships, int FriendRequests, int KillHistoryRows);

/// <summary>Counts actually removed by a persistent-bot wipe.</summary>
public sealed record PersistentBotWipeResult(int AccountsDeleted, int CharactersDeleted, IReadOnlyList<Guid> CharacterIds);

/// <summary>Persistence operations for persistent roster bots, implemented alongside <see cref="ICharacterRepository"/>.</summary>
public interface IPersistentBotRepository
{
    string DatabasePath { get; }

    PersistentBotState? LoadPersistentBotState();

    void SavePersistentBotState(PersistentBotState state);

    IReadOnlyList<PersistentBotRecord> LoadPersistentBots();

    /// <summary>Creates a batch of persistent bots (account, character, items, progression and metadata) in one transaction.</summary>
    int CreatePersistentBots(IReadOnlyList<(Account Account, Character Character, PersistentBotRecord Record)> batch);

    /// <summary>Updates metadata rows for one or more persistent bots in one transaction.</summary>
    int UpdatePersistentBots(IReadOnlyList<PersistentBotRecord> records);

    /// <summary>Applies accumulated fame, silver and ranking deltas for online-not-visible persistent bots in one transaction.</summary>
    void ApplyPersistentBotProgress(IReadOnlyList<PersistentBotProgressDelta> deltas, int week);

    /// <summary>Saves both character rows and their persistent-bot metadata in one transaction.</summary>
    int SavePersistentBots(IReadOnlyList<(Character Character, PersistentBotRecord Record)> batch);

    /// <summary>Counts persistent bots and related rows without modifying the database.</summary>
    PersistentBotWipePreview PreviewPersistentBotWipe();

    /// <summary>Deletes all persistent bot accounts, characters and non-cascading references in one transaction.</summary>
    PersistentBotWipeResult WipePersistentBots(bool suspend);

    /// <summary>Deletes one persistent bot account and character by character id in one transaction.</summary>
    bool DeletePersistentBot(Guid characterId);

    /// <summary>Takes a consistent database backup to <paramref name="backupPath"/>.</summary>
    void BackupTo(string backupPath);
}
