using DLHH.Protocol.Title.V1;
using DLHH.Protocol.RoleInfo.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Mine.V1;

namespace LocalEdition.Server;

public sealed record TitlePublication(uint Command,WorldPublicationStamp Stamp,EnterWorldResponse World,RoleInfoView RoleInfo,IMessage Body);
public static class TitleProtocol
{
    public const int Field=19012;
    public const string Version="title-effects-full-publication-v1";
    public static byte[] Stamp(IMessage response,uint command,EnterWorldResponse world,RoleInfoView roleInfo,WorldPublicationStamp stamp)
    {
        RequireBody(response,command);var(plain,old)=Separate(response);
        if(old is not null)throw new InvalidDataException("Title response is already stamped.");
        var snapshot=Snapshot(world);ValidateSnapshot(snapshot,roleInfo,stamp);ValidateMineBody(response,command,snapshot);
        if(!WorldPublicationPolicy.IsActivationId(stamp.ActivationId))throw new InvalidDataException("Title publication activation is invalid.");
        var rules=new TitleRulesCatalog();using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
        {
            void Text(int id,string value){output.WriteTag(id,WireFormat.WireType.LengthDelimited);output.WriteString(value);}
            void Number(int id,ulong value){output.WriteTag(id,WireFormat.WireType.Varint);output.WriteUInt64(value);}
            void Bytes(int id,byte[] value){output.WriteTag(id,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(value));}
            Text(1,Version);Number(2,command);Number(3,stamp.AccountId);Text(4,TitleRulesCatalog.Version);
            Text(5,stamp.ActivationId);Number(6,stamp.CommitSequence);Text(7,FormationReceiptPolicy.Hash(plain));
            Bytes(8,snapshot.ToByteArray());Bytes(9,roleInfo.ToByteArray());Text(10,rules.SourceSha256);Text(11,rules.PolicySha256);output.Flush();
        }
        using var result=new MemoryStream();result.Write(plain);
        using(var output=new CodedOutputStream(result,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}
        HeartMethodProtocol.RequireFrameSize(result.Length);return result.ToArray();
    }
    public static TitlePublication Read(IMessage response,uint command,ulong accountId)
    {
        RequireBody(response,command);var(plain,payload)=Separate(response);
        if(payload is null)throw new InvalidDataException("Title response lacks its complete current publication.");
        var text=new Dictionary<int,string>();var number=new Dictionary<int,ulong>();var bytes=new Dictionary<int,byte[]>();var seen=new HashSet<int>();
        using(var input=new CodedInputStream(payload))
        {
            uint tag;while((tag=input.ReadTag())!=0)
            {
                var id=WireFormat.GetTagFieldNumber(tag);var wire=WireFormat.GetTagWireType(tag);
                if(!seen.Add(id))throw new InvalidDataException("Duplicate title publication field.");
                if(id is 1 or 4 or 5 or 7 or 10 or 11&&wire==WireFormat.WireType.LengthDelimited)text.Add(id,input.ReadString());
                else if(id is 2 or 3 or 6&&wire==WireFormat.WireType.Varint)number.Add(id,input.ReadUInt64());
                else if(id is 8 or 9&&wire==WireFormat.WireType.LengthDelimited)bytes.Add(id,input.ReadBytes().ToByteArray());
                else throw new InvalidDataException("Unknown title publication field or wire type.");
            }
        }
        var rules=new TitleRulesCatalog();
        if(!seen.Order().SequenceEqual(Enumerable.Range(1,11))||text[1]!=Version||text[4]!=TitleRulesCatalog.Version||text[10]!=rules.SourceSha256||text[11]!=rules.PolicySha256||
            number[2]!=command||number[3]!=accountId||!WorldPublicationPolicy.IsActivationId(text[5])||text[7]!=FormationReceiptPolicy.Hash(plain))
            throw new InvalidDataException("Title publication source, owner, command, activation or original response hash differs.");
        var world=EnterWorldResponse.Parser.ParseFrom(bytes[8]);var roleInfo=RoleInfoView.Parser.ParseFrom(bytes[9]);var stamp=new WorldPublicationStamp(text[5],number[6],accountId);ValidateSnapshot(world,roleInfo,stamp);
        var body=response.Descriptor.Parser.ParseFrom(plain);ValidateMineBody(body,command,world);return new(command,stamp,world,roleInfo,body);
    }
    private static void ValidateSnapshot(EnterWorldResponse world,RoleInfoView view,WorldPublicationStamp stamp)
    {
        var accountId=stamp.AccountId;
        if(accountId==0||world.Profile?.Baseline?.Role?.PlayerId!=accountId||world.Inventory?.Baseline is null||world.Wallet?.Baseline is null||world.Formation?.Baseline is null||
            world.Ready is null||world.Title?.Baseline is null||world.Heroes.Count==0||!world.Equals(Snapshot(world))||world.Ready.ServerTimeMs==0||world.Ready.ServerTimeMs>long.MaxValue)
            throw new InvalidDataException("Title publication has incomplete, foreign or unauthorized domains.");
        if(world.Mine is not null)
        {
            var mineBaseline=world.Mine.Baseline;var mine=MinePublicationProtocol.Read(mineBaseline,accountId);
            var calendar=MineStorage.Calendar(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs)));
            if(mine.Publication!=stamp||mine.CapturedAtMs!=(long)world.Ready.ServerTimeMs||mine.Context.WeekId!=mineBaseline.WeekId||mineBaseline.WeekId!=calendar.Week||mineBaseline.BusinessDay!=calendar.Day||
                mineBaseline.Normal is null||mineBaseline.High is null||mineBaseline.Normal.Mode!=MineMode.Normal||mineBaseline.High.Mode!=MineMode.High||
                mineBaseline.Normal.Initialized!=(mine.Context.NormalGeneration!="")||mineBaseline.High.Initialized!=(mine.Context.HighGeneration!="")||
                mine.Context.Band==0&&(mineBaseline.Normal.Initialized||mineBaseline.High.Initialized)||mine.ActiveMap==MineMapKind.High&&(!mineBaseline.High.Initialized||mine.HighAbandoned))
                throw new InvalidDataException("Mine current baseline differs from its exact full publication identity, sequence, time, week or map context.");
        }
        ResourceRecovery.Validate(world);var profile=world.Profile.Baseline;var role=profile.Role;var baseline=world.Title.Baseline;
        if(view.ServerTimeMs!=world.Ready.ServerTimeMs||view.Name!=role.Name||view.Sex!=(uint)role.Sex||view.AvatarId!=role.AvatarId||view.Level!=role.Level||view.VipLevel!=profile.VipLevel||view.Experience!=profile.Experience||
            view.BattlePower!=world.Formation.Baseline.CombatPower||view.ActiveTitleId!=baseline.ActiveTitleId||view.OwnedBadgeIds.Distinct().Count()!=view.OwnedBadgeIds.Count||view.OwnedBadgeIds.Any(x=>x is <1 or >5)||view.CurrentBadgeId!=0&&!view.OwnedBadgeIds.Contains(view.CurrentBadgeId))
            throw new InvalidDataException("Title role-info view differs from the current captured profile, formation, title or badge ownership.");
        var expected=new TitleRulesCatalog().Definitions;
        if(baseline.MinimumPlayerLevel!=40||!baseline.Definitions.SequenceEqual(expected)||baseline.Titles.Select(x=>x.TitleId).Distinct().Count()!=baseline.Titles.Count||
            baseline.ActiveTitleId!=0&&!baseline.Titles.Any(x=>x.TitleId==baseline.ActiveTitleId&&(x.UseExpiresAtMs==0||x.UseExpiresAtMs>world.Ready.ServerTimeMs)))
            throw new InvalidDataException("Title publication definitions, ownership or effective selection is invalid.");
        foreach(var owned in baseline.Titles)
            if(!expected.Any(x=>x.DefinitionId==owned.TitleId)||owned.ActivatedAtMs==0||owned.ActivatedAtMs>world.Ready.ServerTimeMs||
                owned.UseExpiresAtMs!=0&&owned.UseExpiresAtMs<=owned.ActivatedAtMs||owned.TitleId==157&&owned.UseExpiresAtMs==0)
                throw new InvalidDataException("Title publication ownership has an unknown identity or invalid actual lifetime.");
        if(view.Balances.Count!=world.Wallet.Baseline.Currencies.Count||view.Balances.Select(x=>x.RewardType).Distinct().Count()!=view.Balances.Count)
            throw new InvalidDataException("Title role-info balance set is incomplete or duplicated.");
        foreach(var currency in world.Wallet.Baseline.Currencies)
        {
            var reward=currency.CurrencyId switch{2=>52u,3=>95u,_=>currency.CurrencyId};
            if(!view.Balances.Any(x=>x.RewardType==reward&&x.Balance==currency.Balance))throw new InvalidDataException("Title role-info balance differs from the actual wallet currency.");
        }
        var recoverable=world.Wallet.Baseline.Currencies.Where(x=>x.CurrencyId is 5 or 8 or 9).ToArray();
        if(view.Recoveries.Count!=recoverable.Length||view.Recoveries.Select(x=>x.RewardType).Distinct().Count()!=view.Recoveries.Count)throw new InvalidDataException("Title role-info recovery set is incomplete or duplicated.");
        foreach(var currency in recoverable)
        {
            var interval=currency.CurrencyId switch{5=>360u,8=>1800u,9=>3600u,_=>throw new InvalidDataException("Unknown recoverable currency.")};var maximum=ResourceRecovery.Maximum(currency.CurrencyId);
            if(!view.Recoveries.Any(x=>x.RewardType==currency.CurrencyId&&x.Current==currency.Balance&&x.Maximum==maximum&&x.IntervalSeconds==interval&&x.NextRecoveryAtMs==(currency.Balance>=maximum?0:checked(currency.RecoveryAnchorMs+interval*1000UL))))
                throw new InvalidDataException("Title role-info next recovery differs from actual wallet anchor.");
        }
    }
    private static EnterWorldResponse Snapshot(EnterWorldResponse world)
    {
        if(world.Profile?.Baseline?.Role is null||world.Inventory?.Baseline is null||world.Wallet?.Baseline is null||world.Formation?.Baseline is null||world.Ready is null||world.Title?.Baseline is null||world.Heroes.Count==0)
            throw new InvalidDataException("Title capture lacks a required complete domain.");
        var result=HeartMethodProtocol.SnapshotOnly(world);result.Ready=world.Ready.Clone();result.Title=world.Title.Clone();
        if(world.Mine?.Baseline is{} mine)
        {
            var stamped=false;using(var input=new CodedInputStream(mine.ToByteArray()))while(!input.IsAtEnd)
            {var tag=input.ReadTag();if(WireFormat.GetTagFieldNumber(tag)==MinePublicationProtocol.Field)stamped=true;input.SkipLastField();}
            if(stamped)result.Mine=world.Mine.Clone();else MineStorage.ValidateOld(mine);
        }
        return result;
    }
    private static void ValidateMineBody(IMessage response,uint command,EnterWorldResponse world)
    {
        if(command is not(142 or 143))return;
        if(world.Mine?.Baseline is not{} baseline)throw new InvalidDataException("Mine command publication requires its activated current Mine domain.");
        var expected=MinePublicationProtocol.Read(baseline,world.Profile.Baseline.Role.PlayerId);
        IMessage body=command==142?MineCommandCommit.Parser.ParseFrom(((BattleResult)response).StateOps):(ListMineRankingsResponse)response;
        var actual=MinePublicationProtocol.Read(body,expected.Publication.AccountId);
        var week=body is MineCommandCommit commit?commit.WeekId:((ListMineRankingsResponse)body).WeekId;
        if(actual!=expected||week!=baseline.WeekId)throw new InvalidDataException("Mine command body context differs from its full current capture.");
    }
    private static(byte[] Plain,byte[]? Payload) Separate(IMessage response)
    {
        var raw=response.ToByteArray();using var clean=new MemoryStream();byte[]? payload=null;using var input=new CodedInputStream(raw);
        while(!input.IsAtEnd)
        {
            var start=input.Position;var tag=input.ReadTag();
            if(WireFormat.GetTagFieldNumber(tag)==Field)
            {if(payload is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Duplicate or wrong-wire title marker.");payload=input.ReadBytes().ToByteArray();}
            else{input.SkipLastField();clean.Write(raw,checked((int)start),checked((int)(input.Position-start)));}
        }
        return(clean.ToArray(),payload);
    }
    private static void RequireBody(IMessage response,uint command)
    {
        var valid=command switch{54 or 55=>response is ItemUseMutation,56=>response is RandomItemBoxCommitted,72=>response is OperateTitleResponse,142=>response is BattleResult,143=>response is ListMineRankingsResponse,258=>response is GetFeatureViewResponse,259=>response is ExecuteFeatureActionResponse,265=>response is GetRoleInfoResponse,266=>response is ExecuteRoleInfoActionResponse,_=>false};
        if(!valid||response.Descriptor.FindFieldByNumber(Field) is not null)throw new InvalidDataException("Title publication command/type is invalid or collides with an original field.");
    }
}
