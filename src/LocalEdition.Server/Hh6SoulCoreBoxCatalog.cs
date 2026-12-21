using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalEdition.Server;

// Batch H2 (M3): 3 new HH6 SoulCore weighted random boxes (40723 gold, 40724 rainbow, 40725 high-tier red/gold/rainbow).
// Registered as an additive RemainingInventoryCatalog package so frozen banxia-random-boxes-v1 (61 boxes / 922 branches)
// and all historical RandomBoxCatalog receipts remain 100% byte-untouched.
public static class Hh6SoulCoreBoxCatalog
{
    public const string PackageName = "hh6-soul-core-boxes";
    public const string Version = "hh6-soul-core-boxes-v1";

    public const uint GoldSoulCoreBoxId = 40723u;
    public const uint RainbowSoulCoreBoxId = 40724u;
    public const uint HighTierSoulCoreBoxId = 40725u;

    public static readonly uint[] BoxIds = [GoldSoulCoreBoxId, RainbowSoulCoreBoxId, HighTierSoulCoreBoxId];
    public static readonly uint[] RedCoreIds = [64001u, 64002u, 64021u, 64022u, 64040u, 64041u, 64059u, 64060u];
    public static readonly uint[] GoldCoreIds = [64101u, 64102u, 64103u, 64104u, 64105u, 64106u, 64107u, 64108u];
    public static readonly uint[] RainbowCoreIds = [64201u, 64202u, 64203u, 64204u, 64205u, 64206u, 64207u, 64208u];

    private static readonly byte[] CanonicalBytes = BuildCanonicalJson();
    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(CanonicalBytes));

    public static bool IsSoulCoreBox(uint itemId) =>
        itemId is GoldSoulCoreBoxId or RainbowSoulCoreBoxId or HighTierSoulCoreBoxId;

    internal static byte[] ReadSource()
    {
        VerifySource();
        return CanonicalBytes.ToArray();
    }

    internal static void VerifySource()
    {
        if (Convert.ToHexString(SHA256.HashData(CanonicalBytes)) != SourceSha256)
            throw new InvalidDataException("Hh6SoulCoreBoxCatalog SHA256 verification failed.");
    }

    private static byte[] BuildCanonicalJson()
    {
        var goldBranches = GoldCoreIds.Select((id, i) => (Opt: (uint)(i + 1), Type: 4u, DefId: id, Qty: 1UL, Weight: 100)).ToArray();
        var rainbowBranches = RainbowCoreIds.Select((id, i) => (Opt: (uint)(i + 1), Type: 4u, DefId: id, Qty: 1UL, Weight: 100)).ToArray();

        // 40725 高级神核宝箱: exact 60% red (8 x 150 = 1200) / 30% gold (8 x 75 = 600) / 10% rainbow (8 x 25 = 200), total = 2000.
        var highBranches = new List<(uint Opt, uint Type, uint DefId, ulong Qty, int Weight)>(24);
        uint opt = 1;
        foreach (var id in RedCoreIds) highBranches.Add((opt++, 4u, id, 1UL, 150));
        foreach (var id in GoldCoreIds) highBranches.Add((opt++, 4u, id, 1UL, 75));
        foreach (var id in RainbowCoreIds) highBranches.Add((opt++, 4u, id, 1UL, 25));

        (uint Id, (uint Opt, uint Type, uint DefId, ulong Qty, int Weight)[] Branches)[] pools =
        [
            (GoldSoulCoreBoxId, goldBranches),
            (RainbowSoulCoreBoxId, rainbowBranches),
            (HighTierSoulCoreBoxId, highBranches.ToArray())
        ];

        var payload = new
        {
            schemaVersion = 1,
            ruleVersion = Version,
            randomBoxes = pools.Select(p => new
            {
                itemId = p.Id,
                mode = "WeightedOne",
                rewards = p.Branches.Select(b => new
                {
                    rewardType = b.Type,
                    definitionId = b.DefId,
                    quantity = b.Qty,
                    weight = b.Weight,
                    sourceOptionId = b.Opt
                }).ToArray()
            }).ToArray(),
            boxes = Array.Empty<object>()
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }
}
