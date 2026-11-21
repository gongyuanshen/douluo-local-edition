using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    public SetSoulBoneImmunityResponse SetImmunity(ulong accountId, SetSoulBoneImmunityRequest request)
    {
        Operation(request.OperationId);
        if (request.Quantity != 1 || request.ItemId is not (40015 or 40016))
            throw Reject(ResultCode.BadPayload, "Native immunity uses exactly one of the two source truce tokens.");
        return _store.Commit(data =>
        {
            var (account, world, _, _, _) = Read(data, accountId);
            var key = Key(accountId, 49, request.OperationId);
            if (Replay(data, key, request, request.OperationId, 49, out var receipt))
            {
                var replay = SetSoulBoneImmunityResponse.Parser.ParseFrom(receipt.Response);
                Reconcile(replay.Mutation, world); replay.Mutation.Replayed = true; return replay;
            }
            var now = _clock.GetUtcNow(); ResourceRecovery.Settle(world, now);
            SpendItem(world, request.ItemId, 1);
            var state = Block(world).RobState;
            var hours = request.ItemId == 40015 ? _catalog.SoulBones.Source.ImmunitySmallHours : _catalog.SoulBones.Source.ImmunityLargeHours;
            state.ImmunityExpiresAtMs = checked(Math.Max(checked((ulong)now.ToUnixTimeMilliseconds()), state.ImmunityExpiresAtMs) + hours * 3600000uL);
            var response = new SetSoulBoneImmunityResponse { Mutation = Mutation(world, new ResourceGrantCommit()) };
            account.World = world.ToByteArray();
            Save(data, key, 49, request, response, [], [], 0);
            return response;
        });
    }

    public ClaimSoulBoneAchievementResponse ClaimAchievement(ulong accountId, ClaimSoulBoneAchievementRequest request)
    {
        Operation(request.OperationId);
        if (!_catalog.Achievements.TryGetValue(request.AchievementDefinitionId, out var definition))
            throw Reject(ResultCode.SoulBoneAchievementNotReady, "Soul-bone achievement is absent from the complete92-row source.");
        return _store.Commit(data =>
        {
            var (account, world, _, _, _) = Read(data, accountId);
            var key = Key(accountId, 50, request.OperationId);
            if (Replay(data, key, request, request.OperationId, 50, out var receipt))
            {
                var replay = ClaimSoulBoneAchievementResponse.Parser.ParseFrom(receipt.Response);
                Reconcile(replay.Mutation, world); replay.Mutation.Replayed = true; return replay;
            }
            var state = Block(world).Achievements.Single(row => row.AchievementDefinitionId == request.AchievementDefinitionId);
            var previous = _catalog.Achievements.Values.SingleOrDefault(row => row.NextDefinitionId == definition.DefinitionId);
            if (state.Claimed || state.Progress < definition.RequiredProgress || previous is not null &&
                !Block(world).Achievements.Single(row => row.AchievementDefinitionId == previous.DefinitionId).Claimed)
                throw Reject(ResultCode.SoulBoneAchievementNotReady, "Achievement requires its actual source progress, an unclaimed state and the previous claim in the same chain.");
            ResourceRecovery.Settle(world, _clock.GetUtcNow());
            var grant = _rewards.Grant(account, world, _clock.GetUtcNow(), definition.Rewards.Select(row => new ResourceRewardSummary
                { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }));
            state.Claimed = true;
            var response = new ClaimSoulBoneAchievementResponse { Mutation = Mutation(world, grant) };
            account.World = world.ToByteArray();
            Save(data, key, 50, request, response, [], [], 0);
            return response;
        });
    }

    private SoulBoneMutation Mutation(EnterWorldResponse world, ResourceGrantCommit grant)
    {
        _rewards.Reconcile(grant, world);
        var result = new SoulBoneMutation { SoulBoneUpserts = { grant.SoulBoneUpserts.Select(row => row.Clone()) } };
        result.ItemStacks.Add(grant.ItemStacks.Select(row => row.Clone()));
        Reconcile(result, world);
        return result;
    }

    private void Reconcile(SoulBoneMutation mutation, EnterWorldResponse world)
    {
        var current = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToDictionary(row => row.SoulBoneInstanceId);
        for (var index = 0; index < mutation.SoulBoneUpserts.Count; index++)
        {
            var prior = mutation.SoulBoneUpserts[index];
            if (!current.TryGetValue(prior.SoulBoneInstanceId, out var item) || item.SoulBoneDefinitionId != prior.SoulBoneDefinitionId)
                throw Reject(ResultCode.RequestConflict, "Achievement was already claimed and its actual soul-bone reward was consumed or transformed; resynchronize, it will not be granted again.");
            mutation.SoulBoneUpserts[index] = item.Clone();
        }
        var grant = new ResourceGrantCommit(); _rewards.Reconcile(grant, world);
        mutation.ItemStacks.Clear(); mutation.ItemStacks.Add(grant.ItemStacks.Select(row => row.Clone()));
        mutation.CurrencyBalances.Clear(); mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        mutation.RobState = Block(world).RobState.Clone();
        mutation.Achievements.Clear(); mutation.Achievements.Add(Block(world).Achievements.Select(row => row.Clone()));
        mutation.AffectedHeroes.Clear(); mutation.AffectedHeroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower;
        mutation.PlayerLevel = world.Profile.Baseline.Role.Level; mutation.PlayerExperience = world.Profile.Baseline.Experience;
        mutation.RequiredPlayerExperience = _growth.RequiredExperience(world.Profile.Baseline.Role.Level);
    }

    private void Reconcile(SoulBoneRobMutation mutation, EnterWorldResponse world)
    {
        var grant = new ResourceGrantCommit(); _rewards.Reconcile(grant, world);
        mutation.ItemStacks.Clear(); mutation.ItemStacks.Add(grant.ItemStacks.Select(row => row.Clone()));
        mutation.CurrencyBalances.Clear(); mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        mutation.RobState = Block(world).RobState.Clone();
        mutation.Achievements.Clear(); mutation.Achievements.Add(Block(world).Achievements.Select(row => row.Clone()));
        mutation.ProtagonistUpsert = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1).Clone();
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower;
        mutation.PlayerLevel = world.Profile.Baseline.Role.Level; mutation.PlayerExperience = world.Profile.Baseline.Experience;
        mutation.RequiredPlayerExperience = _growth.RequiredExperience(world.Profile.Baseline.Role.Level);
    }

    private static void SpendItem(EnterWorldResponse world, uint itemId, ulong amount)
    {
        var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == itemId);
        if (stack is null || stack.Quantity < amount) throw Reject(ResultCode.ItemNotEnough, $"Source item{itemId} has insufficient owned quantity.");
        stack.Quantity -= amount;
        if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
    }

    private bool Replay(SaveData data, string key, IMessage request, ByteString id, ushort command, out SoulBoneRobReceipt receipt)
    {
        receipt = null!;
        if (!data.Operations.TryGetValue(key, out var operation)) return false;
        if (operation.RequestSha256 != Hash(request.ToByteArray()))
            throw Reject(ResultCode.RequestConflict, "Soul-bone rob operation ID was already committed with different parameters.");
        ValidateCommitted(operation, id, command);
        receipt = JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)!;
        if (operation.ReceiptFormat == PvpReceiptFormat)
            ValidatePvpSourceReceipt(data, key, receipt, operation.CommittedAtMs);
        else
            ValidateSourceReceipt(receipt, operation.CommittedAtMs);
        return true;
    }

    private void Save(SaveData data, string key, ushort command, IMessage request, IMessage response,
        IReadOnlyList<SoulBoneRobRandomDraw> draws, IReadOnlyList<SoulBoneRobBattleEvidence> battles, uint energyItems,SoulCoreDungeonContext? frozenCore=null,TitleCombatContext? frozenTitle=null,
        uint? festivalWindowId=null,NormalDropReward[]? festivalRewards=null,long? committedAtMs=null)
    {
        var owner=data.Accounts.Single(x=>x.AccountId==ulong.Parse(key.Split('/')[0],System.Globalization.CultureInfo.InvariantCulture));
        var coreBefore=battles.Count==0?null:frozenCore;
        if(battles.Count!=0&&owner.SoulCore is not null&&coreBefore is null)throw new InvalidDataException("Core NPC robbery is missing the actual pre-battle Core source snapshot.");
        var effectiveFestivalWindowId = battles.Count == 0 ? null : festivalWindowId;
        var effectiveFestivalRewards = effectiveFestivalWindowId is null ? null : (festivalRewards ?? []);
        var receipt = new SoulBoneRobReceipt(SoulBoneRobCatalog.Version, SoulBoneRobCatalog.ManifestSha256, command,
            request.ToByteArray(), response.ToByteArray(), draws.ToArray(), battles.ToArray(), energyItems,coreBefore,battles.Count==0?null:frozenTitle,
            effectiveFestivalWindowId, effectiveFestivalRewards);
        var actualCommittedAtMs = committedAtMs ?? _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var operation = new OperationRecord { ReceiptFormat = coreBefore is null?SoulBoneRobCatalog.Version:CoreContextReceiptFormat,
            SoulBoneRobRuleVersion = SoulBoneRobCatalog.Version, SoulBoneRobSourceSha256 = SoulBoneRobCatalog.ManifestSha256,
            RequestSha256 = Hash(receipt.Request),TitleContext=receipt.TitleBefore, Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
            CommittedAtMs = actualCommittedAtMs,
            TaskRuleVersion = command == 48 && battles.Count != 0 ? TaskCatalog.Version : null,
            TaskSourceSha256 = command == 48 && battles.Count != 0 ? TaskCatalog.ManifestSha256 : null };
        ValidateCommitted(operation, command switch
        {
            48 => RobSoulBoneRequest.Parser.ParseFrom(receipt.Request).ActionId,
            49 => SetSoulBoneImmunityRequest.Parser.ParseFrom(receipt.Request).OperationId,
            50 => ClaimSoulBoneAchievementRequest.Parser.ParseFrom(receipt.Request).OperationId,
            _ => throw new InvalidDataException("Unknown soul-bone rob commit command.")
        }, command);
        ValidateSourceReceipt(receipt, actualCommittedAtMs);
        data.Operations.Add(key, operation);
        if(coreBefore is not null||receipt.TitleBefore is not null||effectiveFestivalWindowId is not null)FormationReceiptPolicy.AddCurrent(data,key,operation);
    }
}
