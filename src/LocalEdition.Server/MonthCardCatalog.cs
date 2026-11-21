using System.Text.Json;
namespace LocalEdition.Server;

public sealed class MonthCardCatalog
{
    public const string Version="MC-voucher-local-v1";
    public const string SourceSha256="BBA9C61FF292F45C221B6B6EA56BE6A946B4F8B5314A2DDB81B496FFB7B3040C";
    private static readonly Lazy<MonthCardCatalog> Catalog=new(()=>new());
    public static MonthCardCatalog Shared=>Catalog.Value;
    private MonthCardCatalog()
    {
        using var stream=typeof(MonthCardCatalog).Assembly.GetManifestResourceStream("MonthCard.source.json")??throw new InvalidDataException("Month-card source missing.");
        using var copy=new MemoryStream();stream.CopyTo(copy);var bytes=copy.ToArray();
        if(FormationReceiptPolicy.Hash(bytes)!=SourceSha256)throw new InvalidDataException("Month-card source SHA differs.");
        using var json=JsonDocument.Parse(bytes);var r=json.RootElement;
        if(r.GetProperty("ruleVersion").GetString()!=Version||r.GetProperty("voucherItemId").GetUInt32()!=40515||
            r.GetProperty("productId").GetUInt32()!=1||r.GetProperty("serviceKey").GetString()!="month_card_50"||
            r.GetProperty("businessDayOffsetHours").GetInt32()!=8||r.GetProperty("businessDays").GetInt32()!=30||
            r.GetProperty("dailyDiamonds").GetUInt64()!=300||r.GetProperty("immediateDiamonds").GetUInt64()!=0||
            r.GetProperty("renewWhileActive").GetBoolean()||r.GetProperty("catchUp").GetBoolean()||r.GetProperty("rechargeOrVipCredit").GetBoolean())
            throw new InvalidDataException("Month-card approved contract differs.");
    }
}
