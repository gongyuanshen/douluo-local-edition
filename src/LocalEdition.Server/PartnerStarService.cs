using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PartnerStarReceipt(string RuleVersion,string SourceSha256,byte[] Request,byte[] Response);
public sealed class PartnerStarService
{
    public const string Feature="partner-star";
    public const string Version="partner-star-local-v1";
    public const string Kind="PartnerStarUpgrade";
    private static readonly Lazy<Dictionary<uint,(uint Fragment,uint Base)>> Rules=new(()=>
    {
        using var input=typeof(PartnerStarService).Assembly.GetManifestResourceStream("PartnerStar.development.json")??throw new InvalidDataException("Partner star original development source is missing.");
        using var output=new MemoryStream();input.CopyTo(output);var bytes=output.ToArray();
        if(FormationReceiptPolicy.Hash(bytes)!=PartnerInvestmentLedger.DevelopmentSource)throw new InvalidDataException("Partner star original development source hash differs.");
        using var document=JsonDocument.Parse(bytes);var root=document.RootElement;
        var counts=root.GetProperty("partnerFragmentComposeRules").EnumerateArray().Where(x=>x.GetProperty("color").GetUInt32() is >=3 and <=6)
            .ToDictionary(x=>x.GetProperty("color").GetUInt32(),x=>x.GetProperty("requiredCount").GetUInt32());
        var rules=root.GetProperty("partners").EnumerateArray().Where(x=>!x.GetProperty("isStarter").GetBoolean()&&x.GetProperty("color").GetUInt32() is >=3 and <=6&&
            x.GetProperty("experienceType").GetUInt32()==0&&x.GetProperty("fragmentDefinitionId").GetUInt32()>0)
            .ToDictionary(x=>x.GetProperty("definitionId").GetUInt32(),x=>(x.GetProperty("fragmentDefinitionId").GetUInt32(),counts[x.GetProperty("color").GetUInt32()]));
        if(rules.Count!=151||!counts.OrderBy(x=>x.Key).Select(x=>x.Value).SequenceEqual(new uint[]{10,40,80,150}))throw new InvalidDataException("Partner star151 original composition range differs.");
        return rules;
    });

