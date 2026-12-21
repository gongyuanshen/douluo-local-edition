using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DivineWingService
{
    public ExecuteFeatureActionResponse ConvertBagGem(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire = default)
    {
        var (sourceId, targetId) = ParseGemConvertFeatureRequest(request, wire);
        var requestBytes = request.ToByteArray();
        var requestHash = Hash(requestBytes);
        var key = $"{accountId}/{FeatureActionCommand}/{Convert.ToHexString(request.OperationId.Span)}";
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at = clock.GetUtcNow();
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: at);
            ValidateInvestments(account, world);
            RequireOpen(world);
            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.ReceiptFormat != Version || previous.RequestSha256 != requestHash)
                    throw Reject(ResultCode.RequestConflict, "神翼宝石转换操作标识已用于不同请求。");
                _ = ReadReceipt(previous, accountId, FeatureActionCommand);
                var replayGem = Catalog.Gem(sourceId);
                if (!Catalog.TryGemConversionDiamondCost(replayGem.Level, out var replayCost))
                    throw new InvalidDataException("Divine-wing gem-conversion replay references an unpriced gem level.");
                return BuildGemConvertFeatureResponse(sourceId, targetId, replayGem.Level, replayCost, world, replayed: true);
            }
            var before = world.ToByteArray();
            var beforeState = StateBytes(account.DivineWingState);
            var (gemLevel, diamondCost) = ApplyBagGemConvert(world, sourceId, targetId);
            Refresh(world, account);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            account.World = world.ToByteArray();
            var response = BuildGemConvertFeatureResponse(sourceId, targetId, gemLevel, diamondCost, world, replayed: false);
            var receipt = new DivineWingReceipt(Version, DivineWingSourceCatalog.SourceSha256, DivineWingSourceCatalog.PolicySha256,
                accountId, FeatureActionCommand, requestBytes, response.ToByteArray(), before, account.World,
                beforeState, StateBytes(account.DivineWingState), [], at.ToUnixTimeMilliseconds());
            var record = new OperationRecord
            {
                ReceiptFormat = Version,
                RequestSha256 = requestHash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                CommittedAtMs = at.ToUnixTimeMilliseconds()
            };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, request.OperationId, accountId, FeatureActionCommand);
            store.RegisterFinalReceipt(data, key, record);
            return ExecuteFeatureActionResponse.Parser.ParseFrom(response.ToByteArray());
        });
    }

    public ConvertDivineWingGemWireResponse ConvertBagGemWire(ulong accountId, ReadOnlySpan<byte> payload)
    {
        ConvertDivineWingGemWireRequest request;
        try { request = ConvertDivineWingGemWireRequest.ParseFrom(payload); }
        catch (Exception error) when (error is InvalidProtocolBufferException or InvalidDataException)
        {
            throw Reject(ResultCode.BadPayload, "神翼宝石转换协议载荷无效：" + error.Message);
        }
        return ConvertBagGem(accountId, request);
    }

    public ConvertDivineWingGemWireResponse ConvertBagGem(ulong accountId, ConvertDivineWingGemWireRequest request)
    {
        var (sourceId, targetId) = ValidateGemConvertWireRequest(request);
        var requestBytes = request.ToByteArray();
        var requestHash = Hash(requestBytes);
        var key = $"{accountId}/{ConvertGemCommand}/{Convert.ToHexString(request.OperationId.Span)}";
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at = clock.GetUtcNow();
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: at);
            ValidateInvestments(account, world);
            RequireOpen(world);
            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.ReceiptFormat != Version || previous.RequestSha256 != requestHash)
                    throw Reject(ResultCode.RequestConflict, "神翼宝石转换操作标识已用于不同请求。");
                var priorReceipt = ReadReceipt(previous, accountId, ConvertGemCommand);
                var replay = ConvertDivineWingGemWireResponse.ParseFrom(priorReceipt.Response);
                replay.Mutation ??= new DivineWingMutation();
                Reconcile(replay.Mutation, world, true, replay.Mutation.ItemStacks.Select(x => x.ItemId).ToArray());
                var currentIds = Items(world).Select(x => x.DivineWingInstanceId).ToHashSet();
                foreach (var retired in Items(EnterWorldResponse.Parser.ParseFrom(priorReceipt.WorldBefore))
                    .Concat(Items(EnterWorldResponse.Parser.ParseFrom(priorReceipt.WorldAfter)))
                    .Select(x => x.DivineWingInstanceId).Distinct().Where(id => !currentIds.Contains(id)))
                    if (!replay.Mutation.RemovedDivineWingInstanceIds.Contains(retired))
                        replay.Mutation.RemovedDivineWingInstanceIds.Add(retired);
                return replay;
            }
            var before = world.ToByteArray();
            var beforeState = StateBytes(account.DivineWingState);
            _ = ApplyBagGemConvert(world, sourceId, targetId);
            Refresh(world, account);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            var response = BuildGemConvertWireResponse(world, replayed: false,
                EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
            account.World = world.ToByteArray();
            var receipt = new DivineWingReceipt(Version, DivineWingSourceCatalog.SourceSha256, DivineWingSourceCatalog.PolicySha256,
                accountId, ConvertGemCommand, requestBytes, response.ToByteArray(), before, account.World,
                beforeState, StateBytes(account.DivineWingState), [], at.ToUnixTimeMilliseconds());
            var record = new OperationRecord
            {
                ReceiptFormat = Version,
                RequestSha256 = requestHash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                CommittedAtMs = at.ToUnixTimeMilliseconds()
            };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, request.OperationId, accountId, ConvertGemCommand);
            store.RegisterFinalReceipt(data, key, record);
            return ConvertDivineWingGemWireResponse.ParseFrom(response.ToByteArray());
        });
    }

    public static ulong GemConvertGrossDiamondCost(OperationRecord record)
    {
        if (record.ReceiptFormat != Version)
            throw new InvalidDataException("Divine-wing gem-conversion receipt format differs.");
        var receipt = JsonSerializer.Deserialize<DivineWingReceipt>(record.Response)
            ?? throw new InvalidDataException("Divine-wing gem-conversion receipt is null.");
        if (receipt.Command is not (FeatureActionCommand or ConvertGemCommand))
            throw new InvalidDataException("Divine-wing gem-conversion receipt has an unexpected command.");
        _ = ReadReceipt(record, receipt.AccountId, receipt.Command);
        var (sourceId, _) = ParseGemConvertSelectors(receipt.Command, receipt.Request);
        var gem = Catalog.Gem(sourceId);
        if (!Catalog.TryGemConversionDiamondCost(gem.Level, out var cost))
            throw new InvalidDataException("Divine-wing gem-conversion receipt references a non-convertible level.");
        return cost;
    }

    private static (uint GemLevel, ulong DiamondCost) ApplyBagGemConvert(EnterWorldResponse world, uint sourceId, uint targetId)
    {
        var sourceGem = Catalog.TryGem(sourceId);
        if (sourceGem is null || !Catalog.TryGemConversionDiamondCost(sourceGem.Level, out var diamondCost))
            throw Reject(ResultCode.DivineWingGemConflict, Catalog.GemConversion.RejectionMessage);
        var targetGem = Catalog.TryGem(targetId);
        if (targetGem is null || targetGem.Level != sourceGem.Level || targetGem.DefinitionId == sourceGem.DefinitionId)
            throw Reject(ResultCode.DivineWingGemConflict, "请选择另一种同等级的10至14级神石。");
        var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == sourceId);
        if (stack is null || stack.Quantity < 1)
            throw Reject(ResultCode.DivineWingMaterialNotEnough, "背包中的待转换神石不足。");
        var diamonds = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == 3);
        if (diamonds is null || diamonds.Balance < diamondCost)
            throw Reject(ResultCode.DivineWingCurrencyNotEnough, "钻石不足。");
        Pay(world, 4, sourceId, 1);
        Pay(world, 95, 0, diamondCost);
        Add(world, 4, targetId, 1);
        return (sourceGem.Level, diamondCost);
    }

    private static ExecuteFeatureActionResponse BuildGemConvertFeatureResponse(
        uint sourceId, uint targetId, uint gemLevel, ulong diamondCost, EnterWorldResponse world, bool replayed)
    {
        var sourceQuantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == sourceId)?.Quantity ?? 0;
        var targetQuantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == targetId)?.Quantity ?? 0;
        var body = new
        {
            feature = GemConvertFeature,
            action = GemConvertAction,
            replayed,
            source_gem_definition_id = sourceId,
            target_gem_definition_id = targetId,
            gem_level = gemLevel,
            diamond_cost = diamondCost,
            source_quantity = sourceQuantity,
            target_quantity = targetQuantity
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        foreach (var itemId in new[] { sourceId, targetId }.Distinct().Order())
        {
            var qty = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == itemId)?.Quantity ?? 0;
            response.ItemStacks.Add(new ItemStack { ItemId = itemId, Quantity = qty });
        }
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        return response;
    }

    private static ConvertDivineWingGemWireResponse BuildGemConvertWireResponse(
        EnterWorldResponse world, bool replayed, IEnumerable<uint> priorItems)
    {
        var response = new ConvertDivineWingGemWireResponse { Mutation = new DivineWingMutation() };
        Reconcile(response.Mutation, world, replayed, priorItems);
        return response;
    }

    internal static (uint SourceGemDefinitionId, uint TargetGemDefinitionId) ParseGemConvertFeatureRequest(
        ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != GemConvertFeature || request.Action != GemConvertAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "神翼宝石转换请求需要规范的特性键、动作与16字节操作号。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.Memory);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected JSON object.");
            var names = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length != 2 || !names.Contains("source_gem_definition_id") || !names.Contains("target_gem_definition_id"))
                throw new JsonException("Expected source_gem_definition_id and target_gem_definition_id.");
            var srcProp = root.GetProperty("source_gem_definition_id");
            var dstProp = root.GetProperty("target_gem_definition_id");
            if (srcProp.ValueKind != JsonValueKind.Number || !srcProp.TryGetUInt32(out var sourceId) || sourceId == 0 ||
                dstProp.ValueKind != JsonValueKind.Number || !dstProp.TryGetUInt32(out var targetId) || targetId == 0)
                throw new JsonException("Expected positive integer source_gem_definition_id and target_gem_definition_id.");
            return (sourceId, targetId);
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "神翼宝石转换请求体无效：" + error.Message);
        }
    }

    internal static (uint SourceGemDefinitionId, uint TargetGemDefinitionId) ValidateGemConvertWireRequest(ConvertDivineWingGemWireRequest request)
    {
        if (request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "神翼操作或累计动作标识必须为16字节。");
        if (request.SourceGemDefinitionId == 0 || request.TargetGemDefinitionId == 0)
            throw Reject(ResultCode.BadPayload, "神翼宝石转换请求必须指定合法的源神石与目标神石定义。");
        return (request.SourceGemDefinitionId, request.TargetGemDefinitionId);
    }

    private static (uint SourceGemDefinitionId, uint TargetGemDefinitionId) ParseGemConvertSelectors(ushort command, byte[] requestBytes) =>
        command switch
        {
            FeatureActionCommand => ParseGemConvertFeatureRequest(ExecuteFeatureActionRequest.Parser.ParseFrom(requestBytes), []),
            ConvertGemCommand => ValidateGemConvertWireRequest(ConvertDivineWingGemWireRequest.ParseFrom(requestBytes)),
            _ => throw new InvalidDataException("Unsupported divine-wing gem-conversion command.")
        };

    private static InlayDivineWingGemResponse ApplyInlay(EnterWorldResponse world,InlayDivineWingGemRequest request)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,5);RequireSlot(item,request.Slot);
        var position=checked((int)request.Slot-1);var old=item.GemDefinitionIds[position];
        if(old==request.GemDefinitionId)throw Reject(ResultCode.DivineWingGemConflict,"该槽的神石未改变。");
        if(request.GemDefinitionId!=0)
        {
            var gem=Catalog.Gem(request.GemDefinitionId);
            if(item.GemDefinitionIds.Where((id,index)=>index!=position&&id!=0).Any(id=>Catalog.Gem(id).Type==gem.Type))
                throw Reject(ResultCode.DivineWingGemConflict,"同一神翼不能镶嵌重复类型的神石。");
            Pay(world,4,request.GemDefinitionId,1);
        }
        if(old!=0)
        {
            foreach(var cost in Catalog.RemoveCost(Catalog.Gem(old).Level).Costs)Pay(world,cost.RewardType,cost.DefinitionId,cost.Quantity);
            Add(world,4,old,1);
        }
        item.GemDefinitionIds[position]=request.GemDefinitionId;return new(){Mutation=new()};
    }
    private static ComposeDivineWingGemResponse ApplyGemCompose(EnterWorldResponse world,ComposeDivineWingGemRequest request,Func<int,int> draw)
    {
        var response=new ComposeDivineWingGemResponse{Mutation=new()};
        if(request.Mode==DivineWingGemComposeMode.Slotted)
        {
            var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,5);RequireSlot(item,request.Slot);
            var position=checked((int)request.Slot-1);var old=item.GemDefinitionIds[position];
            if(old==0)throw Reject(ResultCode.DivineWingGemConflict,"指定槽位没有神石。");
            var gem=Catalog.Gem(old);var next=Catalog.Source.Gems.SingleOrDefault(x=>x.Type==gem.Type&&x.Level==gem.Level+1)
                ??throw Reject(ResultCode.DivineWingMaxed,"该神石已达到最高等级。");
            Pay(world,4,old,Catalog.Source.SlottedGemComposeBagCount);item.GemDefinitionIds[position]=next.DefinitionId;
            response.ResultGemDefinitionId=next.DefinitionId;response.ResultCount=1;
            response.Rewards.Add(new DivineWingRewardSummary{RewardType=4,DefinitionId=next.DefinitionId,Quantity=1});return response;
        }
        var inputs=request.Materials.Select(x=>Catalog.Gem(x.GemDefinitionId)).ToArray();
        if(inputs.Select(x=>x.Level).Distinct().Count()!=1)throw Reject(ResultCode.BadPayload,"背包神石合成要求同一等级。");
        var level=inputs[0].Level;var candidates=Catalog.Source.Gems.Where(x=>x.Level==level+1).OrderBy(x=>x.DefinitionId).ToArray();
        if(candidates.Length==0)throw Reject(ResultCode.DivineWingMaxed,"该神石已达到最高等级。");
        foreach(var material in request.Materials)Pay(world,4,material.GemDefinitionId,material.Count);
        var uniform=inputs.Select(x=>x.Type).Distinct().Count()>1;
        for(uint index=0;index<request.BatchCount;index++)
        {
            var result=uniform?candidates[draw(candidates.Length)]:candidates.Single(x=>x.Type==inputs[0].Type);
            Add(world,4,result.DefinitionId,1);AddReward(response.Rewards,4,result.DefinitionId,1);
        }
        response.ResultCount=request.BatchCount;
        if(response.Rewards.Count==1)response.ResultGemDefinitionId=response.Rewards[0].DefinitionId;
        return response;
    }
    private static DecomposeDivineWingGemResponse ApplyGemDecompose(EnterWorldResponse world,DecomposeDivineWingGemRequest request,Func<int,int> draw)
    {
        var gem=Catalog.Gem(request.GemDefinitionId);var source=Catalog.Source;
        if(world.Profile.Baseline.Role.Level<source.GemDecomposeOpenLevel)throw Reject(ResultCode.DivineWingLevelNotEnough,"神石分解等级不足。");
        if(gem.Level<source.GemDecomposeMinimumLevel)throw Reject(ResultCode.DivineWingGemConflict,"该等级神石不可分解。");
        var candidates=source.Gems.Where(x=>x.Level==gem.Level-1).OrderBy(x=>x.DefinitionId).ToArray();
        Pay(world,4,request.GemDefinitionId,request.Count);
        Pay(world,95,0,checked((ulong)source.GemDecomposeDiamondFactor*(gem.Level*gem.Level+1)*request.Count));
        var response=new DecomposeDivineWingGemResponse{Mutation=new()};
        for(ulong index=0;index<checked((ulong)request.Count*source.GemDecomposeResultCount);index++)
        {
            var result=candidates[draw(candidates.Length)];Add(world,4,result.DefinitionId,1);AddReward(response.Rewards,4,result.DefinitionId,1);
        }
        return response;
    }
    private static void RequireSlot(DivineWingInstance item,uint slot)
    {
        if(slot==0||slot>item.GemDefinitionIds.Count||slot>Catalog.InlayRule(item.DivineWingDefinitionId).UnlockedSlotCount)
            throw Reject(ResultCode.DivineWingSlotLocked,"神翼神石槽尚未开放。");
    }
    private static void AddReward(Google.Protobuf.Collections.RepeatedField<DivineWingRewardSummary> rewards,uint type,uint id,ulong quantity)
    {
        var row=rewards.SingleOrDefault(x=>x.RewardType==type&&x.DefinitionId==id);
        if(row is null){row=new(){RewardType=type,DefinitionId=id};rewards.Add(row);}row.Quantity=checked(row.Quantity+quantity);
    }
}
