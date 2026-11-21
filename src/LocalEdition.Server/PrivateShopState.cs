namespace LocalEdition.Server;

public sealed class PrivateShopState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public ulong ShelfRevision { get; set; }
    public required string BusinessDay { get; set; }
    public uint FreeTimes { get; set; }
    public long NextFreeRefreshAtMs { get; set; }
    public uint DailyPaidRefreshes { get; set; }
    public required Dictionary<uint, uint> DailyMaterialPurchases { get; set; }
    public required List<PrivateShopSlot> Slots { get; set; }
}

public sealed class PrivateShopSlot
{
    public uint Position { get; set; }
    public uint GoodsId { get; set; }
    public bool Purchased { get; set; }
}

public sealed class PrivateShopAudit
{
    public uint Command { get; set; }
    public byte[] Request { get; set; } = [];
    public PrivateShopGood? Good { get; set; }
}
