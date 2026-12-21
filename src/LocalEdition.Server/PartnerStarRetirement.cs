using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PartnerStarRetirementResult(int Retired, string? BackupPath, string BeforeSha256);

public static class PartnerStarRetirement
{
    internal const string Version = "partner-star-retirement-v1";
    internal const string Kind = "RetirePartnerStar";

    internal static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--retire-partner-stars", StringComparer.Ordinal)) return false;
        if (args is not ["--retire-partner-stars", var save, var hash])
            throw new ArgumentException("Use --retire-partner-stars <explicit-save-path> <current-save-sha256>.");
        save = Path.GetFullPath(save);
        var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        var result = Apply(save, hash, Path.Combine(Path.GetDirectoryName(save)!, "backups"), TimeProvider.System, growth);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return true;
    }

    public static PartnerStarRetirementResult Apply(string path, string expectedSha256, string backupRoot, TimeProvider clock, HeroGrowth growth)
    {
        path = Path.GetFullPath(path);
        using var writer = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var hash = FormationReceiptPolicy.Hash(original);
        if (!hash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Partner star retirement requires the exact selected save SHA256.");
        var store = MigrationStoreLoader.OpenForMigration(path, clock);
        var (stars, linked, operationCount) = store.ReadUnsettledProjection(data =>
            (CountLiveStars(data), data.FormationReceiptAudit?.CrossFoundation is not null || data.FormationReceiptAudit?.CrossHomeZone is not null, data.Operations.Count));
        if (stars == 0) return new(0, null, hash);
        if (linked)
            throw new InvalidOperationException("Partner star retirement on a cross-zone home requires --retire-partner-stars-cross from its owning primary; no save was changed.");
        var authority = File.ReadAllBytes(path + FormationReceiptPolicy.AuthoritySuffix);
        var backup = new SaveManagement(store, backupRoot, clock).CreateBackup();
        var backupPath = Path.Combine(Path.GetFullPath(backupRoot), backup.BackupId);
        if (!File.ReadAllBytes(backupPath).SequenceEqual(original) ||
            !File.ReadAllBytes(backupPath + FormationReceiptPolicy.AuthoritySuffix).SequenceEqual(authority))
            throw new InvalidDataException("Partner star retirement requires an exact paired snapshot and formation authority backup.");

        var now = clock.GetUtcNow();
        var retired = store.Commit(draft => RetireDraft(draft, now, growth, operationCount));
        return new(retired, backupPath, hash);
    }

    internal static int RetireDraft(SaveData draft, DateTimeOffset now, HeroGrowth growth, int operationCount)
    {
        FormationReceiptPolicy.RequireCurrent(draft);
        if (draft.Operations.Count != operationCount)
            throw new InvalidOperationException("Partner star retirement has due VIP/dress settlement; settle it separately before pinning a new input set.");
        var count = 0;
        foreach (var account in draft.Accounts.Where(x => x.World is not null).OrderBy(x => x.AccountId))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var pending = Heroes(world).Where(x => x.StarLevel != 0).OrderBy(x => x.HeroInstanceId).ToArray();
            if (pending.Length == 0) continue;
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            var context = HeartMethodService.Context(account, now);
            if (context is not null) context = context with { CurrentEvaluationAtMs = null };
            foreach (var hero in pending)
            {
                var id = hero.HeroInstanceId;
                var history = new PartnerInvestmentLedger.HistoryPrefix(PartnerInvestmentLedger.CurrentHistory(draft));
                var claims = Claims(history, account.AccountId, id);
                var capture = PartnerInvestmentLedger.Capture(account, id, world, partners);
                var projected = world.Clone();
                var zero = Heroes(projected).Single(x => x.HeroInstanceId == id);
                zero.StarLevel = 0;
                growth.ApplyFormation(projected, partners, context);
                ResetProjection(hero, zero);
                UpdateFormation(world);
                account.World = world.ToByteArray();
                var key = Key(account.AccountId, id);
                var response = Identity(id);
                draft.Operations.Add(key, new()
                {
                    ReceiptFormat = Version, CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = response,
                    RequestSha256 = FormationReceiptPolicy.Hash(response)
                });
                PartnerInvestmentLedger.Seal(draft, key, capture, Kind, Version, claims, exactCosts: []);
                count++;
            }
            PartnerStarService.ValidateState(draft, account.AccountId, world);
        }
        RequireRetired(draft);
        return count;
    }

    internal static void RequireRetired(SaveData data)
    {
        if (CountLiveStars(data) != 0)
            throw new InvalidOperationException("已下线伙伴星级；包含旧星级的存档必须先完成有备份的退役迁移。");
    }

    internal static int CountLiveStars(SaveData data) =>
        data.Accounts.Where(x => x.World is not null).Sum(x => Heroes(EnterWorldResponse.Parser.ParseFrom(x.World)).Count(h => h.StarLevel != 0));

    internal static PartnerInvestmentClaim[] Claims(PartnerInvestmentLedger.HistoryPrefix history, ulong accountId, ulong id) =>
        history.InvestmentsFor(accountId, [id])
            .Where(row => row.Value.PartnerInvestment!.Kind == PartnerStarService.Kind)
            .SelectMany(row => row.Value.PartnerInvestment!.Costs.Select((cost, index) =>
                new PartnerInvestmentClaim(row.Key, index, checked(cost.Quantity - history.Claimed(row.Key, index)), "ConsumedWithoutRefund")))
            .Where(claim => claim.Quantity != 0).ToArray();

    internal static void Validate(string key, OperationRecord record)
    {
        var proof = record.PartnerInvestment ?? throw new InvalidDataException("Star retirement has no signed investment proof.");
        var id = proof.HeroInstanceId;
        var identity = Identity(id);
        if (record.ReceiptFormat != Version || proof.Kind != Kind || proof.SourceRule != Version ||
            key != Key(proof.AccountId, id) || !record.Response.SequenceEqual(identity) ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(identity) || proof.Costs.Length != 0 || proof.Consumed.Length != 0 ||
            !proof.PartnersBefore.SequenceEqual(proof.PartnersAfter))
            throw new InvalidDataException("Star retirement changed unrelated receipt or partner-development state.");

        var expected = EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore);
        var after = EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter);
        var previous = Heroes(expected).Single(x => x.HeroInstanceId == id);
        var projected = Heroes(after).Single(x => x.HeroInstanceId == id);
        if (previous.StarLevel == 0 || projected.StarLevel != 0 || projected.CombatPower != HeroCombatPower.Calculate(projected))
            throw new InvalidDataException("Star retirement must clear an owned paid star and publish the real projected combat power.");
        ResetProjection(previous, projected);
        UpdateFormation(expected);
        if (!expected.Equals(after))
            throw new InvalidDataException("Star retirement must preserve every unrelated world field, including wallet and inventory.");
    }

    private static void ResetProjection(HeroSummary target, HeroSummary projected)
    {
        target.StarLevel = 0;
        target.Attack = projected.Attack; target.Health = projected.Health;
        target.PhysicalDefense = projected.PhysicalDefense; target.MagicDefense = projected.MagicDefense;
        target.BreakthroughDisplayAttack = projected.BreakthroughDisplayAttack; target.BreakthroughDisplayHealth = projected.BreakthroughDisplayHealth;
        target.BreakthroughDisplayPhysicalDefense = projected.BreakthroughDisplayPhysicalDefense; target.BreakthroughDisplayMagicDefense = projected.BreakthroughDisplayMagicDefense;
        target.NextBreakthroughAttack = projected.NextBreakthroughAttack; target.NextBreakthroughHealth = projected.NextBreakthroughHealth;
        target.NextBreakthroughPhysicalDefense = projected.NextBreakthroughPhysicalDefense; target.NextBreakthroughMagicDefense = projected.NextBreakthroughMagicDefense;
        target.CombatPower = HeroCombatPower.Calculate(target);
    }

    private static void UpdateFormation(EnterWorldResponse world)
    {
        var lineup = world.Formation.Baseline;
        var active = lineup.Formations.Single().MainHeroInstanceIds.Where(x => x != 0).ToHashSet();
        var power = Heroes(world).Where(x => active.Contains(x.HeroInstanceId)).Aggregate(0UL, (sum, hero) => checked(sum + hero.CombatPower));
        var loadout = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == HiddenWeaponLoadoutMode.Battle);
        var weapon = loadout is null ? null : HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == loadout.HiddenWeaponInstanceId);
        world.Formation.Baseline = FormationHiddenWeaponPower.Attach(lineup, weapon, power);
    }

    private static byte[] Identity(ulong id) => JsonSerializer.SerializeToUtf8Bytes(new { version = Version, heroInstanceId = id });
    private static string Key(ulong accountId, ulong id)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, 0x4E30335245544952UL); // N03RETIR
        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], id);
        return accountId.ToString(CultureInfo.InvariantCulture) + "/259/" + Convert.ToHexString(bytes);
    }

    private static IEnumerable<HeroSummary> Heroes(EnterWorldResponse world) =>
        world.Heroes.SelectMany(block => block.BaselineChunk.Heroes);
}
