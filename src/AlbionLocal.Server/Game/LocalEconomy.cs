namespace AlbionLocal.Server.Game;

// The existing per-character Goals JSON is persisted with the two balances, including
// immutable, unreserved local limit orders and the last two weekly fame buckets.
public sealed record LocalGoldOrder(long Amount, long Limit, long Until);
public sealed class LocalFame
{
    public int Week { get; set; }
    public long[] All { get; set; } = new long[5];
    public long[] This { get; set; } = new long[5];
    public long[] Last { get; set; } = new long[5];
    public LocalFame Copy() => new(){ Week=Week, All=[.. All], This=[.. This], Last=[.. Last] };
}
