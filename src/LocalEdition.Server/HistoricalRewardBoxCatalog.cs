using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed class HistoricalRewardBoxCatalog
{
    public const string CurrencyVersion = "historical-currency-boxes-v1";
    public const string CurrencyManifestSha256 = "70728C216D9D3AA582BDD20E762DD369C6A252B2A9B73011F6D09DDFD048E2EC";
    public const string PartnerVersion = "historical-partner-boxes-v1";
    public const string PartnerManifestSha256 = "BD803EA7639C5D578D0C5B5B972243060AB2F1C92DFE3B5C4ED29D3A0BF9D50A";
    public IReadOnlyDictionary<uint, RandomBoxRule> Boxes { get; }

    public HistoricalRewardBoxCatalog(string catalogRoot)
    {
        var root=Path.Combine(catalogRoot,"historical-currency-boxes");
        using var manifest=JsonDocument.Parse(ReadVerified(root,"manifest.json",CurrencyManifestSha256));
        var outputs=manifest.RootElement.GetProperty("outputs");
        var bytes=ReadVerified(root,"ItemCatalog.bytes",outputs.GetProperty("ItemCatalog.bytes").GetString()!);
        if(!bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(catalogRoot,"banxia-random-boxes/ItemCatalog.bytes"))))
            throw new InvalidDataException("Historical currency boxes changed the preserved native client catalog.");
        var items=ClientItemCatalog.Parser.ParseFrom(bytes).Definitions.ToDictionary(row=>row.DefinitionId);
        ReadVerified(root,"identity-audit.json",outputs.GetProperty("identity-audit.json").GetString()!);
        using var rules=JsonDocument.Parse(ReadVerified(root,"RandomBoxRules.json",outputs.GetProperty("RandomBoxRules.json").GetString()!));
        if(rules.RootElement.GetProperty("ruleVersion").GetString()!=CurrencyVersion)
            throw new InvalidDataException("Historical currency-box source version changed.");
        Boxes=rules.RootElement.GetProperty("boxes").EnumerateArray().Select(row=>new RandomBoxRule(row.GetProperty("itemId").GetUInt32(),
            row.GetProperty("rewards").EnumerateArray().Select(value=>new RandomBoxReward(value.GetProperty("rewardType").GetUInt32(),
                value.GetProperty("definitionId").GetUInt32(),value.GetProperty("quantity").GetUInt64(),value.GetProperty("weight").GetInt32(),
                value.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row=>row.ItemId);
        if(!Boxes.Keys.SequenceEqual(new uint[]{40090,40127}))throw new InvalidDataException("Historical currency boxes require the exact two complete source IDs.");
        foreach(var rule in Boxes.Values)
            if(items[rule.ItemId].UseMode!=ItemUseMode.WeightedOne || items[rule.ItemId].QuickUseType!=2 ||
                !rule.Rewards.SequenceEqual(Expected(rule.ItemId).Rewards))
                throw new InvalidDataException("A complete currency-box source pool or native56 entry changed.");
        var partnerRoot=Path.Combine(catalogRoot,"historical-partner-boxes");
        using var partnerManifest=JsonDocument.Parse(ReadVerified(partnerRoot,"manifest.json",PartnerManifestSha256));
        var partnerOutputs=partnerManifest.RootElement.GetProperty("outputs");
        if(!ReadVerified(partnerRoot,"ItemCatalog.bytes",partnerOutputs.GetProperty("ItemCatalog.bytes").GetString()!).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Historical partner boxes changed the preserved native client catalog.");
        ReadVerified(partnerRoot,"identity-audit.json",partnerOutputs.GetProperty("identity-audit.json").GetString()!);
        using var partnerRules=JsonDocument.Parse(ReadVerified(partnerRoot,"RandomBoxRules.json",partnerOutputs.GetProperty("RandomBoxRules.json").GetString()!));
        if(partnerRules.RootElement.GetProperty("ruleVersion").GetString()!=PartnerVersion)
            throw new InvalidDataException("Historical partner-box source version changed.");
        var partners=partnerRules.RootElement.GetProperty("boxes").EnumerateArray().Select(row=>new RandomBoxRule(row.GetProperty("itemId").GetUInt32(),
            row.GetProperty("rewards").EnumerateArray().Select(value=>new RandomBoxReward(value.GetProperty("rewardType").GetUInt32(),
                value.GetProperty("definitionId").GetUInt32(),value.GetProperty("quantity").GetUInt64(),value.GetProperty("weight").GetInt32(),
                value.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row=>row.ItemId);
        if(!partners.Keys.SequenceEqual(new uint[]{40036,40037}))throw new InvalidDataException("Historical partner boxes require the exact two complete source IDs.");
        foreach(var rule in partners.Values)
            if(items[rule.ItemId].UseMode!=ItemUseMode.WeightedOne || items[rule.ItemId].QuickUseType!=0 || !rule.Rewards.SequenceEqual(Expected(rule.ItemId).Rewards))
                throw new InvalidDataException("A complete partner-box source pool, original weight or native quick0 route changed.");
        Boxes=Boxes.Concat(partners).ToDictionary(pair=>pair.Key,pair=>pair.Value);
    }

    public static string SourceVersion(uint id)=>id switch{40090 or 40127=>CurrencyVersion,40036 or 40037=>PartnerVersion,_=>throw new InvalidDataException("Item has no historical reward-box source.")};
    public static string SourceSha256(uint id)=>id switch{40090 or 40127=>CurrencyManifestSha256,40036 or 40037=>PartnerManifestSha256,_=>throw new InvalidDataException("Item has no historical reward-box source.")};

    public static void ValidateDraw(RandomBoxDrawAudit draw)
    {
        var rule=Expected(draw.ItemId);
        if(draw.UpperBound!=rule.TotalWeight)throw new InvalidDataException("Historical reward-box source total changed.");
        var selected=rule.Select(draw.Sample);
        if(draw.SourceOptionId!=selected.SourceOptionId || draw.RewardType!=selected.RewardType ||
            draw.DefinitionId!=selected.DefinitionId || draw.Quantity!=selected.Quantity)
            throw new InvalidDataException("Historical reward-box receipt differs from its complete source interval.");
    }

    private static RandomBoxRule Expected(uint id)
    {
        if(id is 40036 or 40037)
        {
            uint[] partners=id==40036 ? [21111,21121,21131,21141,21151,21161,21171,21181,22111,22121,22131,22141,22151,22161,22171,
                23111,23121,23131,23141,23151,23161,23171,23181,23191,24111,24121,24131,24141,24151,24161,24171,24181] :
                [21021,21031,21041,21051,21061,21071,21081,21091,21101,22021,22031,22041,22051,22061,22071,22081,22091,22101,
                23021,23031,23041,23051,23061,23071,23081,23091,23101,24021,24031,24041,24051,24061,24071,24081,24091,24101];
            return new(id,partners.Select((definition,index)=>new RandomBoxReward(1,definition,1,id==40036?313:278,(uint)index+1)).ToArray());
        }
        (uint Type,uint Id,ulong Quantity,int Weight)[] values=id switch
        {
            40090=>[(58,0,100,2727),(58,0,200,1364),(58,0,300,909),(61,0,100,2727),(61,0,200,1364),(61,0,300,909)],
            40127=>[(1,24531,1,800),(4,40017,10,900),(4,40010,5,900),(4,40002,1,1500),(4,40003,1,1500),(4,40043,20,800),
                (4,40012,5,600),(58,0,50,900),(61,0,50,900),(52,0,50000,900),(4,40137,1,300)],
            _=>throw new InvalidDataException("Item has no published historical reward-box source.")
        };
        return new(id,values.Select((row,index)=>new RandomBoxReward(row.Type,row.Id,row.Quantity,row.Weight,(uint)index+1)).ToArray());
    }

    private static byte[] ReadVerified(string root,string name,string hash)
    {
        var bytes=File.ReadAllBytes(Path.Combine(root,name));
        if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Historical reward-box source {name} does not match its reviewed policy.");
        return bytes;
    }
}