    public GetFeatureViewResponse GetView(ulong accountId, GetFeatureViewRequest request) =>
        throw Reject(ResultCode.UnsupportedCommand, "伙伴星级已下线。");

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request) =>
        throw Reject(ResultCode.UnsupportedCommand, "伙伴星级已下线。");

    public static bool Eligible(HeroSummary hero,PartnerCatalog catalog)=>hero.HeroInstanceId>1&&!PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)&&
        catalog.ByDefinition(hero.HeroDefinitionId) is {Color:>=3 and <=6,FragmentId:>0,FragmentsPerHero:>0,ExperienceType:0};
    public static (ulong Fragments,ulong Coins) Cost(PartnerDefinition definition,uint target)
    {
        if(target is <1 or >5||definition.Color is <3 or >6||definition.FragmentId==0||definition.ExperienceType!=0)
            throw new InvalidDataException("Partner star cost is outside the approved original partner composition rules.");
        var fragments=checked((ulong)definition.FragmentsPerHero*target);return(fragments,checked(fragments*1000));
    }
    internal static (ulong Id,uint Expected) Parse(ExecuteFeatureActionRequest request)
    {
        if(request.Feature!=Feature||request.Action!="upgrade"||request.OperationId.Length!=16||
            !request.Equals(new ExecuteFeatureActionRequest{Feature=Feature,Action="upgrade",OperationId=request.OperationId,PayloadJson=request.PayloadJson}))
            throw Reject(ResultCode.BadPayload,"伙伴星级请求需要upgrade及16字节操作编号。");
        try
        {
            using var document=JsonDocument.Parse(request.PayloadJson.Memory);var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"expected_star","hero_id","rule_version"})||
                root.GetProperty("hero_id").ValueKind!=JsonValueKind.String||!TryId(root.GetProperty("hero_id").GetString()!,out var id)||
                !root.GetProperty("expected_star").TryGetUInt32(out var expected)||expected>5||root.GetProperty("rule_version").ValueKind!=JsonValueKind.String)
                throw new JsonException("Expected exact hero_id decimal string, expected_star uint0–5 and rule_version string.");
            if(root.GetProperty("rule_version").GetString()!=Version)throw Reject(ResultCode.RequestConflict,"伙伴星级规则版本已变化，请重新读取。");
            return(id,expected);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or KeyNotFoundException)
        {throw Reject(ResultCode.BadPayload,"伙伴星级请求无效："+error.Message);}
    }
    internal static void ValidateOperation(string key,OperationRecord record)
    {
        var receipt=JsonSerializer.Deserialize<PartnerStarReceipt>(record.Response)??throw new InvalidDataException("Partner star receipt is null.");
        var request=ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);var(id,expected)=Parse(request);
        var proof=record.PartnerInvestment??throw new InvalidDataException("Partner star payment lacks its independently anchored proof.");
        var before=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)).Single(x=>x.HeroInstanceId==id);
        var after=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter)).Single(x=>x.HeroInstanceId==id);
        if(!Rules.Value.TryGetValue(before.HeroDefinitionId,out var rule)||before.HeroInstanceId<=1||expected>=5)throw new InvalidDataException("Partner star receipt has an ineligible original definition or star cursor.");
        var fragments=checked((ulong)rule.Base*(expected+1));var coins=checked(fragments*1000);
        if(record.ReceiptFormat!=Version||receipt.RuleVersion!=Version||receipt.SourceSha256!=PartnerInvestmentLedger.DevelopmentSource||proof.Kind!=Kind||proof.SourceRule!=Version||proof.HeroInstanceId!=id||
            key!=$"{proof.AccountId}/259/{Convert.ToHexString(request.OperationId.Span)}"||record.RequestSha256!=FormationReceiptPolicy.Hash(receipt.Request)||
            before.StarLevel!=expected||after.StarLevel!=expected+1||before.HeroDefinitionId!=after.HeroDefinitionId||
            !proof.Costs.SequenceEqual(new[]{new PartnerPaidCost(4,rule.Fragment,fragments,true),new PartnerPaidCost(52,0,coins,true)})||
            proof.Claims.Length!=0||proof.Consumed.Length!=0)
            throw new InvalidDataException("Partner star receipt differs from its exact actor, original composition cost or single-star transition.");
        var stable=before.Clone();stable.StarLevel=after.StarLevel;
        // Only derived combat fields are recomputed by the shared growth formula.
        stable.Attack=after.Attack;stable.Health=after.Health;stable.PhysicalDefense=after.PhysicalDefense;stable.MagicDefense=after.MagicDefense;
        stable.BreakthroughDisplayAttack=after.BreakthroughDisplayAttack;stable.BreakthroughDisplayHealth=after.BreakthroughDisplayHealth;
        stable.BreakthroughDisplayPhysicalDefense=after.BreakthroughDisplayPhysicalDefense;stable.BreakthroughDisplayMagicDefense=after.BreakthroughDisplayMagicDefense;
        stable.NextBreakthroughAttack=after.NextBreakthroughAttack;stable.NextBreakthroughHealth=after.NextBreakthroughHealth;
        stable.NextBreakthroughPhysicalDefense=after.NextBreakthroughPhysicalDefense;stable.NextBreakthroughMagicDefense=after.NextBreakthroughMagicDefense;stable.CombatPower=after.CombatPower;
        if(!stable.Equals(after))throw new InvalidDataException("Partner star altered skills, level, cultivation or non-four-dimensional properties.");
        using var body=JsonDocument.Parse(ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response).ResultJson.Memory);
        if(body.RootElement.GetProperty("replayed").GetBoolean()||body.RootElement.GetProperty("projection").GetProperty("star_level").GetUInt32()!=after.StarLevel)
            throw new InvalidDataException("Partner star committed result differs from its real star transition.");
    }

    internal static void ValidateState(SaveData data,ulong accountId,EnterWorldResponse world)
    {
        var state=new Dictionary<ulong,(uint Definition,uint Star)>();
        var history = data.FormationReceiptAudit?.CurrentReceipts ?? [];
        for (var index = 0; index < history.Length; index++)
        {
            var entry = history[index];
            if(entry.AccountId!=accountId)continue;var record=data.Operations[entry.OperationKey];
            if(record.PartnerInvestment is{} proof)
            {
                var before=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore));var after=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter));
                foreach(var hero in before)Check(hero);if(proof.Kind==HeroMirrorService.Kind&&state.TryGetValue(proof.HeroInstanceId,out var mirrored))state[proof.HeroInstanceId]=(HeroMirrorService.Target(proof),mirrored.Star);
                if(proof.Kind==Kind){ValidateOperation(entry.OperationKey,record);var target=after.Single(x=>x.HeroInstanceId==proof.HeroInstanceId);state[target.HeroInstanceId]=(target.HeroDefinitionId,target.StarLevel);}
                if (proof.Kind == PartnerStarRetirement.Kind)
                {
                    var prefix = new PartnerInvestmentLedger.HistoryPrefix(history[..index]
                        .Select(row => KeyValuePair.Create(row.OperationKey, data.Operations[row.OperationKey])).ToArray());
                    if (!PartnerStarRetirement.Claims(prefix, accountId, proof.HeroInstanceId).SequenceEqual(proof.Claims)
                        || !state.Remove(proof.HeroInstanceId))
                        throw new InvalidDataException("Partner star retirement did not settle the exact unsettled owned star costs.");
                }
                foreach(var hero in after)Check(hero);
                var afterIds=after.Select(y=>y.HeroInstanceId).ToHashSet();
                foreach(var removed in before)if(!afterIds.Contains(removed.HeroInstanceId))state.Remove(removed.HeroInstanceId);
            }
            if(record.PartnerRecovery is{} recovery)
            {
                foreach(var hero in All(EnterWorldResponse.Parser.ParseFrom(recovery.WorldBefore)))Check(hero);
                foreach(var id in recovery.Plan.RemovedIds)state.Remove(id);
                foreach(var hero in recovery.Plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom))
                {if(hero.StarLevel!=0)throw new InvalidDataException("Recovered star body must be cleared and its paid costs settled.");state.Remove(hero.HeroInstanceId);}
                foreach(var hero in All(EnterWorldResponse.Parser.ParseFrom(recovery.WorldAfter)))Check(hero);
            }
        }
        foreach(var hero in All(world))Check(hero);
        void Check(HeroSummary hero)
        {
            if(hero.StarLevel>5||hero.StarLevel>0&&(hero.HeroInstanceId<=1||!Rules.Value.ContainsKey(hero.HeroDefinitionId))||
                (state.TryGetValue(hero.HeroInstanceId,out var paid)?paid!=(hero.HeroDefinitionId,hero.StarLevel):hero.StarLevel!=0))
                throw new InvalidDataException("Saved partner star has no continuous independently protected original-instance payment history.");
        }
    }
    private static bool TryId(string text,out ulong id)=>ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out id)&&id>0&&N(id)==text;
    private static string N(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static HeroSummary[] All(EnterWorldResponse world)=>world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).ToArray();
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}

