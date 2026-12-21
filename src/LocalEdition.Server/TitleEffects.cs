using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record TitleCombatContext(string Version,string SourceSha256,string PolicySha256,ulong AccountId,
    long CapturedAtMs,uint TitleId,ulong ActivatedAtMs,ulong ExpiresAtMs,byte[] Definition,uint BadgeId,uint BadgeRatioBasisPoints,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]uint? VipShareRatioBasisPoints=null);
public sealed record TitleActorContext(TitleCombatContext Title,ulong HeroInstanceId,uint HeroDefinitionId,uint CoefficientBasisPoints,long RoundAngerPartsPerMillion);
public sealed record TitleEconomicAudit(TitleCombatContext Context,uint StageType,uint StartingLevel,uint StaminaCost,bool Victory,
    ulong SourceExperience,ulong SourceSoulCoins,uint ExperienceBonusBasisPoints,uint SoulCoinBonusBasisPoints,ulong Experience,ulong SoulCoins,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]GuildResearchEffectContext? GuildResearchContext=null);
public sealed record TitleMineModifiers(uint MaximumDigsAddition,uint DigCooldownReductionBasisPoints,uint BattleCooldownReductionBasisPoints);

public static class TitleEffects
{
    public const string Version="title-effects-v1";
    public static TitleCombatContext? Capture(AccountRecord account,EnterWorldResponse world,DateTimeOffset capturedAt)
    {
        if(account.Titles is null)return null; // Explicit legacy account without activated title policy.
        if(account.AccountId!=world.Profile.Baseline.Role.PlayerId||account.Titles.Version!=TitleRulesCatalog.Version)
            throw new InvalidDataException("Title combat capture account or policy differs from the actual world.");
        return Capture(account.AccountId,account.Titles,capturedAt,world.Profile.Baseline.VipLevel);
    }
    internal static TitleCombatContext Capture(ulong accountId,TitleState state,DateTimeOffset capturedAt,uint vipLevel=0)
    {
        var rules=new TitleRulesCatalog();var selected=TitleService.Project(state,capturedAt,rules);
        var owned=selected.Titles.SingleOrDefault(x=>x.TitleId==selected.ActiveTitleId);
        var vipShare=VipTitleShareRules.VipShareBasisPoints(vipLevel);
        return new(Version,rules.SourceSha256,rules.PolicySha256,accountId,capturedAt.ToUnixTimeMilliseconds(),
            selected.ActiveTitleId,owned?.ActivatedAtMs??0,owned?.UseExpiresAtMs??0,
            owned is null?[]:rules.Get(owned.TitleId).ToByteArray(),state.Badges?.EquippedId??0,TitleService.BadgeRatio(state.Badges),
            vipShare==0?null:vipShare);
    }
    public static void Validate(TitleCombatContext context)
    {
        var rules=new TitleRulesCatalog();
        if(context.Version!=Version||context.SourceSha256!=rules.SourceSha256||context.PolicySha256!=rules.PolicySha256||context.AccountId==0||context.CapturedAtMs<=0||context.BadgeRatioBasisPoints!=TitleService.BadgeRatioForId(context.BadgeId)||!VipTitleShareRules.IsValidVipShareBasisPoints(context.VipShareRatioBasisPoints))
            throw new InvalidDataException("Frozen title context source, account or time is invalid.");
        if(context.TitleId==0)
        {if(context.ActivatedAtMs!=0||context.ExpiresAtMs!=0||context.Definition.Length!=0)throw new InvalidDataException("An empty title context carries an effect.");return;}
        if(context.ActivatedAtMs==0||context.ActivatedAtMs>(ulong)context.CapturedAtMs||context.ExpiresAtMs!=0&&context.ExpiresAtMs<=(ulong)context.CapturedAtMs||!context.Definition.SequenceEqual(rules.Get(context.TitleId).ToByteArray()))
            throw new InvalidDataException("Frozen title definition or usable lifetime differs from its source.");
    }
    public static IReadOnlyDictionary<string,decimal> Attributes(TitleCombatContext? context,HeroSummary hero,IReadOnlySet<ulong> primary)
    {
        if(context is null||context.TitleId==0||!primary.Contains(hero.HeroInstanceId)||PartnerCatalog.IsExperienceMaterialDefinition(hero.HeroDefinitionId))return new Dictionary<string,decimal>();
        Validate(context);
        var ratio=Coefficient(context,hero);
        var b=TitleDefinition.Parser.ParseFrom(context.Definition).Bonus;
        var values=new Dictionary<string,decimal>{["atk"]=b.Attack,["maxhp"]=b.Health,["def"]=b.PhysicalDefense,["mdef"]=b.MagicDefense,
            ["atkpercent"]=b.AttackBasisPoints/10000m,["maxhppercent"]=b.HealthBasisPoints/10000m,
            ["defpercent"]=b.PhysicalDefenseBasisPoints/10000m,["mdefpercent"]=b.MagicDefenseBasisPoints/10000m,
            ["damadd"]=b.DamageAddBasisPoints/10000m,["hit"]=b.HitBasisPoints/10000m,
            ["dodge"]=b.DodgeBasisPoints/10000m,["hurtsub"]=b.DamageReduceBasisPoints/10000m};
        return values.ToDictionary(x=>x.Key,x=>x.Value*ratio);
    }
    public static uint EffectivePartnerRatioBasisPoints(TitleCombatContext context)=>VipTitleShareRules.EffectivePartnerBasisPoints(context.BadgeRatioBasisPoints,context.VipShareRatioBasisPoints);
    private static decimal Coefficient(TitleCombatContext context,HeroSummary hero)=>hero.HeroInstanceId==1&&DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId)?1m:EffectivePartnerRatioBasisPoints(context)/10000m;
    public static TitleActorContext? Actor(TitleCombatContext? context,HeroSummary hero)
    {
        if(context is null)return null;
        Validate(context);
        if(PartnerCatalog.IsExperienceMaterialDefinition(hero.HeroDefinitionId))throw new InvalidDataException("An experience material cannot receive a battle title.");
        var ratio=checked((uint)(Coefficient(context,hero)*10000m));
        var anger=context.TitleId==0?0:TitleDefinition.Parser.ParseFrom(context.Definition).Bonus.InitialAnger;
        return new(context,hero.HeroInstanceId,hero.HeroDefinitionId,ratio,checked((long)anger*ratio*100));
    }
    public static void ValidateActor(TitleActorContext? context,HeroSummary hero)
    {
        if(context is null)return;
        var expected=Actor(context.Title,hero)!;
        if(expected.HeroInstanceId!=context.HeroInstanceId||expected.HeroDefinitionId!=context.HeroDefinitionId||expected.CoefficientBasisPoints!=context.CoefficientBasisPoints||expected.RoundAngerPartsPerMillion!=context.RoundAngerPartsPerMillion)
            throw new InvalidDataException("Frozen title actor does not match its real hero identity, equipped badge or source regeneration.");
    }
    public static void ValidateActors(TitleCombatContext? context,IReadOnlyList<DungeonBattleActorSnapshot> actors)
    {
        foreach(var actor in actors)
        {
            var expected=context is not null&&actor.Position<=6?Actor(context,HeroSummary.Parser.ParseFrom(actor.HeroSnapshot)):null;
            if(!System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(expected).SequenceEqual(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(actor.Title)))throw new InvalidDataException("Frozen battle actor title differs from its exact actual owner title/badge context.");
        }
    }
    public static TitleMineModifiers MineModifiers(TitleCombatContext? context)
    {
        if(context is null||context.TitleId==0)return new(0,0,0);
        Validate(context);var b=TitleDefinition.Parser.ParseFrom(context.Definition).Bonus;
        if(b.MiningDigCooldownReductionBasisPoints is not(0 or 2500)||b.MiningBattleCooldownReductionBasisPoints is not(0 or 2500))throw new InvalidDataException("Title mining cooldown differs from the approved0/25% source.");
        return new(b.MiningMaximumDigs,b.MiningDigCooldownReductionBasisPoints,b.MiningBattleCooldownReductionBasisPoints);
    }
    public static long[] ChangeTimes(TitleState state,long fromMs,long toMs)
    {
        if(fromMs<=0||toMs<fromMs)throw new InvalidDataException("Title time segment is invalid.");
        var raw=DLHH.Protocol.Title.V1.TitleBaseline.Parser.ParseFrom(state.RawBaseline);
        return raw.Titles.Where(x=>x.TitleId==raw.ActiveTitleId&&x.UseExpiresAtMs>(ulong)fromMs&&x.UseExpiresAtMs<=(ulong)toMs).Select(x=>checked((long)x.UseExpiresAtMs)).ToArray();
    }
    public static TitleEconomicAudit Economy(TitleCombatContext context,uint stageType,uint level,uint stamina,bool won,GuildResearchEffectContext? guildResearch=null)
    {
        Validate(context);if(stageType is not(1 or 2 or 4)||level is <1 or >180)throw new InvalidDataException("Title income requires an actual supported dungeon and starting level.");
        var n=stamina/5;var xp=checked((ulong)level*10*n);var coins=checked(((54UL*level+325)/10)*10*n);
        var b=context.TitleId==0?null:TitleDefinition.Parser.ParseFrom(context.Definition).Bonus;
        var xpRate=stageType is 1 or 2?b?.ExperienceBasisPoints??0:0;var coinRate=stageType is 1 or 2?b?.SoulCoinBasisPoints??0:0;
        ulong Apply(decimal value,uint basis){var amount=value*(1+basis/10000m);var result=context.TitleId==0?decimal.Floor(amount):decimal.Ceiling(amount);if(result>int.MaxValue)throw new InvalidDataException("Title dungeon income exceeds the native signed integer bound.");return won?checked((ulong)result):0;}
        return new(context,stageType,level,stamina,won,xp,coins,xpRate,coinRate,Apply(GuildResearchEffects.Experience(guildResearch,xp,stageType),xpRate),Apply(coins,coinRate),guildResearch);
    }
    public static void ValidateEconomy(TitleEconomicAudit audit)
    {if(audit!=Economy(audit.Context,audit.StageType,audit.StartingLevel,audit.StaminaCost,audit.Victory,audit.GuildResearchContext))throw new InvalidDataException("Frozen title dungeon income differs from its actual source base, scope or per-run rounding.");}
    public static void ValidateOperationContext(OperationRecord operation)
    {
        var context=operation.TitleContext??throw new InvalidDataException("Protected title input is absent.");Validate(context);
        TitleCombatContext? frozen=operation.ReceiptFormat switch
        {
            DivinitySourceCatalog.Version or DivinityService.CoreContextReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<DivinityReceipt>(operation.Response)!.TitleBefore,
            SoulToolService.HeartContextReceiptFormat or SoulToolService.CoreContextReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<SoulToolFrozenReceipt>(operation.Response)!.TitleBefore,
            HiddenWeaponService.HeartContextReceiptFormat or HiddenWeaponService.CoreContextReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<HiddenWeaponReceipt>(operation.Response)!.TitleBefore,
            HeartMethodCatalog.Version or HeartMethodService.CoreContextReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<HeartMethodReceipt>(operation.Response)!.TitleBefore,
            WorldBossService.ReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<WorldBossOperationReceipt>(operation.Response)!.TitleBefore,
            BeastCatalog.Version or BeastService.CoreContextReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<BeastOperationReceipt>(operation.Response)!.TitleBefore,
            SoulBoneRobCatalog.Version or SoulBoneRobService.CoreContextReceiptFormat or SoulBoneRobService.PvpReceiptFormat=>System.Text.Json.JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)!.TitleBefore,
            _=>throw new InvalidDataException("Unsupported title formation-input receipt format.")
        };
        if(!System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(context).SequenceEqual(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(frozen)))throw new InvalidDataException("Frozen source growth title input differs from its protected operation context.");
    }
    public static void ValidateEconomicOperation(string key,OperationRecord operation,ushort command)
    {
        if(operation.TitleEconomy is not{} audit)return;
        ValidateEconomy(audit);
        if(!key.StartsWith(audit.Context.AccountId+"/",StringComparison.Ordinal)||audit.Context.CapturedAtMs>operation.CommittedAtMs||command!=(ushort)DLHH.Protocol.Boot.V1.CommandId.StartDungeonBattle&&command!=(ushort)DLHH.Protocol.Boot.V1.CommandId.AdvanceDungeonSweep)throw new InvalidDataException("Title economic audit is attached to another actor, time or command.");
        using var json=System.Text.Json.JsonDocument.Parse(operation.Response);var raw=json.RootElement.GetProperty("Response").GetBytesFromBase64();
        DLHH.Protocol.Dungeon.V1.DungeonBattleCommit commit;
        if(command==(ushort)DLHH.Protocol.Boot.V1.CommandId.StartDungeonBattle)
        {
            var saved=System.Text.Json.JsonSerializer.Deserialize<SavedDungeonBattle>(operation.Response)!;ValidateActors(audit.Context,saved.Actors??throw new InvalidDataException("Title battle actual actors are missing."));
            var result=DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(raw);commit=DLHH.Protocol.Dungeon.V1.DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
            if((result.Settlement.Completion==DLHH.Protocol.Battle.V1.BattleCompletionReason.Victory)!=audit.Victory)throw new InvalidDataException("Title economic audit victory differs from real battle.");
        }
        else
        {
            var result=DLHH.Protocol.Dungeon.V1.AdvanceDungeonSweepResponse.Parser.ParseFrom(raw);commit=result.Commit;
            if(result.Runs.Count!=1||result.Runs[0].BaseExperience!=audit.Experience||result.Runs[0].BaseSoulCoins!=audit.SoulCoins||result.CumulativeBaseExperience!=audit.Experience||result.CumulativeBaseSoulCoins!=audit.SoulCoins)throw new InvalidDataException("Title single-sweep actual amounts differ from frozen source income.");
        }
        if(commit.StageType!=audit.StageType||commit.BaseExperience!=audit.Experience||commit.BaseSoulCoins!=audit.SoulCoins)throw new InvalidDataException("Title native dungeon result differs from frozen exact income.");
    }
}
