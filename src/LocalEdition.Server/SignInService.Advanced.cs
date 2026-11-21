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
        if (data.SignInAdvancedActivation is null)
            throw Reject(ResultCode.UnsupportedCommand, "豪华签到资格尚未启用。");
        var quotedDay = SignInAdvancedProtocol.ReadQuote(request);
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        var account = RequireAccount(data, accountId);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var now = _clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        account.SignInState ??= new SignInProgress();
        if (data.Operations.TryGetValue(key, out var saved))
        {
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "签到操作编号已用于其他请求。");
            SignInAdvancedMigration.ValidateOperation(saved, key, (ushort)CommandId.ExecuteActivityAction);
            if (saved.ReceiptFormat != SignInAdvancedMigration.ClaimFormat)
                throw new InvalidDataException("Advanced sign-in replay has no authenticated advanced receipt.");
            var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
            _rewards.Reconcile(replay.Grant, world);
            replay.SignIn = BuildDetail(data, account, world, account.SignInState, now);
            replay.Replayed = true;
            RefreshHome(world, account.SignInState, now);
            account.World = world.ToByteArray();
            return replay;
        }

        var today = BusinessDay(now);
        if (quotedDay != today) throw Reject(ResultCode.RequestConflict, "豪华签到日期已变，请重新打开签到页面。");
        var progress = account.AdvancedSignInState ?? new SignInProgress();
        if (progress.LastClaimBusinessDay > today || now.ToUnixTimeMilliseconds() < data.SignInAdvancedActivation.AtMs)
            throw new InvalidDataException("Advanced sign-in clock predates the role's signed claim or activation.");
        if (progress.LastClaimBusinessDay == today) throw Reject(ResultCode.ActivityUnavailable, "今日豪华签到奖励已领取。");
        var (group, day) = AdvancedPosition(progress.TotalClaims);
        if (request.TargetType != day) throw Reject(ResultCode.RequestConflict, "豪华签到奖励行已变，请重新打开签到页面。");
        var qualifier = Qualification(data, accountId, today) ??
            throw Reject(ResultCode.ActivityUnavailable, "领取当日的30分日常积分宝箱后可领取豪华签到奖励。");
        var rewards = _catalog.Groups[(int)group - 1].Days[(int)day - 1].PremiumRewards;
        var balances = rewards.Select(reward => reward.RewardType == 4
            ? world.Inventory.Baseline.Items.SingleOrDefault(stack => stack.ItemId == reward.DefinitionId)?.Quantity ?? 0
            : world.Wallet.Baseline.Currencies.SingleOrDefault(wallet => wallet.CurrencyId == reward.CurrencyId)?.Balance ?? 0).ToArray();
        var grant = _rewards.Grant(account, world, now, rewards.Select(reward => reward.Summary()));
        progress.TotalClaims = checked(progress.TotalClaims + 1);
        progress.LastClaimBusinessDay = today;
        account.AdvancedSignInState = progress;
        var result = new ExecuteActivityActionResponse
        {
            OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId, ActionKind = request.ActionKind,
            ActionId = 1, TargetType = day, ActionCount = 1, RuleId = request.RuleId, Grant = grant,
            SignIn = BuildDetail(data, account, world, account.SignInState, now)
        };
        RefreshHome(world, account.SignInState, now);
        account.World = world.ToByteArray();
        var operation = new OperationRecord
        {
            RequestSha256 = hash, Response = result.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
            ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
            SignInRuleVersion = SignInCatalog.Version, SignInSourceSha256 = SignInCatalog.ManifestSha256,
            ReceiptFormat = SignInAdvancedMigration.ClaimFormat,
            SignInAdvancedClaim = new(qualifier, FormationReceiptPolicy.RecordHash(data.Operations[qualifier]), today, group, day, balances)
        };
        data.Operations.Add(key, operation);
        FormationReceiptPolicy.AddCurrent(data, key, operation);
        return result;
    });

    private SignInDetail ProjectAdvanced(SaveData data, AccountRecord account, SignInDetail detail, uint today)
    {
        var progress = account.AdvancedSignInState;
        if (progress is not null && progress.LastClaimBusinessDay > today)
            throw new InvalidDataException("Advanced sign-in contains a claim after the current UTC+8 business day.");
        var claimedToday = progress?.LastClaimBusinessDay == today;
        var claims = progress?.TotalClaims ?? 0;
        var (group, currentDay) = AdvancedPosition(claimedToday ? claims - 1 : claims);
        var lastClaimedDay = claimedToday ? currentDay : currentDay - 1;
        var eligible = !claimedToday && Qualification(data, account.AccountId, today) is not null;
        detail.AdvancedRewardSet = group;
        detail.AdvancedCurrentDay = currentDay;
        detail.AdvancedDays.Add(_catalog.Groups[(int)group - 1].Days.Select(day => new SignInAdvancedDay
        {
            Day = day.Day,
            State = day.Day <= lastClaimedDay ? 2u : day.Day == currentDay && eligible ? 1u : 0u,
            Rewards = { day.PremiumRewards.Select(reward => reward.Configured()) }
        }));
        return SignInAdvancedProtocol.BindVersion(detail);
    }

    internal static (uint RewardSet, uint Day) AdvancedPosition(uint claimed) => (claimed / 30 % 2 + 1, claimed % 30 + 1);

    private static string? Qualification(SaveData data, ulong accountId, uint businessDay)
    {
        var activation = data.SignInAdvancedActivation!;
        var receipts = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = receipts.Length - 1; index >= activation.BeforeAuditCount; index--)
        {
            var entry = receipts[index];
            if (entry.AccountId != accountId || entry.Command != (ushort)CommandId.ClaimTaskReward) continue;
            var operation = data.Operations[entry.OperationKey];
            if (operation.ReceiptFormat != SignInAdvancedMigration.QualifierFormat) continue;
            var day = BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs));
            if (day < businessDay) return null;
            if (day > businessDay) throw new InvalidDataException("Advanced sign-in clock predates the role's signed qualification.");
            return entry.OperationKey;
        }
        return null;
    }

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
