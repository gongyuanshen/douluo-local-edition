namespace LocalEdition.Server;

public sealed class DivineWingState
{
    public required string Version {get;set;}
    public ulong NextInstanceId {get;set;}=1;
    public Dictionary<ulong,DivineWingInvestment> Investments {get;set;}=[];
    public Dictionary<string,DivineWingAction> Actions {get;set;}=[];
}

public sealed class DivineWingInvestment
{
    public required uint OriginalFragmentItemId {get;set;}
    public required ulong OriginalFragmentQuantity {get;set;}
    public List<DivineWingPaidCost> Costs {get;set;}=[];
}

public sealed record DivineWingPaidCost(string Kind,uint RewardType,uint DefinitionId,ulong Quantity);

public sealed class DivineWingAction
{
    public required ulong InstanceId {get;set;}
    public required uint Mode {get;set;}
    public required uint[] Processed {get;set;}
    public uint StrengthenLevelGain {get;set;}
    public uint BreakthroughLevelGain {get;set;}
    public uint RefineLevelGain {get;set;}
    public ulong GainedExperience {get;set;}
    public bool Sealed {get;set;}
    public bool Terminal {get;set;}
    public required string Fingerprint {get;set;}
}

public sealed record DivineWingDraw(int Upper,int Value);
public sealed record DivineWingReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,ushort Command,
    byte[] Request,byte[] Response,byte[] WorldBefore,byte[] WorldAfter,byte[] StateBefore,byte[] StateAfter,
    DivineWingDraw[] Draws,long CommittedAtMs);
public sealed record DivineWingPreview(string Version,string SourceSha256,string PolicySha256,ulong AccountId,ulong ExpiresAtMs,
    uint Kind,ulong[] InstanceIds,uint TargetDefinitionId,bool UseMirrorTicket,string[] Fingerprints);
