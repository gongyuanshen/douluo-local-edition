using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    public static void ValidateInvestments(AccountRecord account, EnterWorldResponse world)
    {
        if (world.SoulWeapons.Count != 1 || world.SoulWeapons[0].BaselineChunk is null || Domain(world).BaselineChunk.ChunkCount != 1 || Domain(world).BaselineChunk.ChunkIndex != 0 ||
            Domain(world).ForgeState is null || Domain(world).ForgeState.CurrentSmith is < 1 or > 5 || Domain(world).BagCapacity != 270)
            throw new InvalidDataException("Soul-weapon world requires its one original complete baseline, smith and capacity.");
        var items = Items(world); var ids = items.Select(x => x.SoulWeaponInstanceId).ToArray();
        if (ids.Any(x => x == 0) || ids.Distinct().Count() != ids.Length || items.Length > Domain(world).BagCapacity ||
            items.Where(x => x.OwnerHeroInstanceId != 0).Select(x => x.OwnerHeroInstanceId).Distinct().Count() != items.Count(x => x.OwnerHeroInstanceId != 0) ||
            Domain(world).ShopPurchases.Select(x => x.OfferId).Distinct().Count() != Domain(world).ShopPurchases.Count ||
            Domain(world).ShopPurchases.Any(x => !Catalog.Source.GetProperty("fragment_shop").EnumerateArray().Any(r => N(r, "defineid") == x.OfferId) || x.Purchased == 0 || x.DayKey != 0))
            throw new InvalidDataException("Soul-weapon instance, owner or shop purchase identities are invalid.");
        var state = account.SoulWeaponState;
        if (state is null)
        {
            if (items.Length != 0 || Domain(world).ForgeState.CurrentSmith != 1 || Domain(world).ShopPurchases.Count != 0)
                throw new InvalidDataException("Unknown nonempty legacy soul-weapon state has no actual paid history; it cannot be guessed.");
            return;
        }
        if (state.Version != Version || state.NextInstanceId == 0 || state.Investments is null || state.WashSessions is null || !state.Investments.Keys.Order().SequenceEqual(ids.Order()) || ids.Any(x => x >= state.NextInstanceId))
            throw new InvalidDataException("Soul-weapon allocation cursor and actual investment identities are invalid.");
        var heroes = world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).Where(x => !PartnerCatalog.IsMaterialDefinition(x.HeroDefinitionId)).Select(x => x.HeroInstanceId).ToHashSet();
        foreach (var item in items)
        {
            if (item.OwnerHeroInstanceId != 0 && !heroes.Contains(item.OwnerHeroInstanceId)) throw new InvalidDataException("Soul-weapon owner is not an actual nonmaterial hero.");
            var copy = item.Clone(); Catalog.Apply(copy);
            if (item.Attributes is null || !item.Attributes.Equals(copy.Attributes) || !Equals(item.NextStrengthenAttributes, copy.NextStrengthenAttributes) ||
                item.PendingWashes.Select(x => x.Position).Distinct().Count() != item.PendingWashes.Count || item.PendingWashes.Any(x => x.Locked || item.Washes.Any(w => w.Position == x.Position && w.Locked)))
                throw new InvalidDataException("Soul-weapon published source attributes or pending candidates are inconsistent.");
            copy.Washes.Clear(); copy.Washes.Add(item.PendingWashes.Select(x => x.Clone())); Catalog.Apply(copy);
            var investment = state.Investments[item.SoulWeaponInstanceId];
            if (investment is null || !Catalog.ContainsDefinition(investment.OriginalDefinitionId) || investment.Origin is not ("Compose" or "RefundedMaterial") || investment.Costs is null || investment.Costs.Any(x => !ValidCost(x)))
                throw new InvalidDataException("Soul-weapon actual origin or cultivation payment ledger is malformed.");
        }
        foreach (var (key, session) in state.WashSessions)
            if (key.Length != 32 || !key.All(char.IsAsciiHexDigit) || session is null || session.InstanceId == 0 || session.InstanceId >= state.NextInstanceId || session.Fingerprint is null ||
                session.Fingerprint.Length != 64 || !session.Fingerprint.All(char.IsAsciiHexDigit) || !session.Stopped && !ids.Contains(session.InstanceId))
                throw new InvalidDataException("Soul-weapon cumulative wash session is malformed.");
    }
    private static bool ValidCost(SoulWeaponPaidCost cost)
    {
        if (cost is null || cost.Quantity == 0) return false;
        return cost.Kind switch
        {
            "StrengthenWeapon" => cost.RewardType == 34 && Catalog.ContainsDefinition(cost.DefinitionId),
            "Strengthen" => cost.RewardType == 4 && (Policy.GetProperty("strengthen_materials").EnumerateArray().Any(x => N(x, "definition_id") == cost.DefinitionId) || cost.DefinitionId is >= 53003 and <= 53006),
            "Star" => cost.RewardType == 4 && (cost.DefinitionId == N(Policy, "star_item_id") || cost.DefinitionId is >= 53003 and <= 53006),
            "Advance" => cost.RewardType == 4 && (cost.DefinitionId == 40681 || cost.DefinitionId == 64078 || cost.DefinitionId is >= 53003 and <= 53006),
            "Wash" => cost.RewardType == 4 && cost.DefinitionId == N(Policy, "wash_item_id"),
            "Cast" => cost.RewardType == 4 && Policy.GetProperty("cast_soul_materials").EnumerateArray().Any(x => N(x, "goods_definition_id") == cost.DefinitionId),
            "CastDiamond" => cost.RewardType == 95 && cost.DefinitionId == 0,
            "Lock" => cost.RewardType == 95 && cost.DefinitionId == 0,
            _ => false
        };
    }
    public static void ValidateOperationSource(OperationRecord operation, ushort? command = null)
    {
        if (operation.ReceiptFormat is not (Version or CastUpgradeVersion or SyncMirrorVersion)) return;
        var receipt = JsonSerializer.Deserialize<SoulWeaponReceipt>(operation.Response) ?? throw new InvalidDataException("Soul-weapon receipt is null.");
        _ = ReadReceipt(operation, receipt.AccountId, command ?? receipt.Command);
    }
    private static SoulWeaponReceipt ReadReceipt(OperationRecord operation, ulong accountId, ushort command)
    {
        var r = JsonSerializer.Deserialize<SoulWeaponReceipt>(operation.Response) ?? throw new InvalidDataException("Soul-weapon receipt is null.");
        var expectedValid = command == 259
            ? operation.ReceiptFormat is CastUpgradeVersion or SyncMirrorVersion && r.Version == operation.ReceiptFormat
            : operation.ReceiptFormat == Version && r.Version == Version;
        if (!expectedValid || r.SourceSha256 != SoulWeaponSourceCatalog.SourceSha256 || r.PolicySha256 != SoulWeaponSourceCatalog.PolicySha256 ||
            r.AccountId != accountId || r.Command != command || command is not (97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 108 or 188 or 259) ||
            r.Request is null || r.Response is null || Hash(r.Request) != operation.RequestSha256 || r.CommittedAtMs != operation.CommittedAtMs || r.WorldBefore is null || r.WorldAfter is null || r.StateBefore is null || r.StateAfter is null || r.Draws is null)
            throw new InvalidDataException("Soul-weapon frozen rule, account, command, request or time identity differs.");
        return r;
    }
    public static void ValidateCommitted(SaveData data, OperationRecord operation, ByteString operationId, ulong accountId, ushort command)
    {
        var receipt = ReadReceipt(operation, accountId, command);
        var before = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore); var after = EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
        if (before.Profile.Baseline.Role.PlayerId != accountId || after.Profile.Baseline.Role.PlayerId != accountId) throw new InvalidDataException("Soul-weapon frozen world belongs to another account.");
        var account = new AccountRecord
        {
            AccountId = accountId, Username = "frozen-soul-weapon-transition", PasswordSalt = [], PasswordHash = [], ResumeCredential = [], RegistrationId = [], RegistrationRequestHash = "",
            World = receipt.WorldBefore, SoulWeaponState = JsonSerializer.Deserialize<SoulWeaponState>(receipt.StateBefore)
        };
        ValidateInvestments(account, before); RequireOpen(before); var index = 0;
        int Draw(int upper)
        {
            if (index >= receipt.Draws.Length || receipt.Draws[index].Upper != upper || receipt.Draws[index].Value < 0 || receipt.Draws[index].Value >= upper)
                throw new InvalidDataException("Soul-weapon frozen RNG does not match its original source population.");
            return receipt.Draws[index++].Value;
        }
        if (command == 259 && operation.ReceiptFormat == SyncMirrorVersion)
        {
            var featureRequest = Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
            _ = ParseSyncMirrorRequest(featureRequest, []);
            if (!featureRequest.OperationId.Equals(operationId)) throw new InvalidDataException("Soul-weapon sync-mirror signed operation ID differs from its request.");
            var outcome = ApplySyncMirror(account, before, featureRequest, DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs), data.TicketSigningKey);
            Refresh(before);
            NightMarketBuffEffects.Evaluate(before, DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs));
            if (receipt.Draws.Length != 0 || !StateBytes(account.SoulWeaponState).SequenceEqual(receipt.StateAfter) || !EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
                throw new InvalidDataException("Soul-weapon sync-mirror transition or private investment differs from exact source execution.");
            Reconcile(outcome.MirrorResponse.Mutation, after, false, EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Inventory.Baseline.Items.Select(x => x.ItemId));
            var expectedFeature = BuildSyncMirrorResponse(outcome, after, replayed: false);
            if (!expectedFeature.ToByteArray().SequenceEqual(receipt.Response))
                throw new InvalidDataException("Soul-weapon sync-mirror frozen response differs from its real state mutation.");
            ValidateInvestments(account, after);
            return;
        }
        if (command == 259)
        {
            var featureRequest = Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
            var (instanceId, position) = ParseCastUpgradeRequest(featureRequest, []);
            if (!featureRequest.OperationId.Equals(operationId)) throw new InvalidDataException("Soul-weapon cast-upgrade signed operation ID differs from its request.");
            var (castResponse, upgraded) = ApplyCastUpgrade(account, before, featureRequest, Draw);
            Refresh(before);
            NightMarketBuffEffects.Evaluate(before, DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs));
            if (index != receipt.Draws.Length || !StateBytes(account.SoulWeaponState).SequenceEqual(receipt.StateAfter) || !EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
                throw new InvalidDataException("Soul-weapon cast-upgrade transition, frozen draw or private investment differs from exact source execution.");
            Reconcile(castResponse.Mutation, after, false, EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Inventory.Baseline.Items.Select(x => x.ItemId));
            var expectedFeature = BuildCastUpgradeResponse(
                instanceId.ToString(System.Globalization.CultureInfo.InvariantCulture), position,
                upgraded.AttributeType, upgraded.Value, castResponse, after, replayed: false);
            if (!expectedFeature.ToByteArray().SequenceEqual(receipt.Response))
                throw new InvalidDataException("Soul-weapon cast-upgrade frozen response differs from its real state mutation.");
            ValidateInvestments(account, after);
            return;
        }
        var request = ParseRequest(command, receipt.Request); ValidateRequest(command, request);
        if (!OperationId(request).Equals(operationId)) throw new InvalidDataException("Soul-weapon signed operation ID differs from its request.");
        var response = Apply(command, request, account, before, DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs), Draw, data.TicketSigningKey);
        Refresh(before); CompleteWash(command, request, account, before);
        NightMarketBuffEffects.Evaluate(before, DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs));
        if (index != receipt.Draws.Length || !StateBytes(account.SoulWeaponState).SequenceEqual(receipt.StateAfter) || !EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
            throw new InvalidDataException("Soul-weapon actual paid transition, frozen draw or private investment differs from exact source execution.");
        Reconcile(Mutation(response), after, false, EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Inventory.Baseline.Items.Select(x => x.ItemId));
        if (!response.ToByteArray().SequenceEqual(receipt.Response)) throw new InvalidDataException("Soul-weapon frozen response differs from its real state mutation.");
        ValidateInvestments(account, after);
    }
    public static void ValidateHistory(SaveData data)
    { foreach (var account in data.Accounts.Where(x => x.World is not null)) ValidateHistory(data, account, EnterWorldResponse.Parser.ParseFrom(account.World)); }
    public static void ValidateHistory(SaveData data, AccountRecord account, EnterWorldResponse world)
    {
        ValidateInvestments(account, world); var state = StateBytes(null); byte[]? last = null; var found = false;
        foreach (var entry in (data.FormationReceiptAudit?.CurrentReceipts ?? []).Where(x => x.AccountId == account.AccountId))
        {
            var operation = data.Operations[entry.OperationKey]; if (operation.ReceiptFormat is not (Version or CastUpgradeVersion or SyncMirrorVersion)) continue;
            var receipt = ReadReceipt(operation, account.AccountId, entry.Command);
            if (!receipt.StateBefore.SequenceEqual(state) || last is not null && !WeaponsOnly(last).SequenceEqual(WeaponsOnly(receipt.WorldBefore)))
                throw new InvalidDataException("Soul-weapon signed history has a missing predecessor or unexplained domain transition.");
            ValidateCommitted(data, operation, ByteString.CopyFrom(Convert.FromHexString(entry.OperationKey.Split('/')[2])), account.AccountId, entry.Command);
            state = receipt.StateAfter; last = receipt.WorldAfter; found = true;
        }
        if (!state.SequenceEqual(StateBytes(account.SoulWeaponState)) || found && !WeaponsOnly(last!).SequenceEqual(WeaponsOnly(world.ToByteArray())) || !found && Items(world).Length != 0)
            throw new InvalidDataException("Current soul-weapon domain and private state are not terminal signed payment history.");
    }
    private static byte[] EconomicWorld(EnterWorldResponse world)
    { var copy = world.Clone(); copy.Heroes.Clear(); copy.Formation.Baseline = FormationHiddenWeaponPower.Attach(copy.Formation.Baseline, null, 0); return copy.ToByteArray(); }
    private static byte[] WeaponsOnly(byte[] bytes)
    { var copy = new EnterWorldResponse(); copy.SoulWeapons.Add(EnterWorldResponse.Parser.ParseFrom(bytes).SoulWeapons.Select(x => x.Clone())); return copy.ToByteArray(); }
    private static IMessage ParseRequest(ushort command, byte[] bytes) => command switch
    {
        97 => ChangeSoulWeaponLoadoutRequest.Parser.ParseFrom(bytes), 98 => ComposeSoulWeaponRequest.Parser.ParseFrom(bytes), 99 => StrengthenSoulWeaponRequest.Parser.ParseFrom(bytes),
        100 => AdvanceSoulWeaponRequest.Parser.ParseFrom(bytes), 101 => StarSoulWeaponRequest.Parser.ParseFrom(bytes), 102 => ToggleSoulWeaponWashLockRequest.Parser.ParseFrom(bytes),
        103 => ProposeSoulWeaponWashRequest.Parser.ParseFrom(bytes), 104 => AcceptSoulWeaponWashRequest.Parser.ParseFrom(bytes), 105 => CastSoulWeaponRequest.Parser.ParseFrom(bytes),
        106 => ForgeSoulWeaponRequest.Parser.ParseFrom(bytes), 108 => PurchaseSoulWeaponShopRequest.Parser.ParseFrom(bytes), 188 => ConfirmSoulWeaponLifecycleRequest.Parser.ParseFrom(bytes),
        _ => throw new InvalidDataException("Unsupported soul-weapon receipt command.")
    };
    private static void ValidateRequest(ushort command, IMessage request)
    {
        if (OperationId(request).Length != 16) throw Reject(ResultCode.BadPayload, "魂兵操作标识必须为16字节。");
        var valid = command switch
        {
            97 => request is ChangeSoulWeaponLoadoutRequest r && r.SoulWeaponInstanceId != 0 && r.Operation is SoulWeaponLoadoutOperation.Equip or SoulWeaponLoadoutOperation.Unequip && (r.Operation != SoulWeaponLoadoutOperation.Equip || r.HeroInstanceId != 0),
            98 => request is ComposeSoulWeaponRequest r && Catalog.ContainsDefinition(r.SoulWeaponDefinitionId) && r.ComposeCount is > 0 and <= 270,
            99 => request is StrengthenSoulWeaponRequest r && r.SoulWeaponInstanceId != 0 && (r.Mode == SoulWeaponStrengthenMode.OneClick && r.DesiredLevelGain is > 0 and <= 359 && r.Materials.Count == 0 ||
                r.Mode == SoulWeaponStrengthenMode.Manual && r.DesiredLevelGain == 0 && r.Materials.Count > 0 && r.Materials.Aggregate(0uL, (n, x) => n + x.Quantity) is > 0 and <= 5 &&
                r.Materials.All(x => x.Quantity > 0 && (x.Kind == SoulWeaponMaterialKind.Item && x.SoulWeaponInstanceId == 0 && Policy.GetProperty("strengthen_materials").EnumerateArray().Any(m => N(m, "definition_id") == x.DefinitionId) ||
                    x.Kind == SoulWeaponMaterialKind.Fragment && x.SoulWeaponInstanceId == 0 && x.DefinitionId is >= 53003 and <= 53006 || x.Kind == SoulWeaponMaterialKind.Weapon && x.SoulWeaponInstanceId != 0 && x.Quantity == 1 && Catalog.ContainsDefinition(x.DefinitionId))) &&
                r.Materials.Select(x => (x.Kind, x.DefinitionId, x.SoulWeaponInstanceId)).Distinct().Count() == r.Materials.Count),
            100 => request is AdvanceSoulWeaponRequest r && r.SoulWeaponInstanceId != 0,
            101 => request is StarSoulWeaponRequest r && r.SoulWeaponInstanceId != 0,
            102 => request is ToggleSoulWeaponWashLockRequest r && r.SoulWeaponInstanceId != 0 && r.Position is >= 1 and <= 11,
            103 => request is ProposeSoulWeaponWashRequest r && r.SoulWeaponInstanceId != 0 && (r.Mode == SoulWeaponWashMode.Single && r.AutoSessionId.Length == 0 && r.DesiredTotal == 1 || r.Mode == SoulWeaponWashMode.Auto && r.AutoSessionId.Length == 16 && r.DesiredTotal is > 0 and <= int.MaxValue),
            104 => request is AcceptSoulWeaponWashRequest r && r.SoulWeaponInstanceId != 0,
            105 => request is CastSoulWeaponRequest r && r.SoulWeaponInstanceId != 0 && r.Position is >= 1 and <= 11 && Policy.GetProperty("cast_soul_materials").EnumerateArray().Any(x => N(x, "goods_definition_id") == r.MaterialDefinitionId),
            106 => request is ForgeSoulWeaponRequest r && r.RunCount is 1 or 20 or 200,
            108 => request is PurchaseSoulWeaponShopRequest r && r.Quantity is > 0 and <= int.MaxValue && Catalog.Source.GetProperty("fragment_shop").EnumerateArray().Any(x => N(x, "defineid") == r.OfferId),
            188 => request is ConfirmSoulWeaponLifecycleRequest r && r.PreviewToken.Length > 32 && r.Kind is SoulWeaponLifecycleKind.Recycle or SoulWeaponLifecycleKind.Rebirth or SoulWeaponLifecycleKind.Mirror,
            _ => false
        };
        if (!valid) throw Reject(ResultCode.BadPayload, "魂兵请求需要完整原协议目标、材料、模式及数量。");
    }
}
