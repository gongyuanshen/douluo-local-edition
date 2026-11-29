using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildBossService
{
    private static bool Hex(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);
    private static bool Same<T>(T left,T right)=>JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if((IsReceipt(operation) || command is 166 or 167) && (command is not (166 or 167) || operation.ReceiptFormat!=Version || operation.GuildBossReceipt?.Command!=command))throw new InvalidDataException("Boss166/167 requires its complete protected source receipt.");
    }
    private static (GuildBossState State,ResourceGrantCommit Grant,bool Replayed) Response(GuildBossReceipt r)
    {
        if(r.Command==166){var response=GuildBossMutationResponse.Parser.ParseFrom(r.Response);if(GuildProtocol.Read(response)!=r.Expected)throw new InvalidDataException("Boss166 response belongs to another membership.");return(response.State,response.Grant,response.Replayed);}
        var battle=BattleResult.Parser.ParseFrom(r.Response);var commit=GuildBossBattleCommit.Parser.ParseFrom(battle.StateOps);
        if(GuildProtocol.Read(commit)!=r.Expected || battle.BattleId!=r.Sequence || commit.Damage!=r.Damage || commit.Won!=r.AfterHp.All(hp=>hp==0) || battle.Settlement is null || battle.Settlement.Damage!=r.Damage)throw new InvalidDataException("Boss167 result differs from frozen battle/HP facts.");
        return(commit.State,commit.Grant,commit.Replayed);
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildBossReceipt??throw new InvalidDataException("Missing protected Boss receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildBossCatalog.SourceSha256 || r.PolicySha256!=GuildBossCatalog.PolicySha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 || r.PlayerLevel is <60 or >180 || r.VipLevel>20 || r.BossId is <1 or >3 ||
            r.Expected is null || r.Expected.GuildId==0 || r.Expected.MembershipGeneration==0 || r.Request is null || r.Response is null || r.BeforeGrant is null || r.BeforeGrant.World is null || r.BeforeGrant.Partners is null ||
            !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) || operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) ||
            data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            r.GuildNextSequence is 0 || r.GuildNextSequence>data.Guilds.NextSequence || r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence || r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence || r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            !data.Accounts.Any(a=>a.AccountId==r.AccountId && a.World is not null) || GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence).Membership!=r.Expected)
            throw new InvalidDataException("Boss receipt lost exact source,qualification,organization/three-income prefixes,assets or request/response.");
        var now=DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);var request=GuildBossTargetRequest.Parser.ParseFrom(r.Request);
        try{if(Request(request,r.Command)!=r.Expected)throw new InvalidDataException("Boss request membership differs.");}catch(CommandRejectedException error){throw new InvalidDataException("Committed Boss request is not canonical.",error);}
        var before=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);var response=Response(r);var state=response.State;var grant=response.Grant;var publication=grant is null?null:GuildResearchPublication.Read(grant);
        if(key!=Key(r.AccountId,r.Command,request.Context.OpId) || request.EventId!=Event(now) || r.BusinessDay!=GuildDungeonService.Day(now) || !Open(now) || r.DamageNumerator!=GuildBossCatalog.DamageMultiplierNumerator(now) ||
            before.Profile?.Baseline?.Role?.PlayerId!=r.AccountId || before.Profile.Baseline.Role.Level!=r.PlayerLevel || before.Profile.Baseline.VipLevel!=r.VipLevel || before.Ready is null || before.Ready.ServerTimeMs>(ulong)r.AtMs ||
            state is null || grant is null || response.Replayed || GuildProtocol.Read(state)!=r.Expected || state.GuildId!=r.Expected.GuildId || state.Window?.EventId!=request.EventId || state.ServerTimeMs!=(ulong)r.AtMs || state.BossDefinitionId!=r.BossId || state.Settled || state.SettledAtMs!=0 || state.RewardClaimed || !state.AttackOpen ||
            state.PurchasedAttempts!=r.PurchasedBefore+(r.Command==166?request.Quantity:0) || state.RemainingAttempts!=3+state.PurchasedAttempts-r.AttemptsBefore-(r.Command==167?1u:0) || state.PurchaseLimit!=10 || state.RemainingPurchases!=10-state.PurchasedAttempts ||
            publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected || publication.FormationPower!=before.Formation.Baseline.CombatPower || publication.Entry.Membership.Role!=GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence).Role)
            throw new InvalidDataException("Boss canonical event,clock,source/membership state,attempts or real Grant publication differs.");
        if(r.Command==166 ? r.Actors is not null || r.Draws is not null || r.Research is not null || r.Core is not null || r.Title is not null || r.AfterHp is not {Length:0} || r.Damage!=0 || r.Contribution!=0 : r.Actors is null || r.Actors.Count==0 || r.Draws is null || r.Research is null || r.AfterHp is not {Length:6} || r.Contribution!=Contribution(r.Damage))
            throw new InvalidDataException("Boss purchase fabricated battle facts or attack lacks its complete real battle/reward inputs.");
    }
    private static void PrefixClock(SaveData data,GuildBossReceipt r)
    {
        if(GuildService.HasLaterOrganizationObservation(data,r.GuildNextSequence,r.AtMs) ||
            data.Operations.Values.Select(row=>row.GuildEconomyReceipt).OfType<GuildEconomyReceipt>().Any(row=>row.Sequence<r.EconomyNextSequence && row.AtMs>r.AtMs) ||
            data.Operations.Values.Select(row=>row.GuildResearchReceipt).OfType<GuildResearchReceipt>().Any(row=>row.Sequence<r.ResearchNextSequence && row.AtMs>r.AtMs) ||
            data.Operations.Values.Select(row=>row.GuildDungeonReceipt).OfType<GuildDungeonReceipt>().Any(row=>row.Sequence<r.DungeonNextSequence && row.AtMs>r.AtMs))throw new InvalidDataException("Boss frozen prefix contains later real observations.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(account=>account.World is not null).ToArray();
        if(data.GuildBoss is not {} state){if(records.Length!=0 || data.Accounts.Any(a=>a.GuildBossRuleVersion is not null))throw new InvalidDataException("Boss history/marker lacks independent activated domain.");return;}
        if(state.Version!=Version || state.SourceSha256!=GuildBossCatalog.SourceSha256 || state.PolicySha256!=GuildBossCatalog.PolicySha256 || state.ActivatedAtMs<=0 || state.ObservedAtMs<state.ActivatedAtMs || !Hex(state.ActivationBeforeSha256) || !Hex(state.ActivationSignature) || !Hex(state.SeedHex) || state.SeedHex!=state.SeedHex.ToUpperInvariant() || state.Accounts is null || state.NextSequence!=checked((ulong)records.Length+1) ||
            data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null || roles.Any(a=>a.GuildBossRuleVersion!=Version) || data.Accounts.Any(a=>a.World is null && a.GuildBossRuleVersion is not null))throw new InvalidDataException("Boss activation,seed,source,markers or independent sequence is invalid.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(Signature(data,state))))throw new InvalidDataException("Boss activation/seed differs from independently loaded authority signature.");
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,Convert.FromHexString(state.SeedHex));replay.ActivationSignature=state.ActivationSignature;
        var ops=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (key,record) in records.OrderBy(pair=>pair.Value.GuildBossReceipt?.Sequence))
        {
            ValidateCommitted(data,key,record);var r=record.GuildBossReceipt!;var request=GuildBossTargetRequest.Parser.ParseFrom(r.Request);PrefixClock(data,r);
            if(r.BeforeStateSha256!=Hash(replay))throw new InvalidDataException("Boss exact before-state chain differs.");
            var player=PlayerDay(replay,r.AccountId,r.BusinessDay);
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.ObservedAtMs || player.Attempts!=r.AttemptsBefore || player.Purchased!=r.PurchasedBefore || !ops.Add($"{r.AccountId}/{Convert.ToHexString(request.Context.OpId.Span)}"))throw new InvalidDataException("Boss account-day history,clock,sequence or cross-command op identity differs.");
            if(r.Command==166){if(request.Quantity>10-player.Purchased)throw new InvalidDataException("Boss purchase exceeds account-day10.");player.Purchased=checked(player.Purchased+request.Quantity);}
            else{if(player.Attempts>=3+player.Purchased)throw new InvalidDataException("Boss attack exceeds actual3+purchased attempts.");player.Attempts=checked(player.Attempts+1);}
            replay.NextSequence=checked(r.Sequence+1);replay.ObservedAtMs=r.AtMs;if(r.AfterStateSha256!=Hash(replay))throw new InvalidDataException("Boss exact account-day transition differs from protected after-state.");
        }
        if(Hash(replay)!=Hash(state))throw new InvalidDataException("Boss current ledger cannot be rebuilt from exact protected receipts.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildBoss is not {} state)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var previous=Hash(NewStateForReplay(state));
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var r in Receipts(data).OrderBy(row=>row.Sequence))
        {
            if(r.BeforeStateSha256!=previous || r.BossId!=GuildBossCatalog.SelectBoss(r.BusinessDay,Convert.FromHexString(state.SeedHex)))throw new InvalidDataException("Boss daily source selection or before-state chain differs.");previous=r.AfterStateSha256;
            var before=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(before.World);var account=new AccountRecord {AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=before.World,PartnerState=before.Partners,NextHeroInstanceId=before.NextHero,NextEquipmentInstanceId=before.NextEquipment,HeartMethods=before.Heart,SoulCore=before.Core,Titles=before.Titles};
            var request=GuildBossTargetRequest.Parser.ParseFrom(r.Request);var response=Response(r);var publication=GuildResearchPublication.Read(response.Grant)!;
            var boss=catalog.Value.Boss(r.BossId);
            if(response.State.BossVisualId!=boss.DisplayId || response.State.BossColor!=boss.Color || response.State.BossName!=boss.Name || response.State.MaximumHp!=boss.MaximumHp || response.State.RemainingHp!=boss.MaximumHp || !response.State.PurchaseCosts.SequenceEqual(Enumerable.Repeat(50UL,checked((int)response.State.RemainingPurchases))) ||
                !response.State.RankRewards.SequenceEqual(catalog.Value.RankRewards.Select(row=>new GuildRankRewardRule {MinimumRank=row.MinimumRank,MaximumRank=row.MaximumRank,Rewards={row.Rewards.Select(reward=>reward.Clone())}})))throw new InvalidDataException("Boss typed state lost exact source visuals/full encounter HP/prices/reward preview.");
            if(r.Command==166){var wallet=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3);var cost=checked(50UL*request.Quantity);if(wallet.Balance<cost)throw new InvalidDataException("Boss source purchase lacks actual diamonds.");wallet.Balance-=cost;}
            else ValidateBattleSource(data,r);
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),r.Command==167?[new ResourceRewardSummary {RewardType=57,Quantity=r.Contribution}]:[]);
            grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            if(!grant.Equals(response.Grant) || FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)throw new InvalidDataException("Boss real Grant,exact assets/cursors or after-world cannot be rebuilt from complete BeforeGrant.");
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            if(publication.Entry.Guild.Level!=progress.Rule.Level || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience)throw new InvalidDataException("Boss publication changed real guild XP/research budget prefix.");
        }
    }
    private static GuildBossWorldState NewStateForReplay(GuildBossWorldState state)
    {var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,Convert.FromHexString(state.SeedHex));replay.ActivationSignature=state.ActivationSignature;return replay;}
    private void ValidateBattleSource(SaveData data,GuildBossReceipt r)
    {
        GuildResearchEffects.Validate(r.Research!);var learned=new Dictionary<uint,uint>();
        foreach(var receipt in data.Operations.Values.Select(row=>row.GuildResearchReceipt).OfType<GuildResearchReceipt>().Where(row=>row.AccountId==r.AccountId && row.Sequence<r.ResearchNextSequence).OrderBy(row=>row.Sequence))
        {var request=GuildFeatureActionRequest.Parser.ParseFrom(receipt.Request);if(request.Kind==GuildFeatureActionKind.LearnResearch)learned[request.TargetId]=checked(learned.GetValueOrDefault(request.TargetId)+1);}
        if(r.Research!.AccountId!=r.AccountId || r.Research.GuildId!=r.Expected.GuildId || r.Research.MembershipGeneration!=r.Expected.MembershipGeneration || !r.Research.LearnedLevels.OrderBy(row=>row.Key).SequenceEqual(learned.OrderBy(row=>row.Key)))throw new InvalidDataException("Boss research context differs from its exact paid learning prefix.");
        if(r.Title is not null)TitleEffects.ValidateActors(r.Title,r.Actors!);else if(r.Actors!.Any(actor=>actor.Title is not null))throw new InvalidDataException("Boss title actor lacks frozen source context.");
        if(r.Core is not null)DungeonService.ValidateCoreActors(r.Core,r.Actors!);else if(r.Actors!.Any(actor=>actor.SoulCoreBase is not null))throw new InvalidDataException("Boss Core actor lacks frozen source context.");
        foreach(var actor in r.Actors!){HiddenWeaponBattleCatalog.ValidateFrozen(actor);DivineWingBattleProfile.ValidateFrozen(actor);SoulWeaponBattleProfile.ValidateFrozen(actor);DressBattleProfile.ValidateFrozen(actor);}
        var index=0;int Sample(int upper){if(index>=r.Draws!.Count || r.Draws[index].UpperBound!=upper)throw new InvalidDataException("Boss actual RNG replay tape diverged.");return r.Draws[index++].Value;}
        var players=r.Actors!.Where(actor=>actor.Position<=6 || actor.Position==13).Select(WorldBossService.RestoreActor);
        var run=DungeonBattleSimulation.Simulate(r.Sequence,new BattleScenario(r.BossId,GuildBossCatalog.Version) {BattleType=24,GuildBossDamageNumerator=r.DamageNumerator},players.Concat(catalog.Value.CreateEnemies(r.BossId)).ToArray(),Sample);
        var result=BattleResult.Parser.ParseFrom(r.Response);if(result.Compression!=BattleScriptCompression.Gzip)throw new InvalidDataException("Boss167 requires actual frozen gzip script.");
        using var compressed=new MemoryStream(result.FrozenScript.ToByteArray());using var gzip=new GZipStream(compressed,CompressionMode.Decompress);using var output=new MemoryStream();gzip.CopyTo(output);var bytes=output.ToArray();
        if(index!=r.Draws!.Count || !Same(run.Actors,r.Actors) || !Same(run.RandomDraws,r.Draws) || !run.Script.ToByteArray().AsSpan().SequenceEqual(bytes) || result.FrozenScriptUncompressedSize!=bytes.Length || !result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(bytes)) || result.Settlement.Completion!=run.Script.Completion || result.Settlement.Rounds!=run.Script.Rounds ||
            !Enumerable.Range(7,6).Select(position=>run.FinalHealthByPosition.GetValueOrDefault((uint)position)).SequenceEqual(r.AfterHp) || r.Damage!=Damage(catalog.Value.MaximumHp(r.BossId),r.AfterHp) || run.Impacts.Where(row=>row.TargetActorId is >=7 and <=12).Aggregate(0UL,(sum,row)=>checked(sum+row.HpLoss))!=r.Damage)throw new InvalidDataException("Boss source enemies,actual RNG,actors,5-round script,multiplier or six-enemy HP damage fails deterministic replay.");
    }
}
