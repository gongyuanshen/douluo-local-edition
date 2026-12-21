using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record NormalShopOffer(ShopRuntimeOffer Runtime, ulong[] Prices, uint[] MaximumByVip,
    string RuleVersion=NormalShopCatalog.Version,string SourceSha256=NormalShopCatalog.ManifestSha256)
{
    public uint MaximumPurchases(uint vip) => MaximumByVip[vip];
}

public sealed class NormalShopCatalog
{
    public const string Version = "historical-normal-shops-v1";
    public const string ManifestSha256 = "1E9F4D6321E1C746F3E9D429EB2E21070B208F0657AEFFA2971652DAA11AFA27";
    public const string LegacyVersion = "banxia-normal-shops-v1";
    public const string LegacyManifestSha256 = "31744053E38D12449A958262F04F1930BD69FF32CEA539199E6583560A51B966";
    public const string RedPartnerExchangeVersion = "red-partner-source-exchange-v1";
    public IReadOnlyDictionary<uint, NormalShopOffer> Offers { get; }

    public NormalShopCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "historical-normal-shops");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var rules = JsonDocument.Parse(ReadVerified(root, "NormalShopRules.json", outputs.GetProperty("NormalShopRules.json").GetString()!));
        ReadVerified(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        var offers = rules.RootElement.GetProperty("offers").EnumerateArray().Select(row => new NormalShopOffer(
            JsonParser.Default.Parse<ShopRuntimeOffer>(row.GetProperty("runtime").GetRawText()),
            row.GetProperty("prices").EnumerateArray().Select(price => price.GetUInt64()).ToArray(),
            row.GetProperty("maximumByVip").EnumerateArray().Select(maximum => maximum.GetUInt32()).ToArray()))
            .ToDictionary(offer => offer.Runtime.OfferId);
        var supply=new EquipmentCatalog(catalogRoot).GodQuenchSupply();
        offers.Add(supply.OfferId,new(supply,[],[],EquipmentCatalog.LateVersion,EquipmentCatalog.LateManifestSha256));
        var cores=new SoulCoreCatalog(catalogRoot);
        var cold=DLHH.Protocol.Catalog.V1.ShopCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(catalogRoot).ReadCatalog("ShopCatalog.bytes"));
        var red = cold.Offers.Single(row => row.OfferId == 1007003);
        if (red.ShopKey != "domination-store" || red.OriginalShopType != 7 || red.Tab != 1 || red.SortWeight != 3 ||
            red.Reward.RewardType != 4 || red.Reward.DefinitionId != 40209 || red.Reward.Quantity != 1 ||
            red.Costs.Count != 1 || red.Costs[0].RewardType != 4 || red.Costs[0].DefinitionId != 40049 || red.Costs[0].Quantity != 100 ||
            red.MinimumPlayerLevel != 0 || red.Condition != 0 || red.DailyLimit != 1 || red.TotalLimit != 0 || red.PriceSchedule.Count != 0)
            throw new InvalidDataException("Red-partner essence exchange differs from original source3.");
        var redRuntime = offers[1007004].Runtime.Clone();
        // Source3 shares the already verified source4 shop entry: level60, VIP0.
        redRuntime.OfferId = red.OfferId; redRuntime.Reward = red.Reward.Clone(); redRuntime.SortWeight = red.SortWeight;
        redRuntime.Costs.Clear(); redRuntime.Costs.Add(red.Costs.Select(row => row.Clone()));
        offers.Add(red.OfferId, new(redRuntime, [], [], RedPartnerExchangeVersion, HorseShopCatalog.SourceSha256));
        var extendedCold=cores.IsExtended
            ? DLHH.Protocol.Catalog.V1.ShopCatalog.Parser.ParseFrom(Hh6SoulCoreShopCatalog.ReadVerifiedShopCatalog(catalogRoot))
            : cold;
        foreach(var row in cores.ScoreOffers.Values)
        {
            var isLegacyOffer=SoulCoreCatalog.IsLegacyScoreOffer(row.OfferId);
            var exact=(isLegacyOffer?cold:extendedCold).Offers.Single(x=>x.OfferId==row.OfferId);
            if(exact.OriginalShopType!=19||exact.Costs.Count!=1||exact.Costs[0].RewardType!=89||exact.Costs[0].DefinitionId!=0||exact.Costs[0].Quantity!=row.Price||exact.Reward.RewardType!=4||exact.Reward.DefinitionId!=row.DefinitionId||exact.Reward.Quantity!=1||exact.DailyLimit!=row.DailyLimit||exact.MinimumPlayerLevel!=0||exact.Condition!=0||exact.TotalLimit!=0||exact.SortWeight!=row.SortWeight||exact.PriceSchedule.Count!=0)throw new InvalidDataException("SoulCore score-shop row differs from complete source economics.");
            if(!isLegacyOffer&&(exact.ShopKey!="soul-battle-store"||exact.Tab!=(row.OfferId<=1019060?4u:5u)))throw new InvalidDataException($"SoulCore extended score-shop row {row.OfferId} tab or shopKey differs.");
            var runtime=new ShopRuntimeOffer{OfferId=exact.OfferId,Reward=exact.Reward.Clone(),Enabled=true,ShopKey=exact.ShopKey,OriginalShopType=exact.OriginalShopType,Tab=exact.Tab,SortWeight=exact.SortWeight,MinimumPlayerLevel=exact.MinimumPlayerLevel,Condition=exact.Condition,DailyLimit=exact.DailyLimit,TotalLimit=exact.TotalLimit};
            runtime.Costs.Add(exact.Costs.Select(x=>x.Clone()));
            var offerVersion=isLegacyOffer?SoulCoreCatalog.LegacyVersion:SoulCoreCatalog.Version;
            var offerSha=isLegacyOffer?SoulCoreCatalog.LegacySourceSha256:SoulCoreCatalog.SourceSha256;
            offers.Add(row.OfferId,new(runtime,[],[],offerVersion,offerSha));
        }
        foreach (var (id, row) in new ForbiddenShopCatalog(catalogRoot).Offers)
        {
            if (offers.TryGetValue(id, out var previous) && previous.Runtime.OriginalShopType != 2)
                throw new InvalidDataException("A forbidden source offer collides with an unrelated existing native shop identity.");
            offers[id] = row;
        }
        foreach (var row in new HorseShopCatalog(catalogRoot).Offers)
            offers.Add(row.Runtime.OfferId, row);
        foreach (var row in new GodKingCatalog(catalogRoot).ShopOffers)
            offers.Add(row.OfferId, new(row.Clone(), [], [], GodKingCatalog.Version, GodKingCatalog.ManifestSha256));
        foreach (var row in new PromotionShopCatalog(catalogRoot).Offers)
            offers.Add(row.Runtime.OfferId,row);
        foreach (var row in TemporaryVipSupplyCatalog.Shared.Offers)
        {
            if (cold.Offers.Any(existing => existing.OfferId == row.Runtime.OfferId) || !offers.TryAdd(row.Runtime.OfferId, row))
                throw new InvalidDataException($"Temporary VIP supply offer {row.Runtime.OfferId} collides with an existing source offer.");
        }
        foreach (var row in PermanentDressSupplyCatalog.Shared.AllOffers)
            if (cold.Offers.Any(x => x.OfferId == row.Runtime.OfferId) || !offers.TryAdd(row.Runtime.OfferId, row))
                throw new InvalidDataException("Permanent dress supply offer collision.");
        foreach (var row in TimedDressSupplyCatalog.Offers)
            if (cold.Offers.Any(x => x.OfferId == row.Runtime.OfferId) || !offers.TryAdd(row.Runtime.OfferId, row)) throw new InvalidDataException("Timed dress supply offer collision.");
        foreach (var row in LuckyDrawSupplyCatalog.Offers)
            if (cold.Offers.Any(x => x.OfferId == row.Runtime.OfferId) || !offers.TryAdd(row.Runtime.OfferId, row)) throw new InvalidDataException("LuckyDraw supply offer collision.");
        foreach (var row in FestivalSendSupplyCatalog.Offers)
            if (cold.Offers.Any(x => x.OfferId == row.Runtime.OfferId) || !offers.TryAdd(row.Runtime.OfferId, row)) throw new InvalidDataException("Festival-send supply offer collision.");
        foreach (var row in new PeakArenaCatalog(catalogRoot).ShopOffers)
            if (!offers.TryAdd(row.Runtime.OfferId, row)) throw new InvalidDataException("PeakArena honor-shop offer collision.");
        foreach (var row in new CrossServerHegemonyCatalog(catalogRoot).ShopOffers)
            if (!offers.TryAdd(row.Runtime.OfferId, row)) throw new InvalidDataException("CrossServerHegemony domination-shop offer collision.");
        Offers=offers;
    }

    public static void ValidateOperationSource(string? version, string? sourceSha256)
    {
        // Older receipts belong to the unchanged pre-existing shop sources.
        if (version is null && sourceSha256 is null) return;
        if (!((version == HeartMethodShopCatalog.Version && sourceSha256 == HeartMethodShopCatalog.SourceSha256) ||
            (version == Version && sourceSha256 == ManifestSha256) ||
            (version == FestivalSendSupplyCatalog.Version && sourceSha256 == FestivalSendSupplyCatalog.SourceSha256) ||
            (version == PeakArenaCatalog.ShopVersion && sourceSha256 == PeakArenaCatalog.SourceSha256) ||
            (version == CrossServerHegemonyCatalog.ShopVersion && sourceSha256 == CrossServerHegemonyCatalog.SourceSha256) ||
            (version == AncientDragonShopCatalog.Version && sourceSha256 == AncientDragonShopCatalog.SourceSha256) ||
            (version == LuckyDrawSupplyCatalog.Version && sourceSha256 == LuckyDrawSupplyCatalog.SourceSha256) ||
            (version == TimedDressSupplyCatalog.Version && sourceSha256 == TimedDressSupplyCatalog.SourceSha256) ||
            (version == PermanentDressSupplyCatalog.Version && PermanentDressSupplyCatalog.IsAcceptedSourceSha256(sourceSha256)) ||
            (version == TemporaryVipSupplyCatalog.Version && sourceSha256 == TemporaryVipSupplyCatalog.SourceSha256) ||
            (version == LegacyVersion && sourceSha256 == LegacyManifestSha256) ||
            (version == HorseShopCatalog.Version && sourceSha256 == HorseShopCatalog.SourceSha256) ||
            (version == RedPartnerExchangeVersion && sourceSha256 == HorseShopCatalog.SourceSha256) ||
            (version == GodKingCatalog.Version && sourceSha256 == GodKingCatalog.ManifestSha256) ||
            (version == PromotionShopCatalog.Version && sourceSha256 == PromotionShopCatalog.SourceSha256) ||
            (version == ForbiddenShopCatalog.Version && sourceSha256 == ForbiddenCatalog.ManifestSha256) ||
            (version == EquipmentCatalog.LateVersion && sourceSha256 == EquipmentCatalog.LateManifestSha256)))
            throw new InvalidDataException("Normal shop operation has an unknown or incomplete source receipt.");
    }

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Normal shop catalog {name} does not match the frozen {Version} source.");
        return bytes;
    }
}
