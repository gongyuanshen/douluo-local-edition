using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SignInService
{
    private ExecuteActivityActionResponse ExecuteAdvanced(ulong accountId, ExecuteActivityActionRequest request) => _store.Commit(data =>
    {
        const string retired = "本地已下线豪华签到的日常积分领取方式，保留历史奖励。";
        if (data.SignInAdvancedActivation is null || request.RuleId.Length == 0)
            throw Reject(ResultCode.UnsupportedCommand, retired);
        SignInAdvancedProtocol.ReadQuote(request);
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        if (!data.Operations.TryGetValue(key, out var saved))
            throw Reject(ResultCode.UnsupportedCommand, retired);
        if (saved.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()))
            throw Reject(ResultCode.RequestConflict, "签到操作编号已用于其他请求。");
        SignInAdvancedMigration.ValidateOperation(saved, key, (ushort)CommandId.ExecuteActivityAction);
        if (saved.ReceiptFormat != SignInAdvancedMigration.ClaimFormat)
            throw new InvalidDataException("Advanced sign-in replay has no authenticated advanced receipt.");

        var account = RequireAccount(data, accountId);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var now = _clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        account.SignInState ??= new SignInProgress();
        var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
        _rewards.Reconcile(replay.Grant, world);
        replay.SignIn = BuildDetail(data, account, world, account.SignInState, now);
        replay.Replayed = true;
        RefreshHome(world, account.SignInState, now);
        account.World = world.ToByteArray();
        return replay;
    });

    private SignInDetail ProjectAdvanced(AccountRecord account, SignInDetail detail, uint today)
    {
        var progress = account.AdvancedSignInState;
        if (progress is not null && progress.LastClaimBusinessDay > today)
            throw new InvalidDataException("Advanced sign-in contains a claim after the current UTC+8 business day.");
        var claimedToday = progress?.LastClaimBusinessDay == today;
        var claims = progress?.TotalClaims ?? 0;
        var (group, currentDay) = AdvancedPosition(claimedToday ? claims - 1 : claims);
        var lastClaimedDay = claimedToday ? currentDay : currentDay - 1;
        detail.AdvancedRewardSet = group;
        detail.AdvancedCurrentDay = currentDay;
        detail.AdvancedDays.Add(_catalog.Groups[(int)group - 1].Days.Select(day => new SignInAdvancedDay
        {
            Day = day.Day,
            State = day.Day <= lastClaimedDay ? 2u : 0u,
            Rewards = { day.PremiumRewards.Select(reward => reward.Configured()) }
        }));
        return detail;
    }

    internal static (uint RewardSet, uint Day) AdvancedPosition(uint claimed) => (claimed / 30 % 2 + 1, claimed % 30 + 1);

    public static void ValidateAdvancedSourceReceipts(SaveData data, string catalogRoot)
    {
        if (data.SignInAdvancedActivation is null) return;
        var catalog = new SignInCatalog(catalogRoot);
        var qualifier = new TaskCatalog(catalogRoot).Rules[SignInAdvancedMigration.QualificationBox];
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.ReceiptFormat == SignInAdvancedMigration.QualifierFormat)
            {
                var claim = ClaimTaskRewardResponse.Parser.ParseFrom(operation.Response);
                var box = claim.View.ScoreBoxes.Single(row => row.Definition.DefinitionId == SignInAdvancedMigration.QualificationBox);
                var actual = claim.Grant.Rewards.Select(row => (row.RewardType, row.DefinitionId, row.Quantity));
                if (!box.Definition.Equals(qualifier.Definition) || !qualifier.RewardTiers.Any(tier =>
                    tier.Rewards.Select(row => (row.RewardType, row.DefinitionId, row.Quantity)).SequenceEqual(actual)))
                    throw new InvalidDataException($"Advanced sign-in qualification {key} differs from the exact task1001 definition or grant tier.");
                continue;
            }
            if (operation.SignInAdvancedClaim is not { } fact) continue;
            var source = catalog.Groups[(int)fact.RewardSet - 1].Days;
            var rewards = source[(int)fact.Day - 1].PremiumRewards;
            var result = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (!result.Grant.Rewards.SequenceEqual(rewards.Select(row => row.Summary())) || fact.BeforeBalances.Length != rewards.Count ||
                !result.SignIn.AdvancedDays.SequenceEqual(source.Select(row => new SignInAdvancedDay
                    { Day = row.Day, State = row.Day <= fact.Day ? 2u : 0u, Rewards = { row.PremiumRewards.Select(reward => reward.Configured()) } })))
                throw new InvalidDataException($"Advanced sign-in claim {key} differs from its exact published reward row.");
            for (var index = 0; index < rewards.Count; index++)
            {
                var reward = rewards[index];
                var after = reward.RewardType == 4
                    ? result.Grant.ItemStacks.Single(stack => stack.ItemId == reward.DefinitionId).Quantity
                    : result.Grant.CurrencyBalances.Single(wallet => wallet.CurrencyId == reward.CurrencyId).Balance;
                if (after != checked(fact.BeforeBalances[index] + reward.Quantity))
                    throw new InvalidDataException($"Advanced sign-in claim {key} did not grant the exact source balance delta.");
            }
        }
    }
}
