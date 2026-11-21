using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed class MemoryDungeonCatalog
{
    public const string Version = "personal-memory-dungeon-v1";
    public const string TransactionVersion = "personal-memory-dungeon-transactions-v1";
    public const string ManifestSha256 = "921095F16AEAC48F1E3D7579FF32234D133059DAD463BEEB7EA8035D5163FA43";
    public const string SourceSha256 = "440777A7865C2E870E12555BA42F805C6E170BBE87AB4C9DC2F42DD1E93219AA";
    private readonly Dictionary<uint, BattleCombatant[][]> _waves = [];
    private readonly Dictionary<uint, JsonElement> _drops;
    public IReadOnlyList<ClientChapterDefinition> Chapters { get; }
    public IReadOnlyList<ClientStageDefinition> Stages { get; }
    public IReadOnlyList<DungeonBoxRule> MapBoxes { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }
    public int MonsterCount { get; }

    public MemoryDungeonCatalog(string catalogRoot, DungeonEnemyCatalog normal, EliteDungeonCatalog elite)
    {
        using var policy = JsonDocument.Parse(Read(catalogRoot, "memory-dungeon-execution-v1/manifest.json", ManifestSha256));
        if (policy.RootElement.GetProperty("version").GetString() != Version || !policy.RootElement.GetProperty("executable").GetBoolean())
            throw new InvalidDataException("Memory execution policy is not explicitly authorized.");
        _ = Read(catalogRoot, "memory-dungeon-source-v1/manifest.json", "CD6D738C41B6A88A1E42222040DB8FE72BC44663BC1B8D280ECF8054CB018E86");
        using var source = JsonDocument.Parse(Read(catalogRoot, "memory-dungeon-source-v1/MemoryDungeonSource.json", SourceSha256));
        var data = source.RootElement;
        using var bindingDocument=JsonDocument.Parse(Read(catalogRoot,"memory-dungeon-execution-v1/fusion-source-bindings.json",
            policy.RootElement.GetProperty("outputs").GetProperty("fusion-source-bindings.json").GetString()!.ToUpperInvariant()));
        var bindingRows=bindingDocument.RootElement.GetProperty("bindings").EnumerateArray().ToDictionary(row=>U(row,"monsterId"));
        if (data.GetProperty("executable").GetBoolean() || data.GetProperty("version").GetString() != "memory-dungeon-source-v1")
            throw new InvalidDataException("Memory source-only identity was rewritten.");
        Chapters = data.GetProperty("chapters").EnumerateArray().Select(row => ClientChapterDefinition.Parser.ParseJson(row.GetProperty("directoryChapter").GetRawText())).ToArray();
        var stageRows = data.GetProperty("stages").EnumerateArray().ToArray();
        Stages = stageRows.Select(row =>
        {
            var stage = ClientStageDefinition.Parser.ParseJson(row.GetProperty("directoryStage").GetRawText());
            stage.FirstWinRewards.Clear();
            stage.FirstWinRewards.Add(row.GetProperty("sourceFirstWinRewards").EnumerateArray().Select(reward => new DungeonFixedRewardDefinition
                { RewardType = U(reward,"rewardType"), DefinitionId = U(reward,"definitionId"), Quantity = reward.GetProperty("quantity").GetUInt64() }));
            return stage;
        }).ToArray();
        MapBoxes = stageRows.Where(row => row.GetProperty("sourceCheckpointBoxRewards").GetArrayLength() != 0).Select(row => new DungeonBoxRule
        {
            Kind = DungeonBoxKind.Checkpoint, ChapterId = U(row.GetProperty("directoryStage"), "chapterId"),
            StageId = U(row.GetProperty("directoryStage"), "stageId"),
            Rewards = { row.GetProperty("sourceCheckpointBoxRewards").EnumerateArray().Select(Reward) }
        }).ToArray();
        _drops = stageRows.ToDictionary(row => U(row.GetProperty("directoryStage"), "stageId"), row => row.GetProperty("dropSource").Clone());
        var definitions = normal.Definitions.Concat(elite.Definitions).DistinctBy(row => row.Id).ToDictionary(row => row.Id);
        using var oldNormal = JsonDocument.Parse(Read(catalogRoot,"BanxiaDungeonEnemies.json","66632739F2EFA5EC11E742DDB71E62CE3F157E323786DF77B64104508EC621E8"));
        using var oldElite = JsonDocument.Parse(Read(catalogRoot,"elite-dungeons/EliteDungeon.json","E5C6B89CB4B59E268E12479A953914E43470630B9AB39A3EA606BBE0851AFFBE"));
        var previous = oldNormal.RootElement.GetProperty("skills").EnumerateArray().Concat(oldElite.RootElement.GetProperty("skills").EnumerateArray())
            .GroupBy(row => U(row, "skillId")).ToDictionary(group => group.Key, group => group.First().GetProperty("rawFields"));
        var previousEffects = oldNormal.RootElement.GetProperty("skillResults").EnumerateArray().Concat(oldElite.RootElement.GetProperty("skillResults").EnumerateArray())
            .GroupBy(row => U(row,"effectId")).ToDictionary(group=>group.Key,group=>group.First().GetProperty("rawFields"));
        var sourceOwners = oldNormal.RootElement.GetProperty("monsters").EnumerateArray().Concat(oldElite.RootElement.GetProperty("monsters").EnumerateArray())
            .Where(row=>row.GetProperty("skillIds").GetArrayLength() is 3 or 4)
            .GroupBy(row=>string.Join('-',row.GetProperty("skillIds").EnumerateArray().Select(key=>key.GetUInt32())))
            .ToDictionary(group=>group.Key,group=>group.Select(row=>U(row,"fusionIdentityId")).Distinct().ToArray());
        var results = data.GetProperty("skillResults").EnumerateArray().ToDictionary(row => U(row, "effectId"), row => row.GetProperty("rawFields"));
        var allSkills = data.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        var executable = new Dictionary<uint, BattleSkillDefinition>();
        foreach (var (id, row) in allSkills)
        {
            var raw = row.GetProperty("rawFields");
            if (U(raw, "SkillType") == 0) continue;
            if (previous.TryGetValue(id, out var old))
            {
                if (!JsonNode.DeepEquals(JsonNode.Parse(old.GetRawText()), JsonNode.Parse(raw.GetRawText())))
                    throw new InvalidDataException($"Memory skill {id} differs from its existing compiler source.");
                foreach(var effectId in row.GetProperty("sourceEffectIds").EnumerateArray().Select(key=>key.GetUInt32()))
                    if(!previousEffects.TryGetValue(effectId,out var oldEffect) || !JsonNode.DeepEquals(JsonNode.Parse(oldEffect.GetRawText()),JsonNode.Parse(results[effectId].GetRawText())))
                        throw new InvalidDataException($"Memory skill{id} child{effectId} differs from the existing compiled source.");
                executable.Add(id, definitions[id] with { RuleVersion = Version });
            }
            else if (id is >= 7101 and <= 7110) executable.Add(id, BossSkill(row, results));
            else
            {
                var growth = row.GetProperty("sourceGrowth");
                if (!growth.GetProperty("available").GetBoolean() || U(growth.GetProperty("rawFields"), "skillLevel") != U(raw, "grow"))
                    throw new InvalidDataException($"Memory skill {id} has no exact source growth description.");
                executable.Add(id, PartnerBattleCatalog.CompileSource(id, U(raw, "SkillType"), growth.GetProperty("rawFields").GetProperty("skillDesc").GetString()!, "memory-source-static0-or-growth1") with { RuleVersion = Version });
            }
        }
        Definitions = executable.Values.OrderBy(row => row.Id).ToArray();
        var monsters = data.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        MonsterCount = monsters.Count;
        var physicalIds = policy.RootElement.GetProperty("approvedLocalRules").GetProperty("occupation0PhysicalMonsterIds").EnumerateArray().Select(row => row.GetUInt32()).ToHashSet();
        var healthMappings=policy.RootElement.GetProperty("approvedLocalRules").GetProperty("healthConversions").EnumerateArray()
            .ToDictionary(row=>U(row,"monsterId"),row=>(Field:row.GetProperty("field").GetString(),Source:Number(row,"sourceValue"),Value:row.GetProperty("executionValue").GetUInt64()));
        if(healthMappings.Count!=2 || healthMappings[31575]!=("maxhp",67493926.5m,67493927uL) || healthMappings[31620]!=("maxhp",93382005.5m,93382006uL))
            throw new InvalidDataException("Memory health conversion must identify only the two exact human-approved source values.");
        if (!monsters.Values.Where(row => U(row.GetProperty("rawFields"), "occupation") == 0).Select(row => U(row, "monsterId")).Order().SequenceEqual(physicalIds.Order()) || physicalIds.Count != 44)
            throw new InvalidDataException("Memory occupation0 approval must identify exactly the44 sourced enemies.");
        foreach (var stage in stageRows)
        {
            var sid = U(stage.GetProperty("directoryStage"), "stageId");
            _waves.Add(sid, stage.GetProperty("waves").EnumerateArray().Select(wave => wave.GetProperty("slots").EnumerateArray()
                .Select((slot, index) => (Id: slot.GetUInt32(), Index: index)).Where(slot => slot.Id != 0).Select(slot =>
            {
                var id = slot.Id; var index = slot.Index;
                var monster = monsters[id]; var raw = monster.GetProperty("rawFields");
                var skillIds = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
                var active = skillIds.Where(key => U(allSkills[key].GetProperty("rawFields"), "SkillType") != 0).ToArray();
                var immunities = skillIds.Except(active).Select(key => Immunity(key, allSkills[key], results)).ToArray();
                if (!active.Select(key => executable[key].Tier).SequenceEqual(Enumerable.Range(1, active.Length).Select(value => (uint)value)))
                    throw new InvalidDataException($"Memory monster {id} source tier order is not1..N.");
                var occupation = U(raw, "occupation");
                var physical = occupation switch { 1 or 3 => true, 2 or 4 => false, 0 when physicalIds.Contains(id) => true,
                    _ => throw new InvalidDataException($"Memory monster {id} occupation has no approved damage category.") };
                var identity = U(raw, "bothmark");
                uint[] fusion = [];
                if (active.Length > 2)
                {
                    identity = sourceOwners[string.Join('-',active)].Single();
                    var binding=bindingRows[id];
                    if(U(binding,"fusionIdentityId")!=identity || !binding.GetProperty("skillIds").EnumerateArray().Select(key=>key.GetUInt32()).SequenceEqual(active) || binding.GetProperty("sourceOwnerMatches").GetArrayLength()==0)
                        throw new InvalidDataException($"Memory monster{id} has no complete-sequence owner provenance.");
                    var compose = allSkills[active[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32()).ToArray();
                    if (identity == 0 || compose.Count(value => value == identity) != 1)
                        throw new InvalidDataException($"Memory monster {id} has no exact source fusion identity.");
                    fusion = compose.Where(value => value != identity).ToArray();
                    if(!fusion.SequenceEqual(binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(key=>key.GetUInt32())))
                        throw new InvalidDataException($"Memory monster{id} fusion partner binding differs from the source owner.");
                    if (active.Length == 4 && !allSkills[active[3]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32()).SequenceEqual(compose))
                        throw new InvalidDataException($"Memory monster {id} source Type3/4 fusion partners disagree.");
                }
                var skills = new BattlePartnerSkillSet(id, U(raw,"faction"), physical, fusion, executable[active[0]], executable[active[1]], active.Length > 2 ? executable[active[2]] : null)
                    { SuperCombined = active.Length == 4 ? executable[active[3]] : null };
                uint Ppm(string key) => checked((uint)ExactScaled(Number(raw,key),key));
                var hero = new HeroSummary { HeroInstanceId = checked((ulong)index + 7), HeroDefinitionId = id, Level = 1, DestinyLevel = 1,
                    Health = Health(id,raw), Attack = Whole(raw,"atk"), PhysicalDefense = Whole(raw,"def"), MagicDefense = Whole(raw,"mdef"),
                    DodgePartsPerMillion = Ppm("dodge"), CriticalChancePartsPerMillion = Ppm("crichance"), AntiCriticalChancePartsPerMillion = Ppm("anticrichance"),
                    DamageAddPartsPerMillion = Ppm("damadd"), DamageReducePartsPerMillion = Ppm("hurtsub"), AdvancedAttributesConfirmed = true };
                if (Number(raw,"hurtadd") != 0 || Number(raw,"damsub") != 0 || U(raw,"maxanger") != 1000)
                    throw new InvalidDataException($"Memory monster {id} has unsupported source attributes.");
                return new BattleCombatant(hero, checked((uint)index+7), U(raw,"faction"), U(raw,"modelID"), U(raw,"color"), physical, skills,
                    checked((int)U(raw,"anger")), 0, new(1000,4,2), ExactScaled(Number(raw,"hit")-1m,"hit"), identity, U(raw,"isboss")==1)
                { EffectImmunities = immunities, SuperCombinedActivation = active.Length == 4 ? BattleSuperCombinedActivation.Enabled : BattleSuperCombinedActivation.NotApplicable };
            }).ToArray()).ToArray());
        }
        if (Chapters.Count != 180 || Stages.Count != 585 || MonsterCount != 1889 || _waves.Values.Count(row => row.Length == 1) != 540 || _waves.Values.Count(row => row.Length == 3) != 45 || _waves.Values.Sum(row => row.Length) != 675 || MapBoxes.Count != 135)
            throw new InvalidDataException("Memory source closure must retain180chapters/585stages/675waves/1889monsters and135boxes.");
        if(!Stages.Select(row=>row.StageId).Order().SequenceEqual(Enumerable.Range(300101,17901).Select(value=>(uint)value).Where(IsSourceStage)))
            throw new InvalidDataException("Memory source stage identities differ from the exact frozen receipt classifier.");
        var attempts = data.GetProperty("attempts").GetProperty("rawFields");
        if (!attempts.GetProperty("SharedTimes").GetBoolean() || !attempts.GetProperty("Once").GetBoolean() ||
            attempts.GetProperty("StartCount").EnumerateObject().Any(row=>row.Value.GetUInt32()!=5) || attempts.GetProperty("BuyCount").EnumerateObject().Any(row=>row.Value.GetUInt32()!=0))
            throw new InvalidDataException("Memory attempts must retain shared5/no-purchase source policy.");
        ulong Health(uint id,JsonElement raw)
        {
            if(!healthMappings.TryGetValue(id,out var mapping)) return Whole(raw,"maxhp");
            if(Number(raw,mapping.Field!)!=mapping.Source) throw new InvalidDataException($"Memory monster{id} approved fractional health source changed.");
            return mapping.Value;
        }
    }

    public IReadOnlyList<IReadOnlyList<BattleCombatant>> Enemies(uint stageId) => _waves[stageId].Select(wave => (IReadOnlyList<BattleCombatant>)wave.Select(row => row with { Hero = row.Hero.Clone() }).ToArray()).ToArray();
    public static StoryDungeonAttempts SettleAttempts(EnterWorldResponse world,DateTimeOffset now)
    {
        var attempts=world.StageProgress[0].StoryAttempts;var date=now.ToOffset(TimeSpan.FromHours(8));var day=checked((uint)(date.Year*10000+date.Month*100+date.Day));
        if(attempts.DailyLimit!=5 || attempts.UsedCount>5 || attempts.BusinessDay>day)
            throw new InvalidDataException("Memory shared attempts conflict with the exact source5/no-buy business-day policy.");
        if(attempts.BusinessDay!=day){attempts.BusinessDay=day;attempts.UsedCount=0;}
        return attempts;
    }
    public NormalDropAudit Roll(uint stageId, bool won, bool autoSell, Func<int,int> draw)
    {
        var rewards = new List<NormalDropReward>(); var draws = new List<NormalDropDraw>();
        if (won) foreach (var row in _drops[stageId].GetProperty("numericalRewards").EnumerateArray())
        {
            var min = row.GetProperty("minimum").GetUInt64(); var max = row.GetProperty("maximum").GetUInt64();
            var width = checked((int)(max - min + 1)); var value = draw(width);
            if (value < 0 || value >= width) throw new InvalidDataException("Memory numerical draw is outside its exact inclusive interval.");
            draws.Add(new("NumericalInterval",U(row,"sourceIndex"),width,value));
            rewards.Add(new(U(row,"rewardType"),U(row,"definitionId"),checked(min+(ulong)value)));
        }
        return new(stageId,won,autoSell,draws.ToArray(),rewards.ToArray(),[],rewards.ToArray());
    }
    public NormalDropAudit ReadAudit(OperationRecord operation, uint stageId, bool won, bool autoSell)
    {
        ValidateDropSource(operation);
        var audit = JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit!)!;
        if (audit.StageId != stageId || audit.Won != won || audit.AutoSell != autoSell) throw new InvalidDataException("Memory drop identity differs from its request.");
        var index=0;
        var expected=Roll(stageId,won,autoSell,maximum=>
        { if(index>=audit.Draws.Length || audit.Draws[index].Maximum!=maximum) throw new InvalidDataException("Memory interval trace differs from its source."); return audit.Draws[index++].Value; });
        if (!Same(audit,expected)) throw new InvalidDataException("Memory drop trace/rewards differ from their complete source intervals.");
        return audit;
    }
    public static void ValidateDropSource(OperationRecord operation)
    {
        if (operation.MemoryRuleVersion != Version || operation.MemorySourceSha256 != ManifestSha256 || operation.DropRuleVersion != Version || operation.DropSourceSha256 != ManifestSha256 || operation.DropAudit is not {Length:>0})
            throw new InvalidDataException("Memory drop is missing its explicit execution/source identity.");
        var audit=JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit) ?? throw new InvalidDataException("Memory drop audit is null.");
        if(audit.StageId==0 || audit.Draws is null || audit.RawRewards is null || audit.NetRewards is null || audit.SoldPartners is null || audit.SoldPartners.Length!=0 ||
            audit.Draws.Any(row=>row.Kind!="NumericalInterval" || row.SourceIndex==0 || row.Maximum<=0 || row.Value<0 || row.Value>=row.Maximum) ||
            audit.RawRewards.Concat(audit.NetRewards).Any(row=>row.RewardType is not (58 or 61) || row.DefinitionId!=0 || row.Quantity==0) ||
            !audit.Won && (audit.Draws.Length!=0 || audit.RawRewards.Length!=0 || audit.NetRewards.Length!=0))
            throw new InvalidDataException("Memory drop contains invalid source intervals or rewards.");
    }
    public static void ValidateOperationSource(OperationRecord operation,ushort? command=null)
    {
        try { ValidateOperationSourceCore(operation,command); }
        catch(Exception error) when(error is JsonException or KeyNotFoundException or FormatException or Google.Protobuf.InvalidProtocolBufferException or InvalidOperationException)
        { throw new InvalidDataException("Memory source receipt contains malformed JSON, protocol data or source metadata.",error); }
    }
    private static void ValidateOperationSourceCore(OperationRecord operation,ushort? command)
    {
        var identity=operation.MemoryRuleVersion is not null || operation.MemorySourceSha256 is not null;
        if(command is not (33 or 67 or 117))
        {
            if(identity) throw new InvalidDataException("Memory source identity is attached to another command.");
            return;
        }
        using var document=JsonDocument.Parse(operation.Response);var body=document.RootElement;
        var rule=body.TryGetProperty("RuleVersion",out var version)?version.GetString():null;
        var source=body.TryGetProperty("SourceHash",out var hash)?hash.GetString():null;
        var declared=body.TryGetProperty("MemoryRuleVersion",out var memory)?memory.GetString():null;
        if(!identity && rule is not (Version or TransactionVersion) && source!=ManifestSha256 && declared is null && !HasMemoryPayload(operation,command.Value)) return;
        if(operation.MemoryRuleVersion!=Version || operation.MemorySourceSha256!=ManifestSha256)
            throw new InvalidDataException("Memory receipt lost its complete independent execution/source pair.");
        if(command is 33 or 117 ? !TaskCatalog.IsMemorySource(operation) : operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null)
            throw new InvalidDataException("Memory task provenance must exactly match actual challenge/sweep counting; boxes never count.");
        if(command==33)
        {
            if(rule!=Version || source!=ManifestSha256 || body.GetProperty("AuditVersion").GetUInt32()!=5 || body.GetProperty("MultiwaveAudit").ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Memory battle receipt lost its complete multiwave source metadata.");
            ValidateDropSource(operation);
        }
        else
        {
            if(rule is not (TransactionVersion or EliteDungeonCatalog.TransactionVersion) || declared!=Version || body.GetProperty("Command").GetUInt32()!=command)
                throw new InvalidDataException("Memory transaction receipt lost its explicit source declaration.");
            if(command==117) ValidateDropSource(operation);
        }
    }
    public static bool HasMemoryPayload(OperationRecord operation,ushort command)
    {
        try { return HasMemoryPayloadCore(operation,command); }
        catch(Exception error) when(error is JsonException or KeyNotFoundException or FormatException or Google.Protobuf.InvalidProtocolBufferException or InvalidOperationException)
        { throw new InvalidDataException("Dungeon receipt cannot be classified from its actual requested stage and frozen source protocol.",error); }
    }
    private static bool HasMemoryPayloadCore(OperationRecord operation,ushort command)
    {
        if(command is not (33 or 67 or 117)) return false;
        using var document=JsonDocument.Parse(operation.Response);var body=document.RootElement;
        if(body.TryGetProperty("StageId",out var stage) && stage.ValueKind==JsonValueKind.Number && IsSourceStage(stage.GetUInt32())) return true;
        var response=body.GetProperty("Response").GetBytesFromBase64();
        if(command==33)
        {
            var battle=BattleResult.Parser.ParseFrom(response);
            if(DungeonBattleCommit.Parser.ParseFrom(battle.StateOps).StageType==4) return true;
            using var compressed=new MemoryStream(battle.FrozenScript.ToByteArray());using var gzip=new GZipStream(compressed,CompressionMode.Decompress);
            var script=BattleFrozenScript.Parser.ParseFrom(gzip);
            return script.Events.Any(row=>row.Started is not null && (row.Started.BattleType==4 || IsSourceStage(row.Started.StageId)));
        }
        if(command==117)
        {
            var sweep=AdvanceDungeonSweepResponse.Parser.ParseFrom(response);
            return sweep.Commit?.StageType==4 || sweep.Runs.Any(row=>IsSourceStage(row.StageId)) ||
                AdvanceDungeonSweepRequest.Parser.ParseFrom(body.GetProperty("Request").GetBytesFromBase64()).StageId is var id && IsSourceStage(id);
        }
        var claim=ClaimDungeonBoxResponse.Parser.ParseFrom(response);var request=ClaimDungeonBoxRequest.Parser.ParseFrom(body.GetProperty("Request").GetBytesFromBase64());
        return claim.StageType==4 || IsSourceStage(claim.StageId) || claim.ChapterId is >=14001 and <=14180 || IsSourceStage(request.StageId) || request.ChapterId is >=14001 and <=14180;
    }
    // Source v1 has180consecutive chapter groups: three four-checkpoint chapters followed by one single-checkpoint tale.
    // Constructor proves exact set equality against all585frozen source IDs before any gameplay is available.
    private static bool IsSourceStage(uint id)=>id/100 is >=3001 and <=3180 && id%100>=1 && id%100<=((id/100-3000)%4==0?1u:4u);
    private static BattleEffectType Immunity(uint id, JsonElement source, IReadOnlyDictionary<uint,JsonElement> results)
    {
        var effectId=id switch {6601=>5601u,6603=>5603u,9306=>9412u,_=>throw new InvalidDataException($"Memory passive{id} has no source execution binding.")};
        var raw=source.GetProperty("rawFields"); var effect=results[effectId]; var value=id switch{6601=>3m,6603=>7m,_=>26m};
        if(raw.GetProperty("SkillEffect").GetString()!=effectId.ToString(CultureInfo.InvariantCulture) || U(raw,"SkillType")!=0 || U(effect,"effectype")!=13 || Number(effect,"param1")!=value || U(effect,"lastround")!=(id==9306?0:99))
            throw new InvalidDataException($"Memory passive{id} source immunity changed.");
        return id switch{6601=>BattleEffectType.DecreaseAnger,6603=>BattleEffectType.Stun,_=>BattleEffectType.Lethal};
    }
    private static BattleSkillDefinition BossSkill(JsonElement source,IReadOnlyDictionary<uint,JsonElement> results)
    {
        var id=U(source,"skillId");var raw=source.GetProperty("rawFields");var tier=U(raw,"SkillType");var normal=tier==1;
        if(tier is not (1 or 2) || U(raw,"grow")!=0 || U(raw,"Anger")!=(normal?0:4) || raw.GetProperty("SkillEffect").GetString()!=(normal?"100;5505":"101;5506;5507"))
            throw new InvalidDataException($"Memory boss skill{id} source chain differs.");
        var damage=results[normal?5505u:5506u];var anger=results[normal?100u:101u];
        if(U(damage,"effectype")!=1 || U(damage,"selecttype")!=7 || U(damage,"selectparam1")!=6 || U(damage,"enemy")!=0 || U(damage,"trigger")!=100 || Number(damage,"param1")!=1 || Number(damage,"param2")!=(normal?1m:2.6m) ||
            U(anger,"effectype")!=(normal?4:3) || Number(anger,"param1")!=(normal?2:4)) throw new InvalidDataException($"Memory boss skill{id} exact numeric values changed.");
        var effects=new List<BattleSkillEffect>{new(BattleSkillEffectKind.Damage,new(BattleTargetKind.MainTargets,0),0,normal?100:260,0,100,0,BattleDurationSource.None,BattleSkillAttribute.None,0,0,0,BattleEffectBasis.SourceAttack,true,false,$"skillresult:{(normal?5505:5506)}")};
        if(!normal)
        {
            var add=results[5507];if(U(add,"effectype")!=4 || U(add,"selecttype")!=0 || U(add,"enemy")!=1 || Number(add,"param1")!=1 || U(add,"trigger")!=100) throw new InvalidDataException("Memory boss source extra anger changed.");
            effects.Add(new(BattleSkillEffectKind.Anger,new(BattleTargetKind.Self,1),1,0,0,100,0,BattleDurationSource.None,BattleSkillAttribute.None,0,1,0,BattleEffectBasis.None,false,false,"skillresult:5507"));
        }
        return new(id,tier,raw.GetProperty("skillname").GetString()!,raw.GetProperty("skilldesc").GetString()!,Version,"exact-memory-source-numeric-chain",new(BattleTargetKind.EnemiesAll,6),effects,0,0,false,false,0,["Approved physical category only for44exact occupation0 source enemies."]);
    }
    private static DungeonRewardSummary Reward(JsonElement row)=>new(){RewardType=U(row,"rewardType"),DefinitionId=U(row,"definitionId"),Quantity=row.GetProperty("quantity").GetUInt64()};
    private static uint U(JsonElement row,string key)=>row.GetProperty(key).GetUInt32();
    private static decimal Number(JsonElement row,string key)=>row.GetProperty(key).ValueKind==JsonValueKind.String?decimal.Parse(row.GetProperty(key).GetString()!,CultureInfo.InvariantCulture):row.GetProperty(key).GetDecimal();
    private static ulong Whole(JsonElement row,string key){var value=Number(row,key);if(value!=decimal.Truncate(value))throw new InvalidDataException($"Memory {key} stat is fractional.");return checked((ulong)value);}
    private static long ExactScaled(decimal value,string field){var scaled=value*1_000_000m;if(scaled!=decimal.Truncate(scaled))throw new InvalidDataException($"Memory {field} is not exact in millionths.");return checked((long)scaled);}
    private static bool Same<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
    private static byte[] Read(string root,string name,string hash){var bytes=File.ReadAllBytes(Path.Combine(root,name));if(Convert.ToHexString(SHA256.HashData(bytes))!=hash)throw new InvalidDataException($"Memory source {name} differs from its frozen hash.");return bytes;}
}
