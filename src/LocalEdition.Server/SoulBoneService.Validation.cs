using System.Text.Json;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class SoulBoneService
{
    public static void ValidateShape(AccountRecord account, EnterWorldResponse world) => Validate(account, world, null);

    public static void ValidateInvestments(AccountRecord account, EnterWorldResponse world, SoulBoneCatalog catalog) =>
        Validate(account, world, catalog);

    private static void Validate(AccountRecord account, EnterWorldResponse world, SoulBoneCatalog? catalog)
    {
        var items = Bones(world);
        if (items.Length > 99999 || items.Any(item => item.SoulBoneInstanceId == 0) ||
            items.Select(item => item.SoulBoneInstanceId).Distinct().Count() != items.Length ||
            (account.NextSoulBoneInstanceId is null ? items.Length != 0 : account.NextSoulBoneInstanceId == 0) ||
            (account.SoulBoneInvestments?.Count ?? 0) != items.Length ||
            account.SoulBoneInvestments is not null && account.SoulBoneInvestments.Keys.Except(items.Select(item => item.SoulBoneInstanceId)).Any())
            throw new InvalidDataException("Saved soul-bone instances, capacity, allocation cursor and origin ledgers disagree.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.HeroInstanceId).ToHashSet();
        if (items.Any(item => item.OwnerHeroInstanceId != 0 && (!heroes.Contains(item.OwnerHeroInstanceId) || item.Kind != SoulBoneKind.Equippable)) ||
            items.Where(item => item.OwnerHeroInstanceId != 0).GroupBy(item => (item.OwnerHeroInstanceId, item.Slot)).Any(group => group.Count() > 1))
            throw new InvalidDataException("Soul-bone ownership refers to an absent hero or a duplicate slot.");
        var seen = new HashSet<ulong>();
        var pending = new Stack<(SoulBoneInstance, SoulBoneInvestment)>();
        var validated = catalog is null ? null :
            new List<(SoulBoneInstance Item, SoulBoneInvestment Ledger, (SoulBoneConsumedMaterial Entry, SoulBoneInstance Item, SoulBoneInvestment Ledger)[] Children)>();
        foreach (var item in items)
        {
            if (account.SoulBoneInvestments is null || !account.SoulBoneInvestments.TryGetValue(item.SoulBoneInstanceId, out var ledger) || ledger is null)
                throw new InvalidDataException("Soul-bone origin or actual investment is absent; historical investment cannot be inferred.");
            pending.Push((item, ledger));
        }
        while (pending.TryPop(out var value))
        {
            var (item, ledger) = value;
            if (!seen.Add(item.SoulBoneInstanceId) || item.SoulBoneInstanceId >= account.NextSoulBoneInstanceId || ledger.OriginDefinitionId == 0 ||
                ledger.Items is null || ledger.ConsumedMaterials is null || ledger.PaidOperationIds is null || ledger.Transforms is null ||
                ledger.CurrentGrowthSha256 != GrowthHash(item) || ledger.Items.Any(row => row.Key == 0 || row.Value == 0) ||
                ledger.PaidOperationIds.Any(string.IsNullOrWhiteSpace) || ledger.PaidOperationIds.Distinct().Count() != ledger.PaidOperationIds.Count ||
                ledger.ConsumedMaterials.Any(row => row is null || row.Purpose is < 1 or > 3 || row.TargetDefinitionId == 0 || row.TargetLevel == 0 ||
                    row.Instance is null || row.Instance.Length == 0 || row.Investment is null || row.Investment.Length == 0))
                throw new InvalidDataException($"Soul-bone investment{item.SoulBoneInstanceId} has invalid identity, bound state or direct materials.");
            if (HasPaidInvestment(ledger) && ledger.PaidOperationIds.Count == 0)
                throw new InvalidDataException("Soul-bone paid investment is missing its real operation identity.");
            // Each paid material is decoded once, then shared by its parent's costs and its own checks.
            var children = ledger.ConsumedMaterials.Select(row => (Entry: row, Item: SoulBoneInstance.Parser.ParseFrom(row.Instance),
                Ledger: ReadInvestment(row.Investment))).ToArray();
            foreach (var child in children) pending.Push((child.Item, child.Ledger));
            validated?.Add((item, ledger, children));
        }
        // Validate the complete tree before cost replay reads any decoded child ledger.
        if (catalog is not null)
            foreach (var (item, ledger, children) in validated!)
                ValidateInvestment(item, ledger, children, catalog);
    }

    private static void ValidateInvestment(SoulBoneInstance item, SoulBoneInvestment ledger,
        (SoulBoneConsumedMaterial Entry, SoulBoneInstance Item, SoulBoneInvestment Ledger)[] children, SoulBoneCatalog catalog)
    {
        catalog.Validate(item);
        if (!catalog.Definitions.ContainsKey(ledger.OriginDefinitionId) ||
            item.TotalExperience != checked(catalog.Definitions[item.SoulBoneDefinitionId].BaseExperience +
                catalog.CompletedStrengthenExperience(item.Quality, item.Level) + item.Experience))
            throw new InvalidDataException("Soul-bone current experience or origin definition disagrees with its source.");
        uint identity = ledger.OriginDefinitionId;
        uint previousRefine = 0;
        ulong diamonds = 0;
        var historicalDefinitions = new HashSet<uint> { identity };
        foreach (var transform in ledger.Transforms)
        {
            if (transform.SourceDefinitionId != identity || transform.RefineLevel < previousRefine || transform.RefineLevel > item.RefineLevel)
                throw new InvalidDataException("Soul-bone definition lineage is discontinuous.");
            var definition = catalog.Definitions[identity];
            if (transform.Type is 1 or 2)
            {
                var rows = transform.Type == 1 ? catalog.Source.SoulUpgrades : catalog.Source.SoulTransforms;
                var rule = rows.SingleOrDefault(row => row.SourceDefinitionId == identity && row.TargetDefinitionId == transform.TargetDefinitionId)
                    ?? throw new InvalidDataException("Soul-bone paid transform is not a source pair.");
                var atPayment = new SoulBoneInstance { Quality = definition.Quality, RefineLevel = transform.RefineLevel };
                diamonds = checked(diamonds + catalog.TransformDiamondCost(atPayment, rule.UnboundDiamondCost));
            }
            else if (transform.Type == 4)
            {
                if (definition.Quality != 6 || definition.GoldDefinitionId != transform.TargetDefinitionId || item.SpiritLevel != 18)
                    throw new InvalidDataException("Soul-bone gold lineage lacks its completed spirit path.");
            }
            else if (transform.Type == 5)
            {
                if (definition.Quality != 7 || definition.GoldDefinitionId != transform.TargetDefinitionId || item.ForgeColorLevel != 25)
                    throw new InvalidDataException("Soul-bone rainbow lineage lacks its completed forge path.");
            }
            else throw new InvalidDataException("Unknown soul-bone transformation lineage kind.");
            identity = transform.TargetDefinitionId; historicalDefinitions.Add(identity); previousRefine = transform.RefineLevel;
        }
        if (identity != item.SoulBoneDefinitionId || diamonds != ledger.DirectDiamonds)
            throw new InvalidDataException("Soul-bone current definition or actual diamond spend differs from its lineage.");
        if (children.Any(row => !historicalDefinitions.Contains(row.Entry.TargetDefinitionId) || row.Item.OwnerHeroInstanceId != 0))
            throw new InvalidDataException("Soul-bone consumption uses a foreign definition or a worn material.");
        ulong coins = 0;
        foreach (var child in children.Where(row => row.Entry.Purpose == 1))
        {
            if (child.Item.RefineLevel != 0 || child.Item.Kind == SoulBoneKind.SpiritMaterial || child.Entry.TargetLevel >= 80)
                throw new InvalidDataException("Soul-bone strengthening consumed an ineligible original material.");
            coins = checked(coins + child.Item.TotalExperience);
        }
        var expectedItems = new Dictionary<uint, ulong>();
        void Add(uint id, ulong amount) { if (amount != 0) expectedItems[id] = checked(expectedItems.GetValueOrDefault(id) + amount); }
        for (uint level = 1; level <= item.RefineLevel; level++)
        {
            var cost = catalog.Refine(level);
            var index = (int)item.Quality - 1;
            coins = checked(coins + cost.SoulCoinCostByQuality[index]);
            Add(catalog.Source.RefineStoneItemId, cost.StoneCountByQuality[index]);
            var copies = children.Where(row => row.Entry.Purpose == 2 && row.Entry.TargetLevel == level).ToArray();
            if ((ulong)copies.Length != cost.SelfCountByQuality[index] || copies.Any(row => !Pristine(row.Item, row.Ledger) ||
                row.Item.SoulBoneDefinitionId != CopyDefinition(catalog, row.Entry.TargetDefinitionId)))
                throw new InvalidDataException("Soul-bone refinement original copies do not match the source step.");
        }
        for (uint level = 1; level <= item.SpiritLevel; level++)
        {
            var cores = children.Where(row => row.Entry.Purpose == 3 && row.Entry.TargetLevel == level).ToArray();
            var costs = catalog.Spirit(level).Costs;
            foreach (var cost in costs.Where(row => row.RewardType == 4)) Add(cost.DefinitionId, cost.Quantity);
            var coreCost = costs.Single(row => row.RewardType == 3);
            if ((ulong)cores.Length != coreCost.Quantity || cores.Any(row => !Pristine(row.Item, row.Ledger) || row.Item.SoulBoneDefinitionId != coreCost.DefinitionId))
                throw new InvalidDataException("Soul-bone spirit original cores do not match the source step.");
        }
        for (uint level = 1; level <= item.ForgeColorLevel; level++)
            foreach (var cost in catalog.Forge(level).Costs) Add(cost.DefinitionId, cost.Quantity);
        if (children.Any(row => row.Entry.Purpose == 2 && row.Entry.TargetLevel > item.RefineLevel || row.Entry.Purpose == 3 && row.Entry.TargetLevel > item.SpiritLevel) ||
            coins != ledger.DirectSoulCoins || expectedItems.Count != ledger.Items.Count || expectedItems.Any(row => ledger.Items.GetValueOrDefault(row.Key) != row.Value))
            throw new InvalidDataException("Soul-bone actual direct investment is inconsistent with its source cultivation and captured materials.");
    }

    private static uint CopyDefinition(SoulBoneCatalog catalog, uint target)
    {
        var definition = catalog.Definitions[target];
        return definition.Quality >= 7 ? definition.RedDefinitionId : target;
    }
    private static SoulBoneInvestment ReadInvestment(byte[] bytes) => JsonSerializer.Deserialize<SoulBoneInvestment>(bytes)
        ?? throw new InvalidDataException("Consumed soul-bone has no original investment payload.");

}
