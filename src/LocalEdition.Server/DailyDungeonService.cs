using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DailyDungeonReceipt(ulong AccountId, uint StageId, uint BusinessDay, long AtMs, byte[] Request,
    byte[] BeforeWorld, byte[] BeforePartners, SoulCoreBattleRoleInputs RoleInputs, HeartMethodProgress? HeartBefore,
    SoulCoreProgress? CoreBefore, TitleState? TitlesBefore, DressState? DressBefore, DungeonBattleRandomDraw[] RandomDraws,
    string ActorSha256, string AfterWorldSha256, string AfterPartnersSha256, ulong? NextSoulBoneInstanceId, bool Won);

internal sealed class DailyDungeonService(LocalStore store, TimeProvider clock, DungeonCatalog dungeons, DungeonService battle, Func<int, int> draw)
{
    private readonly AcquisitionRewards _rewards = new(dungeons.CatalogRoot);
    private DailyDungeonCatalog? _catalog;
    private DailyDungeonCatalog Catalog => LazyInitializer.EnsureInitialized(ref _catalog, () => new DailyDungeonCatalog(dungeons, _rewards));
    private const ushort Command = 33;

    internal GetDungeonChapterViewResponse View(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var account = RequireActive(data, accountId);
        var world = WorldService.ReadSavedWorld(account);
        var now = ReadClock(data, account, world, clock.GetUtcNow());
        var progress = BuildChapter(History(data, accountId), Day(now));
        var response = new GetDungeonChapterViewResponse
        {
            ChapterId = DailyDungeonCatalog.ChapterId,
            StageProgress = { world.StageProgress.Select(block => block.Clone()) },
            RewardPreviews = { Catalog.Stages.Values.Select(stage => new DungeonStageRewardPreview
            {
                StageId = stage.Id, DailyGroupId = stage.Group.Id, DailyLevelLimit = stage.Level, DailyBattlePower = stage.Power,
                DailyDescription = stage.Group.Description, DailyDialog = stage.Group.Dialog, DailyIconRes = stage.Group.Icon,
                DailyShowPartnerId = stage.Group.ActorId, DailyOpenWeekDays = { stage.Group.Weekdays },
                DailyRewards = { DailyDungeonCatalog.Summary(stage.Reward) }, DailyChallengeLimit = 1
            }) }
        };
        response.StageProgress[0].BaselineChunk.Chapters.Add(progress);
        return response;
    });

    internal BattleResult Start(ulong accountId, StartDungeonBattleRequest request)
    {
        if (request.OpId.Length != 16 || !request.Equals(new StartDungeonBattleRequest { OpId = request.OpId, StageId = request.StageId }))
            throw Reject(ResultCode.BadPayload, "Daily Type3 battle requires an exact stage and 16-byte operation identity.");
        var key = Key(accountId, request.OpId);
        var requestBytes = request.ToByteArray();
        var requestHash = FormationReceiptPolicy.Hash(requestBytes);
        SaveData? published = null;
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior))
            {
                // ResolveOrCommit keeps this verified root and the fresh draft under the same store gate.
                published = data;
                return null;
            }
            if (!IsReceipt(prior) || prior.RequestSha256 != requestHash)
                throw Reject(ResultCode.RequestConflict, "Dungeon operation ID already belongs to another request.");
            var account = RequireActive(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            var replayed = BattleResult.Parser.ParseFrom(prior.Response);
            var commit = DungeonBattleCommit.Parser.ParseFrom(replayed.StateOps);
            commit.Replayed = true;
            Reconcile(commit, world, BuildChapter(History(data, accountId), Day(now)));
            replayed.StateOps = commit.ToByteString();
            return replayed;
        }, data =>
        {
            var account = RequireActive(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            var chapter = BuildChapter(History(data, accountId), Day(now));
            var stage = Catalog.Stages[request.StageId];
            RequireEligible(stage, world, now, chapter);
            ResourceRecovery.Settle(world, now);
            TitleService.RefreshWorld(data, account, world, now);
            world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, accountId));
            var beforeWorld = world.ToByteArray();
            var beforePartners = account.PartnerState!.ToArray();
            var roleInputs = SoulCoreBattleRoleInputs.Capture(data, account);
            var (reply, randomDraws, actorSha, won) = Play(data, account, world, stage, chapter, now, BattleId(accountId, request.OpId), null, null,
                published ?? throw new InvalidOperationException("A fresh daily battle has no owning published root."));
            account.World = world.ToByteArray();
            var receipt = new DailyDungeonReceipt(accountId, stage.Id, chapter.AttemptBusinessDay, now.ToUnixTimeMilliseconds(), requestBytes,
                beforeWorld, beforePartners, roleInputs, account.HeartMethods, account.SoulCore, account.Titles, account.DressState, randomDraws, actorSha,
                FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!), account.NextSoulBoneInstanceId, won);
            var record = new OperationRecord
            {
                ReceiptFormat = DailyDungeonCatalog.Version, RequestSha256 = requestHash, CommittedAtMs = receipt.AtMs,
                Response = reply.ToByteArray(), DailyDungeonReceipt = receipt
            };
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return reply;
        });
    }

    private (BattleResult Reply, DungeonBattleRandomDraw[] Draws, string Actors, bool Won) Play(SaveData data, AccountRecord account,
        EnterWorldResponse world, DailyDungeonStage stage, ChapterStageProgress chapter, DateTimeOffset now, ulong battleId,
        DungeonBattleRandomDraw[]? replay, SoulCoreBattleRoleInputs.HistorySelection? history, SaveData? published = null)
    {
        var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5);
        if (stamina.Balance < stage.Stamina)
            throw Reject(ResultCode.DungeonStaminaNotEnough, $"日常副本需要 {stage.Stamina} 体力。");
        var players = published is null
            ? battle.PrepareCurrentBattlePlayers(data, account, world, now, history)
            : battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world, now,
                ActivityReceiptReadIndex.PublishedEquipmentKeys(published, account.AccountId));
        stamina.Balance -= stage.Stamina;
        var cursor = 0;
        int Draw(int upper)
        {
            if (replay is null) return draw(upper);
            if (cursor >= replay.Length || replay[cursor].UpperBound != upper)
                throw new InvalidDataException("Daily Type3 replay RNG call order or bound differs from the actual battle.");
            return replay[cursor++].Value;
        }
        var scenario = new BattleScenario(stage.Id, DailyDungeonCatalog.Version) { BattleType = 3 };
        var run = DungeonBattleSimulation.Simulate(battleId, scenario, players.Concat(stage.Enemies).ToArray(), Draw);
        if (replay is not null && cursor != replay.Length)
            throw new InvalidDataException("Daily Type3 replay has extra RNG evidence.");
        var won = run.Script.Completion == BattleCompletionReason.Victory;
        var commit = new DungeonBattleCommit { ChapterId = DailyDungeonCatalog.ChapterId, StageType = 3, PassedStarMask = run.Script.PassedStarMask };
        if (won)
        {
            chapter.Checkpoints.Single(row => row.StageId == stage.Id).UsedCount = 1;
            var grant = _rewards.Grant(account, world, now, [stage.Reward]);
            commit.Rewards.Add(DailyDungeonCatalog.Summary(stage.Reward));
            commit.SoulBoneUpserts.Add(grant.SoulBoneUpserts);
        }
        else ResourceRecovery.AfterMutation(world);
        Reconcile(commit, world, chapter);

        var rawScript = run.Script.ToByteArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, true)) gzip.Write(rawScript);
        var reply = new BattleResult
        {
            BattleId = battleId, Compression = BattleScriptCompression.Gzip, FrozenScript = ByteString.CopyFrom(compressed.ToArray()),
            FrozenScriptUncompressedSize = checked((uint)rawScript.Length), FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(rawScript)),
            StateOps = commit.ToByteString(),
            Settlement = new BattleSettlement
            {
                Completion = run.Script.Completion, Rounds = run.Script.Rounds, Damage = run.Script.Events.Last().Completed.TotalFriendDamage,
                Rewards = { commit.Rewards.Select(row => new BattleSettlementReward
                { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }) }
            }
        };
        return (reply, run.RandomDraws.ToArray(), FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(run.Actors)), won);
    }

    private void Reconcile(DungeonBattleCommit commit, EnterWorldResponse world, ChapterStageProgress chapter)
    {
        commit.ChapterProgress = chapter;
        commit.CurrencyBalances.Clear();
        commit.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => new CurrencyBalanceSet { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        commit.ItemStacks.Clear();
        if (commit.Rewards.SingleOrDefault() is { RewardType: 4 } item)
        {
            var quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item.DefinitionId)?.Quantity ?? 0;
            commit.ItemStacks.Add(new ItemStack { ItemId = item.DefinitionId, Quantity = quantity });
        }
        if (commit.SoulBoneUpserts.Count != 0)
        {
            var bones = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToDictionary(row => row.SoulBoneInstanceId);
            for (var index = 0; index < commit.SoulBoneUpserts.Count; index++)
            {
                var before = commit.SoulBoneUpserts[index];
                if (!bones.TryGetValue(before.SoulBoneInstanceId, out var bone) || bone.SoulBoneDefinitionId != before.SoulBoneDefinitionId)
                    throw Reject(ResultCode.RequestConflict, "日常副本奖励已领取，魂骨已消耗或改变，请重新登录同步。");
                commit.SoulBoneUpserts[index] = bone.Clone();
            }
        }
        commit.PlayerLevel = world.Profile.Baseline.Role.Level;
        commit.ExperienceBalance = world.Profile.Baseline.Experience;
        commit.RequiredExperience = commit.PlayerLevel == 180 ? 0 : dungeons.Experience.Levels.Single(row => row.Level == commit.PlayerLevel + 1).EffectiveExperience;
        commit.StaminaBalance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5).Balance;
        commit.FormationCombatPower = world.Formation.Baseline.CombatPower;
        commit.ProtagonistUpsert = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1).Clone();
    }

    private static void RequireEligible(DailyDungeonStage stage, EnterWorldResponse world, DateTimeOffset now, ChapterStageProgress chapter)
    {
        var weekday = now.DayOfWeek == DayOfWeek.Sunday ? 7u : (uint)now.DayOfWeek;
        if (!stage.Group.Weekdays.Contains(weekday) || world.Profile.Baseline.Role.Level < stage.Level)
            throw Reject(ResultCode.DungeonStageLocked, "日常副本当前日期或角色等级尚未达到开放条件。");
        if (chapter.Checkpoints.Any(row => row.StageId / 100 % 10 == stage.Group.Id && row.UsedCount != 0))
            throw Reject(ResultCode.DungeonDailyLimit, "该组日常副本今天已获胜。");
    }

    private ChapterStageProgress BuildChapter(IEnumerable<DailyDungeonReceipt> history, uint day)
    {
        var wins = history.Where(row => row.Won && row.BusinessDay == day).Select(row => row.StageId).ToHashSet();
        return new ChapterStageProgress
        {
            ChapterId = DailyDungeonCatalog.ChapterId, AttemptBusinessDay = day,
            Checkpoints = { Catalog.Stages.Keys.Select(stage => new CheckpointStageProgress { StageId = stage, UsedCount = wins.Contains(stage) ? 1u : 0u }) }
        };
    }

    private static IEnumerable<DailyDungeonReceipt> History(SaveData data, ulong owner) =>
        data.FormationReceiptAudit!.CurrentReceipts.Where(entry => entry.AccountId == owner && entry.Command == Command)
            .Select(entry => data.Operations[entry.OperationKey].DailyDungeonReceipt).OfType<DailyDungeonReceipt>();

    private static AccountRecord RequireActive(SaveData data, ulong owner)
    {
        if (data.DailyDungeon is null) throw Reject(ResultCode.UnsupportedCommand, "Daily Type3 has not been explicitly activated.");
        return WorldService.RequireAccount(data, owner);
    }

    private static DateTimeOffset ReadClock(SaveData data, AccountRecord owner, EnterWorldResponse world, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (at < data.DailyDungeon!.AtMs || (ulong)at < world.Ready.ServerTimeMs || (ulong)at < owner.ObservedWorldInteractionAtMs)
            throw new InvalidDataException("Daily Type3 clock moved behind its actual activation or world.");
        return now.ToOffset(TimeSpan.FromHours(8));
    }

    private static uint Day(DateTimeOffset now) => checked((uint)(now.Year * 10000 + now.Month * 100 + now.Day));
    private static string Key(ulong owner, ByteString id) => owner.ToString(CultureInfo.InvariantCulture) + "/33/" + Convert.ToHexString(id.Span);
    private static CommandRejectedException Reject(ResultCode result, string message) => new(result, message);

    private static ulong BattleId(ulong owner, ByteString id)
    {
        Span<byte> bytes = stackalloc byte[26];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, owner);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..], Command);
        id.Span.CopyTo(bytes[10..]);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
        return value != 0 ? value : throw new InvalidDataException("Daily Type3 operation produced a zero battle identity.");
    }

    internal static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == DailyDungeonCatalog.Version || record.DailyDungeonReceipt is not null;

    internal static void ValidateOperationSource(string key, OperationRecord operation, ushort command)
    {
        if (command != Command || operation.ReceiptFormat != DailyDungeonCatalog.Version || operation.DailyDungeonReceipt is not { } receipt ||
            receipt.AccountId == 0 || receipt.AtMs <= 0 || receipt.AtMs != operation.CommittedAtMs || !DailyDungeonCatalog.IsStage(receipt.StageId) ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request))
            throw new InvalidDataException("Daily Type3 receipt has conflicting command, time, source or operation hash.");
        var request = StartDungeonBattleRequest.Parser.ParseFrom(receipt.Request);
        if (request.OpId.Length != 16 || Key(receipt.AccountId, request.OpId) != key ||
            !request.Equals(new StartDungeonBattleRequest { OpId = request.OpId, StageId = receipt.StageId }))
            throw new InvalidDataException("Daily Type3 receipt does not bind its exact original request and owner.");
        var canonical = new OperationRecord
        {
            ReceiptFormat = operation.ReceiptFormat, RequestSha256 = operation.RequestSha256, CommittedAtMs = receipt.AtMs,
            Response = operation.Response, DailyDungeonReceipt = receipt, GuildWarIncomePrefix = operation.GuildWarIncomePrefix
        };
        if (FormationReceiptPolicy.RecordHash(canonical) != FormationReceiptPolicy.RecordHash(operation))
            throw new InvalidDataException("Daily Type3 receipt carries unrelated operation metadata.");
    }

    internal void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        DailyDungeonMigration.Validate(data);
        if (data.DailyDungeon is not { } activation) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        _ = Catalog;
        var history = new Dictionary<ulong, List<DailyDungeonReceipt>>();
        var audit = data.FormationReceiptAudit!;
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var operation = data.Operations[entry.OperationKey];
            if (!IsReceipt(operation)) continue;
            ValidateOperationSource(entry.OperationKey, operation, entry.Command);
            var receipt = operation.DailyDungeonReceipt!;
            if (!history.TryGetValue(receipt.AccountId, out var prior)) history.Add(receipt.AccountId, prior = []);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs).ToOffset(TimeSpan.FromHours(8));
            if (index < activation.PriorCount || receipt.AtMs < activation.AtMs || receipt.BusinessDay != Day(now) ||
                prior.LastOrDefault() is { } previous && previous.AtMs > receipt.AtMs)
                throw new InvalidDataException("Daily Type3 receipt precedes its activation or actual business day/order.");
            var owner = WorldService.RequireAccount(data, receipt.AccountId);
            var account = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(owner))!;
            account.World = receipt.BeforeWorld.ToArray();
            account.PartnerState = receipt.BeforePartners.ToArray();
            account.HeartMethods = receipt.HeartBefore;
            account.SoulCore = receipt.CoreBefore;
            account.Titles = receipt.TitlesBefore;
            account.DressState = receipt.DressBefore;
            var roleInputs = JsonSerializer.Deserialize<SoulCoreBattleRoleInputs>(JsonSerializer.SerializeToUtf8Bytes(receipt.RoleInputs))!;
            var paidHistory = roleInputs.Restore(account, data, entry.OperationKey);
            var world = WorldService.ReadSavedWorld(account);
            if (world.Ready.ServerTimeMs != (ulong)receipt.AtMs)
                throw new InvalidDataException("Daily Type3 source world recovery time differs from its accepted clock.");
            var stage = Catalog.Stages[receipt.StageId];
            var chapter = BuildChapter(prior, receipt.BusinessDay);
            RequireEligible(stage, world, now, chapter);
            var request = StartDungeonBattleRequest.Parser.ParseFrom(receipt.Request);
            var actual = Play(data, account, world, stage, chapter, now, BattleId(receipt.AccountId, request.OpId), receipt.RandomDraws, paidHistory);
            if (actual.Won != receipt.Won || actual.Actors != receipt.ActorSha256 || !actual.Reply.ToByteArray().SequenceEqual(operation.Response) ||
                FormationReceiptPolicy.Hash(world.ToByteArray()) != receipt.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!) != receipt.AfterPartnersSha256 || account.NextSoulBoneInstanceId != receipt.NextSoulBoneInstanceId)
                throw new InvalidDataException("Daily Type3 actual actor, battle, resource or progression source replay differs.");
            prior.Add(receipt);
        }
    }
}

