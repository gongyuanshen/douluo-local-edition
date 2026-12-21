using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public static class MailboxProjection
{
    public const string BeastKillSource = "beast-kill";
    public const string BeastRankSource = "beast-rank";
    public const string DragonRankSource = "dragon-rank";
    public const string ArenaRankSource = "arena-rank";
    public const string ArenaRulerSource = "arena-ruler";

    // Stamps wire-only MailEntry.source (field 50111) onto a detached projection copy without mutating persisted saves.
    public static void StampSources(SaveData data, ulong accountId, MailDomainBlock? mailbox)
    {
        var mails = mailbox?.Baseline?.Mails;
        if (mails is null || mails.Count == 0) return;

        var sources = BuildSourceIndex(data, accountId);
        if (sources.Count == 0) return;

        for (int i = 0; i < mails.Count; i++)
        {
            var mail = mails[i];
            if (MailboxWire.ReadSource(mail).Length != 0) continue;
            if (sources.TryGetValue(mail.MailId, out var source))
                mails[i] = MailboxWire.WriteSource(mail, source);
        }
    }

    public static byte[][] EncodePushChunks(
        MailDomainBlock projectedMailbox,
        ulong snapshotId,
        IReadOnlyList<ItemStack>? soulBoneFragmentStacks = null,
        int maxChunkBytes = MailboxWire.DefaultMaxChunkBytes)
    {
        var chunks = MailboxWire.ChunkMailbox(projectedMailbox, maxChunkBytes);
        var payloads = new byte[chunks.Length][];
        for (int i = 0; i < chunks.Length; i++)
        {
            var push = new MailboxChangedPush { Mailbox = chunks[i] };
            var encoded = i == 0 && soulBoneFragmentStacks is { Count: > 0 }
                ? SoulBoneRobWireSchema.EncodeMailboxChangedPush(push, soulBoneFragmentStacks)
                : SoulBoneRobWireSchema.EncodeMailboxChangedPush(push);
            payloads[i] = MailboxWire.StampSnapshotId(encoded, snapshotId);
        }
        return payloads;
    }

    public static Dictionary<ulong, string> BuildSourceIndex(SaveData data, ulong accountId)
    {
        var index = new Dictionary<ulong, string>();

        if (data.Beasts?.Days is { Count: > 0 } beastDays)
        {
            foreach (var day in beastDays.Values)
            {
                if (day.AwardMailIds.TryGetValue(accountId, out var ids))
                {
                    foreach (var id in ids)
                        index[id] = BeastRankSource;
                }
            }
        }

        if (data.DragonLegendWeekMail?.Settlements is { Count: > 0 } dragonSettlements)
        {
            foreach (var week in dragonSettlements)
            {
                foreach (var award in week.Awards)
                {
                    if (award.Rank.AccountId != accountId) continue;
                    var mail = MailEntry.Parser.ParseFrom(award.Mail);
                    index[mail.MailId] = DragonRankSource;
                }
            }
        }

        foreach (var op in data.Operations.Values)
        {
            if (op.CrossMirrorReceipt?.RoleAccountId == accountId &&
                op.CrossDragonLegendMirror is { Kind: "week-mail", MailId: > 0, ImmutableMailBytes.Length: > 0 } crossDragon)
            {
                index[crossDragon.MailId] = DragonRankSource;
            }
        }

        if (data.Arena?.Settlements is { Count: > 0 } arenaSettlements)
        {
            foreach (var settled in arenaSettlements)
            {
                foreach (var award in settled.Awards)
                {
                    if (award.AccountId == accountId)
                        index[award.MailId] = ArenaRankSource;
                }
            }
        }

        if (data.Ruler?.Periods is { Count: > 0 } rulerPeriods)
        {
            foreach (var period in rulerPeriods.Values)
            {
                foreach (var mailFact in period.Mails)
                {
                    if (mailFact.AccountId != accountId) continue;
                    var mail = MailEntry.Parser.ParseFrom(mailFact.Mail);
                    index[mail.MailId] = ArenaRulerSource;
                }
            }
        }

        return index;
    }
}
