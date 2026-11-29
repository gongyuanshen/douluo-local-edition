using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalEdition.Server;

// B03 (2026-11-26): 37 complete Huanghun 4.2 / client ItemCatalog.bytes inventory rules (including B02 41016/41002/41015,
// 40532/42272 client UI quantities, nested gift chains 40607..40640 & 200000..200005, 40615..40617 purple equipment choices,
// 41001 soul-weapon fragments, 40291/40295 bottle caps, and 40353 23-branch weighted holiday pack).
public static class B03HuanghunInventoryCatalog
{
    public const string PackageName = "b03-huanghun-boxes";
    public const string Version = "remaining-inventory-b03-huanghun-v1";

    public static readonly uint[] FixedIds =
    [
        40291, 40295, 40608, 40622, 40623, 40624, 40625, 40626, 40627,
        40628, 40629, 40630, 40631, 40632, 40633, 40634, 200001, 200004
    ];

    public static readonly uint[] ChoiceIds =
    [
        40532, 40607, 40615, 40616, 40617, 40621, 40636, 40637, 40638,
        40639, 40640, 41001, 41002, 41015, 41016, 42272, 200000, 200005
    ];

    public static readonly uint[] RandomIds = [40353, 40714, 40715, 40717, 40720, 40721, 40722];

    private static readonly byte[] CanonicalBytes = BuildCanonicalJson();
    public static readonly string SourceSha256 = "F3DCABD64562EFD48142B6803AE7FB7F2A0E17C08511963C801933B31E561D41";

    internal static byte[] ReadSource()
    {
        VerifySource();
        return CanonicalBytes.ToArray();
    }

    internal static void VerifySource()
    {
        if (Convert.ToHexString(SHA256.HashData(CanonicalBytes)) != SourceSha256)
            throw new InvalidDataException("B03HuanghunInventoryCatalog SHA256 verification failed.");
    }

