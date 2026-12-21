using DLHH.Protocol.AncientRuins.V1;
using DLHH.Protocol.DragonTreasure.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.SoulCore.V1;
using DLHH.Protocol.Title.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class TitleService
{
    // Share the login projection's expiry rule, without cloning the entire title catalog per ranked role.
    private static uint EffectiveTitleId(TitleBaseline baseline, DateTimeOffset now)
    {
        var selected = baseline.Titles.SingleOrDefault(x => x.TitleId == baseline.ActiveTitleId);
        return selected is not null && Usable(selected, checked((ulong)now.ToUnixTimeMilliseconds()))
            ? selected.TitleId : 0;
    }

    internal static uint RankingTitleId(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        // Before TitleMigration the world is authoritative. Once activated, a missing ledger is an error.
        if (data.FormationReceiptAudit?.Titles is null)
            return EffectiveTitleId(WorldService.ReadSavedWorld(account).Title.Baseline, now);
        RequireInitialized(account);
        return EffectiveTitleId(TitleBaseline.Parser.ParseFrom(account.Titles!.RawBaseline), now);
    }
}

internal static class RankingTitleProtocol
{
    // AncientRuinsRankingEntry field 8 is already occupied locally by RankingCombatPowerField.
    internal const int AncientRuinsTitleField = 50110;
    internal const int DragonTreasureTitleField = 11;
    internal const int GroupDupTitleField = 8;
    internal const int GuildMemberTitleField = 12;
    internal const int GuildBossMemberTitleField = 8;
    internal const int GuildWarMemberTitleField = 13;

    // The frozen 4.2 schema ends just before the 5.0 title_id fields (except AncientRuins which uses 50110).
    internal static void Bind(SoulCoreRankingEntry row, uint titleId) => Write(row, 9, titleId);
    internal static void Bind(MineRankingEntry row, uint titleId) => Write(row, 10, titleId);
    internal static void Bind(AncientRuinsRankingEntry row, uint titleId) => Write(row, AncientRuinsTitleField, titleId);
    internal static void Bind(DragonTreasureRankRow row, uint titleId) => Write(row, DragonTreasureTitleField, titleId);
    internal static void Bind(GroupDupRank row, uint titleId) => Write(row, GroupDupTitleField, titleId);
    internal static void Bind(GuildMemberSnapshot row, uint titleId) => Write(row, GuildMemberTitleField, titleId);
    internal static void Bind(GuildBossMemberRankEntry row, uint titleId) => Write(row, GuildBossMemberTitleField, titleId);
    internal static void Bind(GuildWarMemberRankEntry row, uint titleId) => Write(row, GuildWarMemberTitleField, titleId);

    private static void Write(IMessage row, int field, uint titleId)
    {
        if (titleId == 0) return;
        var bytes = new byte[CodedOutputStream.ComputeTagSize(field) + CodedOutputStream.ComputeUInt32Size(titleId)];
        using (var output = new CodedOutputStream(bytes))
        {
            output.WriteTag(field, WireFormat.WireType.Varint);
            output.WriteUInt32(titleId);
            output.CheckNoSpaceLeft();
        }
        row.MergeFrom(bytes);
    }
}
