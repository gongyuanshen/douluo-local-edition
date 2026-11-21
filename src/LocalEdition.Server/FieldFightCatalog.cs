using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record FieldFightDefinition(uint AreaType, uint Index, string Name, ulong SoulCoins, ulong Diamonds)
{
    public uint StageId => AreaType == 1 ? Index : AreaType == 2 ? 5 + Index : 15 + Index;
    public ResourceRewardSummary[] Rewards(uint units) =>
        [new() { RewardType = 52, DefinitionId = 0, Quantity = checked(SoulCoins * units) },
         new() { RewardType = 95, DefinitionId = 0, Quantity = checked(Diamonds * units) }];
}
public sealed class FieldFightCatalog
{
    public const string Version = "FF-local-v1";
    public const string SourceSha256 = "9BC66A4CE8453A5AAD6B100756DBE25DC1AD757089D7A2A9BB46D35B6C217CC7";
    public const long TickMs = 360_000, HoldMs = 7_200_000, ProtectionMs = 900_000;
    public IReadOnlyList<FieldFightDefinition> Slots { get; }
    public FieldFightCatalog()
    {
        using var stream = typeof(FieldFightCatalog).Assembly.GetManifestResourceStream("FieldFight.source.json")
            ?? throw new InvalidDataException("Field fight lost its exact approved embedded source.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("Field-fight source SHA differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != "field-fight-source-v1" || root.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Field-fight source schema/version differs.");
        var slots = new List<FieldFightDefinition>();
        foreach (var row in root.GetProperty("slots").EnumerateArray())
        {
            if (row.GetProperty("outputSeconds").GetInt64() * 1000 != TickMs ||
                row.GetProperty("holdSeconds").GetInt64() * 1000 != HoldMs ||
                row.GetProperty("protectSeconds").GetInt64() * 1000 != ProtectionMs)
                throw new InvalidDataException("Field-fight source timing differs.");
            var slot = new FieldFightDefinition(row.GetProperty("areaType").GetUInt32(), row.GetProperty("index").GetUInt32(),
                row.GetProperty("name").GetString()!, row.GetProperty("soulCoins").GetUInt64(), row.GetProperty("diamonds").GetUInt64());
            if (string.IsNullOrEmpty(slot.Name) || slot.SoulCoins == 0 || slot.Diamonds == 0) throw new InvalidDataException("Field-fight source reward/name missing.");
            slots.Add(slot);
        }
        var expected = Enumerable.Range(1, 3).SelectMany(area => Enumerable.Range(1, new[] { 5, 10, 15 }[area - 1]).Select(index => ((uint)area, (uint)index)));
        if (!slots.Select(row => (row.AreaType, row.Index)).SequenceEqual(expected))
            throw new InvalidDataException("Field-fight complete 5/10/15 source slot identity differs.");
        Slots = slots.ToArray();
    }
    public FieldFightDefinition Get(uint area, uint index) => Slots.Single(row => row.AreaType == area && row.Index == index);
}
