using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using Google.Protobuf;
using System.Text.Json;

namespace LocalEdition.Server;

// A versioned private protobuf field keeps the six-hero subtotal independently verifiable.
// Original clients preserve/ignore it and consume the authoritative CombatPower/ApplyPower path.
internal static class FormationHiddenWeaponPower
{
    private const int Field = 50001;
    private sealed record ContributionProof(string Version, string SourceSha256, string PolicySha256,
        ulong SixHeroPower, ulong WeaponPower, byte[] Weapon);
    public static FormationBaseline Attach(FormationBaseline formation, HiddenWeaponInstance? weapon, ulong sixHeroPower)
    {
        var existing = Read(formation);
        if (existing is null && weapon is null) { formation.CombatPower = sixHeroPower; return formation; }
        var original = formation.ToByteArray(); var input = new CodedInputStream(original);
        using var known = new MemoryStream(); uint tag;
        while (!input.IsAtEnd)
        {
            var start = checked((int)input.Position); tag = input.ReadTag(); input.SkipLastField();
            if (WireFormat.GetTagFieldNumber(tag) != Field) known.Write(original.AsSpan(start, checked((int)input.Position - start)));
        }
        var rebuilt = FormationBaseline.Parser.ParseFrom(known.ToArray());
        // Formation commands retain live roster references across growth recomputation.
        rebuilt.Formations.Clear(); rebuilt.Formations.Add(formation.Formations);
        rebuilt.Heroes.Clear(); rebuilt.Heroes.Add(formation.Heroes);
        rebuilt.CombatPower = checked(sixHeroPower + (weapon is null ? 0 : HiddenWeaponBattleCatalog.CombatPower(weapon)));
        if (weapon is null) return rebuilt;
        using var bytes = new MemoryStream();
        using (var output = new CodedOutputStream(bytes, true))
        {
            output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new ContributionProof(
                HiddenWeaponBattleCatalog.Version, HiddenWeaponSourceCatalog.SourceSha256, HiddenWeaponBattleCatalog.PolicySha256,
                sixHeroPower, HiddenWeaponBattleCatalog.CombatPower(weapon), weapon.ToByteArray())))); output.Flush();
        }
        rebuilt.MergeFrom(bytes.ToArray()); return rebuilt;
    }

    public static HiddenWeaponInstance? Read(FormationBaseline formation)
    {
        var input = new CodedInputStream(formation.ToByteArray()); HiddenWeaponInstance? weapon = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != Field) { input.SkipLastField(); continue; }
            if (weapon is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Formation hidden-weapon contribution has duplicate or invalid schema fields.");
            var proof = JsonSerializer.Deserialize<ContributionProof>(input.ReadBytes().Span) ?? throw new InvalidDataException("Formation hidden-weapon proof is empty.");
            weapon = HiddenWeaponInstance.Parser.ParseFrom(proof.Weapon);
            new HiddenWeaponSourceCatalog().Validate(weapon);
            if (proof.Version != HiddenWeaponBattleCatalog.Version || proof.SourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 ||
                proof.PolicySha256 != HiddenWeaponBattleCatalog.PolicySha256 || proof.WeaponPower != HiddenWeaponBattleCatalog.CombatPower(weapon) ||
                formation.CombatPower != checked(proof.SixHeroPower + proof.WeaponPower))
                throw new InvalidDataException("Formation power is inconsistent with its source/policy, six-hero subtotal or own weapon contribution.");
        }
        return weapon;
    }
    public static ulong Contribution(FormationBaseline formation) => Read(formation) is { } weapon ? HiddenWeaponBattleCatalog.CombatPower(weapon) : 0;
}
