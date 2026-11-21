using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record GuildWarTowerRule(uint Id,ulong MaximumHp,ulong WinDefenseLoss,ulong LossDefenseLoss,
    ulong WinContribution,ulong WinGuildExperience,ulong WinScore);
public sealed record GuildWarRankRewardRule(uint MinimumRank,uint MaximumRank,IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record GuildWarAttackRewardRule(uint Id,uint TowerId,uint RequiredDestructions,IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record GuildWarPeriod(string EventId,DateTimeOffset WeekStart,DateTimeOffset RegistrationOpensAt,
    DateTimeOffset RegistrationClosesAt,DateTimeOffset BattleOpensAt,DateTimeOffset SettlesAt,string Phase,DateTimeOffset NextPhaseAt);

public sealed class GuildWarCatalog
{
    public const string Version="local-guild-war-v1";
    public const string SourceSha256="FEEF021F02711FE471FCA88A5EBE283F76D099C69B0B009D933EF582AFB4EF0C";
    public const string PolicySha256="A8AE165A5D18318AEF8E9B8FDDE45332D51CC6EC74A7A51026F0C1A44129DC15";
    public const uint StageId=9000004;
    public const uint DailyAttacks=5;
    public const uint DefenderLossesPerDay=5;
    public const uint MinimumGuildLevel=4;
    public const uint MinimumMemberLevel=60;
    public const uint MinimumEligibleMembers=16;
    private readonly uint[] prices;
    private readonly Dictionary<uint,uint> vipPurchases;
    private readonly GuildWarRankRewardRule[] guildRankRewards;
    private readonly GuildWarRankRewardRule[] memberRankRewards;
    private readonly GuildWarAttackRewardRule[] attackRewards;
    public IReadOnlyDictionary<uint,GuildWarTowerRule> Towers {get;}
    public IReadOnlyList<GuildWarRankRewardRule> GuildRankRewards=>Clone(guildRankRewards);
    public IReadOnlyList<GuildWarRankRewardRule> MemberRankRewards=>Clone(memberRankRewards);
    public IReadOnlyList<GuildWarAttackRewardRule> AttackRewards=>Array.AsReadOnly(attackRewards.Select(row=>row with {Rewards=Clone(row.Rewards)}).ToArray());

    public GuildWarCatalog(string catalogRoot)
    {
        using var source=Read("Guild.war.source.json",SourceSha256);using var policy=Read("Guild.war.policy.json",PolicySha256);
        var root=source.RootElement;var execution=policy.RootElement;
        if(U(root,"schemaVersion")!=1 || root.GetProperty("version").GetString()!="guild-war-source-v1" ||
            execution.GetProperty("version").GetString()!=Version || execution.GetProperty("sourceCatalogSha256").GetString()!=SourceSha256.ToLowerInvariant() ||
            U(execution,"battleType")!=19 || U(execution,"stageId")!=StageId || U(execution,"maximumRounds")!=20 ||
            U(execution,"dailyAttacks")!=DailyAttacks || U(execution,"defenderLossesPerDay")!=DefenderLossesPerDay ||
            U(execution,"minimumGuildLevel")!=MinimumGuildLevel || U(execution,"minimumMemberLevel")!=MinimumMemberLevel || U(execution,"minimumEligibleMembers")!=MinimumEligibleMembers)
            throw new InvalidDataException("Guild War source or named execution policy differs.");
        var tables=root.GetProperty("tables");
        var towers=tables.GetProperty("faction_pvp").EnumerateObject().Select(row=>row.Value.GetProperty("rawFields")).Select(raw=>new GuildWarTowerRule(
            U(raw,"defineid"),Whole(raw,"totaldef"),Whole(raw,"windef"),Whole(raw,"losedef"),Whole(raw,"gx"),Whole(raw,"Gexp"),Whole(raw,"winscore"))).ToDictionary(row=>row.Id);
        Towers=new ReadOnlyDictionary<uint,GuildWarTowerRule>(towers);
        GuildWarRankRewardRule[] Ranks(string table)=>tables.GetProperty(table).EnumerateObject().Select(row=>row.Value.GetProperty("rawFields"))
            .Select(raw=>new GuildWarRankRewardRule(U(raw,"min"),U(raw,"max"),Rewards(raw))).OrderBy(row=>row.MinimumRank).ToArray();
        guildRankRewards=Ranks("faction_sortaward");memberRankRewards=Ranks("faction_personsortaward");
        attackRewards=tables.GetProperty("faction_attackcityaward").EnumerateObject().Select(row=>row.Value.GetProperty("rawFields")).Select(raw=>
        {
            if(raw.GetProperty("conditionor").EnumerateObject().Any() || raw.GetProperty("conditionand").EnumerateObject().Count()!=1)
                throw new InvalidDataException("Guild War attack reward requires the exact single source condition.");
            var condition=raw.GetProperty("conditionand").GetProperty("1");
            return new GuildWarAttackRewardRule(U(raw,"defineid"),U(condition,"type"),U(condition,"num"),Rewards(raw));
        }).OrderBy(row=>row.Id).ToArray();
        prices=root.GetProperty("purchasePrices").EnumerateArray().Select(row=>row.GetUInt32()).ToArray();
        vipPurchases=root.GetProperty("vipPurchaseLimits").EnumerateArray().ToDictionary(row=>U(row,"vip"),row=>U(row,"maximumPurchases"));
        if(!towers.Keys.Order().SequenceEqual([1u,2u,3u,4u]) || guildRankRewards.Length!=9 || memberRankRewards.Length!=9 ||
            attackRewards.Length!=4 || !attackRewards.Select(row=>row.TowerId).SequenceEqual([1u,2u,3u,4u]) || attackRewards.Any(row=>row.RequiredDestructions!=1) ||
            prices.Length!=32 || vipPurchases.Count!=21 || !vipPurchases.Keys.Order().SequenceEqual(Enumerable.Range(0,21).Select(value=>(uint)value)))
            throw new InvalidDataException("Guild War source closure is incomplete.");
    }
    public GuildWarTowerRule Tower(uint id)=>Towers[id];
    public uint PurchasePrice(uint zeroBased)=>prices[checked((int)zeroBased)];
    public uint MaximumPurchases(uint vip)=>vipPurchases[vip];
    public static string Event(DateTimeOffset now)=>Period(now).EventId;
    public static string Phase(DateTimeOffset now)=>Period(now).Phase;
    public static GuildWarPeriod Period(DateTimeOffset now)
    {
        var local=now.ToOffset(TimeSpan.FromHours(8));
        var date=new DateTimeOffset(local.Year,local.Month,local.Day,0,0,0,local.Offset);
        var monday=date.AddDays(-(((int)local.DayOfWeek+6)%7));
        var week=decimal.Floor((monday.ToUnixTimeSeconds()-316800)/604800m);
        if(week%2!=0)monday=monday.AddDays(-7);
        if(local<monday.AddHours(9))monday=monday.AddDays(-14);
        var start=monday.AddHours(9);var signupEnd=monday.AddDays(1).AddHours(9);
        var battleStart=signupEnd.AddMinutes(30);var end=monday.AddDays(6).AddHours(22);
        string phase;DateTimeOffset next;
        if(local>=start && local<signupEnd){phase="registration";next=signupEnd;}
        else if(local>=end){phase="settled";next=monday.AddDays(14).AddHours(9);}
        else if(local>=date.AddHours(9) && local<date.AddHours(9).AddMinutes(30)){phase="matching";next=date.AddHours(9).AddMinutes(30);}
        else if(local>=date.AddHours(9).AddMinutes(30) && local<date.AddHours(22)){phase="active";next=date.AddHours(22);}
        else{phase="reset";next=local<date.AddHours(9)?date.AddHours(9):date.AddDays(1).AddHours(9);}
        return new("war-"+monday.ToString("yyyyMMdd",CultureInfo.InvariantCulture),monday,start,signupEnd,battleStart,end,phase,next);
    }
    private static IReadOnlyList<ResourceRewardSummary> Rewards(JsonElement raw)=>Array.AsReadOnly(raw.GetProperty("award").EnumerateObject().Select(row=>
    {
        var reward=row.Value;var type=U(reward,"enctype");
        return new ResourceRewardSummary{RewardType=type==51?95u:type,DefinitionId=type==51?0u:U(reward,"id"),Quantity=Whole(reward,"num")};
    }).ToArray());
    private static IReadOnlyList<ResourceRewardSummary> Clone(IReadOnlyList<ResourceRewardSummary> rewards)=>Array.AsReadOnly(rewards.Select(row=>row.Clone()).ToArray());
    private static IReadOnlyList<GuildWarRankRewardRule> Clone(IReadOnlyList<GuildWarRankRewardRule> rows)=>Array.AsReadOnly(rows.Select(row=>row with {Rewards=Clone(row.Rewards)}).ToArray());
    private static JsonDocument Read(string resource,string sha)
    {
        using var stream=typeof(GuildWarCatalog).Assembly.GetManifestResourceStream(resource)??throw new InvalidDataException("Embedded War source missing: "+resource);
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();
        if(Convert.ToHexString(SHA256.HashData(bytes))!=sha)throw new InvalidDataException("Embedded War source SHA differs: "+resource);
        return JsonDocument.Parse(bytes);
    }
    private static uint U(JsonElement row,string key)=>row.GetProperty(key).GetUInt32();
    private static ulong Whole(JsonElement row,string key)=>row.GetProperty(key).GetUInt64();
}
