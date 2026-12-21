using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.ItemUse.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record RemainingInventoryReceipt(string InventoryBoxFormat, string RuleVersion, string SourceSha256,
    uint Command, uint ItemId, uint OptionId, uint Quantity, byte[] Request, byte[] Mutation, RandomBoxDrawAudit? Draw);

public sealed class RemainingInventoryCatalog
{
    public const string SourceVersion = "historical-remaining-source-boxes-v1";
    public const string SourceManifestSha256 = "32FCDAED7C90112B856B5A6A50122274A5619B29514A1A14E43D4C17D2337087";
    public const string ActivityVersion = "historical-remaining-activity-boxes-local-v1";
    public const string ActivityManifestSha256 = "D855A38C9422D3E56801D7D5D7FCFA9D5D7480E67ED263607B79C79AB7E03501";
    public const string WeightVersion = "historical-remaining-weight-boxes-local-v1";
    public const string WeightManifestSha256 = "11F2FAAEAA79E3E8E8408F3BD7A21D7C8E640B486EB21DB0C34107016FDB2958";
    public const string IdentityVersion = "historical-remaining-identity-boxes-v1";
    public const string IdentityManifestSha256 = "20C2535D60E5A4C08E88110E372D62EEA12A2B146B3D6E2BC715851E3E4F4964";
    public const string B03Version = "remaining-inventory-b03-boxes-v1";
    public const string B03ManifestSha256 = "CAA08BB0568BDB4CDAAFECA64FCB966223E2B476074341470F9F72DE9996A8F1";
    public const string ReceiptFormat = "historical-remaining-inventory-receipt-v1";
    private sealed record Package(string Name, string Folder, string Version, string Hash,string RulesFile="InventoryBoxRules.json");
    // Each stage is enabled only after its own real unavailable RED has been preserved.
    private static readonly Package[] ActivePackages = [new("source","remaining-inventory-source-boxes",SourceVersion,SourceManifestSha256),
        new("activity","remaining-inventory-activity-boxes",ActivityVersion,ActivityManifestSha256),
        new("weights","remaining-inventory-weight-boxes",WeightVersion,WeightManifestSha256),
        new("identity","remaining-inventory-identity-boxes",IdentityVersion,IdentityManifestSha256),
        new("b03","remaining-inventory-b03-boxes",B03Version,B03ManifestSha256),
        new(B03HuanghunInventoryCatalog.PackageName,B03HuanghunInventoryCatalog.PackageName,B03HuanghunInventoryCatalog.Version,B03HuanghunInventoryCatalog.SourceSha256),
        new("six",SixBoxDependencyCatalog.Folder,SixBoxDependencyCatalog.Version,SixBoxDependencyCatalog.ManifestSha256),
        new("six-tools",SixBoxDependencyCatalog.Folder,SixBoxDependencyCatalog.Version,SixBoxDependencyCatalog.ManifestSha256,"DependencyBoxRules.json"),
        new("title-gifts",TitleSourceGiftCatalog.Folder,TitleSourceGiftCatalog.Version,TitleSourceGiftCatalog.ManifestSha256),
        new("red-partner-choice","red-partner-choice-v1","red-partner-choice-v1","0493DC8F912D2B211ACC7BEF9591450B799CFEBC898C77EB7274DEF39D51E760"),
        new("partner-choice-remainder","partner-choice-remainder-v1","partner-choice-remainder-v1","324428C7E6DDE3943E6DF8759A91DDC8FBEEAC2C5A93DA86703EA76C2F24035D"),
        new("divine-wing",DivineWingSourceCatalog.Folder,DivineWingSourceCatalog.Version,DivineWingSourceCatalog.ManifestSha256),
        new("dress",DressSourceCatalog.Folder,DressSourceCatalog.Version,DressSourceCatalog.ManifestSha256),
        new(WonderlandMediumResourcePackCatalog.PackageName,WonderlandMediumResourcePackCatalog.PackageName,WonderlandMediumResourcePackCatalog.Version,WonderlandMediumResourcePackCatalog.SourceSha256),
        new(DragonTreasureRankBoxCatalog.PackageName,DragonTreasureRankBoxCatalog.PackageName,DragonTreasureRankBoxCatalog.Version,DragonTreasureRankBoxCatalog.SourceSha256),
        new(CrossServerHegemonyBoxCatalog.PackageName,CrossServerHegemonyBoxCatalog.PackageName,CrossServerHegemonyBoxCatalog.Version,CrossServerHegemonyBoxCatalog.SourceSha256),
        new(Hh6SoulCoreBoxCatalog.PackageName,Hh6SoulCoreBoxCatalog.PackageName,Hh6SoulCoreBoxCatalog.Version,Hh6SoulCoreBoxCatalog.SourceSha256),
        new(DropComplianceInventoryCatalog.PackageName,"banxia-inventory",DropComplianceInventoryCatalog.Version,DropComplianceInventoryCatalog.SourceSha256)];
    private sealed record SourceRule(Package Package, InventoryBoxRule? Box, RandomBoxRule? Random);
    private static readonly Package LegacyTitlePackage = new("title-gifts-v1",TitleSourceGiftCatalog.LegacyFolder,
        TitleSourceGiftCatalog.LegacyVersion,TitleSourceGiftCatalog.LegacyManifestSha256);
    private static readonly Package DropCompliancePackage = ActivePackages.Single(row => row.Name == DropComplianceInventoryCatalog.PackageName);
    private static readonly IReadOnlyDictionary<uint,SourceRule> Expected = ReadExpected(ActivePackages);
    private static readonly IReadOnlyDictionary<uint,SourceRule> DropComplianceOverrideRules = BuildDropComplianceOverrides();
    private static readonly IReadOnlyDictionary<uint,SourceRule> LegacyTitleExpected = ReadExpected([LegacyTitlePackage]);
    public IReadOnlyDictionary<uint,InventoryBoxRule> Boxes { get; }
    public IReadOnlyDictionary<uint,RandomBoxRule> RandomBoxes { get; }

