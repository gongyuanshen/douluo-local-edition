using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Community.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FieldFightService
{
    public static bool HasDue(SaveData data, DateTimeOffset now) => data.FieldFight is { } state &&
        state.Slots.Any(row => row.OwnerId != 0 && Terminal(row) <= now.ToUnixTimeMilliseconds());
    public static void SettleDue(SaveData data, DateTimeOffset now) => SettleDue(data, now, now.ToUnixTimeMilliseconds());

    private static void SettleDue(SaveData data, DateTimeOffset now, long cutoff)
    {
        if (data.FieldFight is null) return;
        RequireClock(data, now);
        foreach (var slot in data.FieldFight.Slots.Where(row => row.OwnerId != 0 && Terminal(row) <= cutoff)
            .OrderBy(Terminal).ThenBy(row => row.AreaType).ThenBy(row => row.Index).ToArray())
        {
            var terminal = Terminal(slot);
            AppendSettlement(data, slot, terminal < slot.EndsAtMs ? "rest-day" : "expired", terminal, slot.OccupationKey, now);
        }
    }
    internal static void SettleModeSwitch(SaveData data, DateTimeOffset now, long cutoff)
    {
        if (data.FieldFight is null) return;
        RequireClock(data, now);
        if (cutoff > now.ToUnixTimeMilliseconds()) throw new InvalidDataException("Field mode-switch cutoff is in the future.");
        SettleDue(data, now, cutoff);
        foreach (var slot in data.FieldFight.Slots.Where(row => row.OwnerId != 0)
            .OrderBy(row => row.AreaType).ThenBy(row => row.Index).ToArray())
        {
            var terminal = Math.Min(Terminal(slot), Math.Max(slot.StartedAtMs, cutoff));
            AppendSettlement(data, slot, "mode-switch", terminal, slot.OccupationKey, now);
        }
    }
    private static void AppendSettlement(SaveData data, FieldFightSlot slot, string kind, long terminal, string cause, DateTimeOffset now)
    {
        var terminalEvent = PrepareSettlement(data, slot, kind, terminal, cause, now);
        FormationReceiptPolicy.AddCurrent(data, terminalEvent.Key, terminalEvent.Record);
    }
    private static (string Key, OperationRecord Record) PrepareSettlement(SaveData data, FieldFightSlot slot,
        string kind, long terminal, string cause, DateTimeOffset now)
    {
        var state = data.FieldFight!; var account = WorldService.RequireAccount(data, slot.OwnerId);
        var before = JsonSerializer.SerializeToUtf8Bytes(account); var key = EventKey(slot, kind, terminal, cause);
        if (data.Operations.ContainsKey(key)) throw new InvalidDataException("Field settlement attempted to repeat a protected terminal event.");
        var reward = Reward(slot, terminal, key);
        if (reward is not null) ClaimCenterService.AppendFieldFight(account, reward, key);
        var prefix = data.FormationReceiptAudit!;
        var fact = new FieldFightEvent(FieldFightCatalog.SourceSha256, kind, before, state, slot, terminal, cause,
            prefix.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), AccountHash(account));
        var after = EventAfter(fact, now.ToUnixTimeMilliseconds());
        var record = new OperationRecord { ReceiptFormat = EventFormat, RequestSha256 = FormationReceiptPolicy.Hash(EventCause(fact)),
            CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = EventResponse(fact, key), FieldFightEvent = fact };
        data.FieldFight = Seal(data, after); data.Operations.Add(key, record);
        return (key, record);
    }
    private static FieldFightState EventAfter(FieldFightEvent fact, long committed)
    {
        var before = fact.BeforeState; var node = fact.EndedSlot;
        if (fact.Kind == "displaced") return before with { LastAtMs = committed, Signature = "" };
        var current = before.Slots.Single(row => row.AreaType == node.AreaType && row.Index == node.Index);
        if (current != node) throw new InvalidDataException("Terminal settlement node differs from the actual owned slot.");
        return before with { LastAtMs = committed, Signature = "", Slots = before.Slots.Select(row => row == node ?
            node with { Revision = checked(node.Revision + 1), OwnerId = 0, OwnerName = "", OccupationKey = "",
                StartedAtMs = 0, EndsAtMs = 0, ProtectUntilMs = 0 } : row).ToArray() };
    }
    private static CommunityClaimReward? Reward(FieldFightSlot slot, long terminal, string key)
    {
        var units = Units(slot, terminal); if (units == 0) return null;
        var source = Rules.Value.Get(slot.AreaType, slot.Index);
        return new() { EntryId = ClaimCenterService.FieldFightEntryId(slot.OwnerId, key), Title = "领域争夺收益",
            Description = FormattableString.Invariant($"{source.Name}：魂币 {source.SoulCoins * units}，钻石 {source.Diamonds * units}（{units}×6分钟）"),
            CreatedAtMs = checked((ulong)terminal), ExpiresAtMs = 0, Diamonds = checked(source.Diamonds * units) };
    }
    private static byte[] EventCause(FieldFightEvent fact) => JsonSerializer.SerializeToUtf8Bytes(new
        { source = FieldFightCatalog.SourceSha256, kind = fact.Kind, slot = fact.EndedSlot, terminal_at_ms = fact.TerminalAtMs, cause_operation = fact.CauseOperationKey });
    private static string EventKey(FieldFightSlot slot, string kind, long terminal, string cause)
    {
        var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{slot.OwnerId}/{slot.AreaType}/{slot.Index}/{slot.OccupationKey}/{kind}/{terminal}/{cause}"));
        return Decimal(slot.OwnerId) + "/" + EventNamespace + "/" + Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 16));
    }
    private static byte[] EventResponse(FieldFightEvent fact, string key) => Bytes(new
    {
        schema = "field-fight-settlement-v1", rule_version = Version, kind = fact.Kind, owner_id = Decimal(fact.EndedSlot.OwnerId),
        area_type = fact.EndedSlot.AreaType, index = fact.EndedSlot.Index, terminal_at_ms = fact.TerminalAtMs,
        units = Units(fact.EndedSlot, fact.TerminalAtMs), reward_base64 = Reward(fact.EndedSlot, fact.TerminalAtMs, key) is { } reward ? Convert.ToBase64String(reward.ToByteArray()) : ""
    }).ToByteArray();
    public static bool IsClaimSource(OperationRecord record) => record.ReceiptFormat == EventFormat &&
        record.FieldFightEvent is { } fact && Units(fact.EndedSlot, fact.TerminalAtMs) > 0;
    public static FieldFightClaimSource ClaimRewardSource(string operationKey, OperationRecord record)
    {
        ValidateOperation(record, operationKey, 0);
        if (!IsClaimSource(record)) throw new InvalidDataException("Claim source is not a nonzero actual field-fight terminal event.");
        var fact = record.FieldFightEvent!; var reward = Reward(fact.EndedSlot, fact.TerminalAtMs, operationKey)!;
        var rewards = Rules.Value.Get(fact.EndedSlot.AreaType, fact.EndedSlot.Index).Rewards(Units(fact.EndedSlot, fact.TerminalAtMs));
        return new(fact.EndedSlot.OwnerId, reward, rewards, fact.BeforeAccount, fact.BeforeReceiptCount, fact.BeforeReceiptSha256);
    }
}
