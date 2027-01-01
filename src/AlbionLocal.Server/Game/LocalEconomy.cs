namespace AlbionLocal.Server.Game;

// Limit orders and weekly fame live in the character's Goals JSON, next to the wallet balances.
// Amounts are a7m raw (× 10 000). Orders do not reserve funds.
public sealed record LocalGoldOrder(long Amount, long Limit, long Until, long Reserved = 0);
public sealed class LocalFame
{
    public int Week { get; set; }
    public long[] All { get; set; } = new long[5];
    public long[] This { get; set; } = new long[5];
    public long[] Last { get; set; } = new long[5];
    public LocalFame Copy() => new(){ Week=Week, All=[.. All], This=[.. This], Last=[.. Last] };
}
