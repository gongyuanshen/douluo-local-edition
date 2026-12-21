using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WorldService
{
    public GetFeatureViewResponse BlessingView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire) =>
        DivineBlessing.View(store, _growth.Partners, accountId, request, wire);
}

internal static partial class DivineBlessing
{
    // CMD258 is a projection, not an initialization or debit. Keep ordinary 223 replies unchanged for old clients.
    internal static GetFeatureViewResponse View(LocalStore store, PartnerCatalog catalog, ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        bool isSummary = request.View == "summary";
        int choice = isSummary ? -1 : Array.FindIndex(Rules.Groups, g => g.Id.ToString(CultureInfo.InvariantCulture) == request.View);
        if ((!isSummary && choice < 0) || !wire.SequenceEqual(new GetFeatureViewRequest { Feature = Feature, View = request.View }.ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "神佑查询只接受本版六系编号或 summary。");

        var account = WorldService.RequireAccount(store.ReadBusiness(), accountId);
        var world = WorldService.ReadSavedWorld(account);
        var main = Roster(world, GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState));
        var level = world.Profile.Baseline.Role.Level;
        var saved = ReadState(world);
        var paid = saved?.Levels ?? new uint[Rules.Groups.Length];
        var masks = saved?.BreakSealMasks ?? new ulong[Rules.Groups.Length];
        var growthReady = account.SoulCore != null;
        var coins = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 2).Balance;
        var balances = world.Inventory.Baseline.Items.Where(x => x.ItemId is 40399 or 40400 or BreakSealItemId)
            .ToDictionary(x => x.ItemId, x => x.Quantity);
        var stones = balances.GetValueOrDefault(40399u);
        var solid = balances.GetValueOrDefault(40400u);
        var breakSeals = balances.GetValueOrDefault(BreakSealItemId);

        var groupFlags = Rules.Groups.Select((g, i) =>
        {
            var can = CanUpgradeGroup(g, paid[i], masks[i], main, level, growthReady, coins, stones, solid, breakSeals,
                out var nextConditionSatisfied, out var canUpgradeWithBreakSeal);
            return (Group: g, Index: i, CanUpgrade: can, NextConditionSatisfied: nextConditionSatisfied, CanUpgradeWithBreakSeal: canUpgradeWithBreakSeal);
        }).ToArray();

        var upgradableIds = groupFlags
            .Where(x => x.CanUpgrade)
            .Select(x => x.Group.Id)
            .ToArray();

        if (isSummary)
        {
            return new GetFeatureViewResponse
            {
                ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Rules.OpenLevel,
                    PlayerLevel = level,
                    GrowthReady = growthReady,
                    CanUpgradeAny = upgradableIds.Length > 0,
                    UpgradableGroupIds = upgradableIds,
                    Coins = coins,
                    Stones = stones,
                    Solid = solid,
                    BreakSeals = breakSeals,
                    RebirthDiamondCost
                }))
            };
        }

        var selected = Rules.Groups[choice];
        var groups = groupFlags.Select(x => new
        {
            x.Group.Id, x.Group.Name, Paid = paid[x.Index], Effective = Effective(x.Group, paid[x.Index], masks[x.Index], main, level),
            Total = x.Group.Levels.Length,
            CanUpgrade = x.CanUpgrade,
            BreakSealMask = masks[x.Index],
            CanRebirth = growthReady && level >= Rules.OpenLevel && paid[x.Index] > 0,
            NextConditionSatisfied = x.NextConditionSatisfied,
            CanUpgradeWithBreakSeal = x.CanUpgradeWithBreakSeal,
            RebirthRefund = ComputeRebirthRefund(x.Index, paid[x.Index], masks[x.Index])
        });
        // Prefix per slot, not independent pass flags: late equipment gates mix four different dimensions.
        var seats = main.Select(m => m == null ? null : new
        {
            Name = m.Hero.HeroInstanceId == 1 ? world.Profile.Baseline.Role.Name : catalog.ByDefinition(m.Hero.HeroDefinitionId).Name,
            Qualified = selected.Levels.TakeWhile(m.Meets).Count()
        });
        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
            {
                GroupId = selected.Id, Groups = groups, selected.Levels, Seats = seats, Rules.OpenLevel, PlayerLevel = level,
                GrowthReady = growthReady, CanUpgradeAny = upgradableIds.Length > 0, UpgradableGroupIds = upgradableIds,
                TotalAttributes = Attributes(main, paid, masks, level),
                Coins = coins, Stones = stones, Solid = solid, BreakSeals = breakSeals, RebirthDiamondCost
            }))
        };
    }
}