    public RemainingInventoryCatalog(string catalogRoot)
    {
        foreach(var package in ActivePackages.Append(LegacyTitlePackage))
        {
            // This single new source is embedded and SHA-checked; legacy vendor files and their pins stay untouched.
            if(package.Name==WonderlandMediumResourcePackCatalog.PackageName)
            {
                _=WonderlandMediumResourcePackCatalog.Definition();
                continue;
            }
            if(package.Name==DragonTreasureRankBoxCatalog.PackageName)
            {
                _=DragonTreasureRankBoxCatalog.ReadSource();
                continue;
            }
            if(package.Name==CrossServerHegemonyBoxCatalog.PackageName)
            {
                CrossServerHegemonyBoxCatalog.VerifySource();
                continue;
            }
            if(package.Name==Hh6SoulCoreBoxCatalog.PackageName)
            {
                Hh6SoulCoreBoxCatalog.VerifySource();
                continue;
            }
            if(package.Name==B03HuanghunInventoryCatalog.PackageName)
            {
                B03HuanghunInventoryCatalog.VerifySource();
                continue;
            }
            if(package.Name==DropComplianceInventoryCatalog.PackageName)
            {
                DropComplianceInventoryCatalog.VerifySource(catalogRoot);
                continue;
            }
            var root=Path.Combine(catalogRoot,package.Folder);
            using var manifest=JsonDocument.Parse(ReadVerified(root,"manifest.json",package.Hash));
            if(manifest.RootElement.GetProperty("ruleVersion").GetString()!=package.Version)
                throw new InvalidDataException("Remaining inventory package version changed.");
            var outputs=manifest.RootElement.GetProperty("outputs");
            foreach(var output in outputs.EnumerateObject())
            {
                var bytes=ReadVerified(root,output.Name,output.Value.GetString()!);
                if(output.Name=="ItemCatalog.bytes" && !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(catalogRoot,"banxia-random-boxes/ItemCatalog.bytes"))))
                    throw new InvalidDataException("Remaining inventory changed an old client catalog.");
                if(output.Name==package.RulesFile && !bytes.AsSpan().SequenceEqual(Embedded(package.Name)))
                    throw new InvalidDataException("Remaining inventory rules differ from the same frozen compiled source.");
            }
        }
        Boxes=Expected.Where(row=>row.Value.Box is not null).ToDictionary(row=>row.Key,row=>row.Value.Box!);
        RandomBoxes=Expected.Where(row=>row.Value.Random is not null).ToDictionary(row=>row.Key,row=>row.Value.Random!);
    }

    public static bool IsVersion(string? version)=>version==TitleSourceGiftCatalog.LegacyVersion || ActivePackages.Any(row=>row.Version==version);
    public static string VersionFor(uint itemId)=>DropComplianceOverrideRules.TryGetValue(itemId,out var ov)?ov.Package.Version:Expected[itemId].Package.Version;
    public static string HashFor(uint itemId)=>DropComplianceOverrideRules.TryGetValue(itemId,out var ov)?ov.Package.Hash:Expected[itemId].Package.Hash;
    public static string LegacyVersionFor(uint itemId)=>Expected[itemId].Package.Version;
    public static string LegacyHashFor(uint itemId)=>Expected[itemId].Package.Hash;

    // Only an already validated v1 receipt may retain its original result after this explicit source retirement.
    public static bool IsRetiredTitleReplay(OperationRecord operation,string currentVersion,string currentHash)=>
        operation.InventoryRuleVersion==TitleSourceGiftCatalog.LegacyVersion && operation.InventorySourceSha256==TitleSourceGiftCatalog.LegacyManifestSha256 &&
        currentVersion==TitleSourceGiftCatalog.Version && currentHash==TitleSourceGiftCatalog.ManifestSha256;

    // Preserve replay compatibility for historical fixed-box receipts committed before DropCompliance (U-03) replaced cash red packets.
    public static bool IsRetiredDropComplianceBoxReplay(OperationRecord operation,uint itemId,string currentVersion,string currentHash)=>
        DropComplianceInventoryCatalog.IsOverriddenBox(itemId) &&
        currentVersion==DropComplianceInventoryCatalog.Version && currentHash==DropComplianceInventoryCatalog.SourceSha256 &&
        operation.InventoryRuleVersion==InventoryCatalog.Version && operation.InventorySourceSha256==InventoryCatalog.ManifestSha256;

    // Preserve replay compatibility for historical divine-wing nested-box receipts committed under the 4.2 manifest SHA.
    public static bool IsRetiredDivineWingManifestReplay(OperationRecord operation,string currentVersion,string currentHash)=>
        currentVersion==DivineWingSourceCatalog.Version && currentHash==DivineWingSourceCatalog.ManifestSha256 &&
        operation.InventoryRuleVersion==DivineWingSourceCatalog.Version &&
        operation.InventorySourceSha256==DivineWingSourceCatalog.LegacyManifestSha256;

    // Preserve replay and audit compatibility for historical dress-source-v1 choice-box receipts committed before HH6 added 49039/49044.
    public static bool IsLegacyDressBoxReplay(OperationRecord operation,string currentVersion,string currentHash)=>
        operation.InventoryRuleVersion==DressSourceCatalog.Version && operation.InventorySourceSha256==DressSourceCatalog.LegacyManifestSha256 &&
        currentVersion==DressSourceCatalog.Version && currentHash==DressSourceCatalog.ManifestSha256;

    private static bool MatchesPackageHash(Package package,string? hash)=>
        hash==package.Hash ||
        (package.Name=="divine-wing" && DivineWingSourceCatalog.IsAcceptedManifestSha256(hash)) ||
        (package.Version==DressSourceCatalog.Version && hash==DressSourceCatalog.LegacyManifestSha256);

    public static byte[] Encode(uint command,IMessage request,ItemUseMutation mutation,RandomBoxDrawAudit? draw=null)
    {
        var (item,option,quantity)=Parameters(command,request.ToByteArray());
        return JsonSerializer.SerializeToUtf8Bytes(new RemainingInventoryReceipt(ReceiptFormat,VersionFor(item),HashFor(item),command,
            item,option,quantity,request.ToByteArray(),mutation.ToByteArray(),draw));
    }

    public static bool HasReceipt(OperationRecord operation)
    {
        if(operation.ReceiptFormat==ReceiptFormat || IsVersion(operation.InventoryRuleVersion))return true;
        if(operation.Response[0]!='{')return false;
        using var json=JsonDocument.Parse(operation.Response);
        return json.RootElement.TryGetProperty(nameof(RemainingInventoryReceipt.InventoryBoxFormat),out var value) && value.GetString()==ReceiptFormat;
    }

    public static ItemUseMutation Mutation(OperationRecord operation)=>ItemUseMutation.Parser.ParseFrom(
        HasReceipt(operation)?ReadReceipt(operation).Mutation:operation.Response);

    public static void Validate(OperationRecord operation,ushort? command=null,string? key=null)
    {
        var receipt=ReadReceipt(operation);
        var sources=receipt.RuleVersion==TitleSourceGiftCatalog.LegacyVersion ? LegacyTitleExpected : Expected;
        var found=receipt.RuleVersion==DropComplianceInventoryCatalog.Version && DropComplianceOverrideRules.TryGetValue(receipt.ItemId,out var source)
            || sources.TryGetValue(receipt.ItemId,out source);
        if(receipt.InventoryBoxFormat!=ReceiptFormat || operation.ReceiptFormat!=ReceiptFormat ||
            receipt.Request is not {Length:>0} || receipt.Mutation is not {Length:>0} ||
            !found || receipt.RuleVersion!=source!.Package.Version ||
            !MatchesPackageHash(source.Package,receipt.SourceSha256) || operation.InventoryRuleVersion!=source.Package.Version ||
            !MatchesPackageHash(source.Package,operation.InventorySourceSha256) || receipt.SourceSha256!=operation.InventorySourceSha256 ||
            command is not null && command!=receipt.Command ||
            operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null ||
            Convert.ToHexString(SHA256.HashData(receipt.Request))!=operation.RequestSha256)
            throw new InvalidDataException("Remaining inventory receipt lacks its exact command/item/request/source identity or carries an unrelated task event.");
        var (item,option,quantity)=Parameters(receipt.Command,receipt.Request);
        if(item!=receipt.ItemId || option!=receipt.OptionId || quantity!=receipt.Quantity || quantity==0)
            throw new InvalidDataException("Remaining inventory request selectors differ from the committed source contract.");
        var requestId=receipt.Command switch{54=>OpenFixedItemBoxRequest.Parser.ParseFrom(receipt.Request).OperationId,
            55=>OpenChoiceItemBoxRequest.Parser.ParseFrom(receipt.Request).OperationId,
            56=>AdvanceRandomItemBoxRequest.Parser.ParseFrom(receipt.Request).ActionId,_=>throw new InvalidDataException("Unexpected remaining inventory command.")};
        if(requestId.Length!=16 || key is not null && !key.EndsWith("/"+Convert.ToHexString(requestId.Span),StringComparison.Ordinal))
            throw new InvalidDataException("Remaining inventory receipt operation identity differs from its ledger key.");
        var mutation=ItemUseMutation.Parser.ParseFrom(receipt.Mutation);
        List<ItemUseRewardSummary> rewards;
        if(source.Random is {} random)
        {
            if(receipt.Command!=56 || receipt.Draw is not {} draw || operation.RandomBoxDraw!=draw || draw.ItemId!=item || draw.UpperBound!=random.TotalWeight)
                throw new InvalidDataException("Remaining random-box sampling evidence or command differs from its complete source.");
            var selected=random.Select(draw.Sample);
            if(draw.SourceOptionId!=selected.SourceOptionId || draw.RewardType!=selected.RewardType || draw.DefinitionId!=selected.DefinitionId || draw.Quantity!=selected.Quantity)
                throw new InvalidDataException("Remaining random-box outcome differs from its exact complete integer source interval.");
            rewards=[new(){RewardType=selected.RewardType,DefinitionId=selected.DefinitionId,Quantity=selected.Quantity}];
        }
        else
        {
            var box=source.Box!;
            if(receipt.Command!=(box.Mode==ItemUseMode.ChoiceOne?55u:54u) || receipt.Draw is not null || operation.RandomBoxDraw is not null)
                throw new InvalidDataException("Remaining fixed/choice receipt carries another command or random evidence.");
            var selected=box.Mode==ItemUseMode.ChoiceOne ? box.Rewards.Where(row=>row.OptionId==option).ToArray():box.Rewards.ToArray();
            if(selected.Length==0)throw new InvalidDataException("Remaining choice receipt has no complete source option.");
            rewards=selected.Select(row=>new ItemUseRewardSummary{RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=checked(row.Quantity*quantity)}).ToList();
        }
        if(mutation.ConsumedQuantity!=quantity || mutation.Replayed || !mutation.Rewards.SequenceEqual(rewards) ||
            mutation.ItemStacks.Count(row=>row.ItemId==item)!=1 || mutation.ItemStacks.Any(row=>row.ItemId==0) ||
            mutation.ItemStacks.Select(row=>row.ItemId).Distinct().Count()!=mutation.ItemStacks.Count ||
            mutation.CurrencyBalances.Any(row=>row.CurrencyId==0) || mutation.CurrencyBalances.Select(row=>row.CurrencyId).Distinct().Count()!=mutation.CurrencyBalances.Count ||
            mutation.VipExperience!=0 || mutation.VipLevel!=0 || mutation.TotalRechargeFen!=0 || mutation.LastRechargeFen!=0)
            throw new InvalidDataException("Remaining inventory mutation differs from its full grant or absolute consumption boundary.");
        var partners=rewards.Where(row=>row.RewardType==1).ToArray();
        var equipment=rewards.Where(row=>row.RewardType==2).ToArray();
        var bones=rewards.Where(row=>row.RewardType==3).ToArray();
        var tools=rewards.Where(row=>row.RewardType==36).ToArray();
        if(mutation.SoulBoneUpserts.Count!=bones.Sum(row=>checked((long)row.Quantity)) ||
            mutation.SoulBoneUpserts.Any(row=>row.SoulBoneInstanceId==0 || !bones.Any(reward=>reward.DefinitionId==row.SoulBoneDefinitionId)) ||
            mutation.SoulBoneUpserts.Select(row=>row.SoulBoneInstanceId).Distinct().Count()!=mutation.SoulBoneUpserts.Count ||
            bones.Any(row=>mutation.SoulBoneUpserts.Count(bone=>bone.SoulBoneDefinitionId==row.DefinitionId)!=(long)row.Quantity))
            throw new InvalidDataException("Remaining inventory soul-bone reward lacks the exact real unique instances.");
        if(mutation.EquipmentUpserts.Count!=equipment.Sum(row=>checked((long)row.Quantity)) ||
            mutation.EquipmentUpserts.Any(row=>row.EquipmentInstanceId==0 || !equipment.Any(reward=>reward.DefinitionId==row.EquipmentDefinitionId)) ||
            mutation.EquipmentUpserts.Select(row=>row.EquipmentInstanceId).Distinct().Count()!=mutation.EquipmentUpserts.Count ||
            equipment.Any(row=>mutation.EquipmentUpserts.Count(eq=>eq.EquipmentDefinitionId==row.DefinitionId)!=(long)row.Quantity))
            throw new InvalidDataException("Remaining inventory equipment reward lacks the exact real unique instances.");
        if(mutation.SoulToolUpserts.Count!=tools.Sum(row=>checked((long)row.Quantity))||
            mutation.SoulToolUpserts.Any(row=>row.SoulToolInstanceId==0||row.StrengthenLevel!=0||row.StrengthenExperience!=0||row.ExtraAttributes is not null&&row.ExtraAttributes.CalculateSize()!=0||!tools.Any(reward=>reward.DefinitionId==row.SoulToolDefinitionId))||
            mutation.SoulToolUpserts.Select(row=>row.SoulToolInstanceId).Distinct().Count()!=mutation.SoulToolUpserts.Count||
            tools.Any(row=>mutation.SoulToolUpserts.Count(tool=>tool.SoulToolDefinitionId==row.DefinitionId)!=(long)row.Quantity))
            throw new InvalidDataException("Remaining inventory soul-tool reward lacks its exact real unique pristine instances.");
        if(mutation.HeroUpserts.Count!=partners.Sum(row=>checked((long)row.Quantity)) ||
            mutation.HeroUpserts.Any(row=>row.HeroInstanceId==0 || !partners.Any(reward=>reward.DefinitionId==row.HeroDefinitionId)) ||
            mutation.HeroUpserts.Select(row=>row.HeroInstanceId).Distinct().Count()!=mutation.HeroUpserts.Count ||
            partners.Any(row=>mutation.HeroUpserts.Count(hero=>hero.HeroDefinitionId==row.DefinitionId)!=(long)row.Quantity))
            throw new InvalidDataException("Remaining inventory partner reward lacks the exact real unique instances.");
        foreach(var reward in rewards)
            if(reward.RewardType==4 ? mutation.ItemStacks.Count(row=>row.ItemId==reward.DefinitionId)!=1 : reward.RewardType is not(1 or 2 or 3 or 36) &&
                mutation.CurrencyBalances.Count(row=>row.CurrencyId==(reward.RewardType==52?2u:reward.RewardType==95?3u:reward.RewardType))!=1)
                throw new InvalidDataException("Remaining inventory reward is missing its unique absolute resource row.");
    }

    private static RemainingInventoryReceipt ReadReceipt(OperationRecord operation)=>JsonSerializer.Deserialize<RemainingInventoryReceipt>(operation.Response)
        ?? throw new InvalidDataException("Remaining inventory receipt contains null instead of its source envelope.");

    private static (uint Item,uint Option,uint Quantity) Parameters(uint command,byte[] bytes)=>command switch
    {
        54=>Fixed(OpenFixedItemBoxRequest.Parser.ParseFrom(bytes)),55=>Choice(OpenChoiceItemBoxRequest.Parser.ParseFrom(bytes)),
        56=>(AdvanceRandomItemBoxRequest.Parser.ParseFrom(bytes).ItemId,0,1),
        _=>throw new InvalidDataException("Remaining inventory supports only native54/55/56.")
    };
    private static (uint,uint,uint) Fixed(OpenFixedItemBoxRequest request)=>(request.ItemId,0,request.Quantity);
    private static (uint,uint,uint) Choice(OpenChoiceItemBoxRequest request)=>(request.ItemId,request.OptionId,request.Quantity);

    private static IReadOnlyDictionary<uint,SourceRule> ReadExpected(IEnumerable<Package> packages)
    {
        var result=new Dictionary<uint,SourceRule>();
        foreach(var package in packages)
        {
            using var json=JsonDocument.Parse(Embedded(package.Name));
            if(json.RootElement.GetProperty("ruleVersion").GetString()!=package.Version)throw new InvalidDataException("Compiled remaining source version changed.");
            foreach(var row in json.RootElement.GetProperty("randomBoxes").EnumerateArray())
            {
                var id=row.GetProperty("itemId").GetUInt32();
                var rewards=row.GetProperty("rewards").EnumerateArray().Select(value=>new RandomBoxReward(value.GetProperty("rewardType").GetUInt32(),
                    value.GetProperty("definitionId").GetUInt32(),value.GetProperty("quantity").GetUInt64(),value.GetProperty("weight").GetInt32(),value.GetProperty("sourceOptionId").GetUInt32())).ToArray();
                result.Add(id,new(package,null,new(id,rewards)));
            }
            if(package.Name!="six-tools")foreach(var row in json.RootElement.GetProperty("boxes").EnumerateArray())
            {
                var id=row.GetProperty("itemId").GetUInt32();
                var rewards=row.GetProperty("rewards").EnumerateArray().Select(value=>new ItemReward{RewardType=value.GetProperty("rewardType").GetUInt32(),
                    DefinitionId=value.GetProperty("definitionId").GetUInt32(),Quantity=value.GetProperty("quantity").GetUInt64(),OptionId=value.GetProperty("optionId").GetUInt32()}).ToArray();
                result.Add(id,new(package,new(id,Enum.Parse<ItemUseMode>(row.GetProperty("mode").GetString()!),rewards),null));
            }
        }
        return result;
    }
    private static byte[] Embedded(string name)
    {
        if(name==WonderlandMediumResourcePackCatalog.PackageName)return WonderlandMediumResourcePackCatalog.ReadSource();
        if(name==DragonTreasureRankBoxCatalog.PackageName)return DragonTreasureRankBoxCatalog.ReadSource();
        if(name==CrossServerHegemonyBoxCatalog.PackageName)return CrossServerHegemonyBoxCatalog.ReadSource();
        if(name==Hh6SoulCoreBoxCatalog.PackageName)return Hh6SoulCoreBoxCatalog.ReadSource();
        if(name==B03HuanghunInventoryCatalog.PackageName)return B03HuanghunInventoryCatalog.ReadSource();
        if(name==DropComplianceInventoryCatalog.PackageName)return DropComplianceInventoryCatalog.ReadSource();
        using var stream=typeof(RemainingInventoryCatalog).Assembly.GetManifestResourceStream("RemainingInventory."+name+".json")
            ?? throw new InvalidDataException("The complete remaining inventory source was not embedded.");
        using var output=new MemoryStream();stream.CopyTo(output);return output.ToArray();
    }
    private static IReadOnlyDictionary<uint,SourceRule> BuildDropComplianceOverrides()
    {
        var result=new Dictionary<uint,SourceRule>();
        foreach(var pair in DropComplianceInventoryCatalog.OverrideBoxes)
            result.Add(pair.Key,new(DropCompliancePackage,pair.Value,null));
        foreach(var pair in DropComplianceInventoryCatalog.OverrideRandomBoxes)
            result.Add(pair.Key,new(DropCompliancePackage,null,pair.Value));
        return result;
    }
    private static byte[] ReadVerified(string root,string name,string expected)
    {
        var bytes=File.ReadAllBytes(Path.Combine(root,name));
        if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Remaining inventory source does not match its immutable package: "+name);
        return bytes;
    }
}
