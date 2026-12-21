using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Divinity.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DivinityExtendedNodeRule(
    ulong ExperienceCost,
    uint MaterialItemId,
    ulong MaterialQuantity,
    uint SuccessPercent,
    uint GuaranteeAttempts)
{
    public bool IsExtended => ExperienceCost > 0;
}

public static class DivinityWireProtocol
{
    // Exact HH6 protobuf field numbers on 4.2 messages (proto3 default-omitted).
    public const int BaselineFailedAttemptsField = 2;
    public const int BaselineAvailableExperienceField = 3;

    public const int ResponseActivationFailedField = 13;
    public const int ResponseGuaranteedField = 14;
    public const int ResponseAttemptNumberField = 15;
    public const int ResponseAttemptedLevelField = 16;

    public const int NodeExperienceCostField = 14;
    public const int NodeMaterialItemIdField = 15;
    public const int NodeMaterialQuantityField = 16;
    public const int NodeSuccessPercentField = 17;
    public const int NodeGuaranteeAttemptsField = 18;

    public const int HeroOffensiveAuraField = 67;

    static DivinityWireProtocol()
    {
        if (DivinityBaseline.Descriptor.FindFieldByNumber(BaselineFailedAttemptsField) is not null ||
            DivinityBaseline.Descriptor.FindFieldByNumber(BaselineAvailableExperienceField) is not null ||
            LightDivinityNodeResponse.Descriptor.FindFieldByNumber(ResponseActivationFailedField) is not null ||
            LightDivinityNodeResponse.Descriptor.FindFieldByNumber(ResponseGuaranteedField) is not null ||
            LightDivinityNodeResponse.Descriptor.FindFieldByNumber(ResponseAttemptNumberField) is not null ||
            LightDivinityNodeResponse.Descriptor.FindFieldByNumber(ResponseAttemptedLevelField) is not null ||
            DivinityNodeDefinition.Descriptor.FindFieldByNumber(NodeExperienceCostField) is not null ||
            HeroSummary.Descriptor.FindFieldByNumber(HeroOffensiveAuraField) is not null)
            throw new InvalidDataException("Divinity HH6 wire extension field number collides with a native 4.2 descriptor field.");
    }

    public static DivinityBaseline StripBaselineExtension(DivinityBaseline baseline) =>
        new() { LitNodeCount = baseline.LitNodeCount };

