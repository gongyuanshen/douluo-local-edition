using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class GuildResearchService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = GuildResearchCatalog.Version;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    public static GuildResearchWorldState NewState(long at, string hash, ulong floor) => new()
        { Version = Version, ActivatedAtMs = at, ObservedAtMs = at, ActivationBeforeSha256 = hash, EconomySequenceFloor = floor };
    public static bool IsReceipt(OperationRecord operation) => operation.GuildResearchReceipt is not null || operation.ReceiptFormat == Version;
    public static bool IsActionRequest(GuildFeatureActionRequest request) => request.Kind is GuildFeatureActionKind.UpgradeResearch or GuildFeatureActionKind.LearnResearch;
    public static ulong Funds(SaveData data, ulong guildId) => data.GuildResearch is not { } state ? 0
        : Available(data,guildId,data.GuildEconomy!.NextSequence,state.Guilds.GetValueOrDefault(guildId)?.SpentFunds ?? 0,state.NextSequence,data.GuildDungeon?.NextSequence ?? 0,GuildWarIncome.Current(data),includePendingPublication:true);
    internal static ulong FundsAtCurrentExperience(SaveData data,ulong guildId,ulong experience)
    {
        if(data.GuildResearch is not {} state)return 0;
        var spent=state.Guilds.GetValueOrDefault(guildId)?.SpentFunds??0;
        var income=Income(data,guildId,data.GuildEconomy!.NextSequence,state.NextSequence,data.GuildDungeon?.NextSequence??0,GuildWarIncome.Current(data),null);
        return Math.Min(checked(income-spent),experience);
    }
    public static object[] ResearchLevels(SaveData data, ulong guildId) => (data.GuildResearch?.Guilds.GetValueOrDefault(guildId)?.Levels ?? [])
        .OrderBy(row => row.Key).Select(row => (object)new { research_id = row.Key, level = row.Value }).ToArray();
    public static object[] LearnedLevels(SaveData data, ulong id) => (data.GuildResearch?.Accounts.GetValueOrDefault(id)?.LearnedLevels ?? [])
        .OrderBy(row => row.Key).Select(row => (object)new { research_id = row.Key, level = row.Value }).ToArray();
    public static uint CapacityBonus(SaveData data, ulong guildId) => data.GuildResearch?.Guilds.GetValueOrDefault(guildId)?.Levels.GetValueOrDefault(10u) is > 0 and var level
        ? checked((uint)GuildResearchCatalog.Shared.Row(10,level).Attributes["chengyuan"]) : 0;

    public GuildFeatureActionResponse FeatureAction(ulong id, GuildFeatureActionRequest request, GuildExpectation expected)
    {
        ValidateRequest(request, expected);
        var raw = request.ToByteArray(); var key = Key(id, request.OpId); var requestHash = Hash(raw);
        return store.Commit(data =>
        {
            var state = Require(data); var account = WorldService.RequireAccount(data,id); var world = WorldService.ReadSavedWorld(account);
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (at < state.ObservedAtMs || at < data.Guilds!.ObservedAtMs || checked((ulong)at) < world.Ready.ServerTimeMs)
                throw new InvalidDataException("Guild research clock precedes a durable actual observation.");
            var guilds=new GuildService(store,clock,catalogRoot);
            if (data.Operations.TryGetValue(key, out var old))
            {
                if (!IsReceipt(old)) throw Reject(ResultCode.RequestConflict,"The234 op_id is already committed by another actual guild feature.");
                ValidateCommitted(data,key,old);
                if (old.RequestSha256 != requestHash || old.GuildResearchReceipt!.Expected != expected)
                    throw Reject(ResultCode.RequestConflict,"The research op_id is already committed with different exact parameters.");
                GuildProtocol.Require(data,id,expected);
                var replay = GuildFeatureActionResponse.Parser.ParseFrom(old.Response); replay.Replayed = true;
                var latestEntry=guilds.Entry(data,id);
                replay.JsonPayload=guilds.EconomyFeatureViewCore(data,id,expected,world,latestEntry).JsonPayload;
                replay.Grant.HeroUpserts.Clear(); replay.Grant.HeroUpserts.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.Clone()));
                rewards.Value.Reconcile(replay.Grant,world);
                replay.Grant=GuildResearchPublication.Stamp(replay.Grant,latestEntry,id,world.Formation.Baseline.CombatPower);
                return replay;
            }
            GuildProtocol.Require(data,id,expected);
            if (account.GuildResearchRuleVersion != Version) throw new InvalidDataException("The role has not explicitly activated original guild research.");
            if (world.Profile.Baseline.Role.Level < 38) throw Reject((ResultCode)29,"Original guild research requires actual player level38.");
            if (expected.GuildId == 0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.TryGetValue(id,out var member))
                throw Reject((ResultCode)34,"Research requires actual current guild membership.");
            var sequence=state.NextSequence;var before=StateHash(state);var contribution=Balance(world);
            var bound=data.GuildEconomy!.NextSequence;var dungeonBound=data.GuildDungeon?.NextSequence;var warBound=GuildWarIncome.Current(data);
            var beforeProgress=GuildService.EconomyProgress(data,expected.GuildId);
            var funds=FundsAtCurrentExperience(data,expected.GuildId,beforeProgress.Experience);
            ApplyCore(data,state,id,request,expected,(uint)member.Role,bound,contribution,dungeonBound??0,warBound,null,
                out var afterContribution,(beforeProgress.Rule.Level,funds));
            world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 57).Balance = afterContribution;
            world = GuildResearchEffects.Bind(world,GuildResearchEffects.Capture(data,id));
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            rewards.Value.Growth.ApplyFormation(world,partners,HeartMethodService.Context(account,DateTimeOffset.FromUnixTimeMilliseconds(at)));
            state.ObservedAtMs = at; state.NextSequence = checked(sequence + 1); account.ObservedWorldInteractionAtMs = checked((ulong)at); account.World = world.ToByteArray();
            var grant = new ResourceGrantCommit(); rewards.Value.Reconcile(grant,world);
            grant.HeroUpserts.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.Clone()));
            var finalEntry=guilds.Entry(data,id);
            var finalFunds=FundsAtCurrentExperience(data,expected.GuildId,finalEntry.Guild.Experience);
            grant=GuildResearchPublication.Stamp(grant,finalEntry,id,world.Formation.Baseline.CombatPower);
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse {Grant=grant,
                JsonPayload=guilds.EconomyFeatureViewCore(data,id,expected,world,finalEntry,finalFunds).JsonPayload},expected);
            var bytes = response.ToByteArray();
            var receipt = new GuildResearchReceipt(Version,GuildResearchCatalog.SourceSha256,id,234,sequence,at,expected,bound,(uint)member.Role,
                before,StateHash(state),raw,bytes,funds,finalFunds,contribution,afterContribution,dungeonBound);
            var record = new OperationRecord { ReceiptFormat = Version, GuildResearchReceipt = receipt, RequestSha256 = requestHash, Response = bytes, CommittedAtMs = at };
            data.Operations.Add(key,record); store.RegisterFinalReceipt(data,key,record); return response;
        });
    }

    private static void ValidateRequest(GuildFeatureActionRequest request, GuildExpectation expected)
    {
        if (request.OpId.Length != 16 || !IsActionRequest(request) || request.TargetId is < 1 or > 10 || request.Quantity != 1 ||
            GuildProtocol.Read(request) != expected || !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest
                { OpId = request.OpId,Kind = request.Kind,TargetId = request.TargetId,Quantity = 1 },expected)))
            throw Reject(ResultCode.BadPayload,"Guild research requires exact single-level action/skill/quantity1/16-byte op_id and canonical membership context.");
    }

    private static void Apply(SaveData data, GuildResearchWorldState state, ulong id, GuildFeatureActionRequest request,
        GuildExpectation expected, uint role, ulong bound, ulong contribution, ulong dungeonBound,ulong warBound, out ulong afterContribution) =>
        ApplyCore(data,state,id,request,expected,role,bound,contribution,dungeonBound,warBound,null,out afterContribution);

    private static void ApplyCore(SaveData data,GuildResearchWorldState state,ulong id,GuildFeatureActionRequest request,
        GuildExpectation expected,uint role,ulong bound,ulong contribution,ulong dungeonBound,ulong warBound,
        GuildService.ResearchHistory? history,out ulong afterContribution,(uint Level,ulong Funds)? knownBudget=null)
    {
        var source = GuildResearchCatalog.Shared; var currentGuild = state.Guilds.GetValueOrDefault(expected.GuildId);
        afterContribution = contribution;
        if (request.Kind == GuildFeatureActionKind.UpgradeResearch)
        {
            if (role is not (1 or 2)) throw Reject((ResultCode)40,"Only the actual guild leader or deputy may research.");
            var next = checked((currentGuild?.Levels.GetValueOrDefault(request.TargetId) ?? 0) + 1);
            if (!source.Has(request.TargetId,next)) throw Reject(ResultCode.RequestConflict,"The selected original research is already at its source maximum.");
            var row = source.Row(request.TargetId,next);
            var spent = currentGuild?.SpentFunds ?? 0;
            var budget=knownBudget??BudgetForUpgrade();
            if(budget.Level<row.MinimumGuildLevel)
                throw Reject((ResultCode)29,"The actual guild level does not meet this original research row.");
            if(budget.Funds<row.ResearchCost)
                throw Reject((ResultCode)32,"Actual post-activation/current-level guild experience is insufficient for source research without losing a level.");
            if (currentGuild is null) { currentGuild = new(); state.Guilds.Add(expected.GuildId,currentGuild); }
            currentGuild.SpentFunds = checked(spent + row.ResearchCost); currentGuild.Levels[request.TargetId] = next;

            (uint Level,ulong Funds) BudgetForUpgrade()
            {
                var progress=GuildService.ResearchProgress(data,expected.GuildId,bound,spent,state.NextSequence,dungeonBound,warBound,history);
                if(progress.Rule.Level<row.MinimumGuildLevel)
                    throw Reject((ResultCode)29,"The actual guild level does not meet this original research row.");
                var income=Income(data,expected.GuildId,bound,state.NextSequence,dungeonBound,warBound,history);
                return(progress.Rule.Level,Math.Min(checked(income-spent),progress.Experience));
            }
        }
        else
        {
            var player = state.Accounts.GetValueOrDefault(id); var next = checked((player?.LearnedLevels.GetValueOrDefault(request.TargetId) ?? 0) + 1);
            if (!source.Has(request.TargetId,next) || !source.Row(request.TargetId,next).Learnable)
                throw Reject(ResultCode.RequestConflict,"The selected source research cannot be learned further by a role.");
            var row = source.Row(request.TargetId,next);
            var researchLevel = currentGuild?.Levels.GetValueOrDefault(request.TargetId) ?? 0;
            if (researchLevel < next)
            {
                var learnedLevel = player?.LearnedLevels.GetValueOrDefault(request.TargetId) ?? 0;
                var researchName = GuildCatalog.ResearchName(request.TargetId);
                var detailJson = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    research_requirement = new
                    {
                        research_id = request.TargetId,
                        research_name = researchName,
                        research_level = researchLevel,
                        learned_level = learnedLevel,
                        required_level = next
                    }
                });
                var detailMsg = string.IsNullOrEmpty(researchName)
                    ? "请会长或副会长先研究该魂技的下一级，再消耗公会贡献学习。"
                    : researchLevel == 0
                        ? $"{researchName}尚未研究，请会长或副会长先研究到{next}级。"
                        : $"{researchName}已学习{learnedLevel}级，公会研究{researchLevel}级；请会长或副会长先研究到{next}级。";
                var payload = new GuildFeatureActionResponse { JsonPayload = ByteString.CopyFrom(detailJson) }.ToByteArray();
                throw new CommandRejectedException(ResultCode.RequestConflict, detailMsg, payload);
            }
            if (contribution < row.LearnCost) throw Reject((ResultCode)32,"Actual guild contribution57 is insufficient for this original learning row.");
            if (player is null) { player = new(); state.Accounts.Add(id,player); }
            player.LearnedLevels[request.TargetId] = next; afterContribution = checked(contribution - row.LearnCost);
        }
    }

    private static ulong Income(SaveData data,ulong guildId,ulong bound,ulong researchBound,ulong dungeonBound,ulong warBound,
        GuildService.ResearchHistory? history)
    {
        var state = Require(data); var economy = data.GuildEconomy!;
        if (bound < state.EconomySequenceFloor || bound > economy.NextSequence) throw new InvalidDataException("Research funding prefix differs from actual protected economy history.");
        var deals=GuildService.ResearchHands(data,guildId,history).Where(hand=>hand.Id>=state.EconomySequenceFloor && hand.Id<bound)
            .Aggregate(0UL,(sum,hand)=>checked(sum+hand.Experience));
        return checked(deals + GuildService.DungeonIncomeAt(data,guildId,bound,researchBound,dungeonBound,history)
            .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.Experience)) +
            GuildService.WarIncomeAt(data,guildId,bound,researchBound,dungeonBound,warBound,history)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.Experience)));
    }
    private static ulong Available(SaveData data,ulong id,ulong bound,ulong spent,ulong researchBound,ulong dungeonBound,ulong warBound,
        bool includePendingPublication=false,GuildService.ResearchHistory? history=null) =>
        Math.Min(checked(Income(data,id,bound,researchBound,dungeonBound,warBound,history)-spent),
            GuildService.ResearchProgress(data,id,bound,spent,researchBound,dungeonBound,warBound,history,includePendingPublication).Experience);
    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if (IsReceipt(operation) && (command != 234 || operation.ReceiptFormat != Version || operation.GuildResearchReceipt?.Command != 234))
            throw new InvalidDataException("Original research234 requires its complete independent protected receipt.");
    }
    public static void ValidateCommitted(SaveData data, string key, OperationRecord operation)
    {
        var r = operation.GuildResearchReceipt ?? throw new InvalidDataException("Missing actual protected guild research receipt.");
        ValidateOperationSource(operation,r.Command);
        if (r.Version != Version || r.SourceSha256 != GuildResearchCatalog.SourceSha256 || r.AccountId == 0 || r.Sequence == 0 || r.AtMs <= 0 ||
            r.Expected is null || r.Expected.GuildId == 0 || r.Expected.MembershipGeneration == 0 || r.ActorRole is < 1 or > 3 ||
            !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || r.Request is null || r.Response is null ||
            r.DungeonSequenceBound is { } dungeonBound && (dungeonBound == 0 || data.GuildDungeon is null || dungeonBound > data.GuildDungeon.NextSequence) ||
            operation.CommittedAtMs != r.AtMs || operation.RequestSha256 != Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response))
            throw new InvalidDataException("Guild research receipt lost source, exact request/response, identity, role, clock or state hashes.");
        var request = GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
        try { ValidateRequest(request,r.Expected); }
        catch (CommandRejectedException error) { throw new InvalidDataException("Committed research request violates its original canonical contract.",error); }
        var response = GuildFeatureActionResponse.Parser.ParseFrom(r.Response);
        var publication = response.Grant is null ? null : GuildResearchPublication.Read(response.Grant);
        if (key != Key(r.AccountId,request.OpId) || response.Grant is null || response.Grant.Rewards.Count != 0 || response.Replayed || response.JsonPayload.IsEmpty || GuildProtocol.Read(response) != r.Expected ||
            publication is null || publication.OwnerId != r.AccountId || publication.Expected != r.Expected ||
            response.Grant.HeroUpserts.Count == 0 || response.Grant.HeroUpserts.Select(hero => hero.HeroInstanceId).Distinct().Count() != response.Grant.HeroUpserts.Count ||
            response.Grant.HeroUpserts.Count(hero => hero.HeroInstanceId == 1 && DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId)) != 1 ||
            response.Grant.HeroUpserts.Any(hero => hero.HeroInstanceId == 0 || hero.HeroDefinitionId == 0 || hero.Level is < 1 or > 180 || hero.CombatPower != HeroCombatPower.Calculate(hero)) ||
            response.Grant.CurrencyBalances.Single(row => row.CurrencyId == 57).Balance != r.ContributionAfter ||
            !data.Accounts.Any(account => account.AccountId == r.AccountId && account.World is not null) ||
            !data.Guilds!.MembershipHistory.Any(period => period.AccountId == r.AccountId && period.GuildId == r.Expected.GuildId && period.Generation == r.Expected.MembershipGeneration &&
                period.JoinedAtMs <= r.AtMs && (period.LeftAtMs is null || period.LeftAtMs >= r.AtMs)))
            throw new InvalidDataException("Research receipt has a foreign membership/key, fabricated grant or different final wallet.");
    }

    public static void ValidateState(SaveData data)
    {
        var operations = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray(); var roles = data.Accounts.Where(account => account.World is not null).ToArray();
        if (data.GuildResearch is not { } state)
        {
            if (operations.Length != 0 || roles.Any(account => account.GuildResearchRuleVersion is not null)) throw new InvalidDataException("Research history/role activation has no original domain.");
            foreach (var account in roles) GuildResearchEffects.ValidateCurrent(data,account.AccountId);
            return;
        }
        if (state.Version != Version || state.ActivatedAtMs <= 0 || !Hex(state.ActivationBeforeSha256) || state.ObservedAtMs < state.ActivatedAtMs ||
            data.Guilds is null || data.GuildEconomy is null || state.EconomySequenceFloor == 0 || state.EconomySequenceFloor > data.GuildEconomy.NextSequence ||
            state.Guilds is null || state.Accounts is null || state.NextSequence != checked((ulong)operations.Length + 1) || roles.Any(account => account.GuildResearchRuleVersion != Version))
            throw new InvalidDataException("Research activation, economy floor, participants or independent sequence is invalid.");
        var replay = NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,state.EconomySequenceFloor);
        foreach (var (key,operation) in operations) ValidateCommitted(data,key,operation);
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? history=null;
        foreach (var (key,operation) in operations.OrderBy(pair => pair.Value.GuildResearchReceipt!.Sequence))
        {
            var r = operation.GuildResearchReceipt!;
            if (r.Sequence != replay.NextSequence || r.AtMs < replay.ObservedAtMs || r.BeforeStateSha256 != StateHash(replay))
                throw new InvalidDataException("Research lost its contiguous independent protected state transition chain.");
            var old = replay.Guilds.GetValueOrDefault(r.Expected.GuildId)?.SpentFunds ?? 0;
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            history??=new(data);
            if (r.FundsBefore != Available(data,r.Expected.GuildId,r.EconomyNextSequence,old,replay.NextSequence,r.DungeonSequenceBound ?? 0,warBound,history:history))
                throw new InvalidDataException("Research funds exceed the exact post-activation Deal prefix or current-level experience after actual source spend.");
            try { ApplyCore(data,replay,r.AccountId,GuildFeatureActionRequest.Parser.ParseFrom(r.Request),r.Expected,r.ActorRole,r.EconomyNextSequence,r.ContributionBefore,r.DungeonSequenceBound ?? 0,warBound,history,out var balance);
                if (balance != r.ContributionAfter) throw new InvalidDataException("Research learning changed its original contribution debit."); }
            catch (CommandRejectedException error) { throw new InvalidDataException("Committed research violates original source eligibility or costs.",error); }
            if (r.FundsAfter != Available(data,r.Expected.GuildId,r.EconomyNextSequence,replay.Guilds.GetValueOrDefault(r.Expected.GuildId)?.SpentFunds ?? 0,replay.NextSequence,r.DungeonSequenceBound ?? 0,warBound,history:history))
                throw new InvalidDataException("Research funds changed their exact source-cost arithmetic.");
            replay.ObservedAtMs = r.AtMs; replay.NextSequence = checked(r.Sequence + 1);
            if (r.AfterStateSha256 != StateHash(replay)) throw new InvalidDataException("Research protected after-state differs from actual original level/spend/learning transition.");
        }
        if (StateHash(replay) != StateHash(state)) throw new InvalidDataException("Research current state differs from its exact protected transitions.");
        foreach (var id in state.Guilds.Keys) { if (!data.Guilds.Guilds.ContainsKey(id)) throw new InvalidDataException("Research references an absent original guild."); _ = Funds(data,id); }
        if (state.Accounts.Keys.Any(id => !roles.Any(account => account.AccountId == id))) throw new InvalidDataException("Research learning references an absent actual role.");
        foreach (var account in roles) GuildResearchEffects.ValidateCurrent(data,account.AccountId);
    }
    public void ValidateSourceReceipts(SaveData data) { _ = GuildResearchCatalog.Shared; ValidateState(data); }
    private static GuildResearchWorldState Require(SaveData data) => data.GuildResearch is { Version: Version } state ? state
        : throw Reject(ResultCode.UnsupportedCommand,"Original guild research requires explicit backed-up --activate-guild-research.");
    private static ulong Balance(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 57).Balance;
    private static string Key(ulong id, ByteString op) => $"{id}/234/{Convert.ToHexString(op.Span)}";
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string StateHash(GuildResearchWorldState state) => Hash(JsonSerializer.SerializeToUtf8Bytes(state));
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static CommandRejectedException Reject(ResultCode code,string message) => new(code,message);
}