public sealed record PartnerStarPublication(uint Command,WorldPublicationStamp Stamp,EnterWorldResponse World,IMessage Body);
public static class PartnerStarProtocol
{
    public const int Field=19015;
    public const string Version="partner-star-full-publication-v1";
    public static byte[] Stamp(IMessage body,uint command,EnterWorldResponse world,WorldPublicationStamp stamp)
    {
        RequireBody(body,command);var(plain,old)=Separate(body);
        if(old is not null)throw new InvalidDataException("Partner star publication is already stamped.");
        var snapshot=Snapshot(world);ValidateSnapshot(snapshot,stamp.AccountId);
        if(!WorldPublicationPolicy.IsActivationId(stamp.ActivationId))throw new InvalidDataException("Partner star publication activation is invalid.");
        using var payload=new MemoryStream();using(var writer=new CodedOutputStream(payload,true))
        {
            void Text(int id,string value){writer.WriteTag(id,WireFormat.WireType.LengthDelimited);writer.WriteString(value);}
            void Number(int id,ulong value){writer.WriteTag(id,WireFormat.WireType.Varint);writer.WriteUInt64(value);}
            Text(1,Version);Number(2,command);Number(3,stamp.AccountId);Text(4,PartnerInvestmentLedger.DevelopmentSource);
            Text(5,stamp.ActivationId);Number(6,stamp.CommitSequence);Text(7,FormationReceiptPolicy.Hash(plain));
            writer.WriteTag(8,WireFormat.WireType.LengthDelimited);writer.WriteBytes(snapshot.ToByteString());writer.Flush();
        }
        using var result=new MemoryStream();result.Write(plain);using(var writer=new CodedOutputStream(result,true))
        {writer.WriteTag(Field,WireFormat.WireType.LengthDelimited);writer.WriteBytes(ByteString.CopyFrom(payload.ToArray()));writer.Flush();}
        HeartMethodProtocol.RequireFrameSize(result.Length);return result.ToArray();
    }
    public static PartnerStarPublication Read(IMessage response,uint command,ulong accountId)
    {
        RequireBody(response,command);var(plain,payload)=Separate(response);
        if(payload is null)throw new InvalidDataException("Partner star response lacks its exact current publication.");
        var text=new Dictionary<int,string>();var number=new Dictionary<int,ulong>();byte[]? world=null;var seen=new HashSet<int>();
        using(var reader=new CodedInputStream(payload))
        {
            uint tag;while((tag=reader.ReadTag())!=0)
            {
                var id=WireFormat.GetTagFieldNumber(tag);var wire=WireFormat.GetTagWireType(tag);
                if(!seen.Add(id))throw new InvalidDataException("Partner star publication repeats a field.");
                if(id is 1 or 4 or 5 or 7&&wire==WireFormat.WireType.LengthDelimited)text.Add(id,reader.ReadString());
                else if(id is 2 or 3 or 6&&wire==WireFormat.WireType.Varint)number.Add(id,reader.ReadUInt64());
                else if(id==8&&wire==WireFormat.WireType.LengthDelimited)world=reader.ReadBytes().ToByteArray();
                else throw new InvalidDataException("Partner star publication has an unknown field or wire type.");
            }
        }
        if(!seen.Order().SequenceEqual(Enumerable.Range(1,8))||text[1]!=Version||text[4]!=PartnerInvestmentLedger.DevelopmentSource||
            number[2]!=command||number[3]!=accountId||!WorldPublicationPolicy.IsActivationId(text[5])||text[7]!=FormationReceiptPolicy.Hash(plain))
            throw new InvalidDataException("Partner star publication source, owner, command, activation or original body hash differs.");
        var snapshot=EnterWorldResponse.Parser.ParseFrom(world!);ValidateSnapshot(snapshot,accountId);
        return new(command,new(text[5],number[6],accountId),snapshot,response.Descriptor.Parser.ParseFrom(plain));
    }
    private static void ValidateSnapshot(EnterWorldResponse world,ulong accountId)
    {
        if(accountId==0||world.Profile?.Baseline?.Role?.PlayerId!=accountId||world.Inventory?.Baseline is null||world.Wallet?.Baseline is null||
            world.Formation?.Baseline is null||world.Heroes.Count==0||world.Heroes.Any(x=>x.BaselineChunk is null)||world.Ready is null||
            world.Ready.ServerTimeMs==0||world.Ready.ServerTimeMs>long.MaxValue||!world.Equals(Snapshot(world)))
            throw new InvalidDataException("Partner star publication has incomplete, foreign or unauthorized world domains.");
        ResourceRecovery.Validate(world);
    }
    private static EnterWorldResponse Snapshot(EnterWorldResponse world)
    {var result=HeartMethodProtocol.SnapshotOnly(world);result.Ready=world.Ready.Clone();return result;}
    private static(byte[] Plain,byte[]? Payload) Separate(IMessage response)
    {
        var raw=response.ToByteArray();using var clean=new MemoryStream();byte[]? payload=null;using var reader=new CodedInputStream(raw);
        while(!reader.IsAtEnd)
        {
            var start=reader.Position;var tag=reader.ReadTag();
            if(WireFormat.GetTagFieldNumber(tag)==Field)
            {if(payload is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Partner star publication marker is duplicate or has another wire type.");payload=reader.ReadBytes().ToByteArray();}
            else{reader.SkipLastField();clean.Write(raw,checked((int)start),checked((int)(reader.Position-start)));}
        }
        return(clean.ToArray(),payload);
    }
    private static void RequireBody(IMessage body,uint command)
    {
        if(!(command==258&&body is GetFeatureViewResponse||command==259&&body is ExecuteFeatureActionResponse)||body.Descriptor.FindFieldByNumber(Field) is not null)
            throw new InvalidDataException("Partner star publication command/body differs or collides with an original field.");
    }
}
