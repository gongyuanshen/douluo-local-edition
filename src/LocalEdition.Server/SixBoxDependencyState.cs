using DLHH.Protocol.Resource.V1;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class SixBoxDependencyProgress
{
    public required string RuleVersion{get;set;}
    public required string SourceSha256{get;set;}
    public required string ShopBusinessDay{get;set;}
    public ulong Revision{get;set;}
    public required Dictionary<string,uint> ShopDailyBought{get;set;}
    public required Dictionary<string,uint> MedalLifetimeBought{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,uint>? WonderlandProtectionDailyBought{get;set;}
}
public sealed class SixBoxDependencyPayload
{
    public string offer_id{get;set;}="";
    public uint quantity{get;set;}
    public uint[] items{get;set;}=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ushort times{get;set;}
}
public sealed record DependencyEnergyDraw(uint ItemId,int Minimum,int Maximum,int Sample,int Value);
public sealed record DependencyBalanceAudit(uint RewardType,uint DefinitionId,ulong Before,ulong After);
public sealed record SixBoxDependencyReceipt(string Format,string RuleVersion,string SourceSha256,ushort Command,byte[] WireRequest,byte[] Request,byte[] Response,
    ResourceRewardSummary[] Costs,ResourceRewardSummary[] Rewards,DependencyEnergyDraw[] EnergyDraws,DependencyBalanceAudit[] Balances,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LocalPolicyVersion=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LocalPolicySha256=null);
