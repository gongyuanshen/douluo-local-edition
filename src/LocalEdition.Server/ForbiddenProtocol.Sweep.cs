using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenSweepProjection(ulong AccountId, string StopCause, uint SealedTotal, uint AppliedTotal);

public static partial class ForbiddenProtocol
{
    public const int SweepField = 19005;
    private const string SweepSalePolicy = "source-white-net-coin-no-instances-v1";
    public static AdvanceDungeonSweepResponse WithSweep(AdvanceDungeonSweepResponse response, ulong accountId, EnterWorldResponse world, string stopCause)
    {
        if (AdvanceDungeonSweepResponse.Descriptor.FindFieldByNumber(SweepField) is not null)
            throw new InvalidDataException("Forbidden sweep extension collides with an original compiled response field.");
        response.Commit = WithWallet(response.Commit, accountId, world);
        var value = new ForbiddenSweepProjection(accountId, stopCause, response.SealedTotal, response.AppliedTotal);
        ValidateSweepProjection(value, response);
        var (plain, old, count) = Separate(response.ToByteArray(), false, SweepField);
        if (count != 0) _ = DecodeSweep(old!, NormalChapterExtension.DropSource(response));
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, DungeonService.PrivilegeSweepFormat); WriteString(output, 2, ForbiddenCatalog.ManifestSha256); WriteNumber(output, 3, accountId);
            WriteString(output, 4, stopCause); WriteNumber(output, 5, response.SealedTotal); WriteNumber(output, 6, response.AppliedTotal);
            WriteString(output, 7, SweepSalePolicy); WriteString(output, 8, NormalChapterExtension.DropSource(response)); output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(SweepField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        return AdvanceDungeonSweepResponse.Parser.ParseFrom(stream.ToArray());
    }
    public static ForbiddenSweepProjection SweepProjection(AdvanceDungeonSweepResponse response)
    {
        var (_, bytes, count) = Separate(response.ToByteArray(), false, SweepField);
        if (count != 1) throw new InvalidDataException("Privilege sweep response lacks its single complete source/stop/plan marker.");
        var value = DecodeSweep(bytes!, NormalChapterExtension.DropSource(response)); ValidateSweepProjection(value, response);
        var wallet = WalletProjection(response.Commit);
        if (wallet.AccountId != value.AccountId || response.Commit.CurrencyBalances.Count != wallet.Wallet.Currencies.Count ||
            response.Commit.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != response.Commit.CurrencyBalances.Count ||
            response.Commit.CurrencyBalances.Any(row => !wallet.Wallet.Currencies.Any(actual => actual.CurrencyId == row.CurrencyId && actual.Balance == row.Balance)))
            throw new InvalidDataException("Privilege sweep standard balances and full authoritative wallet differ.");
        return value;
    }
    private static ForbiddenSweepProjection DecodeSweep(byte[] bytes, string expectedSource)
    {
        using var input = new CodedInputStream(bytes); uint seen = 0, total = 0, applied = 0, tag; ulong account = 0;
        string? version = null, source = null, cause = null, policy = null, drops = null;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag); var wire = field is 3 or 5 or 6 ? WireFormat.WireType.Varint : WireFormat.WireType.LengthDelimited;
            if (field is < 1 or > 8 || (seen & (1u << field)) != 0 || WireFormat.GetTagWireType(tag) != wire)
                throw new InvalidDataException("Privilege sweep extension contains an unknown, duplicate or wrong-type field.");
            seen |= 1u << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: source = input.ReadString(); break; case 3: account = input.ReadUInt64(); break;
                case 4: cause = input.ReadString(); break; case 5: total = input.ReadUInt32(); break; case 6: applied = input.ReadUInt32(); break;
                case 7: policy = input.ReadString(); break; case 8: drops = input.ReadString(); break;
            }
        }
        if (seen != 510 || version != DungeonService.PrivilegeSweepFormat || source != ForbiddenCatalog.ManifestSha256 || drops != expectedSource ||
            policy != SweepSalePolicy || account is 0 or > long.MaxValue || total is < 1 or > 30 || applied == 0 || applied > total ||
            cause is not ("sealed" or "privilege-expired" or "daily-limit" or "diamond-not-enough" or "stamina-not-enough" or "stamina-item-not-enough"))
            throw new InvalidDataException("Privilege sweep extension lacks its exact source/policy/owner/actual completed plan and explicit stop cause.");
        return new(account, cause, total, applied);
    }
    private static void ValidateSweepProjection(ForbiddenSweepProjection value, AdvanceDungeonSweepResponse response)
    {
        var reason = value.StopCause switch { "sealed" => DungeonSweepStopReason.Sealed, "privilege-expired" => DungeonSweepStopReason.Unspecified,
            "daily-limit" => DungeonSweepStopReason.DailyLimit, "diamond-not-enough" => DungeonSweepStopReason.DiamondNotEnough,
            "stamina-not-enough" => DungeonSweepStopReason.StaminaNotEnough, "stamina-item-not-enough" => DungeonSweepStopReason.StaminaItemNotEnough,
            _ => throw new InvalidDataException("Unknown explicit privilege sweep stop cause.") };
        if (response.Commit is null || response.SealedTotal != value.SealedTotal || response.AppliedTotal != value.AppliedTotal || response.ProcessedTotal != value.AppliedTotal ||
            response.Runs.Count != value.AppliedTotal || response.StopReason != reason || (value.StopCause == "sealed") != (value.AppliedTotal == value.SealedTotal))
            throw new InvalidDataException("Privilege sweep source stop/actual run marker and original response disagree.");
    }
}
