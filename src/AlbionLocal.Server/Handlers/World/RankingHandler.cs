using AlbionLocal.Server.Protocol;

namespace AlbionLocal.Server.Network;

public sealed partial class WorldSession
{
    // Keys 0 through 4 identify the client's cached tab and must match exactly.
    [Handles(OperationCodes.GetRankings, Status = SessionStatus.InWorld)]
    private GetRankingsResponse GetRankings(GetRankingsRequest req) =>
        world.Config.LocalEconomy && Player is {} p ? world.Standings.Page(p,req) :
        new GetRankingsResponse { a3t = req.op, a3u = req.oq, a3v = req.or, a3w = req.os, a3x = req.ot }.FillEmpty();

    [Handles(OperationCodes.GetRank, Status = SessionStatus.InWorld)]
    private GetRankResponse GetRank(GetRankRequest req) =>
        new() { a4g=world.Config.LocalEconomy && Player is {} p ? world.Standings.Position(p,req) : 0 };
}
