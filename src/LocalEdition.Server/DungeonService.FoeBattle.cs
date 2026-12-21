using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record FoeBattleFact(ulong Owner,byte[] Request,string RuleSha256,string ActorsSha256,uint FoeId,uint Level,
    uint Cost,uint Min,uint Max,ulong StaminaBefore,ulong LevelUpStamina,ulong CoinsBefore,ulong DiamondsBefore,ulong ItemBefore);

public sealed partial class DungeonService
{
    public const string FoeFeature="foe-invasion", FoeReceiptFormat="foe-invasion-action-v1";
    private FoeInvasionBattleCatalog? _foeCombat;

    private FoeInvasionBattleCatalog FoeCombat => _foeCombat??=new(_catalog.CatalogRoot,_catalog);

    private static (uint FoeId,int Day) ParseFoeStart(ExecuteFeatureActionRequest request,byte[] wire)
    {
        var canonical=new ExecuteFeatureActionRequest { Feature=FoeFeature,Action="start",OperationId=request.OperationId,PayloadJson=request.PayloadJson };
        if (request.OperationId.Length!=16 || new Guid(request.OperationId.Span)==Guid.Empty || !wire.AsSpan().SequenceEqual(canonical.ToByteArray()) || !request.Equals(canonical))
            throw new CommandRejectedException(ResultCode.BadPayload,"外敌开战需要指定功能、start 动作和 16 字节操作号。");
        try
        {
            using var doc=JsonDocument.Parse(request.PayloadJson.Memory);
            var root=doc.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=2 ||
                !root.TryGetProperty("foe_id",out var foe) || foe.ValueKind!=JsonValueKind.Number || !foe.TryGetUInt32(out var id) ||
                id is <500101 or >500484 || !root.TryGetProperty("encounter_day",out var encounter) || encounter.ValueKind!=JsonValueKind.Number ||
                !encounter.TryGetInt32(out var day) || !DateOnly.TryParseExact(encounter.GetRawText(),"yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _))
                throw new CommandRejectedException(ResultCode.BadPayload,"外敌编号或相遇日期无效。");
            return (id,day);
        }
        catch (JsonException ex) { throw new CommandRejectedException(ResultCode.BadPayload,"外敌开战参数不是有效 JSON："+ex.Message); }
    }

    public ExecuteFeatureActionResponse StartFoeBattle(ulong owner,ExecuteFeatureActionRequest request,byte[] wire)
    {
        var (id,day)=ParseFoeStart(request,wire);
        var key=owner.ToString(System.Globalization.CultureInfo.InvariantCulture)+"/259/"+Convert.ToHexString(request.OperationId.Span);
        var hash=FormationReceiptPolicy.Hash(wire);
        IReadOnlyList<string>? equipmentKeys=null;
        return _store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key,out var op))
            {
                equipmentKeys=ActivityReceiptReadIndex.PublishedEquipmentKeys(data,owner);
                return null;
            }
            if (op.ReceiptFormat!=FoeReceiptFormat || op.RequestSha256!=hash || op.FoeBattle is not {} fact || !wire.AsSpan().SequenceEqual(fact.Request))
                throw new CommandRejectedException(ResultCode.RequestConflict,"操作号已用于不同请求。");
            ValidateFoeBattle(op,key);
            var account=WorldService.RequireAccount(data,owner);
            var current=WorldService.ReadSavedWorld(account);
            var now=_clock.GetUtcNow();
            ResourceRecovery.Settle(current,now);
            current=GuildResearchEffects.Bind(current,GuildResearchEffects.Capture(data,owner));
            TitleService.RefreshWorld(data,account,current,now);
            NightMarketBuffEffects.Evaluate(current,now);
            _growth.ApplyFormation(current,GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!),HeartMethodService.Context(account,now));
            return FoeReply(op.Response,current,true);
        },data =>
        {
            var now=_clock.GetUtcNow();
            var window=FoeWindow(now);
            var account=WorldService.RequireAccount(data,owner);
            var world=WorldService.ReadSavedWorld(account);
            var foe=_foes.Value.ById[id];
            if (day!=window.Day || account.FoeInvasions is not {} p || p.Day!=day || p.ActiveByChapter.GetValueOrDefault(foe.Chapter)!=id)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable,"本次外敌已撤离或未出现。");
            AdvanceFoes(p,window);
            if (p.Defeated.Contains(id))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable,"本次外敌未出现或已被击败。");

            ResourceRecovery.Settle(world,now);
            var stamina=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==5);
            if (stamina.Balance<foe.Stamina)
                throw new CommandRejectedException(ResultCode.DungeonStaminaNotEnough,$"外敌挑战需要 {foe.Stamina} 体力。");
            TitleService.RefreshWorld(data,account,world,now);
            world=GuildResearchEffects.Bind(world,GuildResearchEffects.Capture(data,owner));
            // ResolveOrCommit runs the source selection under the same gate as this mutation.
            var players=PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,
                equipmentKeys??throw new InvalidOperationException("External invasion has no published equipment key source."));
            var enemies=FoeCombat.Enemies(id);
            var scenario=new BattleScenario(id,FoeInvasionBattleCatalog.Version){BattleType=FoeInvasionBattleCatalog.BattleType};
            var run=DungeonBattleSimulation.Simulate(checked((ulong)data.Operations.Count+1),scenario,players.Concat(enemies).ToArray(),_draw);
            var won=run.Script.Completion==BattleCompletionReason.Victory;
            var level=world.Profile.Baseline.Role.Level;
            var wallet=world.Wallet.Baseline.Currencies;
            stamina=wallet.Single(x=>x.CurrencyId==5);
            var coins=wallet.Single(x=>x.CurrencyId==2);
            var before=stamina.Balance;
            var coinBefore=coins.Balance;
            var itemBefore=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==foe.Item)?.Quantity??0;
            var diamondsBefore=wallet.Single(x=>x.CurrencyId==3).Balance;
            stamina.Balance-=foe.Stamina;
            var commit=new DungeonBattleCommit { StageType=FoeInvasionBattleCatalog.BattleType };
            if (won)
            {
                var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
                var bound=checked((int)(foe.Max-foe.Min+1));
                var draw=_dropDraw(bound);
                if (draw<0 || draw>=bound) throw new InvalidDataException("External invasion reward sampler exceeded the source range.");
                var quantity=checked(foe.Min+(uint)draw);
                commit.Rewards.Add(new DungeonRewardSummary{RewardType=4,DefinitionId=foe.Item,Quantity=quantity});
                ApplyBoxRewards(account,world,partners,new ResourceGrantCommit(),commit.Rewards);
                commit.BaseExperience=FoeExperience(level,foe.Stamina);
                commit.BaseSoulCoins=FoeCoins(level,foe.Stamina);
                coins.Balance=checked(coins.Balance+commit.BaseSoulCoins);
                PlayerProgression.AddExperience(world,partners,_catalog,_growth,commit.BaseExperience,HeartMethodService.Context(account,now),account);
                account.PartnerState=partners.ToByteArray();
                p.Defeated.Add(id);
            }
            ResourceRecovery.AfterMutation(world);
            CopyFoeState(commit,world);
            var script=run.Script.ToByteArray();
            using var compressed=new MemoryStream();
            using (var gzip=new GZipStream(compressed,CompressionLevel.Optimal,true)) gzip.Write(script);
            var battle=new BattleResult
            {
                BattleId=run.Script.BattleId,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(compressed.ToArray()),
                FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(script)),FrozenScriptUncompressedSize=checked((uint)script.Length),
                StateOps=commit.ToByteString(),Settlement=new BattleSettlement { Completion=run.Script.Completion,Rounds=run.Script.Rounds,
                    Damage=run.Script.Events.Last().Completed.TotalFriendDamage,
                    Rewards={commit.Rewards.Select(r=>new BattleSettlementReward{RewardType=r.RewardType,DefinitionId=r.DefinitionId,Quantity=r.Quantity})} }
            };
            account.World=world.ToByteArray();
            var fact=new FoeBattleFact(owner,wire.ToArray(),EliteChapterExtension.FoeSourceSha(id),FoeInvasionBattleCatalog.BindingsSha256,id,level,
                foe.Stamina,foe.Min,foe.Max,before,checked(stamina.Balance-(before-foe.Stamina)),coinBefore,diamondsBefore,itemBefore);
            var op=new OperationRecord { ReceiptFormat=FoeReceiptFormat,FoeBattle=fact,Response=battle.ToByteArray(),RequestSha256=hash,CommittedAtMs=now.ToUnixTimeMilliseconds() };
            ValidateFoeBattle(op,key);
            data.Operations.Add(key,op);
            return FoeReply(op.Response,world,false);
        });
    }

    // Type 12 has no chapter, uses, stars or story cursor. The 40043 zero tombstone also reconciles a consumed award on replay.
    private void CopyFoeState(DungeonBattleCommit commit,EnterWorldResponse world)
    {
        var wallet=world.Wallet.Baseline.Currencies;
        commit.CurrencyBalances.Add(wallet.Select(x=>new CurrencyBalanceSet {CurrencyId=x.CurrencyId,Balance=x.Balance}));
        commit.StaminaBalance=wallet.Single(x=>x.CurrencyId==5).Balance;
        commit.ItemStacks.Add(world.Inventory.Baseline.Items.Select(x=>x.Clone()));
        if (!commit.ItemStacks.Any(x=>x.ItemId==40043)) commit.ItemStacks.Add(new ItemStack {ItemId=40043});
        commit.PlayerLevel=world.Profile.Baseline.Role.Level;
        commit.ExperienceBalance=world.Profile.Baseline.Experience;
        commit.RequiredExperience=RequiredExperience(commit.PlayerLevel);
        commit.ProtagonistUpsert=world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Single(x=>x.HeroInstanceId==1).Clone();
        commit.FormationCombatPower=world.Formation.Baseline.CombatPower;
    }

    private ExecuteFeatureActionResponse FoeReply(byte[] battle,EnterWorldResponse world,bool replayed)
    {
        var current=new DungeonBattleCommit {StageType=FoeInvasionBattleCatalog.BattleType};
        CopyFoeState(current,world);
        var grant=new ResourceGrantCommit { CurrencyBalances={current.CurrencyBalances.Select(x=>new ResourceCurrencyBalanceSet{CurrencyId=x.CurrencyId,Balance=x.Balance})},
            ItemStacks={current.ItemStacks.Select(x=>x.Clone())} };
        if (!replayed)
            grant.Rewards.Add(BattleResult.Parser.ParseFrom(battle).Settlement.Rewards.Select(x=>new ResourceRewardSummary{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity}));
        return new ExecuteFeatureActionResponse { Grant=grant,CurrencyBalances={world.Wallet.Baseline.Currencies.Select(x=>x.Clone())},
            ItemStacks={current.ItemStacks.Select(x=>x.Clone())},ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{
                schema=FoeReceiptFormat,battle_result_base64=battle,replayed,current_state_ops_base64=current.ToByteArray() })) };
    }

    private static BattleFrozenScript ReadFoeScript(BattleResult battle)
    {
        using var packed=new MemoryStream(battle.FrozenScript.ToByteArray());
        using var gzip=new GZipStream(packed,CompressionMode.Decompress);
        using var raw=new MemoryStream(); gzip.CopyTo(raw);
        var bytes=raw.ToArray();
        if (bytes.Length!=battle.FrozenScriptUncompressedSize || !battle.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(bytes)))
            throw new InvalidDataException("External invasion frozen script hash or raw size mismatch.");
        return BattleFrozenScript.Parser.ParseFrom(bytes);
    }

    internal static void ValidateFoeBattle(OperationRecord op,string key)
    {
        var fact=op.FoeBattle??throw new InvalidDataException("External invasion source receipt is absent.");
        var request=ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        (uint id,int day) input;
        try { input=ParseFoeStart(request,fact.Request); }
        catch (CommandRejectedException ex) { throw new InvalidDataException("Invalid saved external invasion request.",ex); }
        var battle=BattleResult.Parser.ParseFrom(op.Response);
        var commit=DungeonBattleCommit.Parser.ParseFrom(battle.StateOps);
        if (op.ReceiptFormat!=FoeReceiptFormat || key!=$"{fact.Owner}/259/{Convert.ToHexString(request.OperationId.Span)}" ||
            op.RequestSha256!=FormationReceiptPolicy.Hash(fact.Request) || fact.RuleSha256!=EliteChapterExtension.FoeSourceSha(fact.FoeId) ||
            fact.ActorsSha256!=FoeInvasionBattleCatalog.BindingsSha256 || input.id!=fact.FoeId ||
            input.day!=FoeWindow(DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs)).Day || fact.Level is <1 or >180 ||
            fact.Cost==0 || fact.Cost%5!=0 || fact.Cost>fact.StaminaBefore || fact.Min==0 || fact.Min>fact.Max ||
            battle.BattleId==0 || battle.Compression!=BattleScriptCompression.Gzip || battle.Settlement is null ||
            commit.PlayerLevel<fact.Level || commit.PlayerLevel>180 || commit.ProtagonistUpsert?.Level!=commit.PlayerLevel ||
            commit.StageType!=12 || commit.ChapterId!=0 || commit.ChapterProgress is not null || commit.ChapterProgresses.Count!=0 ||
            commit.StoryAttempts is not null || commit.PassedStarMask!=0 || commit.FirstWin || commit.FirstWinRewards.Count!=0 || commit.Replayed)
            throw new InvalidDataException("External invasion receipt identity, mode or source mismatch: "+key);
        var script=ReadFoeScript(battle);
        var won=script.Completion==BattleCompletionReason.Victory;
        var started=script.Events.FirstOrDefault()?.Started;
        var complete=script.Events.LastOrDefault()?.Completed;
        if (commit.Rewards.Count!=(won?1:0)) throw new InvalidDataException("External invasion item grant count differs from the battle outcome.");
        var quantity=won ? commit.Rewards[0].Quantity : 0;
        if (script.BattleId!=battle.BattleId || started?.StageId!=fact.FoeId || started.BattleType!=12 ||
            started.Actors.Count(x=>x.Army==BattleArmy.Enemy)!=6 || !started.Actors.Any(x=>x.Army==BattleArmy.Friend) ||
            script.PassedStarMask!=0 || complete is null || complete.Reason!=script.Completion ||
            battle.Settlement.Completion!=script.Completion || battle.Settlement.Damage!=complete.TotalFriendDamage || battle.Settlement.Rounds!=script.Rounds ||
            commit.BaseExperience!=(won?FoeExperience(fact.Level,fact.Cost):0) || commit.BaseSoulCoins!=(won?FoeCoins(fact.Level,fact.Cost):0) ||
            commit.CurrencyBalances.Single(x=>x.CurrencyId==2).Balance!=checked(fact.CoinsBefore+commit.BaseSoulCoins) ||
            commit.CurrencyBalances.Single(x=>x.CurrencyId==3).Balance!=fact.DiamondsBefore ||
            commit.StaminaBalance!=checked(fact.StaminaBefore-fact.Cost+fact.LevelUpStamina) ||
            commit.CurrencyBalances.Single(x=>x.CurrencyId==5).Balance!=commit.StaminaBalance ||
            commit.PlayerLevel==fact.Level && fact.LevelUpStamina!=0 ||
            commit.ItemStacks.Single(x=>x.ItemId==40043).Quantity!=checked(fact.ItemBefore+quantity) ||
            (won ? quantity<fact.Min || quantity>fact.Max || commit.Rewards[0].RewardType!=4 || commit.Rewards[0].DefinitionId!=40043 :
                commit.Rewards.Count!=0 || script.Completion is not (BattleCompletionReason.Defeat or BattleCompletionReason.Draw)) ||
            !battle.Settlement.Rewards.SequenceEqual(commit.Rewards.Select(x=>new BattleSettlementReward{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity})))
            throw new InvalidDataException("External invasion battle, paid stamina or actual award differs from its receipt: "+key);
    }
}
