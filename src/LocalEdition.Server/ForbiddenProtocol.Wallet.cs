using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenWalletProjection(ulong AccountId, ulong ServerTimeMs, WalletBaseline Wallet);

public static partial class ForbiddenProtocol
{
    public const int WalletField = 19002;
    private const string WalletVersion = "forbidden-wallet-v1";
    private static readonly bool WalletDescriptorChecked = CheckWalletDescriptors();
    private static bool CheckWalletDescriptors()
    {
        foreach (var descriptor in new[] { GetForbiddenLandConfigResponse.Descriptor, ExecuteForbiddenLandActionResponse.Descriptor, ForbiddenLandBattleCommit.Descriptor, ShopMutation.Descriptor, DungeonBattleCommit.Descriptor })
            if (descriptor.FindFieldByNumber(WalletField) is not null)
                throw new InvalidDataException("Forbidden authoritative-wallet extension collides with an original field: " + descriptor.FullName);
        return true;
    }
    public static GetForbiddenLandConfigResponse WithWallet(GetForbiddenLandConfigResponse response, ulong accountId, EnterWorldResponse world) =>
        GetForbiddenLandConfigResponse.Parser.ParseFrom(AppendWallet(response, accountId, world));
    public static ExecuteForbiddenLandActionResponse WithWallet(ExecuteForbiddenLandActionResponse response, ulong accountId, EnterWorldResponse world) =>
        ExecuteForbiddenLandActionResponse.Parser.ParseFrom(AppendWallet(response, accountId, world));
    public static ForbiddenLandBattleCommit WithWallet(ForbiddenLandBattleCommit response, ulong accountId, EnterWorldResponse world) =>
        ForbiddenLandBattleCommit.Parser.ParseFrom(AppendWallet(response, accountId, world));
    public static ShopMutation WithWallet(ShopMutation response, ulong accountId, EnterWorldResponse world) =>
        ShopMutation.Parser.ParseFrom(AppendWallet(response, accountId, world));
    public static DungeonBattleCommit WithWallet(DungeonBattleCommit response, ulong accountId, EnterWorldResponse world) =>
        DungeonBattleCommit.Parser.ParseFrom(AppendWallet(response, accountId, world));
    public static ForbiddenWalletProjection WalletProjection(IMessage response)
    {
        _ = WalletDescriptorChecked;
        var (_, payload, count) = Separate(response.ToByteArray(), false, WalletField);
        if (count != 1) throw new InvalidDataException("Forbidden response lacks its complete authoritative wallet/time extension.");
        return DecodeWallet(payload!);
    }
    private static byte[] AppendWallet(IMessage response, ulong accountId, EnterWorldResponse world)
    {
        _ = WalletDescriptorChecked;
        if (accountId == 0 || world.Profile.Baseline.Role.PlayerId != accountId)
            throw new InvalidDataException("Forbidden wallet projection has another real account identity.");
        ResourceRecovery.Validate(world);
        var (plain, previous, count) = Separate(response.ToByteArray(), false, WalletField);
        if (count == 1) _ = DecodeWallet(previous!);
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, WalletVersion); WriteNumber(output, 2, accountId); WriteString(output, 3, ForbiddenCatalog.ManifestSha256);
            WriteNumber(output, 4, world.Ready.ServerTimeMs); output.WriteTag(5, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(world.Wallet.Baseline.ToByteArray())); output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(WalletField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        return stream.ToArray();
    }
    private static ForbiddenWalletProjection DecodeWallet(byte[] bytes)
    {
        using var input = new CodedInputStream(bytes);
        uint seen = 0; string? version = null, source = null; ulong account = 0, time = 0; WalletBaseline? wallet = null; uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var type = field is 2 or 4 ? WireFormat.WireType.Varint : WireFormat.WireType.LengthDelimited;
            if (field is < 1 or > 5 || (seen & (1u << field)) != 0 || WireFormat.GetTagWireType(tag) != type)
                throw new InvalidDataException("Forbidden wallet extension has an unknown, repeated or wrong-wire-type field.");
            seen |= 1u << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: account = input.ReadUInt64(); break;
                case 3: source = input.ReadString(); break; case 4: time = input.ReadUInt64(); break;
                case 5: wallet = WalletBaseline.Parser.ParseFrom(input.ReadBytes()); break;
            }
        }
        if (seen != 62 || version != WalletVersion || source != ForbiddenCatalog.ManifestSha256 || account is 0 or > long.MaxValue || time is 0 or > long.MaxValue ||
            wallet is null || wallet.Currencies.Count == 0 || wallet.Currencies.Any(row => row.CurrencyId == 0) ||
            wallet.Currencies.Select(row => row.CurrencyId).Distinct().Count() != wallet.Currencies.Count ||
            !new uint[] { 5, 8, 9 }.All(id => wallet.Currencies.Any(row => row.CurrencyId == id)))
            throw new InvalidDataException("Forbidden wallet extension lacks exact account/source/time and the complete authoritative unique currency set.");
        foreach (var row in wallet.Currencies.Where(row => row.CurrencyId is 5 or 8 or 9))
            ResourceRecovery.ValidateCursor(row.CurrencyId, row.Balance, row.RecoveryAnchorMs, time);
        return new(account, time, wallet);
    }
}
