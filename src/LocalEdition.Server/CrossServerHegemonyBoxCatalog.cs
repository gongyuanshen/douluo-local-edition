using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalEdition.Server;

public static class CrossServerHegemonyBoxCatalog
{
    public const string PackageName = "cross-server-hegemony-boxes";
    public const string Version = "cross-server-hegemony-boxes-v1";

    private static readonly byte[] CanonicalBytes = BuildCanonicalJson();
    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(CanonicalBytes));

    internal static byte[] ReadSource()
    {
        VerifySource();
        return CanonicalBytes.ToArray();
    }

    internal static void VerifySource()
    {
        if (Convert.ToHexString(SHA256.HashData(CanonicalBytes)) != SourceSha256)
            throw new InvalidDataException("CrossServerHegemonyBoxCatalog SHA256 verification failed.");
    }

    public static bool IsHegemonyFixedBox(uint itemId) =>
        itemId is (>= 40154u and <= 40160u) or (>= 40220u and <= 40229u);

    private static byte[] BuildCanonicalJson()
    {
        // Exact 17 fixed boxes from Banxia commoditysuse.lua:23298-24330 & 32754-34311
        (uint ItemId, (uint Type, uint DefId, ulong Qty)[] Rewards)[] rows =
        [
            // Qualifier rank boxes 40154..40160
            (40154u, [(65u, 0u, 20000UL), (4u, 40049u, 20UL), (4u, 40048u, 20UL), (4u, 40011u, 50UL), (4u, 40012u, 500UL)]),
            (40155u, [(65u, 0u, 18000UL), (4u, 40049u, 15UL), (4u, 40048u, 15UL), (4u, 40011u, 40UL), (4u, 40012u, 400UL)]),
            (40156u, [(65u, 0u, 16000UL), (4u, 40049u, 12UL), (4u, 40048u, 12UL), (4u, 40011u, 30UL), (4u, 40012u, 300UL)]),
            (40157u, [(65u, 0u, 14000UL), (4u, 40049u, 10UL), (4u, 40048u, 10UL), (4u, 40011u, 25UL), (4u, 40012u, 250UL)]),
            (40158u, [(65u, 0u, 12000UL), (4u, 40049u, 8UL),  (4u, 40048u, 8UL),  (4u, 40011u, 20UL), (4u, 40012u, 200UL)]),
            (40159u, [(65u, 0u, 10000UL), (4u, 40049u, 5UL),  (4u, 40048u, 5UL),  (4u, 40011u, 15UL), (4u, 40012u, 150UL)]),
            (40160u, [(65u, 0u, 8000UL),  (4u, 40049u, 3UL),  (4u, 40048u, 3UL),  (4u, 40011u, 10UL), (4u, 40012u, 100UL)]),

            // Hegemony Arena personal rank boxes 40220..40229
            (40220u, [(65u, 0u, 30000UL), (4u, 40011u, 500UL), (4u, 40012u, 3000UL), (4u, 40063u, 1000UL), (4u, 40049u, 30UL), (4u, 40048u, 30UL)]),
            (40221u, [(65u, 0u, 28000UL), (4u, 40011u, 450UL), (4u, 40012u, 2700UL), (4u, 40063u, 900UL),  (4u, 40049u, 25UL), (4u, 40048u, 25UL)]),
            (40222u, [(65u, 0u, 26000UL), (4u, 40011u, 400UL), (4u, 40012u, 2400UL), (4u, 40063u, 800UL),  (4u, 40049u, 20UL), (4u, 40048u, 20UL)]),
            (40223u, [(65u, 0u, 20000UL), (4u, 40011u, 300UL), (4u, 40012u, 1800UL), (4u, 40063u, 600UL),  (4u, 40049u, 10UL), (4u, 40048u, 10UL)]),
            (40224u, [(65u, 0u, 18000UL), (4u, 40011u, 250UL), (4u, 40012u, 1500UL), (4u, 40063u, 500UL),  (4u, 40049u, 8UL),  (4u, 40048u, 8UL)]),
            (40225u, [(65u, 0u, 15000UL), (4u, 40011u, 200UL), (4u, 40012u, 1200UL), (4u, 40063u, 400UL),  (4u, 40049u, 5UL),  (4u, 40048u, 5UL)]),
            (40226u, [(65u, 0u, 10000UL), (4u, 40011u, 100UL), (4u, 40012u, 600UL),  (4u, 40063u, 300UL)]),
            (40227u, [(65u, 0u, 8000UL),  (4u, 40011u, 60UL),  (4u, 40012u, 360UL),  (4u, 40063u, 200UL)]),
            (40228u, [(65u, 0u, 5000UL),  (4u, 40011u, 40UL),  (4u, 40012u, 240UL),  (4u, 40063u, 100UL)]),
            (40229u, [(65u, 0u, 3000UL),  (4u, 40011u, 20UL),  (4u, 40012u, 160UL),  (4u, 40063u, 50UL)])
        ];

        var payload = new
        {
            ruleVersion = Version,
            randomBoxes = Array.Empty<object>(),
            boxes = rows.Select(r => new
            {
                itemId = r.ItemId,
                mode = "GrantAll",
                rewards = r.Rewards.Select((rw, i) => new
                {
                    rewardType = rw.Type,
                    definitionId = rw.DefId,
                    quantity = rw.Qty,
                    optionId = 0u
                }).ToArray()
            }).ToArray()
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }
}
