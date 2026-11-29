using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FieldFightService
{
    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat is Version or EventFormat ||
        record.FieldFightTransaction is not null || record.FieldFightEvent is not null;
    internal static FieldFightState Initial(string beforeSha, long at, string[] baseline) => new(Version, FieldFightCatalog.SourceSha256,
        beforeSha, at, baseline, at, Rules.Value.Slots.Select(row => new FieldFightSlot(row.AreaType, row.Index, 0, 0, "", "", 0, 0, 0)).ToArray(), [], "");
    internal static FieldFightState Seal(SaveData data, FieldFightState state) => state with { Signature = Convert.ToHexString(Sign(data, state)) };
    private static byte[] Sign(SaveData data, FieldFightState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Field fight requires the independently paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
    private static string StateHash(FieldFightState state) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
    private static string AccountHash(AccountRecord account) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
    internal static string ActivationHash(FieldFightState state) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        { state.Version, state.SourceSha256, state.BeforeSaveSha256, state.ActivatedAtMs, state.BaselineOperationKeys }));
    private static bool Hex(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    private static AccountRecord Before(byte[] bytes) => JsonSerializer.Deserialize<AccountRecord>(bytes)
        ?? throw new InvalidDataException("Field-fight source account is null.");

    public static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        try
        {
            if (record.CommittedAtMs <= 0 || record.Response is not { Length: > 0 } || record.ResourceRuleVersion is not null ||
                record.ResourceSourceSha256 is not null) throw new InvalidDataException("Field-fight non-grant envelope changed.");
            if (record.ReceiptFormat == EventFormat)
            {
                var fact = record.FieldFightEvent ?? throw new InvalidDataException("Field settlement source fact missing.");
                if (command != 0 || record.FieldFightTransaction is not null || fact.SourceSha256 != FieldFightCatalog.SourceSha256 ||
                    fact.BeforeAccount is not { Length: > 0 } || fact.BeforeState is null || fact.EndedSlot is null ||
                    fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) ||
                    fact.Kind is not ("expired" or "rest-day" or "displaced" or "mode-switch") || fact.EndedSlot.OwnerId == 0 ||
                    fact.TerminalAtMs < fact.EndedSlot.StartedAtMs || fact.TerminalAtMs > record.CommittedAtMs ||
                    record.CommittedAtMs < fact.BeforeState.LastAtMs || Before(fact.BeforeAccount).AccountId != fact.EndedSlot.OwnerId ||
                    record.RequestSha256 != FormationReceiptPolicy.Hash(EventCause(fact)) ||
                    key != EventKey(fact.EndedSlot, fact.Kind, fact.TerminalAtMs, fact.CauseOperationKey) ||
                    !record.Response.AsSpan().SequenceEqual(EventResponse(fact, key)))
                    throw new InvalidDataException("Field settlement owner/source/time/request/reward differs.");
                if (fact.Kind is "expired" or "rest-day" && (fact.TerminalAtMs != Terminal(fact.EndedSlot) || fact.CauseOperationKey != fact.EndedSlot.OccupationKey ||
                    fact.Kind != (fact.TerminalAtMs < fact.EndedSlot.EndsAtMs ? "rest-day" : "expired")))
                    throw new InvalidDataException("Field terminal settlement cutoff/reason differs.");
                if (fact.Kind == "mode-switch" && (fact.TerminalAtMs > Terminal(fact.EndedSlot) || fact.CauseOperationKey != fact.EndedSlot.OccupationKey))
                    throw new InvalidDataException("Field mode-switch settlement cutoff/reason differs.");
                if (fact.Kind == "displaced" && (fact.TerminalAtMs != record.CommittedAtMs || fact.TerminalAtMs >= Terminal(fact.EndedSlot) ||
                    fact.TerminalAtMs < fact.EndedSlot.ProtectUntilMs))
                    throw new InvalidDataException("Field displacement happened outside the real challenge interval.");
                _ = EventAfter(fact, record.CommittedAtMs);
                return;
            }
            var tx = record.FieldFightTransaction ?? throw new InvalidDataException("Field action source fact missing.");
            if (record.ReceiptFormat != Version || record.FieldFightEvent is not null || command != 259 || tx.SourceSha256 != FieldFightCatalog.SourceSha256 ||
                tx.Owner == 0 || tx.Request is not { Length: > 0 } || tx.BeforeAccount is not { Length: > 0 } || tx.BeforeState is null ||
                tx.BeforeReceiptCount < 0 || !Hex(tx.BeforeReceiptSha256) || !Hex(tx.AfterStateSha256) ||
                record.RequestSha256 != FormationReceiptPolicy.Hash(tx.Request) || record.CommittedAtMs < tx.BeforeState.LastAtMs)
                throw new InvalidDataException("Field action owner/source/clock/prefix envelope differs.");
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request); ValidateWire(request, tx.Request);
            var action = Parse(request); var account = Before(tx.BeforeAccount);
            if (key != Key(tx.Owner, request.OperationId) || account.AccountId != tx.Owner ||
                WorldService.ReadSavedWorld(account).Profile.Baseline.Role.Level < 50)
                throw new InvalidDataException("Field action before-account/role qualification differs.");
            if (action.Action == "occupy")
            {
                if (tx.Battle is not null || tx.BeforeDefender is not null) throw new InvalidDataException("Empty field occupation acquired a fake battle/defender.");
            }
            else
            {
                if (tx.Battle is not { } battle || tx.BeforeDefender is not { Length: > 0 } defenderBytes ||
                    Before(defenderBytes).AccountId != action.ExpectedOwner || battle.AtMs > record.CommittedAtMs || battle.AtMs < tx.BeforeState.LastAtMs)
                    throw new InvalidDataException("Field challenge lost its actual defender/freeze clock.");
                ValidateBattle(battle, tx.Owner, action.ExpectedOwner, Rules.Value.Get(action.Area, action.Index).StageId, request.OperationId);
            }
            var after = Compute(tx.BeforeState, account, action, key, record.CommittedAtMs, tx.Battle);
            if (StateHash(after) != tx.AfterStateSha256 ||
                !record.Response.AsSpan().SequenceEqual(Result(action.Action, false, action.Action == "occupy" || Won(tx.Battle!), tx.Battle,
                    after, tx.Owner, record.CommittedAtMs).ToByteArray()))
                throw new InvalidDataException("Field action complete transition or original response differs.");
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or JsonException or CommandRejectedException or ArgumentException or OverflowException or InvalidOperationException)
        { throw new InvalidDataException("Field-fight protected source payload is malformed at " + key, error); }
    }
    public static void ValidateState(SaveData data)
    {
        if (data.FieldFight is not { } state)
        {
            if (data.FormationReceiptAudit?.FieldFightActivationSha256 is not null || data.Operations.Values.Any(IsReceipt))
                throw new InvalidDataException("Field-fight state lost its signed explicit activation.");
            return;
        }
        if (state.Version != Version || state.SourceSha256 != FieldFightCatalog.SourceSha256 || !Hex(state.BeforeSaveSha256) ||
            state.ActivatedAtMs <= 0 || state.LastAtMs < state.ActivatedAtMs || state.BaselineOperationKeys is null ||
            state.Slots is null || state.DailyUses is null || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)) ||
            data.FormationReceiptAudit?.FieldFightActivationSha256 != ActivationHash(state) ||
            !state.BaselineOperationKeys.SequenceEqual(state.BaselineOperationKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            state.BaselineOperationKeys.Any(key => !data.Operations.ContainsKey(key) || IsReceipt(data.Operations[key])))
            throw new InvalidDataException("Field-fight activation/source/baseline/signature differs.");
        if (!state.Slots.Select(row => (row.AreaType, row.Index)).SequenceEqual(Rules.Value.Slots.Select(row => (row.AreaType, row.Index))) ||
            state.Slots.Where(row => row.OwnerId != 0).GroupBy(row => row.OwnerId).Any(group => group.Count() != 1) ||
            !state.DailyUses.Select(row => row.Owner).SequenceEqual(state.DailyUses.Select(row => row.Owner).Distinct().Order()))
            throw new InvalidDataException("Field-fight slot coverage, one-owner capacity or ordered daily counters differs.");
        foreach (var slot in state.Slots)
        {
            if (slot.OwnerId == 0)
            {
                if (slot.OwnerName != "" || slot.OccupationKey != "" || slot.StartedAtMs != 0 || slot.EndsAtMs != 0 || slot.ProtectUntilMs != 0)
                    throw new InvalidDataException("Vacant field slot retains fabricated ownership or time.");
            }
            else if (slot.Revision == 0 || string.IsNullOrEmpty(slot.OwnerName) || slot.StartedAtMs < state.ActivatedAtMs ||
                slot.StartedAtMs > state.LastAtMs || slot.EndsAtMs != checked(slot.StartedAtMs + FieldFightCatalog.HoldMs) ||
                slot.ProtectUntilMs != checked(slot.StartedAtMs + FieldFightCatalog.ProtectionMs) || Closed(slot.StartedAtMs) ||
                !data.Accounts.Any(row => row.AccountId == slot.OwnerId && row.World is not null))
                throw new InvalidDataException("Owned field slot lost its real role/time/source limits.");
        }
        foreach (var use in state.DailyUses)
            if (use.Used is < 1 or > 3 || use.Day < Day(state.ActivatedAtMs) || use.Day > Day(state.LastAtMs) ||
                !data.Accounts.Any(row => row.AccountId == use.Owner && row.World is not null))
                throw new InvalidDataException("Field daily successful-use count has no actual role/business day.");
        var expected = Initial(state.BeforeSaveSha256, state.ActivatedAtMs, state.BaselineOperationKeys);
        var registry = data.FormationReceiptAudit!.CurrentReceipts; var seen = new HashSet<string>(StringComparer.Ordinal);
        var displaced = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < registry.Length; index++)
        {
            var entry = registry[index]; var record = data.Operations[entry.OperationKey];
            if (!IsReceipt(record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var tx = record.FieldFightTransaction; var ev = record.FieldFightEvent;
            var before = tx?.BeforeState ?? ev!.BeforeState;
            var prefixCount = tx?.BeforeReceiptCount ?? ev!.BeforeReceiptCount;
            var prefixSha = tx?.BeforeReceiptSha256 ?? ev!.BeforeReceiptSha256;
            if (!seen.Add(entry.OperationKey) || entry.RecordSha256 != FormationReceiptPolicy.RecordHash(record) ||
                prefixCount != index || prefixSha != FormationReceiptPolicy.RegistryHash(registry[..index]) ||
                record.CommittedAtMs < expected.LastAtMs || StateHash(before) != StateHash(expected))
                throw new InvalidDataException("Field state differs from its exact ordered authenticated append prefix.");
            if (tx is not null)
            {
                var account = Before(tx.BeforeAccount); var request = ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request);
                if (entry.AccountId != tx.Owner || WorldService.RequireAccount(data, tx.Owner).CreationRequestHash != account.CreationRequestHash)
                    throw new InvalidDataException("Field transaction substituted another actual created role.");
                expected = Compute(expected, account, Parse(request), entry.OperationKey, record.CommittedAtMs, tx.Battle);
            }
            else
            {
                if (entry.AccountId != ev!.EndedSlot.OwnerId) throw new InvalidDataException("Field settlement substituted its actual owner.");
                if (ev.Kind == "displaced")
                {
                    if (!seen.Contains(ev.CauseOperationKey) || !displaced.Add(ev.CauseOperationKey) ||
                        !data.Operations.TryGetValue(ev.CauseOperationKey, out var cause) || cause.FieldFightTransaction is not { Battle: { } } causeTx ||
                        cause.CommittedAtMs != record.CommittedAtMs || !Won(causeTx.Battle!) ||
                        ExecuteFeatureActionRequest.Parser.ParseFrom(causeTx.Request).Action != "challenge")
                        throw new InvalidDataException("Field displacement debt has no unique already-committed real PVP win.");
                    var a = Parse(ExecuteFeatureActionRequest.Parser.ParseFrom(causeTx.Request));
                    if (Node(causeTx.BeforeState, a) != ev.EndedSlot) throw new InvalidDataException("Field displacement debt changed the defeated actual owner.");
                }
                expected = EventAfter(ev, record.CommittedAtMs);
            }
        }
        if (StateHash(expected) != StateHash(state) || data.Operations.Where(row => IsReceipt(row.Value)).Any(row => !seen.Contains(row.Key)) ||
            data.Operations.Any(row => row.Value.FieldFightTransaction is { Battle: { } b } tx &&
                ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request).Action == "challenge" && Won(b) && !displaced.Contains(row.Key)))
            throw new InvalidDataException("Field final slots/counters or unique displaced terminal debt differs from protected history.");
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data); if (data.FieldFight is null) return;
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            var record = data.Operations[entry.OperationKey];
            if (record.FieldFightEvent is { } ev)
            {
                var account = Before(ev.BeforeAccount); var reward = Reward(ev.EndedSlot, ev.TerminalAtMs, entry.OperationKey);
                if (reward is not null) ClaimCenterService.AppendFieldFight(account, reward, entry.OperationKey);
                if (AccountHash(account) != ev.AfterAccountSha256) throw new InvalidDataException("Field settlement full account source replay differs.");
            }
            if (record.FieldFightTransaction is not { Battle: { } original } tx) continue;
            var attacker = Before(tx.BeforeAccount); var defender = Before(tx.BeforeDefender!);
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request); var action = Parse(request);
            _ = Play(data, attacker, WorldService.ReadSavedWorld(attacker), defender, WorldService.ReadSavedWorld(defender),
                Rules.Value.Get(action.Area, action.Index), DateTimeOffset.FromUnixTimeMilliseconds(original.AtMs), request.OperationId, original);
        }
    }
    private static void ValidateBattle(FieldFightBattle battle, ulong attacker, ulong defender, uint stage, ByteString operation)
    {
        if (defender == 0 || battle.BattleId != BattleId(attacker, operation) || battle.AttackerSource is null || battle.DefenderSource is null ||
            battle.Actors is not { Length: > 0 } || battle.Draws is null || battle.Script is not { Length: > 0 } ||
            battle.ScriptGzip is not { Length: > 0 } || battle.Result is not { Length: > 0 })
            throw new InvalidDataException("Field battle lost its actual both-role source actors/tape/payload.");
        if (battle.AttackerResearch is { } ar) { GuildResearchEffects.Validate(ar); if (ar.AccountId != attacker) throw new InvalidDataException("Field attacker research owner differs."); }
        if (battle.DefenderResearch is { } dr) { GuildResearchEffects.Validate(dr); if (dr.AccountId != defender) throw new InvalidDataException("Field defender research owner differs."); }
        var script = BattleFrozenScript.Parser.ParseFrom(battle.Script); var result = BattleResult.Parser.ParseFrom(battle.Result);
        using var zipped = new GZipStream(new MemoryStream(battle.ScriptGzip), CompressionMode.Decompress); using var raw = new MemoryStream(); zipped.CopyTo(raw);
        if (!raw.ToArray().AsSpan().SequenceEqual(battle.Script) || script.BattleId != battle.BattleId ||
            script.Events.Count == 0 || script.Events[0].Started is not { BattleType: 8 } started || started.StageId != stage ||
            result.BattleId != battle.BattleId || result.Compression != BattleScriptCompression.Gzip ||
            !result.FrozenScript.Span.SequenceEqual(battle.ScriptGzip) || result.FrozenScriptUncompressedSize != battle.Script.Length ||
            !result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(battle.Script)) || result.Settlement is null ||
            result.Settlement.Completion != script.Completion || result.Settlement.Rounds != script.Rounds ||
            result.Settlement.Rewards.Count != 0 || !result.StateOps.IsEmpty)
            throw new InvalidDataException("Field actual Type8 global-slot script/result differs.");
    }
}
