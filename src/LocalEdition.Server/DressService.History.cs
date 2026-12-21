using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    public static void ValidateInvestments(AccountRecord account, EnterWorldResponse world)
    {
        if (world.Dress?.Baseline is null) throw new InvalidDataException("Dress world requires the original complete baseline.");
        var domain = Domain(world); var ids = domain.Dresses.Select(x => x.DressId).ToArray();
        ValidateShape(domain, world.Profile.Baseline.Role.Level);
        var state = account.DressState;
        if (state is null)
        {
            if (ids.Length != 0 || domain.ActiveDressId != 0) throw new InvalidDataException("Unknown legacy dress ownership has no actual activation and paid history; it cannot be guessed.");
            return;
        }
        if (state.Version != Version || state.Investments is null || !state.Investments.Keys.Order().SequenceEqual(ids.Concat(state.Timed?.Dormant.Keys ?? Enumerable.Empty<uint>()).Order()))
            throw new InvalidDataException("Dress ownership and actual investment identities differ.");
        if (state.Timed is null && domain.Dresses.Any(x => x.OwnershipMode == 2)) throw new InvalidDataException("Timed ownership requires its signed source state.");
        if (state.Timed is { } timed)
        {
            if (timed.SourceSha256 != DressTimedWireSchema.SourceSha256 || timed.Sequence == 0 || timed.AcceptedAtMs <= 0 || timed.Dormant.Any(x => PlayerDressState.Parser.ParseFrom(x.Value).DressId != x.Key || PlayerDressState.Parser.ParseFrom(x.Value).OwnershipMode != 2))
                throw new InvalidDataException("Timed dress source, sequence, time or retained identity differs.");
            var display = domain.Clone(); display.Dresses.Add(timed.Dormant.Values.Select(x => PlayerDressState.Parser.ParseFrom(x))); ValidateShape(display, world.Profile.Baseline.Role.Level);
        }
        foreach (var item in domain.Dresses.Concat(state.Timed?.Dormant.Values.Select(x => PlayerDressState.Parser.ParseFrom(x)) ?? Enumerable.Empty<PlayerDressState>()))
        {
            var definition = Catalog.Get(item.DressId); var investment = state.Investments[item.DressId];
            if (investment is null || !ValidOriginal(investment.OriginalCommodityId, item) || investment.ActivationOperationId is not { Length: 32 } ||
                !investment.ActivationOperationId.All(char.IsAsciiHexDigit) || investment.Costs is null || investment.Costs.Any(x => !ValidCost(x)) ||
                (item.StrengthenLevel > 1 || item.BreakthroughLevel > 0) && investment.Costs.Count == 0)
                throw new InvalidDataException("Dress growth or actual activation/payment record is invalid.");
        }
    }
    public static void ValidateShape(DressBaseline domain, uint ownerLevel)
    {
        var ids = domain.Dresses.Select(x => x.DressId).ToArray();
        if (ownerLevel is < 1 or > 180 || ids.Distinct().Count() != ids.Length || domain.ActiveDressId != 0 && !ids.Contains(domain.ActiveDressId) ||
            domain.Dresses.Any(x => !Rules.Definitions.Any(d => d.DefinitionId == x.DressId) || (x.OwnershipMode == 1 ? x.ExpiresAtUnixSeconds != 0 : x.OwnershipMode != 2 || x.ExpiresAtUnixSeconds == 0)))
            throw new InvalidDataException("Dress owner level, identity, active ownership or unsupported timed ownership is invalid.");
        foreach (var item in domain.Dresses)
            if (item.StrengthenLevel < 1 || item.StrengthenLevel > Rules.MaximumStrengthenLevel || item.StrengthenLevel > checked(ownerLevel * Rules.StrengthenLevelMultiplier) ||
                item.BreakthroughLevel > Catalog.BreakthroughMaximum(Catalog.Get(item.DressId).Quality) || item.BreakthroughLevel > checked(ownerLevel * Rules.BreakthroughOwnerLevelMultiplier))
                throw new InvalidDataException("Dress growth exceeds its original quality or owner-level limits.");
    }
    private static bool ValidCost(DressPaidCost cost) => cost is not null && cost.Quantity > 0 &&
        (cost.Kind == "Strengthen" && (cost.RewardType == 52 && cost.DefinitionId == 0 || cost.RewardType == 4 && cost.DefinitionId == Rules.StrengthenItemId) ||
         cost.Kind == "Breakthrough" && (cost.RewardType == 52 && cost.DefinitionId == 0 || cost.RewardType == 4 &&
             Rules.BreakthroughLevels.SelectMany(x => x.Qualities).SelectMany(x => x.ItemCosts).Any(x => x.RewardType == cost.RewardType && x.DefinitionId == cost.DefinitionId)));

    public static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat is Version or TimedUseFormat or TimedEventFormat or StrengthenAllFormat;

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if (!IsReceipt(operation))
        {
            if (command == Command) throw new InvalidDataException("Dress command has no frozen source receipt.");
            return;
        }
        var receipt = JsonSerializer.Deserialize<DressReceipt>(operation.Response) ?? throw new InvalidDataException("Dress receipt is null.");
        _ = ReadReceipt(operation, receipt.AccountId, command, receipt);
    }
    private static DressReceipt ReadReceipt(OperationRecord operation, ulong accountId, ushort command, DressReceipt? parsed = null)
    {
        var r = parsed ?? JsonSerializer.Deserialize<DressReceipt>(operation.Response) ?? throw new InvalidDataException("Dress receipt is null.");
        var expectedCommand = r.Version == StrengthenAllFormat ? StrengthenAllCommand : Command;
        var validSource = r.Version switch
        {
            Version => DressSourceCatalog.IsAcceptedSourceSha256(r.SourceSha256),
            StrengthenAllFormat => r.SourceSha256 == DressSourceCatalog.SourceSha256,
            TimedUseFormat or TimedEventFormat => r.SourceSha256 == DressTimedWireSchema.SourceSha256,
            _ => false
        };
        if (operation.ReceiptFormat != r.Version || !validSource || r.PolicySha256 != DressSourceCatalog.PolicySha256 ||
            r.AccountId != accountId || r.Command != command || command != expectedCommand || r.Request is null || r.Response is null ||
            Hash(r.Request) != operation.RequestSha256 || r.CommittedAtMs != operation.CommittedAtMs || r.WorldBefore is null || r.WorldAfter is null || r.StateBefore is null || r.StateAfter is null)
            throw new InvalidDataException("Dress frozen source, account, command, request or time identity differs.");
        return r;
    }
    public static void ValidateCommitted(SaveData data, OperationRecord operation, ByteString operationId, ulong accountId, ushort command) =>
        _ = CheckHistoryStep(data, operation, operationId, accountId, command);

    internal static DressState? ReadBattlePredecessor(SaveData history, string battleKey, ulong accountId, EnterWorldResponse world)
    {
        var audit = history.FormationReceiptAudit ?? throw new InvalidDataException("Dress battle replay requires authenticated receipt order.");
        // During pre-commit validation the new battle has not registered its own receipt yet.
        var prior = audit.CurrentReceipts.TakeWhile(row => row.OperationKey != battleKey)
            .LastOrDefault(row => row.AccountId == accountId && IsReceipt(history.Operations[row.OperationKey]));
        if (prior is null) return null;
        var receipt = ReadReceipt(history.Operations[prior.OperationKey], accountId, prior.Command);
        if (!Equals(EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter).Dress, world.Dress))
            throw new InvalidDataException("Frozen battle dress differs from its authenticated preceding dress result.");
        return JsonSerializer.Deserialize<DressState>(receipt.StateAfter);
    }

    internal sealed record CheckedHistoryStep(byte[] BeforeState, byte[] AfterState, byte[] BeforeDress, byte[] AfterDress);

    internal static CheckedHistoryStep CheckHistoryStep(SaveData data, OperationRecord operation, ByteString operationId, ulong accountId, ushort command)
    {
        var receipt = ReadReceipt(operation, accountId, command);
        var before = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore); var after = EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
        if (before.Profile.Baseline.Role.PlayerId != accountId || after.Profile.Baseline.Role.PlayerId != accountId) throw new InvalidDataException("Dress frozen world belongs to another account.");
        var account = new AccountRecord
        {
            AccountId = accountId, Username = "frozen-dress-transition", PasswordSalt = [], PasswordHash = [], ResumeCredential = [], RegistrationId = [], RegistrationRequestHash = "",
            World = receipt.WorldBefore, DressState = JsonSerializer.Deserialize<DressState>(receipt.StateBefore)
        };
        ValidateInvestments(account, before); RequireOpen(before);
        var beforeDress = before.Dress.ToByteArray();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs);
        if (receipt.Version == StrengthenAllFormat)
        {
            var featureRequest = ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
            ParseStrengthenAllRequest(featureRequest, receipt.Request);
            if (!featureRequest.OperationId.Equals(operationId))
                throw new InvalidDataException("Dress strengthen-all signed operation ID differs.");
            var outcome = ApplyStrengthenAll(account, before, at);
            ResourceRecovery.AfterMutation(before);
            NightMarketBuffEffects.Evaluate(before, at);
            if (!StateBytes(account.DressState).SequenceEqual(receipt.StateAfter) || !EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
                throw new InvalidDataException("Dress strengthen-all paid transition or private investment differs from exact source execution.");
            var expectedFeature = BuildStrengthenAllResponse(outcome, after, replayed: false);
            if (!expectedFeature.ToByteArray().SequenceEqual(receipt.Response))
                throw new InvalidDataException("Dress strengthen-all frozen response differs from its real state mutation.");
            ValidateInvestments(account, after);
            return new(receipt.StateBefore, receipt.StateAfter, beforeDress, after.Dress.ToByteArray());
        }
        var request = OperateDressRequest.Parser.ParseFrom(receipt.Request); if (receipt.Version != TimedEventFormat) ValidateRequest(request);
        if (!request.OperationId.Equals(operationId) || request.Operation == DressOperation.PreviewReset) throw new InvalidDataException("Dress signed operation ID differs or a read-only preview was persisted as a mutation.");
        var predecessorItems = before.Inventory.Baseline.Items.Select(x => x.ItemId).ToArray();
        var response = receipt.Version == TimedEventFormat
            ? ApplyExpiry(account, before, request, at)
            : Apply(account, before, request, at, data.TicketSigningKey, receipt.Version == Version ? receipt.SourceSha256 : DressSourceCatalog.SourceSha256);
        ResourceRecovery.AfterMutation(before);
        NightMarketBuffEffects.Evaluate(before, at);
        if (!StateBytes(account.DressState).SequenceEqual(receipt.StateAfter) || !EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
            throw new InvalidDataException("Dress actual paid transition or private investment differs from exact source execution.");
        Reconcile(response.Mutation, after, request.DressId, false, predecessorItems);
        if (!response.ToByteArray().SequenceEqual(receipt.Response)) throw new InvalidDataException("Dress frozen response differs from its real state mutation.");
        ValidateInvestments(account, after);
        return new(receipt.StateBefore, receipt.StateAfter, beforeDress, after.Dress.ToByteArray());
    }

    public static void ValidateHistory(SaveData data) => ValidateHistory(data, null);

    // Cold open can reuse exact same-root semantic checks from its operation loop, never from another snapshot.
    internal static void ValidateHistory(SaveData data, IReadOnlyDictionary<string, CheckedHistoryStep>? checkedSteps)
    {
        var history = (data.FormationReceiptAudit?.CurrentReceipts ?? [])
            .Where(entry => IsReceipt(data.Operations[entry.OperationKey]))
            .ToLookup(entry => entry.AccountId);
        foreach (var account in data.Accounts.Where(x => x.World is not null))
        {
            var world = ReadExpiryWorld(account);
            ValidateInvestments(account, world);
            var state = StateBytes(null);
            byte[]? last = null;
            foreach (var entry in history[account.AccountId])
            {
                var step = checkedSteps is not null ? checkedSteps[entry.OperationKey] : CheckHistoryStep(data, data.Operations[entry.OperationKey],
                    ByteString.CopyFrom(Convert.FromHexString(entry.OperationKey.Split('/')[2])), account.AccountId, entry.Command);
                if (!step.BeforeState.AsSpan().SequenceEqual(state) || last is not null && !last.AsSpan().SequenceEqual(step.BeforeDress))
                    throw new InvalidDataException("Dress signed history has a missing predecessor or unexplained ownership transition.");
                state = step.AfterState;
                last = step.AfterDress;
            }
            if (!state.AsSpan().SequenceEqual(StateBytes(account.DressState)) ||
                (last is not null ? !last.AsSpan().SequenceEqual(world.Dress.ToByteArray()) : Domain(world).Dresses.Count != 0))
                throw new InvalidDataException("Current dress domain and actual investment are not terminal signed payment history.");
        }
    }
    private static byte[] EconomicWorld(EnterWorldResponse world)
    { var copy = world.Clone(); copy.Heroes.Clear(); copy.Formation.Baseline = FormationHiddenWeaponPower.Attach(copy.Formation.Baseline, null, 0); return copy.ToByteArray(); }
    private static void ValidateRequest(OperateDressRequest request)
    {
        if (request.OperationId.Length != 16 || request.Operation is < DressOperation.Equip or > DressOperation.Activate ||
            (request.DressId == 0 ? request.Operation != DressOperation.Equip : !Rules.Definitions.Any(x => x.DefinitionId == request.DressId)) ||
            (request.Operation == DressOperation.ConfirmReset ? request.PreviewToken.Length <= 32 : request.PreviewToken.Length != 0))
            throw Reject(ResultCode.BadPayload, "时装请求需要16字节操作标识、原操作及永久目标；仅还原确认携带签名预览。");
    }
}