    public static DivinityBaseline StampBaseline(DivinityBaseline baseline, uint failedAttempts, ulong availableExperience)
    {
        var clean = new DivinityBaseline { LitNodeCount = baseline.LitNodeCount };
        if (failedAttempts == 0 && availableExperience == 0) return clean;
        using var stream = new MemoryStream();
        var baseBytes = clean.ToByteArray();
        stream.Write(baseBytes, 0, baseBytes.Length);
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            if (failedAttempts != 0)
            {
                output.WriteTag(BaselineFailedAttemptsField, WireFormat.WireType.Varint);
                output.WriteUInt32(failedAttempts);
            }
            if (availableExperience != 0)
            {
                output.WriteTag(BaselineAvailableExperienceField, WireFormat.WireType.Varint);
                output.WriteUInt64(availableExperience);
            }
            output.Flush();
        }
        return DivinityBaseline.Parser.ParseFrom(stream.ToArray());
    }

    public static (uint FailedAttempts, ulong AvailableExperience) ReadBaselineExtension(DivinityBaseline? baseline)
    {
        if (baseline is null) return (0, 0);
        uint failedAttempts = 0;
        ulong availableExperience = 0;
        var raw = baseline.ToByteArray();
        using var input = new CodedInputStream(raw);
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);
            if (field == BaselineFailedAttemptsField && wireType == WireFormat.WireType.Varint)
                failedAttempts = input.ReadUInt32();
            else if (field == BaselineAvailableExperienceField && wireType == WireFormat.WireType.Varint)
                availableExperience = input.ReadUInt64();
            else
                input.SkipLastField();
        }
        return (failedAttempts, availableExperience);
    }

    public static LightDivinityNodeResponse StampResponse(
        LightDivinityNodeResponse response,
        bool activationFailed,
        bool guaranteed,
        uint attemptNumber,
        uint attemptedLevel)
    {
        var clean = StripResponseExtensionBytes(response);
        if (!activationFailed && !guaranteed && attemptNumber == 0 && attemptedLevel == 0)
            return LightDivinityNodeResponse.Parser.ParseFrom(clean);
        using var stream = new MemoryStream();
        stream.Write(clean, 0, clean.Length);
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            if (activationFailed)
            {
                output.WriteTag(ResponseActivationFailedField, WireFormat.WireType.Varint);
                output.WriteBool(true);
            }
            if (guaranteed)
            {
                output.WriteTag(ResponseGuaranteedField, WireFormat.WireType.Varint);
                output.WriteBool(true);
            }
            if (attemptNumber != 0)
            {
                output.WriteTag(ResponseAttemptNumberField, WireFormat.WireType.Varint);
                output.WriteUInt32(attemptNumber);
            }
            if (attemptedLevel != 0)
            {
                output.WriteTag(ResponseAttemptedLevelField, WireFormat.WireType.Varint);
                output.WriteUInt32(attemptedLevel);
            }
            output.Flush();
        }
        return LightDivinityNodeResponse.Parser.ParseFrom(stream.ToArray());
    }

    public static (bool ActivationFailed, bool Guaranteed, uint AttemptNumber, uint AttemptedLevel) ReadResponseExtension(
        LightDivinityNodeResponse? response)
    {
        if (response is null) return (false, false, 0, 0);
        bool activationFailed = false, guaranteed = false;
        uint attemptNumber = 0, attemptedLevel = 0;
        var raw = response.ToByteArray();
        using var input = new CodedInputStream(raw);
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);
            if (wireType == WireFormat.WireType.Varint)
            {
                switch (field)
                {
                    case ResponseActivationFailedField: activationFailed = input.ReadBool(); continue;
                    case ResponseGuaranteedField: guaranteed = input.ReadBool(); continue;
                    case ResponseAttemptNumberField: attemptNumber = input.ReadUInt32(); continue;
                    case ResponseAttemptedLevelField: attemptedLevel = input.ReadUInt32(); continue;
                }
            }
            input.SkipLastField();
        }
        return (activationFailed, guaranteed, attemptNumber, attemptedLevel);
    }

    public static bool IsActivationFailed(LightDivinityNodeResponse response) =>
        ReadResponseExtension(response).ActivationFailed;

    public static DivinityExtendedNodeRule ReadNodeExtension(DivinityNodeDefinition node)
    {
        ulong experienceCost = 0, materialQuantity = 0;
        uint materialItemId = 0, successPercent = 0, guaranteeAttempts = 0;
        var raw = node.ToByteArray();
        using var input = new CodedInputStream(raw);
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);
            if (wireType == WireFormat.WireType.Varint)
            {
                switch (field)
                {
                    case NodeExperienceCostField: experienceCost = input.ReadUInt64(); continue;
                    case NodeMaterialItemIdField: materialItemId = input.ReadUInt32(); continue;
                    case NodeMaterialQuantityField: materialQuantity = input.ReadUInt64(); continue;
                    case NodeSuccessPercentField: successPercent = input.ReadUInt32(); continue;
                    case NodeGuaranteeAttemptsField: guaranteeAttempts = input.ReadUInt32(); continue;
                }
            }
            input.SkipLastField();
        }
        if (node.Level <= DivinitySourceCatalog.LegacyMaxNodeLevel)
        {
            if (experienceCost != 0 || materialItemId != 0 || materialQuantity != 0 || successPercent != 0 || guaranteeAttempts != 0)
                throw new InvalidDataException($"Legacy divinity node {node.Level} unexpectedly carries extended fields.");
            return new DivinityExtendedNodeRule(0, 40001u, node.FragmentCost, 100u, 0u);
        }
        return new DivinityExtendedNodeRule(experienceCost, materialItemId, materialQuantity, successPercent, guaranteeAttempts);
    }

    public static bool IsOffensiveAura(HeroSummary? hero)
    {
        if (hero is null || !DivinitySourceCatalog.IsRainbowProtagonistDefinition(hero.HeroDefinitionId))
            return false;
        return ReadRawOffensiveAura(hero);
    }

    internal static bool ReadRawOffensiveAura(HeroSummary hero)
    {
        var raw = hero.ToByteArray();
        using var input = new CodedInputStream(raw);
        bool offensive = false;
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            if (field == HeroOffensiveAuraField)
            {
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.Varint)
                    throw new InvalidDataException("HeroSummary offensive_aura field has invalid wire type.");
                offensive = input.ReadBool();
            }
            else
            {
                input.SkipLastField();
            }
        }
        return offensive;
    }

    public static HeroSummary WithOffensiveAura(HeroSummary hero, bool offensive)
    {
        var raw = hero.ToByteArray();
        using var input = new CodedInputStream(raw);
        using var clean = new MemoryStream(raw.Length + 4);
        while (!input.IsAtEnd)
        {
            var start = checked((int)input.Position);
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            if (field == HeroOffensiveAuraField)
            {
                input.SkipLastField();
                continue;
            }
            input.SkipLastField();
            clean.Write(raw, start, checked((int)input.Position) - start);
        }
        if (offensive)
        {
            using var output = new CodedOutputStream(clean, leaveOpen: true);
            output.WriteTag(HeroOffensiveAuraField, WireFormat.WireType.Varint);
            output.WriteBool(true);
            output.Flush();
        }
        return HeroSummary.Parser.ParseFrom(clean.ToArray());
    }

    public static HeroSummary SetProtagonistOffensiveAura(EnterWorldResponse world, bool offensive)
    {
        foreach (var block in world.Heroes)
        {
            var list = block.BaselineChunk.Heroes;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].HeroInstanceId != 1) continue;
                var updated = WithOffensiveAura(list[i], offensive);
                list[i] = updated;
                return updated;
            }
        }
        throw new InvalidDataException("Saved world lacks protagonist hero instance 1.");
    }

    private static byte[] StripResponseExtensionBytes(LightDivinityNodeResponse response)
    {
        var raw = response.ToByteArray();
        using var input = new CodedInputStream(raw);
        using var clean = new MemoryStream(raw.Length);
        while (!input.IsAtEnd)
        {
            var start = checked((int)input.Position);
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = WireFormat.GetTagFieldNumber(tag);
            if (field is ResponseActivationFailedField or ResponseGuaranteedField or ResponseAttemptNumberField or ResponseAttemptedLevelField)
            {
                input.SkipLastField();
                continue;
            }
            input.SkipLastField();
            clean.Write(raw, start, checked((int)input.Position) - start);
        }
        return clean.ToArray();
    }
}
