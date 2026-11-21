namespace LocalEdition.Server;

public sealed class AncientRuinsAccountState
{
    public string RuleVersion { get; set; } = AncientRuinsCatalog.Version;
    public string SourceSha256 { get; set; } = AncientRuinsCatalog.ManifestSha256;
    public uint BusinessDay { get; set; }
    public long ObservedAtMs { get; set; }
    public ulong Sequence { get; set; }
    public ulong InitialCombatPower { get; set; }
    public uint BattleRemaining { get; set; }
    public uint FreeResetUsed { get; set; }
    public uint PaidResetCount { get; set; }
    public ulong Score { get; set; }
    public ulong HighestScore { get; set; }
    public AncientRuinsGuard[] Guards { get; set; } = [];
    public uint[] ClaimedBoxes { get; set; } = [];
}

public sealed class AncientRuinsGuard
{
    public uint TargetId { get; set; }
    public ulong NpcId { get; set; }
    public byte[] Player { get; set; } = [];
    public DungeonBattleActorSnapshot[] Actors { get; set; } = [];
    public ulong[] CurrentHealth { get; set; } = [];
    public bool Unlocked { get; set; }
    public bool Passed { get; set; }
}

public sealed record AncientRuinsDraw(int UpperBound,int Value);
public sealed class AncientRuinsReceipt
{
    public string Version { get; set; } = AncientRuinsCatalog.Version;
    public string SourceSha256 { get; set; } = AncientRuinsCatalog.ManifestSha256;
    public ulong AccountId { get; set; }
    public long AtMs { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required AccountRecord BeforeAccount { get; set; }
    public required AccountRecord AfterAccount { get; set; }
    public AncientRuinsDraw[] RewardDraws { get; set; } = [];
    public AncientRuinsDraw[] BattleDraws { get; set; } = [];
    public DungeonBattleActorSnapshot[] Actors { get; set; } = [];
    public required SoulCoreBattleRoleInputs RoleInputs { get; set; }
}
