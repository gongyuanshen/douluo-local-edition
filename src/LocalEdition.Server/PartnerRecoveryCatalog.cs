using System.Text.Json;

namespace LocalEdition.Server;

public sealed record PartnerRecoveryBody(uint Color,ulong PartnerSoul,ulong Coins,uint BonusItem,ulong BonusQuantity);
public sealed class PartnerRecoveryCatalog
{
    public const string Sha256="B64C1578FDF0D50296736508D19E45414C56DC9018C62DA1BC99C0C1256434BE";
    public static readonly Lazy<PartnerRecoveryCatalog> Source=new(()=>new());
    public ulong RebirthCost{get;}
    public ulong DecomposeCost{get;}
    public IReadOnlyDictionary<uint,PartnerRecoveryBody> Bodies{get;}
    private PartnerRecoveryCatalog()
    {
        using var stream=typeof(PartnerRecoveryCatalog).Assembly.GetManifestResourceStream("PartnerRecovery.rules.json")??throw new InvalidDataException("Frozen original partner recovery source is missing.");
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();
        if(FormationReceiptPolicy.Hash(bytes)!=Sha256)throw new InvalidDataException("Partner recovery frozen source bytes changed.");
        using var document=JsonDocument.Parse(bytes);var root=document.RootElement;
        if(root.GetProperty("version").GetString()!=PartnerRecoveryService.Version)throw new InvalidDataException("Partner recovery source version differs.");
        var policy=root.GetProperty("policy");RebirthCost=policy.GetProperty("rebirthUnboundDiamondCost").GetUInt64();DecomposeCost=policy.GetProperty("decomposeUnboundDiamondCost").GetUInt64();
        Bodies=root.GetProperty("partnerRecycleBase").EnumerateArray().Select(x=>new PartnerRecoveryBody(x.GetProperty("color").GetUInt32(),x.GetProperty("partnerSoul").GetUInt64(),x.GetProperty("boundSoulCoins").GetUInt64(),
            x.GetProperty("bonusItem").ValueKind==JsonValueKind.Null?0:x.GetProperty("bonusItem").GetProperty("definitionId").GetUInt32(),
            x.GetProperty("bonusItem").ValueKind==JsonValueKind.Null?0:x.GetProperty("bonusItem").GetProperty("quantity").GetUInt64())).ToDictionary(x=>x.Color);
    }
}
