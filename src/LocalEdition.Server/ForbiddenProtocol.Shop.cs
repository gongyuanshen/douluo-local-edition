using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenShopProjection(ulong AccountId, uint OfferId, ResourceGrantCommit Grant, ForbiddenLandState State);

public static partial class ForbiddenProtocol
{
    public const int ShopField = 19004;
    private const string ShopVersion = "forbidden-shop-v1";
    private static readonly bool ShopDescriptorChecked = CheckShopDescriptor();
    private static bool CheckShopDescriptor()
    {
        if (ShopMutation.Descriptor.FindFieldByNumber(ShopField) is not null)
            throw new InvalidDataException("Forbidden source-shop extension collides with an original ShopMutation field.");
        return true;
    }
    public static ShopMutation WithShop(ShopMutation mutation, ulong accountId, uint offerId, ResourceGrantCommit grant, EnterWorldResponse world)
    {
        _ = ShopDescriptorChecked;
        var (plain, previous, count) = Separate(mutation.ToByteArray(), false, ShopField);
        if (count == 1) _ = DecodeShop(previous!);
        if (Separate(plain, false, 19003).Count != 0)
            throw new InvalidDataException("A canonical forbidden source-shop grant cannot carry an arena-shop marker.");
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, ShopVersion); WriteString(output, 2, ForbiddenCatalog.ManifestSha256);
            WriteNumber(output, 3, accountId); WriteNumber(output, 4, offerId);
            output.WriteTag(5, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(grant.ToByteArray()));
            output.WriteTag(6, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(world.ForbiddenLand.Baseline.ToByteArray())); output.Flush();
        }
        _ = DecodeShop(body.ToArray());
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(ShopField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        var result = WithWallet(ShopMutation.Parser.ParseFrom(stream.ToArray()), accountId, world);
        _ = ShopProjection(result);
        return result;
    }
    public static ForbiddenShopProjection ShopProjection(ShopMutation mutation)
    {
        _ = ShopDescriptorChecked;
        var (_, payload, count) = Separate(mutation.ToByteArray(), false, ShopField);
        if (count != 1 || Separate(mutation.ToByteArray(), false, 19003).Count != 0)
            throw new InvalidDataException("Forbidden source-shop mutation must have exactly one own marker and no arena marker.");
        var projection = DecodeShop(payload!); var wallet = WalletProjection(mutation); var grant = projection.Grant;
        if (wallet.AccountId != projection.AccountId || grant.CurrencyBalances.Count != wallet.Wallet.Currencies.Count ||
            grant.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != grant.CurrencyBalances.Count ||
            grant.CurrencyBalances.Any(row => !wallet.Wallet.Currencies.Any(value => value.CurrencyId == row.CurrencyId && value.Balance == row.Balance)) ||
            mutation.Currencies.Count != grant.CurrencyBalances.Count || mutation.Items.Count != grant.ItemStacks.Count ||
            mutation.Currencies.Where((row, index) => row.CurrencyId != grant.CurrencyBalances[index].CurrencyId || row.Balance != grant.CurrencyBalances[index].Balance).Any() ||
            mutation.Items.Where((row, index) => row.ItemId != grant.ItemStacks[index].ItemId || row.Quantity != grant.ItemStacks[index].Quantity).Any() ||
            !mutation.HeroUpserts.SequenceEqual(grant.HeroUpserts) || mutation.Rewards.Count != grant.Rewards.Count ||
            mutation.Rewards.Where((row, index) => row.RewardType != grant.Rewards[index].RewardType || row.DefinitionId != grant.Rewards[index].DefinitionId || row.Quantity != grant.Rewards[index].Quantity).Any() ||
            mutation.Shop?.Baseline is null || mutation.Shop.Baseline.BusinessDay != projection.State.BusinessDay ||
            !mutation.Shop.Baseline.Purchases.Any(row => row.OfferId == projection.OfferId && row.TotalPurchased > 0))
            throw new InvalidDataException("Forbidden shop marker differs from the standard mutation's complete grant/quota/wallet and actual business day.");
        return projection;
    }
    private static ForbiddenShopProjection DecodeShop(byte[] bytes)
    {
        using var input = new CodedInputStream(bytes); uint seen = 0, offer = 0, tag; ulong account = 0;
        string? version = null, source = null; ResourceGrantCommit? grant = null; ForbiddenLandState? state = null;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag); var type = field is 3 or 4 ? WireFormat.WireType.Varint : WireFormat.WireType.LengthDelimited;
            if (field is < 1 or > 6 || (seen & (1u << field)) != 0 || WireFormat.GetTagWireType(tag) != type)
                throw new InvalidDataException("Forbidden shop marker contains an unknown, repeated or wrong-wire-type field.");
            seen |= 1u << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: source = input.ReadString(); break;
                case 3: account = input.ReadUInt64(); break; case 4: offer = input.ReadUInt32(); break;
                case 5: grant = ResourceGrantCommit.Parser.ParseFrom(input.ReadBytes()); break;
                case 6: state = ForbiddenLandState.Parser.ParseFrom(input.ReadBytes()); break;
            }
        }
        if (seen != 126 || version != ShopVersion || source != ForbiddenCatalog.ManifestSha256 || account is 0 or > long.MaxValue ||
            !ForbiddenShopCatalog.IsOffer(offer) || grant is null || grant.Rewards.Count != 1 || state is null || StateBinding(state).AccountId != account)
            throw new InvalidDataException("Forbidden shop marker lost exact source/account/offer/fullgrant/forbidden-state identity.");
        return new(account, offer, grant, state);
    }
}
