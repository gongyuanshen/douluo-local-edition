using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private JsonElement Rule(string id) => catalog.Rules.GetProperty("historicalCandidateRulesNotRuntimeDispatch").EnumerateArray()
        .Single(row => row.GetProperty("id").GetString() == id).GetProperty("candidate");
    private JsonElement Style(uint id) => Rule("B02").GetProperty("styles").EnumerateArray().Single(row => ForbiddenCatalog.U(row, "id") == id);
    private static ulong DurationMs(uint timeType) => checked(timeType * 4uL * 60 * 60 * 1000);
    private static ForbiddenPatrolLandProgress PatrolLand(ForbiddenAccountState progress, uint id) => progress.PatrolLands.Single(row => row.LandId == id);
    private static ForbiddenBusinessBinding LandBinding(ulong accountId, ForbiddenPatrolLandProgress land) =>
        new(ForbiddenCatalog.ManifestSha256, accountId, 0, land.Epoch, 0, land.Job?.JobId ?? 0,
            land.Job?.Treasure is { Consumed: false } treasure ? treasure.TreasureId : 0, 0, land.LandId, 0, (uint?)land.Job?.Phase ?? 0);

    private void StartPatrol(AccountRecord account, EnterWorldResponse world, StartForbiddenLandPatrol request)
    {
        var progress = account.Forbidden!;
        if (world.Profile.Baseline.Role.Level < 32)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Actual patrol jobs open at source level32.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        var partners = growth.Partners;
        foreach (var entry in request.Plan.OrderBy(row => row.LandId))
        {
            var land = PatrolLand(progress, entry.LandId); var visible = world.ForbiddenLand.Baseline.PatrolLands.Single(row => row.LandId == entry.LandId);
            if (land.Job is not null || !visible.Conquered || ForbiddenProtocol.ExpectedBinding(entry) != LandBinding(account.AccountId, land))
                throw new CommandRejectedException(ResultCode.RequestConflict, "A patrol plan requires its actual conquered idle land and current issued epoch.");
            var hero = heroes.SingleOrDefault(row => row.HeroInstanceId == entry.PartnerInstanceId)
                ?? throw new CommandRejectedException(ResultCode.BadPayload, "The patrol partner is not actually owned.");
            if (hero.HeroInstanceId == 1 || !partners.Definitions.Any(row => row.Id == hero.HeroDefinitionId))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Patrol requires an actual ordinary battle partner, never protagonist or EXP material.");
            var definition = partners.ByDefinition(hero.HeroDefinitionId);
            if (definition.Color < 4 || definition.ExperienceType != 0 || definition.FragmentId == 0)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Patrol requires source color4+ nonEXP partner and its real source fragment.");
            ForbiddenPatrolService.RequirePartnerUnoccupied(account, hero.HeroInstanceId);
            var style = Style(entry.PatrolType);
            if (world.Profile.Baseline.VipLevel < ForbiddenCatalog.U(style, "vip"))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "The actual source VIP patrol-style gate is not met.");
            var fee = style.GetProperty("costsByTimeType")[checked((int)entry.TimeType - 1)];
            var currency = ForbiddenCatalog.U(fee, "type") == 8 ? 8u : 3u;
            var cost = fee.GetProperty("quantity").GetUInt64();
            var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == currency);
            if (balance.Balance < cost) throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "The exact patrol plan fee exceeds the actual wallet.");
            balance.Balance -= cost;
            var started = clock.GetUtcNow().ToUnixTimeMilliseconds();
            land.Job = new() { JobId = progress.NextJobId, LandId = entry.LandId, PartnerInstanceId = hero.HeroInstanceId,
                PartnerDefinitionId = hero.HeroDefinitionId, PartnerFragmentId = definition.FragmentId, PatrolType = entry.PatrolType,
                TimeType = entry.TimeType, FrozenSkillLevel = land.SkillLevel, StartedAtMs = started,
                ReadyAtMs = checked(started + (long)DurationMs(entry.TimeType)), AccountedThroughMs = started,
                MaterializedIntervals = 0, Phase = ForbiddenPatrolPhase.Running, Events = [], PendingRewards = [], NextTreasureId = 1 };
            progress.NextJobId = checked(progress.NextJobId + 1); land.Epoch = checked(land.Epoch + 1);
        }
        ResourceRecovery.AfterMutation(world);
    }

    private static void ProjectPatrol(AccountRecord account, ForbiddenLandState state)
    {
        state.PatrolTotalHours = checked((uint)(account.Forbidden!.WorkedMilliseconds / 3600000));
        foreach (var land in account.Forbidden.PatrolLands)
        {
            var old = state.PatrolLands.Single(row => row.LandId == land.LandId);
            var view = new ForbiddenLandPatrolLandState { LandId = land.LandId, Opened = old.Opened, Conquered = old.Conquered, SkillLevel = land.SkillLevel };
            if (land.Job is { } job)
            {
                view.PartnerInstanceId = job.PartnerInstanceId; view.PartnerDefinitionId = job.PartnerDefinitionId;
                view.PatrolType = job.PatrolType; view.TimeType = job.TimeType;
                view.StartedAtMs = checked((ulong)job.StartedAtMs); view.ReadyAtMs = checked((ulong)job.ReadyAtMs);
                view.Events.Add(job.Events.Select(row => row.Clone())); view.PendingRewards.Add(job.PendingRewards.Select(row => row.Clone()));
            }
            state.PatrolLands[state.PatrolLands.IndexOf(old)] = ForbiddenProtocol.WithBinding(view, LandBinding(account.AccountId, land));
        }
    }
}