    private static byte[] BuildCanonicalJson()
    {
        var payload = new
        {
            schemaVersion = 1,
            ruleVersion = Version,
            randomBoxes = BuildRandomBoxes(),
            boxes = BuildFixedBoxes().Concat(BuildChoiceBoxes()).ToArray()
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }

    private static object[] BuildFixedBoxes()
    {
        (uint Id, (uint Type, uint DefId, ulong Qty)[] Rewards)[] rows =
        [
            (40291u, [(4u, 40289u, 1UL)]),
            (40295u, [(4u, 40298u, 1UL)]),
            (40608u, [(4u, 40209u, 6UL), (4u, 40057u, 2UL)]),
            (40622u, [(4u, 40209u, 6UL), (4u, 40057u, 2UL)]),
            (40623u, [(4u, 40469u, 3888UL), (4u, 40470u, 1288UL), (4u, 40473u, 288UL), (4u, 40475u, 288UL), (4u, 40476u, 2UL)]),
            (40624u, [(4u, 40490u, 30UL), (4u, 40469u, 3888UL), (4u, 40470u, 1888UL), (4u, 51001u, 50UL), (4u, 40003u, 50UL), (4u, 40002u, 50UL)]),
            (40625u, [(4u, 40209u, 5UL), (4u, 40199u, 6UL), (4u, 40085u, 60UL), (4u, 40084u, 50UL), (4u, 40125u, 60UL), (4u, 40277u, 1UL)]),
            (40626u, [(4u, 40003u, 50UL), (4u, 40002u, 50UL), (4u, 40458u, 100UL), (4u, 40457u, 70UL), (4u, 40277u, 1UL), (4u, 40050u, 10UL), (4u, 40014u, 100UL)]),
            (40627u, [(4u, 51008u, 70UL), (4u, 40407u, 5888UL), (4u, 40408u, 1288UL), (4u, 40409u, 3888UL)]),
            (40628u, [(4u, 40057u, 5UL), (4u, 40267u, 80UL), (4u, 40233u, 5UL), (4u, 51001u, 150UL), (4u, 40407u, 5888UL), (4u, 40409u, 2888UL), (4u, 40408u, 1888UL)]),
            (40629u, [(4u, 40003u, 100UL), (4u, 40002u, 100UL), (4u, 40458u, 200UL), (4u, 40457u, 150UL), (4u, 40277u, 1UL), (4u, 40050u, 20UL), (4u, 40014u, 200UL)]),
            (40630u, [(4u, 51008u, 150UL), (4u, 40407u, 12888UL), (4u, 40408u, 2888UL), (4u, 40409u, 3888UL)]),
            (40631u, [(4u, 40057u, 15UL), (4u, 40233u, 50UL), (4u, 40011u, 12888UL), (4u, 40344u, 500UL), (4u, 40385u, 100UL)]),
            (40632u, [(4u, 51001u, 200UL), (4u, 40407u, 18888UL), (4u, 40408u, 1888UL), (4u, 40409u, 8888UL)]),
            (40633u, [(4u, 40552u, 1UL), (4u, 40532u, 20UL), (4u, 40531u, 1500UL), (4u, 40490u, 500UL), (4u, 40475u, 5888UL), (4u, 40476u, 50UL), (4u, 40495u, 50UL)]),
            (40634u, [(4u, 40490u, 1000UL), (4u, 40469u, 38888UL), (4u, 40470u, 18888UL), (4u, 40474u, 3888UL), (4u, 40475u, 5888UL), (4u, 40476u, 100UL), (4u, 40495u, 100UL), (4u, 40486u, 20UL)]),
            (200001u, [(4u, 40277u, 8UL), (4u, 40057u, 6UL)]),
            (200004u, [(4u, 40277u, 8UL), (4u, 40057u, 6UL)])
        ];
        return rows.Select(r => (object)new
        {
            itemId = r.Id,
            mode = "GrantAll",
            rewards = r.Rewards.Select(rw => new { rewardType = rw.Type, definitionId = rw.DefId, quantity = rw.Qty, optionId = 0u }).ToArray()
        }).ToArray();
    }

    private static object[] BuildChoiceBoxes()
    {
        (uint Id, (uint Opt, uint Type, uint DefId, ulong Qty)[] Options)[] rows =
        [
            (40532u, [(1u, 4u, 40063u, 10000UL), (2u, 4u, 40370u, 10000UL), (3u, 4u, 40531u, 1000UL)]),
            (40607u, [(1u, 4u, 40608u, 1UL), (2u, 4u, 40531u, 66UL), (3u, 4u, 40005u, 40000UL)]),
            (40615u, [(1u, 2u, 10044u, 1UL), (2u, 2u, 10054u, 1UL), (3u, 2u, 10064u, 1UL)]),
            (40616u, [(1u, 2u, 10043u, 1UL), (2u, 2u, 10053u, 1UL), (3u, 2u, 10063u, 1UL)]),
            (40617u, [(1u, 2u, 10041u, 1UL), (2u, 2u, 10051u, 1UL), (3u, 2u, 10061u, 1UL)]),
            (40621u, [(1u, 4u, 40622u, 1UL), (2u, 4u, 40531u, 50UL), (3u, 4u, 40005u, 38000UL)]),
            (40636u, [(1u, 4u, 40623u, 1UL), (2u, 4u, 40624u, 1UL), (3u, 4u, 40625u, 1UL)]),
            (40637u, [(1u, 4u, 40626u, 1UL), (2u, 4u, 40627u, 1UL), (3u, 4u, 40628u, 1UL)]),
            (40638u, [(1u, 4u, 40629u, 1UL), (2u, 4u, 40630u, 1UL)]),
            (40639u, [(1u, 4u, 40631u, 1UL), (2u, 4u, 40632u, 1UL)]),
            (40640u, [(1u, 4u, 40633u, 1UL), (2u, 4u, 40634u, 1UL)]),
            (41001u, [(1u, 4u, 53003u, 1UL), (2u, 4u, 53004u, 1UL), (3u, 4u, 53005u, 1UL), (4u, 4u, 53006u, 1UL)]),
            (41002u, [(1u, 4u, 41007u, 1UL), (2u, 4u, 41008u, 1UL), (3u, 4u, 41009u, 1UL), (4u, 4u, 41010u, 1UL)]),
            (41015u, [(1u, 4u, 40689u, 1UL), (2u, 4u, 40690u, 1UL), (3u, 4u, 40691u, 1UL), (4u, 4u, 40692u, 1UL)]),
            (41016u, [(1u, 4u, 41002u, 1UL), (2u, 4u, 41015u, 1UL)]),
            (42272u, [(1u, 4u, 40063u, 10000UL), (2u, 4u, 40370u, 10000UL), (3u, 4u, 40697u, 3000UL)]),
            (200000u, [(1u, 4u, 40531u, 80UL), (2u, 4u, 40005u, 80000UL), (3u, 4u, 200001u, 1UL)]),
            (200005u, [(1u, 4u, 40531u, 80UL), (2u, 4u, 40005u, 80000UL), (3u, 4u, 200004u, 1UL)])
        ];
        return rows.Select(r => (object)new
        {
            itemId = r.Id,
            mode = "ChoiceOne",
            rewards = r.Options.Select(o => new { rewardType = o.Type, definitionId = o.DefId, quantity = o.Qty, optionId = o.Opt }).ToArray()
        }).ToArray();
    }

    private static object[] BuildRandomBoxes()
    {
        (uint Id, (uint Opt, uint Type, uint DefId, ulong Qty, int Weight)[] Branches)[] pools =
        [
            (40353u,
            [
                (1u, 52u, 0u, 18000UL, 2000), (2u, 52u, 0u, 188000UL, 140),
                (3u, 4u, 40004u, 18UL, 500), (4u, 4u, 40004u, 188UL, 50),
                (5u, 4u, 40043u, 18UL, 500), (6u, 4u, 40043u, 188UL, 50),
                (7u, 4u, 40326u, 8UL, 1000), (8u, 4u, 40326u, 18UL, 200),
                (9u, 4u, 40327u, 8UL, 1000), (10u, 4u, 40327u, 18UL, 200),
                (11u, 4u, 40328u, 8UL, 1000), (12u, 4u, 40328u, 18UL, 200),
                (13u, 4u, 40329u, 8UL, 1000), (14u, 4u, 40329u, 18UL, 200),
                (15u, 4u, 40012u, 8UL, 1000), (16u, 4u, 40012u, 18UL, 200), (17u, 4u, 40012u, 188UL, 20),
                (18u, 4u, 40313u, 8UL, 500), (19u, 4u, 40313u, 18UL, 50),
                (20u, 4u, 40314u, 8UL, 100), (21u, 4u, 40314u, 18UL, 50),
                (22u, 4u, 40330u, 1UL, 20), (23u, 4u, 40352u, 1UL, 20)
            ]),
            (40714u,
            [
                (1u, 52u, 0u, 880000UL, 1250), (2u, 4u, 40004u, 200UL, 1250),
                (3u, 4u, 40005u, 200UL, 1250), (4u, 4u, 40043u, 200UL, 1250),
                (5u, 4u, 40012u, 188UL, 1250), (6u, 4u, 40408u, 30UL, 1250),
                (7u, 4u, 40385u, 2UL, 1250), (8u, 4u, 40330u, 2UL, 1250)
            ]),
            (40715u,
            [
                (1u, 4u, 40531u, 20UL, 1250), (2u, 4u, 40370u, 1000UL, 1250),
                (3u, 4u, 40063u, 1000UL, 1250), (4u, 4u, 40012u, 500UL, 1250),
                (5u, 4u, 40209u, 1UL, 1250), (6u, 4u, 40199u, 1UL, 1250),
                (7u, 4u, 40057u, 1UL, 1250), (8u, 4u, 40490u, 5UL, 1250)
            ]),
            (40717u,
            [
                (1u, 4u, 64001u, 1UL, 1250), (2u, 4u, 64002u, 1UL, 1250),
                (3u, 4u, 64021u, 1UL, 1250), (4u, 4u, 64022u, 1UL, 1250),
                (5u, 4u, 64040u, 1UL, 1250), (6u, 4u, 64041u, 1UL, 1250),
                (7u, 4u, 64059u, 1UL, 1250), (8u, 4u, 64060u, 1UL, 1250)
            ]),
            (40720u,
            [
                (1u, 4u, 40005u, 188UL, 1250), (2u, 4u, 40004u, 188UL, 1250),
                (3u, 4u, 40043u, 188UL, 1250), (4u, 4u, 40012u, 188UL, 1250),
                (5u, 4u, 40370u, 588UL, 1250), (6u, 4u, 40520u, 2UL, 1250),
                (7u, 4u, 40385u, 1UL, 1250), (8u, 4u, 40330u, 1UL, 1250)
            ]),
            (40721u,
            [
                (1u, 4u, 40005u, 888UL, 1250), (2u, 4u, 40004u, 388UL, 1250),
                (3u, 4u, 40043u, 1888UL, 1250), (4u, 4u, 40370u, 1888UL, 1250),
                (5u, 4u, 40520u, 5UL, 1250), (6u, 4u, 40057u, 1UL, 1250),
                (7u, 4u, 40209u, 1UL, 1250), (8u, 4u, 40531u, 20UL, 1250)
            ]),
            (40722u, BuildAdvancedMysteryBranches())
        ];
        return pools.Select(p => (object)new
        {
            itemId = p.Id,
            mode = "WeightedOne",
            rewards = p.Branches.Select(b => new { rewardType = b.Type, definitionId = b.DefId, quantity = b.Qty, weight = b.Weight, sourceOptionId = b.Opt }).ToArray()
        }).ToArray();
    }

    private static (uint Opt, uint Type, uint DefId, ulong Qty, int Weight)[] BuildAdvancedMysteryBranches()
    {
        var result = new List<(uint, uint, uint, ulong, int)>(45);
        uint opt = 1;
        foreach (var (offset, weight) in new (uint Offset, int Weight)[] { (3u, 8500), (4u, 1200), (5u, 300) })
            for (uint unit = 0; unit < 15; unit++)
                result.Add((opt++, 36u, 90000u + unit * 5u + offset, 1UL, weight));
        return result.ToArray();
    }
}
