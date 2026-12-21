using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Formation.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class EliteDungeonCatalog
{
    public const string Version = "personal-banxia-elite-v1";
    public const string TransactionVersion = "personal-elite-dungeon-transactions-v1";
    public const string ManifestSha256 = "FB946454A4D61A0D1F1391A0F5852EF06A28C8C5AB19E60B7BC8179E708ECA14";
    private readonly Dictionary<uint, BattleCombatant[]> _enemies = [];
    private readonly Dictionary<uint, JsonElement> _drops;
    private readonly Dictionary<uint, uint> _attempts;
    private readonly uint[] _prices;
    public IReadOnlyList<ClientChapterDefinition> Chapters { get; }
    public IReadOnlyList<ClientStageDefinition> Stages { get; }
    public IReadOnlyList<DungeonBoxRule> StarBoxes { get; }
    public IReadOnlyList<DungeonBoxRule> MapBoxes { get; }
    public int MonsterCount { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }

    public EliteDungeonCatalog(string catalogRoot, DungeonEnemyCatalog normal)
    {
        var root = Path.Combine(catalogRoot, "elite-dungeons");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        if (manifest.RootElement.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Elite source bundle has an unknown version.");
        using var document = JsonDocument.Parse(Read(root, "EliteDungeon.json", manifest.RootElement.GetProperty("outputSha256").GetString()!.ToUpperInvariant()));
        var data = document.RootElement;
        Chapters = data.GetProperty("chapters").EnumerateArray()
            .Select(row => ClientChapterDefinition.Parser.ParseJson(row.GetRawText()))
            .Concat(EliteChapterExtension.Rows("chapters").Select(row => ClientChapterDefinition.Parser.ParseJson(row.GetRawText())))
            .ToArray();
        Stages = data.GetProperty("stages").EnumerateArray()
            .Select(row => ClientStageDefinition.Parser.ParseJson(row.GetProperty("stage").GetRawText()))
            .Concat(EliteChapterExtension.Rows("stages").Select(row => ClientStageDefinition.Parser.ParseJson(row.GetRawText())))
            .ToArray();
        _drops = data.GetProperty("drops").EnumerateArray()
            .Concat(EliteChapterExtension.Rows("drops"))
            .ToDictionary(row => U(row, "stageId"), row => row.GetProperty("rawFields").Clone());
        var attempts = data.GetProperty("attempts");
        _attempts = attempts.GetProperty("BuyCount").EnumerateObject().ToDictionary(row => uint.Parse(row.Name, CultureInfo.InvariantCulture), row => row.Value.GetUInt32());
        _prices = attempts.GetProperty("BuyCost").EnumerateObject().OrderBy(row => uint.Parse(row.Name, CultureInfo.InvariantCulture)).Select(row => row.Value.GetUInt32()).ToArray();
        StarBoxes = Boxes(data.GetProperty("starBoxes"), DungeonBoxKind.ChapterStar)
            .Concat(Boxes(EliteChapterExtension.Rows("starBoxes"), DungeonBoxKind.ChapterStar))
            .ToArray();
        MapBoxes = Boxes(data.GetProperty("mapBoxes"), DungeonBoxKind.Checkpoint)
            .Concat(Boxes(EliteChapterExtension.Rows("mapBoxes"), DungeonBoxKind.Checkpoint))
            .ToArray();
        var definitions = normal.Definitions.ToDictionary(row => row.Id);
        foreach (var row in data.GetProperty("skills").EnumerateArray())
        {
            var id = U(row, "skillId");
            if (definitions.ContainsKey(id)) continue;
            var raw = row.GetProperty("rawFields");
            if (row.GetProperty("numeric").GetBoolean()) throw new InvalidDataException($"Elite numeric skill {id} has no reviewed existing binding.");
            definitions.Add(id, PartnerBattleCatalog.CompileSource(id, U(raw, "SkillType"), row.GetProperty("sourceDescription").GetString()!, "elite-source-static0-or-growth1") with { RuleVersion = Version });
        }
        var monsters = data.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        Definitions = definitions.Values.OrderBy(row => row.Id).ToArray();
        MonsterCount = monsters.Count;
        BattleCombatant BuildCombatant(uint id, int index, ulong? maxHpOverride = null, ulong? atkOverride = null, ulong? defOverride = null, ulong? mdefOverride = null)
        {
            var monster = monsters[id]; var raw = monster.GetProperty("rawFields");
            var ids = monster.GetProperty("skillIds").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
            var combined = ids.Length > 2 && monster.GetProperty("immunities").GetArrayLength() == 0 && monster.GetProperty("normalActionCycle").GetArrayLength() == 0 ? definitions[ids[2]] : null;
            var super = combined is not null && ids.Length == 4 ? definitions[ids[3]] : null;
            var skills = new BattlePartnerSkillSet(id, U(raw,"faction"), U(raw,"occupation") is 1 or 3,
                monster.GetProperty("fusionPartnerIds").EnumerateArray().Select(x => x.GetUInt32()).ToArray(), definitions[ids[0]], definitions[ids[1]], combined) { SuperCombined = super };
            uint Ppm(string key) => checked((uint)(Number(raw,key) * 1_000_000m));
            var hero = new HeroSummary { HeroInstanceId = checked((ulong)index+7), HeroDefinitionId = id, Level = 1, DestinyLevel = 1,
                Health = maxHpOverride ?? U64(raw,"maxhp"), Attack = atkOverride ?? U64(raw,"atk"),
                PhysicalDefense = defOverride ?? U64(raw,"def"), MagicDefense = mdefOverride ?? U64(raw,"mdef"),
                DodgePartsPerMillion = Ppm("dodge"), CriticalChancePartsPerMillion = Ppm("crichance"), AntiCriticalChancePartsPerMillion = Ppm("anticrichance"),
                DamageAddPartsPerMillion = Ppm("damadd"), DamageReducePartsPerMillion = Ppm("hurtsub"), AdvancedAttributesConfirmed = true };
            return new BattleCombatant(hero, checked((uint)index+7), U(raw,"faction"), U(raw,"modelID"), U(raw,"color"), U(raw,"occupation") is 1 or 3,
                skills, checked((int)U(raw,"anger")), 0, new(1000,4,2), checked((long)((Number(raw,"hit")-1m)*1_000_000m)), U(monster,"fusionIdentityId"), U(raw,"isboss")==1)
            {
                SuperCombinedActivation = super is null ? BattleSuperCombinedActivation.NotApplicable : BattleSuperCombinedActivation.Enabled,
                EffectImmunities = monster.GetProperty("immunities").EnumerateArray().Select(x => (BattleEffectType)x.GetInt32()).ToArray(),
                NormalActionCycle = monster.GetProperty("normalActionCycle").EnumerateArray().Select(x => definitions[x.GetUInt32()]).ToArray()
            };
        }
        foreach (var stage in data.GetProperty("stages").EnumerateArray())
        {
            var sid = U(stage.GetProperty("stage"), "stageId");
            _enemies.Add(sid, stage.GetProperty("slots").EnumerateArray().Select((slot, index) => BuildCombatant(slot.GetUInt32(), index)).ToArray());
        }
        foreach (var encounter in EliteChapterExtension.Rows("encounters"))
        {
            var sid = U(encounter, "stageId");
            _enemies.Add(sid, encounter.GetProperty("slots").EnumerateArray().Select((slot, index) => BuildCombatant(
                U(slot, "templateMonsterId"), index, U64(slot, "maxhp"), U64(slot, "atk"), U64(slot, "def"), U64(slot, "mdef"))).ToArray());
        }
        if (Chapters.Count!=128 || Stages.Count!=512 || MonsterCount!=1008 || _enemies.Count!=512 || StarBoxes.Count!=384 || MapBoxes.Count!=128 || Stages.Any(x => x.DailyLimit != 5))
            throw new InvalidDataException("Elite source closure must preserve 128 chapters/512 stages/1008 base monsters, dailyLimit=5 and all boxes.");
    }

    public IReadOnlyList<BattleCombatant> Enemies(uint stageId) => _enemies[stageId].Select(row => row with { Hero = row.Hero.Clone() }).ToArray();
    public uint AttemptMaximum(uint vip) => _attempts.TryGetValue(vip, out var maximum)
        ? maximum : throw new InvalidDataException($"Elite dungeon attempt catalog {Version} has no purchase limit for VIP {vip}.");
    public uint AttemptPrice(uint purchased) => _prices[Math.Min(purchased, checked((uint)_prices.Length-1))];
    public void ValidateBattleActors(SavedDungeonBattle saved,uint stageId)
    {
        var expected=Enemies(stageId).OrderBy(x=>x.Position).ToArray();
        var actual=saved.Actors!.Where(x=>x.Position is >=7 and <=12).OrderBy(x=>x.Position).ToArray();
        if(saved.SourceHash!=EliteChapterExtension.SourceSha(stageId) || !actual.Select(x=>x.Position).SequenceEqual(expected.Select(x=>x.Position)))
            throw new InvalidDataException("Elite battle actor/source identities differ from their fixed source.");
        for(var i=0;i<actual.Length;i++)
        {
            var a=actual[i];var e=expected[i];
            var cycle=e.NormalActionCycle.Count==0?null:e.NormalActionCycle;
            if(!a.HeroSnapshot.AsSpan().SequenceEqual(e.Hero.ToByteArray()) || a.Faction!=e.Faction || a.ModelId!=e.ModelId ||
                a.DisplayQuality!=e.DisplayQuality || a.PhysicalDamage!=e.PhysicalDamage || a.InitialRage!=e.InitialRage ||
                a.RoundRage!=e.RoundRage || a.Boss!=e.Boss || a.RageProfile!=e.RageProfile || a.HitBonusPartsPerMillion!=e.HitBonusPartsPerMillion ||
                a.FusionIdentityId!=e.FusionIdentityId || a.SuperCombinedActivation!=e.SuperCombinedActivation ||
                !Same(a.Skills,e.Skills) || !Same(a.NormalActionCycle,cycle) || !Same(a.EffectImmunities,e.EffectImmunities))
                throw new InvalidDataException($"Elite battle actor {a.Position} differs from its complete fixed source skills, normal cycle or immunities.");
        }
        static bool Same<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
    }
    public NormalDropAudit Roll(uint stageId, bool won, bool autoSell, Func<int,int> draw)
    {
        var rewards = new List<NormalDropReward>(); var draws = new List<NormalDropDraw>();
        if (won)
        {
            var source = _drops[stageId];
            var fixedRow = source.GetProperty("NumericalRewardInterval").GetProperty("1");
            rewards.Add(new(U(fixedRow,"RewardType"), U(fixedRow,"DefineId"), U64(fixedRow,"Min")));
            var rows = source.GetProperty("Roulette").GetProperty("1").EnumerateObject().Select(x=>x.Value).ToArray();
            var maximum = rows.Sum(x=>x.GetProperty("Odds").GetInt32()); var value = draw(maximum);
            if (value<0 || value>=maximum) throw new InvalidDataException("Elite roulette draw is outside its complete source interval.");
            draws.Add(new("Roulette",1,maximum,value)); var cursor=0;
            foreach(var row in rows)
            {
                cursor=checked(cursor+row.GetProperty("Odds").GetInt32()); if(value>=cursor) continue;
                if(U64(row,"Amount")!=0) rewards.Add(new(U(row,"RewardType"),U(row,"DefineId"),U64(row,"Amount")));
                break;
            }
        }
        return new(stageId,won,autoSell,draws.ToArray(),rewards.ToArray(),[],rewards.ToArray());
    }
    public NormalDropAudit ReadAudit(OperationRecord operation,uint stageId,bool won,bool autoSell)
    {
        ValidateDropSource(operation);
        var audit=JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit!) ?? throw new InvalidDataException("Elite drop audit is null.");
        if(audit.StageId!=stageId || audit.Won!=won || audit.AutoSell!=autoSell || audit.Draws is null) throw new InvalidDataException("Elite drop request identity differs.");
        var index=0;
        var expected=Roll(stageId,won,autoSell,maximum => {
            if(index>=audit.Draws.Length || audit.Draws[index].Maximum!=maximum) throw new InvalidDataException("Elite drop draw interval differs.");
            return audit.Draws[index++].Value;
        });
        if(!audit.Draws.SequenceEqual(expected.Draws) || !audit.RawRewards.SequenceEqual(expected.RawRewards) || !audit.NetRewards.SequenceEqual(expected.NetRewards) || audit.SoldPartners.Length!=0)
            throw new InvalidDataException("Elite drop source sampling/rewards differ from its frozen audit.");
        return audit;
    }
    public static void ValidateDropSource(OperationRecord operation)
    {
        if(operation.DropRuleVersion!=Version || !EliteChapterExtension.IsAcceptedEliteSource(operation.DropSourceSha256) || operation.DropAudit is not {Length:>0})
            throw new InvalidDataException("Elite drop receipt has an unknown or incomplete source identity.");
        if(operation.EliteRuleVersion!=Version || !EliteChapterExtension.IsAcceptedEliteSource(operation.EliteSourceSha256))
            throw new InvalidDataException("Elite drop receipt is missing its whole-source identity.");
        NormalDropAudit? audit;
        try { audit=JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit); }
        catch(JsonException error) { throw new InvalidDataException("Elite drop audit is invalid JSON.",error); }
        if(audit is null || audit.StageId==0 || operation.DropSourceSha256!=EliteChapterExtension.SourceSha(audit.StageId) ||
            operation.EliteSourceSha256!=EliteChapterExtension.SourceSha(audit.StageId) ||
            audit.Draws is null || audit.RawRewards is null || audit.NetRewards is null || audit.SoldPartners is null ||
            audit.SoldPartners.Length!=0 || audit.Draws.Any(x=>x is null || x.Kind!="Roulette" || x.SourceIndex!=1 || x.Maximum!=10000 || x.Value<0 || x.Value>=10000) ||
            audit.RawRewards.Concat(audit.NetRewards).Any(x=>x is null || x.RewardType!=4 || x.DefinitionId==0 || x.Quantity==0) ||
            !audit.Won && (audit.Draws.Length!=0 || audit.RawRewards.Length!=0 || audit.NetRewards.Length!=0))
            throw new InvalidDataException("Elite drop audit contains incomplete or invalid source fields.");
    }
    public static void ValidateOperationSource(OperationRecord operation,ushort? command=null)
    {
        var hasIdentity=operation.EliteRuleVersion is not null || operation.EliteSourceSha256 is not null;
        if(command is 33 or 67 or 116 or 117)
        {
            JsonDocument document;
            try{document=JsonDocument.Parse(operation.Response);}
            catch(JsonException error){throw new InvalidDataException("Dungeon source receipt is invalid JSON.",error);}
            using(document)
            {
                var body=document.RootElement;
                if(body.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Dungeon source receipt must be an object.");
                string? Header(string name)
                {
                    if(!body.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null) return null;
                    if(value.ValueKind!=JsonValueKind.String) throw new InvalidDataException($"Dungeon source receipt {name} must be a string.");
                    return value.GetString();
                }
                var rule=Header("RuleVersion");var source=Header("SourceHash");var drop=Header("DropRuleVersion");
                var elite=hasIdentity || rule is Version or TransactionVersion || EliteChapterExtension.IsAcceptedEliteSource(source) || drop==Version;
                if(!elite) return;
                if(operation.EliteRuleVersion!=Version || !EliteChapterExtension.IsAcceptedEliteSource(operation.EliteSourceSha256))
                    throw new InvalidDataException("Elite receipt is missing its independently frozen whole-source identity.");
                var counted=command is 33 or 117;
                if(counted ? !TaskCatalog.IsCombatSource(operation) : operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null)
                    throw new InvalidDataException("Elite task provenance must exactly match paid challenge/sweep counting; box claims and attempt purchases do not count.");
                if(command==33)
                {
                    if(rule!=Version || source!=operation.EliteSourceSha256 || drop!=Version)
                        throw new InvalidDataException("Elite battle receipt has a missing or conflicting source header.");
                    ValidateDropSource(operation);
                }
                else
                {
                    if(rule!=TransactionVersion || !body.TryGetProperty("Command",out var savedCommand) ||
                        savedCommand.ValueKind!=JsonValueKind.Number || !savedCommand.TryGetUInt32(out var number) || number!=command)
                        throw new InvalidDataException("Elite transaction receipt has a missing or conflicting source header.");
                    if(command==117)
                    {
                        if(drop!=Version) throw new InvalidDataException("Elite sweep receipt is missing its source drop header.");
                        ValidateDropSource(operation);
                    }
                }
            }
            return;
        }
        if(!hasIdentity) return;
        if(command is not null || operation.EliteRuleVersion!=Version || !EliteChapterExtension.IsAcceptedEliteSource(operation.EliteSourceSha256))
            throw new InvalidDataException("Elite operation has an unknown or incomplete source identity.");
    }
    private static DungeonBoxRule[] Boxes(JsonElement rows,DungeonBoxKind kind) => Boxes(rows.EnumerateArray(),kind);
    private static DungeonBoxRule[] Boxes(IEnumerable<JsonElement> rows,DungeonBoxKind kind) => rows.Select(row=>new DungeonBoxRule
    {
        Kind=kind,ChapterId=U(row,"chapter_id"),StageId=kind==DungeonBoxKind.Checkpoint?U(row,"stage_id"):0,
        Tier=kind==DungeonBoxKind.ChapterStar?U(row,"tier"):0,RequiredStars=kind==DungeonBoxKind.ChapterStar?U(row,"required_stars"):0,
        Rewards={row.GetProperty("rewards").EnumerateArray().Select(x=>new DungeonRewardSummary {RewardType=U(x,"reward_type"),DefinitionId=U(x,"definition_id"),Quantity=U64(x,"quantity")})}
    }).ToArray();
    private static uint U(JsonElement row,string key)=>row.GetProperty(key).GetUInt32();
    private static ulong U64(JsonElement row,string key)=>row.GetProperty(key).GetUInt64();
    private static decimal Number(JsonElement row,string key) => row.GetProperty(key).ValueKind==JsonValueKind.String ? decimal.Parse(row.GetProperty(key).GetString()!,CultureInfo.InvariantCulture) : row.GetProperty(key).GetDecimal();
    private static byte[] Read(string root,string name,string hash)
    {
        var bytes=File.ReadAllBytes(Path.Combine(root,name));
        if(Convert.ToHexString(SHA256.HashData(bytes))!=hash) throw new InvalidDataException($"Elite source {name} differs from its pinned hash.");
        return bytes;
    }
}
