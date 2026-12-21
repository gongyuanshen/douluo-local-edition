using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HeroBreakthrough.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using Dlhh.FeatureView.V1;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed partial class PartnerDevelopmentService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public const string RuleVersion = "personal-partner-fengshen-v1";
    public const string MaterialRuleVersion = "personal-partner-experience-cultivation-v2";
    public const string RefundRuleVersion = FormationReceiptPolicy.PartnerRefundFormat;
    public const string SalePreviewFeature="partner-disposal";
    public const PartnerDevelopmentAction SelectProtagonistAuraAction = (PartnerDevelopmentAction)26;
    private static readonly JsonSerializerOptions SaleJson=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};

    public ExecuteFeatureActionResponse PreviewSale(ulong accountId,ExecuteFeatureActionRequest request)
    {
        if(request.Feature!=SalePreviewFeature||request.Action!="preview-sale"||request.OperationId.Length!=16)
            throw Reject(ResultCode.BadPayload,"Partner sale preview requires its dedicated route and16-byte request identity.");
        SaleSelectors selectors;
        try{selectors=JsonSerializer.Deserialize<SaleSelectors>(request.PayloadJson.Span,SaleJson)??throw new JsonException("Null sale selectors.");}
        catch(JsonException error){throw Reject(ResultCode.BadPayload,"Invalid partner sale selectors: "+error.Message);}
        var selection=new ExecutePartnerDevelopmentRequest{OperationId=request.OperationId,Action=PartnerDevelopmentAction.Sell};
        selection.TargetHeroInstanceIds.Add(selectors.hero_ids??[]);ValidateSaleSelectors(selection);
        var data=store.Read();var (account,world,_,partners,_)=heroes.ReadRole(data,accountId);
        var heroesById=IndexHeroesById(world);var disposable=new DisposableIndex(world);
        var sold=selection.TargetHeroInstanceIds.Select(id=>SellTarget(account,heroesById,disposable,id)).ToArray();
        var plan=PartnerInvestmentLedger.Prepare(data,account,world,partners,selection.TargetHeroInstanceIds);
        var price=SalePrice(sold);var preview=new SalePreview(SalePreviewVersion,accountId,selection.TargetHeroInstanceIds.ToArray(),
            clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds(),SaleFingerprint(data,account,world,partners,sold,plan,price,SalePreviewVersion));
        var payload=JsonSerializer.SerializeToUtf8Bytes(preview);var token=Convert.ToBase64String(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey,payload)).ToArray());
        return new(){ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{policy_id=RefundRuleVersion,action="preview-sale",preview_token=token,
            expires_at_ms=preview.ExpiresAtMs,hero_ids=preview.HeroIds.Select(x=>x.ToString(CultureInfo.InvariantCulture)).ToArray(),source_exp_sale_coins=price.ToString(CultureInfo.InvariantCulture),
            real_nonlevel_refunds=plan.Refunds.Select(x=>new{reward_type=x.RewardType,definition_id=x.DefinitionId,quantity=x.Quantity.ToString(CultureInfo.InvariantCulture),
                original_instance_id=x.RewardType==1?HeroSummary.Parser.ParseFrom(x.Hero).HeroInstanceId.ToString(CultureInfo.InvariantCulture):null}).ToArray(),
            unknown_history=plan.Consumed.Select(x=>new{hero_id=x.HeroInstanceId.ToString(CultureInfo.InvariantCulture),domains=x.UnknownHistory}).ToArray(),
            loss="Delete the selected white/green/blue/purple partners. Source EXP determines the sale price; level-up coin costs are not returned again. Only proven active nonlevel costs return; unknown history is not estimated. Account-shared heart privileges remain owned.",
            restored_original_instances=plan.Refunds.Count(x=>x.RewardType==1)}))};
    }

    public ExecutePartnerDevelopmentResponse Execute(ulong accountId, ExecutePartnerDevelopmentRequest request)
    {
        if(request.Action is PartnerDevelopmentAction.FengshenResetPreview or PartnerDevelopmentAction.FengshenResetConfirm)return ExecuteFengshenReset(accountId,request);
        ValidateRequest(request);
        var key = Key(accountId, 228, request.OperationId);
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                var audit = ReadCommitted(committed, request, hash, request.OperationId, 228);
                var replay = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
                Reconcile(replay, world, partners);
                replay.Replayed = true;
                return replay;
            }
            var response = new ExecutePartnerDevelopmentResponse { OperationId = request.OperationId, Action = request.Action };
            var created = new List<ulong>();
            HeroSummary? target = null;
            PartnerInvestmentCapture? investmentCapture=null;
            PartnerRefundPlan? refundPlan=null;
            switch (request.Action)
            {
                case PartnerDevelopmentAction.FragmentCompose:
                {
                    var definition = growth.Partners.Definitions.SingleOrDefault(row => row.FragmentId == request.DefinitionId)
                        ?? throw Reject(ResultCode.BadPayload, "The fragment has no published ordinary partner composition rule.");
                    created.AddRange(InventoryRewards.GrantPartners(account, world, partners, growth, definition.Id, request.Quantity)
                        .Select(hero => hero.HeroInstanceId));
                    var cost = checked((ulong)definition.FragmentsPerHero * request.Quantity);
                    RequireItem(world, definition.FragmentId, cost, ResultCode.ItemNotEnough);
                    DebitItem(world, definition.FragmentId, cost);
                    response.ItemStacks.Add(new ItemStack { ItemId = definition.FragmentId });
                    break;
                }
                case PartnerDevelopmentAction.Upgrade:
                {
                    var heroesById = IndexHeroesById(world);
                    var statesById = IndexStatesById(partners.States);
                    var disposable = new DisposableIndex(world);
                    target = Target(heroesById, request.HeroInstanceId, material: true);
                    var playerLevel = world.Profile.Baseline.Role.Level;
                    if (PartnerCatalog.IsExperienceMaterialDefinition(target.HeroDefinitionId) && playerLevel < 4)
                        throw Reject(ResultCode.UnsupportedCommand, "The source experience-material upgrade entry requires player level4.");
                    if (target.Level >= playerLevel)
                        throw Reject(ResultCode.UnsupportedCommand, "The ordinary partner is already at the player's level cap.");
                    var materials = request.MaterialHeroInstanceIds.Select(id => Material(account, heroesById, statesById, disposable, id)).ToArray();
                    ulong experience = 0;
                    foreach (var material in materials)
                    {
                        var definition = growth.Partners.ByDefinition(material.HeroDefinitionId);
                        experience = checked(experience + definition.BaseExperience +
                            growth.Partners.TotalExperience(material.HeroDefinitionId, material.Level) + material.Experience);
                    }
                    var wireExperience = UpgradeExperienceForWire(experience);
                    RequireCoins(world, experience, ResultCode.ItemNotEnough);
                    investmentCapture=PartnerInvestmentLedger.Capture(account,target.HeroInstanceId,world,partners);
                    refundPlan=PartnerInvestmentLedger.Prepare(data,account,world,partners,request.MaterialHeroInstanceIds);
                    response.PreviousLevel = target.Level;
                    response.ExperienceGained = wireExperience;
                    var progress = checked(target.Experience + experience);
                    while (target.Level < playerLevel)
                    {
                        var required = growth.Partners.RequiredExperience(target.HeroDefinitionId, target.Level);
                        if (progress < required) break;
                        progress -= required;
                        target.Level++;
                    }
                    target.Experience = target.Level == playerLevel ? 0 : progress;
                    world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance -= experience;
                    Remove(world, partners, request.MaterialHeroInstanceIds);
                    PartnerInvestmentLedger.Apply(account,world,partners,refundPlan);
                    response.ItemStacks.Add(refundPlan.Refunds.Where(x=>x.RewardType==4).Select(x=>x.DefinitionId).Distinct().Order().Select(id=>new ItemStack{ItemId=id}));
                    response.ResetRefunds.Add(refundPlan.Refunds.Select(x=>new DLHH.Protocol.Resource.V1.ResourceRewardSummary{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity}));
                    response.RemovedHeroInstanceIds.Add(request.MaterialHeroInstanceIds);
                    response.Level = target.Level;
                    response.Upgraded = target.Level > response.PreviousLevel;
                    break;
                }
                case PartnerDevelopmentAction.Sell:
                {
                    var heroesById=IndexHeroesById(world);var disposable=new DisposableIndex(world);
                    var sold=request.TargetHeroInstanceIds.Select(id=>SellTarget(account,heroesById,disposable,id)).ToArray();
                    target=sold[0];
                    investmentCapture=PartnerInvestmentLedger.Capture(account,target.HeroInstanceId,world,partners);
                    refundPlan=PartnerInvestmentLedger.Prepare(data,account,world,partners,request.TargetHeroInstanceIds);
                    var price=SalePrice(sold);
                    ValidateSalePreview(data,account,world,partners,sold,refundPlan,price,request);
                    Remove(world,partners,request.TargetHeroInstanceIds);
                    PartnerInvestmentLedger.Apply(account,world,partners,refundPlan);
                    var coins=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==2);coins.Balance=checked(coins.Balance+price);
                    response.RemovedHeroInstanceIds.Add(request.TargetHeroInstanceIds);
                    response.Rewards.Add(new DLHH.Protocol.Resource.V1.ResourceRewardSummary{RewardType=52,Quantity=price});
                    response.ResetRefunds.Add(refundPlan.Refunds.Select(x=>new DLHH.Protocol.Resource.V1.ResourceRewardSummary{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity}));
                    response.ItemStacks.Add(refundPlan.Refunds.Where(x=>x.RewardType==4).Select(x=>x.DefinitionId).Distinct().Order().Select(id=>new ItemStack{ItemId=id}));
                    break;
                }
                case PartnerDevelopmentAction.FengshenUpgrade:
                {
                    target = Target(world, request.HeroInstanceId);
                    var definition = growth.Partners.ByDefinition(target.HeroDefinitionId);
                    if (!definition.IsFengshenAllowed || definition.Color is not (5 or 6) ||
                        world.Profile.Baseline.Role.Level < 80 || target.BreakthroughLevel < 8)
                        throw Reject(ResultCode.UnsupportedCommand, "Ascension requires an eligible ordinary orange/red partner, player level 80 and breakthrough +8.");
                    if (target.AscensionLevel == definition.MaximumFengshenLevel)
                        throw Reject(ResultCode.UnsupportedCommand, "The partner has reached its published ascension maximum.");
                    investmentCapture=PartnerInvestmentLedger.Capture(account,target.HeroInstanceId,world,partners);
                    var row = growth.Partners.Fengshen(definition.Id, target.AscensionLevel + 1);
                    RequireItem(world, row.ItemId, row.ItemCost, ResultCode.ItemNotEnough);
                    RequireItem(world, definition.FragmentId, row.FragmentCost, ResultCode.ItemNotEnough);
                    RequireCoins(world, row.CoinCost, ResultCode.ItemNotEnough);
                    DebitItem(world, row.ItemId, row.ItemCost);
                    DebitItem(world, definition.FragmentId, row.FragmentCost);
                    world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2).Balance -= row.CoinCost;
                    response.PreviousLevel = target.AscensionLevel;
                    target.AscensionLevel++;
                    response.Level = target.AscensionLevel;
                    response.Upgraded = true;
                    response.Milestone = target.AscensionLevel % 4 == 0;
                    response.QualityUpgrade = definition.Color == 5 && target.AscensionLevel == 12;
                    response.ItemStacks.Add(new ItemStack { ItemId = row.ItemId });
                    response.ItemStacks.Add(new ItemStack { ItemId = definition.FragmentId });
                    break;
                }
                case SelectProtagonistAuraAction:
                {
                    var protagonist = FindSingleHeroOrDefault(world, 1)
                        ?? throw Reject(ResultCode.InvalidRoleSelection, "Protagonist hero instance 1 is absent.");
                    if (!DivinitySourceCatalog.IsRainbowProtagonistDefinition(protagonist.HeroDefinitionId))
                        throw Reject(ResultCode.UnsupportedCommand, "仅升彩主角可切换攻防光环。");
                    var offensive = request.Method == 2u;
                    account.ProtagonistOffensiveAura = offensive;
                    target = DivinityWireProtocol.SetProtagonistOffensiveAura(world, offensive);
                    break;
                }
            }
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            Reconcile(response, world, partners);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, Record(228, request, response, created, response.RemovedHeroInstanceIds, request.Action==PartnerDevelopmentAction.Sell?null:target, partners));
            if(investmentCapture is not null) PartnerInvestmentLedger.Seal(data,key,investmentCapture,request.Action.ToString(),PartnerInvestmentLedger.DevelopmentSource,
                claims:refundPlan?.Claims,consumed:refundPlan?.Consumed,exactCosts:request.Action==PartnerDevelopmentAction.Upgrade ? [new PartnerPaidCost(52,0,response.ExperienceGained,false)] : request.Action==PartnerDevelopmentAction.Sell ? [] : null);
            return response;
        });
    }

    public BreakthroughHeroResponse Breakthrough(ulong accountId, BreakthroughHeroRequest request)
    {
        if (request.OperationId.Length != 16 || request.HeroInstanceId == 0)
            throw Reject(ResultCode.BadPayload, "Breakthrough requires a 16-byte operation ID and hero instance ID.");
        var key = Key(accountId, 73, request.OperationId);
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                var audit = ReadCommitted(committed, request, hash, request.OperationId, 73);
                var replay = BreakthroughHeroResponse.Parser.ParseFrom(audit.Response);
                var current = Target(world, request.HeroInstanceId);
                if (current.BreakthroughLevel != replay.PreviousLevel + 1)
                    throw Reject(ResultCode.RequestConflict,
                        $"Historical breakthrough +{replay.PreviousLevel} receipt cannot describe current +{current.BreakthroughLevel}; refresh the hero state.");
                Reconcile(replay, world, current);
                replay.Replayed = true;
                return replay;
            }
            var target = Target(world, request.HeroInstanceId);
            var definition = growth.Partners.ByDefinition(target.HeroDefinitionId);
            if (target.BreakthroughLevel >= growth.Partners.MaximumBreakthrough(target.HeroDefinitionId))
                throw Reject(ResultCode.UnsupportedCommand, "Partner breakthrough is already at its source definition limit.");
            var investmentCapture=PartnerInvestmentLedger.Capture(account,target.HeroInstanceId,world,partners);
            var row = growth.Partners.Breakthrough(target.HeroDefinitionId, target.BreakthroughLevel + 1);
            if (world.Profile.Baseline.Role.Level < 5 || target.Level < row.MinimumLevel)
                throw Reject(ResultCode.HeroBreakthroughLevelNotEnough, $"Breakthrough +{row.Level} requires player level 5 and partner level {row.MinimumLevel}.");
            var statesById = IndexStatesById(partners.States);
            var disposable = new DisposableIndex(world);
            var material = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Where(hero => hero.HeroInstanceId != target.HeroInstanceId &&
                hero.HeroDefinitionId == target.HeroDefinitionId &&
                disposable.IsUnoccupiedInWorld(hero.HeroInstanceId) &&
                !ForbiddenPatrolService.IsPartnerOccupied(account, hero.HeroInstanceId) &&
                Pristine(hero, GetSingleState(statesById, hero.HeroInstanceId), account))
                .OrderBy(hero => hero.HeroInstanceId.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .Take(checked((int)row.PartnerCost)).Select(hero => hero.HeroInstanceId).ToArray();
            if (material.Length != row.PartnerCost)
                throw Reject(ResultCode.HeroBreakthroughMaterialNotEnough, $"Breakthrough +{row.Level} requires {row.PartnerCost} undeveloped same-definition partners.");
            RequireItem(world, 40005, row.StoneCost, ResultCode.HeroBreakthroughStoneNotEnough);
            RequireCoins(world, row.CoinCost, ResultCode.HeroBreakthroughSoulCoinNotEnough);
            DebitItem(world, 40005, row.StoneCost);
            world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2).Balance -= row.CoinCost;
            var response = new BreakthroughHeroResponse { OperationId = request.OperationId, PreviousLevel = target.BreakthroughLevel };
            Remove(world, partners, material);
            response.RemovedHeroInstanceIds.Add(material);
            target.BreakthroughLevel++;
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            Reconcile(response, world, target);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, Record(73, request, response, [], material, target, partners));
            PartnerInvestmentLedger.Seal(data,key,investmentCapture,"Breakthrough",PartnerInvestmentLedger.DevelopmentSource);
            return response;
        });
    }

    private static uint UpgradeExperienceForWire(ulong experience) => experience <= uint.MaxValue ? (uint)experience :
        throw Reject(ResultCode.BadPayload, $"Partner upgrade materials produce {experience} experience, exceeding the 32-bit response limit {uint.MaxValue}.");

    private static void ValidateRequest(ExecutePartnerDevelopmentRequest request)
    {
        if (request.Action is not (PartnerDevelopmentAction.FragmentCompose or PartnerDevelopmentAction.Upgrade or PartnerDevelopmentAction.FengshenUpgrade or PartnerDevelopmentAction.Sell or SelectProtagonistAuraAction))
            throw Reject(ResultCode.UnsupportedCommand, "This ordinary partner action is not implemented.");
        if (request.Action == SelectProtagonistAuraAction)
        {
            if (request.OperationId.Length != 16 || request.HeroInstanceId != 1 || request.Method is not (1u or 2u) ||
                request.Position != 0 || request.Times != 0 || request.DefinitionId != 0 || request.Quantity != 0 ||
                request.MaterialHeroInstanceIds.Count != 0 || request.RetainedPositions.Count != 0 ||
                request.TargetHeroInstanceIds.Count != 0 || request.ResetPreviewToken.Length != 0)
                throw Reject(ResultCode.BadPayload, "SelectProtagonistAura requires 16-byte OperationId, HeroInstanceId=1 and Method=1 (Defense) or Method=2 (Attack).");
            return;
        }
        if (request.OperationId.Length != 16 || request.Position != 0 || request.Method != 0 || request.Times != 0 ||
            request.RetainedPositions.Count != 0 || request.Action!=PartnerDevelopmentAction.Sell && (request.TargetHeroInstanceIds.Count != 0 || request.ResetPreviewToken.Length != 0))
            throw Reject(ResultCode.BadPayload, "Ordinary partner request contains missing identity or unrelated action parameters.");
        if(request.Action==PartnerDevelopmentAction.Sell)
        {
            ValidateSaleSelectors(request);
            if(request.ResetPreviewToken.Length==0)throw Reject(ResultCode.BadPayload,"Partner sale requires a current free loss-and-refund preview before confirmation.");
            return;
        }
        if (request.Action == PartnerDevelopmentAction.FragmentCompose)
        {
            if (request.DefinitionId == 0 || request.Quantity is < 1 or > 255 || request.HeroInstanceId != 0 || request.MaterialHeroInstanceIds.Count != 0)
                throw Reject(ResultCode.BadPayload, "Fragment composition requires a fragment ID and quantity 1 through 255 only.");
        }
        else if (request.HeroInstanceId == 0 || request.DefinitionId != 0 || request.Quantity != 0 ||
            (request.Action == PartnerDevelopmentAction.Upgrade ? request.MaterialHeroInstanceIds.Count == 0 ||
                request.MaterialHeroInstanceIds.Any(id => id == 0 || id == request.HeroInstanceId) ||
                request.MaterialHeroInstanceIds.Distinct().Count() != request.MaterialHeroInstanceIds.Count : request.MaterialHeroInstanceIds.Count != 0))
            throw Reject(ResultCode.BadPayload, "Upgrade or ascension has invalid target/material parameters.");
    }

    private HeroSummary Target(EnterWorldResponse world, ulong id, bool material = false)
    {
        var hero = FindSingleHeroOrDefault(world, id)
            ?? throw Reject(ResultCode.InvalidRoleSelection, $"Partner instance {id} is not currently owned.");
        return ValidateTargetHero(hero, id, material);
    }
    private HeroSummary Target(Dictionary<ulong, HeroSummary> heroesById, ulong id, bool material = false)
    {
        if (!heroesById.TryGetValue(id, out var hero))
            throw Reject(ResultCode.InvalidRoleSelection, $"Partner instance {id} is not currently owned.");
        return ValidateTargetHero(hero, id, material);
    }
    private HeroSummary ValidateTargetHero(HeroSummary hero, ulong id, bool material)
    {
        if (id == 1)
            throw Reject(ResultCode.UnsupportedCommand, "This cultivation path requires an ordinary partner.");
        if (!material && PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId))
            throw Reject(ResultCode.UnsupportedCommand, "Experience-material cultivation is not implemented; this instance can be consumed as upgrade material.");
        growth.Partners.ByDefinition(hero.HeroDefinitionId);
        return hero;
    }
    private HeroSummary Material(AccountRecord account, Dictionary<ulong, HeroSummary> heroesById,
        Dictionary<ulong, PartnerDevelopmentState> statesById, DisposableIndex disposable, ulong id)
    {
        var hero = Target(heroesById, id, material: true);
        disposable.RequireDisposable(account, id);
        var state = GetSingleState(statesById, id);
        if (!PartnerCatalog.IsExperienceMaterialDefinition(hero.HeroDefinitionId) && !Pristine(hero, state, account))
            throw Reject(ResultCode.UnsupportedCommand, $"Partner instance {id} has cultivation and cannot be consumed as material.");
        return hero;
    }
    private HeroSummary SellTarget(AccountRecord account, Dictionary<ulong, HeroSummary> heroesById, DisposableIndex disposable, ulong id)
    {
        var hero=Target(heroesById,id,material:true);
        if(growth.Partners.ByDefinition(hero.HeroDefinitionId).Color>=5 || hero.GoldAdvanced)
            throw Reject(ResultCode.UnsupportedCommand,"The original partner sale entry permits white/green/blue/purple only; orange and higher use their separate lifecycle systems.");
        disposable.RequireDisposable(account,id);
        return hero;
    }
    private static void ValidateSaleSelectors(ExecutePartnerDevelopmentRequest request)
    {
        if(request.TargetHeroInstanceIds.Count is <1 or >PartnerCatalog.MaximumOwnedCount || request.TargetHeroInstanceIds.Any(id=>id<=1) ||
            request.TargetHeroInstanceIds.Distinct().Count()!=request.TargetHeroInstanceIds.Count || request.HeroInstanceId!=0 ||
            request.DefinitionId!=0 || request.Quantity!=0 || request.MaterialHeroInstanceIds.Count!=0)
            throw Reject(ResultCode.BadPayload,"Partner sale requires distinct owned ordinary instance IDs and no cultivation parameters.");
    }
    private ulong SalePrice(IEnumerable<HeroSummary> sold)=>sold.Aggregate(0uL,(sum,hero)=>checked(sum+growth.Partners.ByDefinition(hero.HeroDefinitionId).BaseExperience+
        growth.Partners.TotalExperience(hero.HeroDefinitionId,hero.Level)+hero.Experience));
    private const string SalePreviewVersion="personal-partner-sale-preview-v2";
    private static string SaleFingerprint(SaveData data,AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,
        HeroSummary[] sold,PartnerRefundPlan plan,ulong price,string version)
    {
        if(version==RefundRuleVersion)return LegacySaleFingerprint(data,account,world,partners,sold,plan,price);
        var ids=sold.Select(hero=>hero.HeroInstanceId).ToArray();
        var affected=ids.Concat(plan.Refunds.Where(cost=>cost.RewardType==1)
            .Select(cost=>HeroSummary.Parser.ParseFrom(cost.Hero!).HeroInstanceId)).ToHashSet();
        return Hash(JsonSerializer.SerializeToUtf8Bytes(new{
            Targets=PartnerDisposalPreviewScope.Targets(account,world,partners,ids),Capacity=PartnerDisposalPreviewScope.OwnedCount(world),Price=price,
            plan.Claims,plan.Refunds,Unknown=plan.Consumed.Select(snapshot=>new{snapshot.HeroInstanceId,snapshot.UnknownHistory}).ToArray(),
            RelevantOperations=PartnerDisposalPreviewScope.OperationKeys(data,account.AccountId,affected)}));
    }

    private static string LegacySaleFingerprint(SaveData data,AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,
        HeroSummary[] sold,PartnerRefundPlan plan,ulong price)
    {
        var statesById=IndexStatesById(partners.States);
        return Hash(JsonSerializer.SerializeToUtf8Bytes(new{
            Level=world.Profile.Baseline.Role.Level,Heroes=sold.Select(x=>x.ToByteArray()).ToArray(),
            Partners=sold.Select(x=>GetSingleState(statesById,x.HeroInstanceId).ToByteArray()).ToArray(),
            Formation=world.Formation.ToByteArray(),Equipment=world.Equipment.Select(x=>x.ToByteArray()).ToArray(),
            Bones=world.SoulBones.Select(x=>x.ToByteArray()).ToArray(),Tools=world.SoulTools.Select(x=>x.ToByteArray()).ToArray(),
            OwnedIds=All(world).Select(x=>x.HeroInstanceId).Order().ToArray(),Plan=plan,Price=price,
            // Existing operation identities detect real equip/unequip ABA without a second revision store.
            ExistingOperationKeys=data.Operations.Keys.Where(key=>key.StartsWith(account.AccountId.ToString(CultureInfo.InvariantCulture)+"/",StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray()}));
    }
    private void ValidateSalePreview(SaveData data,AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,
        HeroSummary[] sold,PartnerRefundPlan plan,ulong price,ExecutePartnerDevelopmentRequest request)
    {
        byte[] bytes;
        try{bytes=Convert.FromBase64String(request.ResetPreviewToken);}catch(FormatException error){throw Reject(ResultCode.BadPayload,"Invalid partner sale preview token: "+error.Message);}
        if(bytes.Length<=32||!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,bytes.AsSpan(0,bytes.Length-32)),bytes.AsSpan(bytes.Length-32)))
            throw Reject(ResultCode.BadPayload,"Partner sale preview signature is invalid.");
        var preview=JsonSerializer.Deserialize<SalePreview>(bytes.AsSpan(0,bytes.Length-32))??throw new InvalidDataException("Authenticated sale preview is null.");
        if(preview.Version is not(RefundRuleVersion or SalePreviewVersion)||preview.AccountId!=account.AccountId||preview.ExpiresAtMs<=clock.GetUtcNow().ToUnixTimeMilliseconds()||
            !preview.HeroIds.SequenceEqual(request.TargetHeroInstanceIds)||preview.StateFingerprint!=SaleFingerprint(data,account,world,partners,sold,plan,price,preview.Version))
            throw Reject(ResultCode.RequestConflict,"Partner sale preview expired or selected instances, cultivation, placements, active investment claims or refund capacity changed; preview again.");
    }
    private sealed record SaleSelectors(ulong[]? hero_ids);
    private sealed record SalePreview(string Version,ulong AccountId,ulong[] HeroIds,long ExpiresAtMs,string StateFingerprint);
    internal static void RequireDisposable(AccountRecord account,EnterWorldResponse world,ulong id)
    {
        if (id==1)throw Reject(ResultCode.UnsupportedCommand,"The protagonist cannot be consumed or sold.");
        ForbiddenPatrolService.RequirePartnerUnoccupied(account, id);
        if (InFormation(world, id))
            throw Reject(ResultCode.UnsupportedCommand, $"Partner instance {id} is assigned to a main or reinforcement slot and cannot be consumed.");
        if (WearsEquipment(world, id))
            throw Reject(ResultCode.EquipmentWorn, $"Partner instance {id} wears equipment and cannot be consumed; unequip it first.");
        if (WearsSoulBone(world, id))
            throw Reject(ResultCode.SoulBoneWorn, $"Partner instance {id} wears a soul-bone and cannot be consumed; unequip it first.");
        if (WearsSoulTool(world, id))
            throw Reject(ResultCode.SoulToolWorn, $"Partner instance {id} wears a soul tool and cannot be consumed; unequip it first.");
        if (WearsDivineWing(world, id))
            throw Reject(ResultCode.DivineWingLoadoutInvalid, $"Partner instance {id} wears a divine wing and cannot be consumed; unequip it first.");
        if (WearsSoulWeapon(world, id))
            throw Reject(ResultCode.UnsupportedCommand, $"Partner instance {id} wears a soul weapon and cannot be consumed; unequip it first.");
    }
    internal static bool Pristine(HeroSummary hero, PartnerDevelopmentState partner, AccountRecord account) =>
        account.TrainingInvestments?.ContainsKey(hero.HeroInstanceId) != true && Pristine(hero, partner);

    private static bool PristineHero(HeroSummary hero) =>
        hero.HeroInstanceId != 1 && hero.Level == 1 && hero.Experience == 0 && hero.BreakthroughLevel == 0 && hero.StarLevel == 0 &&
        hero.DestinyLevel == 1 && hero.DestinyProgress == 0 && hero.DestinyDay == 0 && hero.AwakeningLevel == 0 &&
        hero.AwakeningItemIds.All(id => id == 0) && hero.AwakeningAttack == 0 && hero.AwakeningHealth == 0 &&
        hero.AwakeningPhysicalDefense == 0 && hero.AwakeningMagicDefense == 0 && hero.AwakeningAttackBasisPoints == 0 &&
        hero.AwakeningHealthBasisPoints == 0 && hero.AwakeningPhysicalDefenseBasisPoints == 0 && hero.AwakeningMagicDefenseBasisPoints == 0 &&
        hero.AscensionLevel == 0 && !hero.GoldAdvanced && !hero.SpecialTrainingLocked && !hero.RecoveryBlocked &&
        hero.Promotions.Count == 0 && hero.SoulSpirits.Count == 0;
    internal static bool Pristine(HeroSummary hero, PartnerDevelopmentState partner) =>
        PristineHero(hero) && partner.TrainingAttack == 0 && partner.TrainingDefense == 0 &&
        partner.TrainingMagicDefense == 0 && partner.TrainingMaxHp == 0 && partner.TrainingPending is null &&
        partner.SoulStars.Count == 0 && partner.SoulGrids.Count == 0;
    internal static bool InFormation(EnterWorldResponse world, ulong id) => world.Formation.Baseline.Formations
        .Any(lineup => lineup.MainHeroInstanceIds.Contains(id) || lineup.ReinforcementHeroInstanceIds.Contains(id));
    private static bool WearsEquipment(EnterWorldResponse world, ulong id) => world.Equipment
        .Any(block => block.BaselineChunk.Equipment.Any(item => item.OwnerHeroInstanceId == id));
    private static bool WearsSoulBone(EnterWorldResponse world, ulong id) => world.SoulBones
        .Any(block => block.BaselineChunk.SoulBones.Any(item => item.OwnerHeroInstanceId == id));
    internal static bool WearsSoulTool(EnterWorldResponse world, ulong id) => world.SoulTools.Any(block=>block.Placements.Any(item=>item.HeroInstanceId==id));
    internal static bool WearsDivineWing(EnterWorldResponse world, ulong id) => world.DivineWings.Any(block=>block.BaselineChunk.DivineWings.Any(item=>item.OwnerHeroInstanceId==id));
    internal static bool WearsSoulWeapon(EnterWorldResponse world, ulong id) => world.SoulWeapons.Any(block=>block.BaselineChunk.SoulWeapons.Any(item=>item.OwnerHeroInstanceId==id));
    private static HeroSummary[] All(EnterWorldResponse world) => world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
    private static HeroSummary? FindSingleHeroOrDefault(EnterWorldResponse world, ulong id)
    {
        HeroSummary? match = null;
        foreach (var block in world.Heroes)
            foreach (var hero in block.BaselineChunk.Heroes)
                if (hero.HeroInstanceId == id)
                {
                    if (match is not null) throw new InvalidOperationException($"Duplicate hero instance {id}.");
                    match = hero;
                }
        return match;
    }
    internal static Dictionary<ulong, HeroSummary> IndexHeroesById(EnterWorldResponse world)
    {
        var count = 0;
        foreach (var block in world.Heroes) count += block.BaselineChunk.Heroes.Count;
        var map = new Dictionary<ulong, HeroSummary>(count);
        foreach (var block in world.Heroes)
            foreach (var hero in block.BaselineChunk.Heroes)
                if (!map.TryAdd(hero.HeroInstanceId, hero))
                    throw new InvalidOperationException($"Duplicate hero instance {hero.HeroInstanceId}.");
        return map;
    }
    internal static HeroSummary GetSingleHero(Dictionary<ulong, HeroSummary> map, ulong id) =>
        map.TryGetValue(id, out var hero) ? hero : throw new InvalidOperationException($"Missing hero instance {id}.");
    internal static Dictionary<ulong, PartnerDevelopmentState> IndexStatesById(ICollection<PartnerDevelopmentState> states)
    {
        var map = new Dictionary<ulong, PartnerDevelopmentState>(states.Count);
        foreach (var state in states)
            if (!map.TryAdd(state.HeroInstanceId, state))
                throw new InvalidOperationException($"Duplicate partner development state {state.HeroInstanceId}.");
        return map;
    }
    internal static PartnerDevelopmentState GetSingleState(Dictionary<ulong, PartnerDevelopmentState> map, ulong id) =>
        map.TryGetValue(id, out var state) ? state : throw new InvalidOperationException($"Missing partner development state {id}.");
    internal readonly struct DisposableIndex
    {
        private readonly HashSet<ulong> _inFormation;
        private readonly HashSet<ulong> _equipped;
        private readonly HashSet<ulong> _bones;
        private readonly HashSet<ulong> _tools;
        private readonly HashSet<ulong> _wings;
        private readonly HashSet<ulong> _weapons;
        public DisposableIndex(EnterWorldResponse world)
        {
            _inFormation = [];
            foreach (var lineup in world.Formation.Baseline.Formations)
            {
                foreach (var id in lineup.MainHeroInstanceIds) if (id != 0) _inFormation.Add(id);
                foreach (var id in lineup.ReinforcementHeroInstanceIds) if (id != 0) _inFormation.Add(id);
            }
            _equipped = [];
            foreach (var block in world.Equipment)
                foreach (var item in block.BaselineChunk.Equipment)
                    if (item.OwnerHeroInstanceId != 0) _equipped.Add(item.OwnerHeroInstanceId);
            _bones = [];
            foreach (var block in world.SoulBones)
                foreach (var item in block.BaselineChunk.SoulBones)
                    if (item.OwnerHeroInstanceId != 0) _bones.Add(item.OwnerHeroInstanceId);
            _tools = [];
            foreach (var block in world.SoulTools)
                foreach (var item in block.Placements)
                    if (item.HeroInstanceId != 0) _tools.Add(item.HeroInstanceId);
            _wings = [];
            foreach (var block in world.DivineWings)
                foreach (var item in block.BaselineChunk.DivineWings)
                    if (item.OwnerHeroInstanceId != 0) _wings.Add(item.OwnerHeroInstanceId);
            _weapons = [];
            foreach (var block in world.SoulWeapons)
                foreach (var item in block.BaselineChunk.SoulWeapons)
                    if (item.OwnerHeroInstanceId != 0) _weapons.Add(item.OwnerHeroInstanceId);
        }
        public bool IsUnoccupiedInWorld(ulong id) =>
            !_inFormation.Contains(id) && !_equipped.Contains(id) && !_bones.Contains(id) &&
            !_tools.Contains(id) && !_wings.Contains(id) && !_weapons.Contains(id);
        public void RequireDisposable(AccountRecord account, ulong id)
        {
            if (id == 1) throw Reject(ResultCode.UnsupportedCommand, "The protagonist cannot be consumed or sold.");
            ForbiddenPatrolService.RequirePartnerUnoccupied(account, id);
            if (_inFormation.Contains(id))
                throw Reject(ResultCode.UnsupportedCommand, $"Partner instance {id} is assigned to a main or reinforcement slot and cannot be consumed.");
            if (_equipped.Contains(id))
                throw Reject(ResultCode.EquipmentWorn, $"Partner instance {id} wears equipment and cannot be consumed; unequip it first.");
            if (_bones.Contains(id))
                throw Reject(ResultCode.SoulBoneWorn, $"Partner instance {id} wears a soul-bone and cannot be consumed; unequip it first.");
            if (_tools.Contains(id))
                throw Reject(ResultCode.SoulToolWorn, $"Partner instance {id} wears a soul tool and cannot be consumed; unequip it first.");
            if (_wings.Contains(id))
                throw Reject(ResultCode.DivineWingLoadoutInvalid, $"Partner instance {id} wears a divine wing and cannot be consumed; unequip it first.");
            if (_weapons.Contains(id))
                throw Reject(ResultCode.UnsupportedCommand, $"Partner instance {id} wears a soul weapon and cannot be consumed; unequip it first.");
        }
    }
    internal static void Remove(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners, IEnumerable<ulong> ids)
    {
        var removeSet = new HashSet<ulong>();
        foreach (var id in ids)
            if (!removeSet.Add(id))
                throw new InvalidOperationException($"Duplicate partner removal target {id}.");
        if (removeSet.Count == 0) return;
        var foundHeroes = new HashSet<ulong>(removeSet.Count);
        foreach (var chunk in world.Heroes)
        {
            var list = chunk.BaselineChunk.Heroes;
            var hasRemoved = false;
            for (var i = 0; i < list.Count; i++)
            {
                var id = list[i].HeroInstanceId;
                if (!removeSet.Contains(id)) continue;
                if (!foundHeroes.Add(id))
                    throw new InvalidOperationException($"Duplicate hero instance {id} during removal.");
                hasRemoved = true;
            }
            if (!hasRemoved) continue;
            var kept = new List<HeroSummary>(list.Count);
            for (var i = 0; i < list.Count; i++)
                if (!removeSet.Contains(list[i].HeroInstanceId))
                    kept.Add(list[i]);
            list.Clear();
            list.Add(kept);
        }
        if (foundHeroes.Count != removeSet.Count)
            throw new InvalidOperationException("Cannot remove a non-existent hero instance.");

        var foundStates = new HashSet<ulong>(removeSet.Count);
        var stateList = partners.States;
        var keptStates = new List<PartnerDevelopmentState>(stateList.Count - removeSet.Count);
        for (var i = 0; i < stateList.Count; i++)
        {
            var state = stateList[i];
            if (removeSet.Contains(state.HeroInstanceId))
            {
                if (!foundStates.Add(state.HeroInstanceId))
                    throw new InvalidOperationException($"Duplicate partner state {state.HeroInstanceId} during removal.");
            }
            else
            {
                keptStates.Add(state);
            }
        }
        if (foundStates.Count != removeSet.Count)
            throw new InvalidOperationException("Cannot remove a non-existent partner development state.");
        stateList.Clear();
        stateList.Add(keptStates);
    }
    private static ulong Quantity(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == id)?.Quantity ?? 0;
    private static void RequireItem(EnterWorldResponse world, uint id, ulong quantity, ResultCode code)
    { if (Quantity(world, id) < quantity) throw Reject(code, $"Partner cultivation requires {quantity} of item {id}."); }
    private static void RequireCoins(EnterWorldResponse world, ulong quantity, ResultCode code)
    { if (world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance < quantity) throw Reject(code, $"Partner cultivation requires {quantity} soul coins."); }
    private static void DebitItem(EnterWorldResponse world, uint id, ulong quantity)
    {
        var stack = world.Inventory.Baseline.Items.Single(item => item.ItemId == id);
        stack.Quantity = checked(stack.Quantity - quantity);
        if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
    }
    private static FormationBaseline Formation(EnterWorldResponse world)
    {
        var formation = world.Formation.Baseline.Clone();
        formation.Heroes.Add(All(world).OrderBy(hero => hero.HeroInstanceId).Select(hero => hero.Clone()));
        return formation;
    }
    private static void Reconcile(ExecutePartnerDevelopmentResponse response, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners)
    {
        foreach (var item in response.ItemStacks) item.Quantity = Quantity(world, item.ItemId);
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        response.Formation = Formation(world);
        response.HeroUpserts.Clear(); response.HeroUpserts.Add(response.Formation.Heroes.Select(hero => hero.Clone()));
        response.States.Clear(); response.States.Add(partners.States.OrderBy(row => row.HeroInstanceId).Select(row => row.Clone()));
    }
    private static void Reconcile(BreakthroughHeroResponse response, EnterWorldResponse world, HeroSummary hero)
    {
        response.Hero = hero.Clone();
        response.BreakthroughStone = new ItemStack { ItemId = 40005, Quantity = Quantity(world, 40005) };
        response.SoulCoin = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Clone();
        response.Formation = Formation(world);
    }

    private OperationRecord Record(uint command, IMessage request, IMessage response, IEnumerable<ulong> created, IEnumerable<ulong> consumed, HeroSummary? target,
        GetPartnerDevelopmentStateResponse partners)
    {
        uint[] talents = target is null ? [] : growth.Partners.ActiveTalentIds(target).ToArray();
        var formation = command == 73 ? ((BreakthroughHeroResponse)response).Formation : ((ExecutePartnerDevelopmentResponse)response).Formation;
        byte[][] materialStates;
        if (formation.Heroes.Any(hero => PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)))
        {
            var statesById = IndexStatesById(partners.States);
            materialStates = formation.Heroes.Where(hero => PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId))
                .Select(hero => GetSingleState(statesById, hero.HeroInstanceId).ToByteArray()).ToArray();
        }
        else
        {
            materialStates = [];
        }
        var receiptVersion=command==228 && ((ExecutePartnerDevelopmentRequest)request).Action is PartnerDevelopmentAction.Upgrade or PartnerDevelopmentAction.Sell ? RefundRuleVersion : MaterialRuleVersion;
        var audit = new PartnerReceipt(receiptVersion, command, request.ToByteArray(), response.ToByteArray(), created.ToArray(), consumed.ToArray(),
            talents, JsonSerializer.SerializeToElement(growth.Partners.Talents.Effects(talents)), materialStates);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(audit);
        var operation = command == 228 ? ((ExecutePartnerDevelopmentRequest)request).OperationId : ((BreakthroughHeroRequest)request).OperationId;
        ValidateReceipt(bytes, operation, command);
        ValidateMaterialSource(audit);
        return new OperationRecord { ReceiptFormat = receiptVersion, RequestSha256 = Hash(audit.Request), Response = bytes,
            CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() };
    }
    private PartnerReceipt ReadCommitted(OperationRecord record, IMessage request, string hash, ByteString operation, uint command)
    {
        if (record.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Partner operation ID was committed with different parameters.");
        if (record.ReceiptFormat is not (RuleVersion or MaterialRuleVersion or RefundRuleVersion)) throw new InvalidDataException("Partner operation receipt format differs from its command.");
        var audit = ReadReceipt(record.Response, operation, command);
        if (record.ReceiptFormat != audit.RuleVersion) throw new InvalidDataException("Partner operation receipt format differs from its frozen source version.");
        ValidateMaterialSource(audit);
        if (!audit.Request.SequenceEqual(request.ToByteArray())) throw new InvalidDataException("Partner receipt request differs from its hashed request.");
        HeroSummary? target;
        if (command == 73)
        {
            target = BreakthroughHeroResponse.Parser.ParseFrom(audit.Response).Hero;
        }
        else
        {
            var parsedRequest = ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request);
            target = parsedRequest.Action is PartnerDevelopmentAction.FragmentCompose or PartnerDevelopmentAction.Sell ? null :
                ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response).HeroUpserts.Single(hero =>
                    hero.HeroInstanceId == parsedRequest.HeroInstanceId);
        }
        uint[] talents = target is null ? [] : growth.Partners.ActiveTalentIds(target).ToArray();
        if (!audit.ActiveTalentIds.SequenceEqual(talents) || audit.TalentEffects.GetRawText() !=
            JsonSerializer.SerializeToElement(growth.Partners.Talents.Effects(talents)).GetRawText())
            throw new InvalidDataException("Partner receipt talents differ from the verified original descriptions.");
        return audit;
    }

    public static void ValidateReceipt(byte[] receipt, ByteString operationId, uint commandId) => ReadReceipt(receipt, operationId, commandId);
    public static void ValidateReceipt(OperationRecord record, ByteString operationId, uint commandId)
    {
        var audit = ReadReceipt(record.Response, operationId, commandId);
        if (record.ReceiptFormat != audit.RuleVersion)
            throw new InvalidDataException("Partner receipt source header differs from its frozen format.");
    }
    private void ValidateMaterialSource(PartnerReceipt audit)
    {
        var formation = audit.CommandId == 73 ? BreakthroughHeroResponse.Parser.ParseFrom(audit.Response).Formation :
            ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response).Formation;
        if (audit.RuleVersion == RuleVersion)
        {
            foreach (var hero in formation.Heroes.Where(hero => PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)))
                if (!hero.Equals(growth.Partners.CreateHero(hero.HeroDefinitionId, hero.HeroInstanceId)))
                    throw new InvalidDataException("Legacy partner receipt material differs from its exact pristine source template.");
            return;
        }
        var states = audit.MaterialStates!.Select(PartnerDevelopmentState.Parser.ParseFrom).ToDictionary(state => state.HeroInstanceId);
        foreach (var hero in formation.Heroes.Where(hero => PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)))
        {
            growth.Cultivation.Validate(states[hero.HeroInstanceId], hero);
            growth.ValidateMaterialProjection(hero, states[hero.HeroInstanceId]);
        }
    }
    private static PartnerReceipt ReadReceipt(byte[] receipt, ByteString operation, uint command)
    {
        PartnerReceipt audit;
        try { audit = JsonSerializer.Deserialize<PartnerReceipt>(receipt) ?? throw new InvalidDataException("Partner receipt is null."); }
        catch (JsonException error) { throw new InvalidDataException("Partner receipt JSON is invalid.", error); }
        if (audit.RuleVersion is not (RuleVersion or MaterialRuleVersion or RefundRuleVersion) || audit.CommandId != command || command is not (73 or 228) || operation.Length != 16 ||
            audit.Request is not { Length: > 0 } || audit.Response is not { Length: > 0 } || audit.CreatedHeroIds is null || audit.ConsumedHeroIds is null ||
            audit.ActiveTalentIds is null || audit.TalentEffects.ValueKind != JsonValueKind.Array ||
            audit.CreatedHeroIds.Any(id => id <= 1) || audit.ConsumedHeroIds.Any(id => id <= 1) ||
            audit.CreatedHeroIds.Distinct().Count() != audit.CreatedHeroIds.Length || audit.ConsumedHeroIds.Distinct().Count() != audit.ConsumedHeroIds.Length ||
            audit.CreatedHeroIds.Intersect(audit.ConsumedHeroIds).Any() || audit.ActiveTalentIds.Any(id => id == 0) ||
            audit.ActiveTalentIds.Distinct().Count() != audit.ActiveTalentIds.Length)
            throw new InvalidDataException("Partner receipt version, command, request or identity audit is invalid.");
        try
        {
            if (command == 73)
            {
                var request = BreakthroughHeroRequest.Parser.ParseFrom(audit.Request);
                var response = BreakthroughHeroResponse.Parser.ParseFrom(audit.Response);
                if (!request.OperationId.Equals(operation) || !response.OperationId.Equals(operation) || request.HeroInstanceId <= 1 ||
                    response.Replayed || response.Hero is null || response.Hero.HeroInstanceId != request.HeroInstanceId ||
                    response.PreviousLevel >= 18 || response.Hero.BreakthroughLevel != response.PreviousLevel + 1 ||
                    response.BreakthroughStone?.ItemId != 40005 || response.SoulCoin?.CurrencyId != 2 ||
                    audit.CreatedHeroIds.Length != 0 || !response.RemovedHeroInstanceIds.SequenceEqual(audit.ConsumedHeroIds))
                    throw new InvalidDataException("Partner breakthrough receipt action or material cursor is invalid.");
                ValidateFormation(response.Formation, audit);
                if (!response.Formation.Heroes.Single(hero => hero.HeroInstanceId == request.HeroInstanceId).Equals(response.Hero))
                    throw new InvalidDataException("Partner breakthrough receipt hero differs from its formation.");
            }
            else
            {
                var request = ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request);
                var response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
                try { ValidateRequest(request); }
                catch (CommandRejectedException error) { throw new InvalidDataException("Partner receipt contains an invalid original request.", error); }
                if (!request.OperationId.Equals(operation) || !response.OperationId.Equals(operation) || response.Action != request.Action || response.Replayed ||
                    !response.RemovedHeroInstanceIds.SequenceEqual(audit.ConsumedHeroIds) ||
                    response.ItemStacks.Any(item => item.ItemId == 0) || response.ItemStacks.Select(item => item.ItemId).Distinct().Count() != response.ItemStacks.Count ||
                    response.CurrencyBalances.Any(currency => currency.CurrencyId == 0) ||
                    response.CurrencyBalances.Select(currency => currency.CurrencyId).Distinct().Count() != response.CurrencyBalances.Count ||
                    response.CurrencyBalances.Count(currency => currency.CurrencyId == 2) != 1 || audit.RuleVersion!=RefundRuleVersion && response.Rewards.Count != 0 ||
                    response.ResetPreviewToken.Length != 0 || response.ResetCosts.Count != 0 || audit.RuleVersion!=RefundRuleVersion && response.ResetRefunds.Count != 0)
                    throw new InvalidDataException("Partner receipt action, currency or material shape is invalid.");
                var materialStatesById = ValidateFormation(response.Formation, audit);
                if (!response.HeroUpserts.SequenceEqual(response.Formation.Heroes) || response.States.Count != response.HeroUpserts.Count)
                    throw new InvalidDataException("Partner receipt lacks the complete matching hero and development state collection.");
                var responseStatesById = new Dictionary<ulong, PartnerDevelopmentState>(response.States.Count);
                foreach (var stateRow in response.States)
                    if (!responseStatesById.TryAdd(stateRow.HeroInstanceId, stateRow))
                        throw new InvalidDataException("Partner receipt lacks the complete matching hero and development state collection.");
                foreach (var hero in response.HeroUpserts)
                    if (!responseStatesById.ContainsKey(hero.HeroInstanceId))
                        throw new InvalidDataException("Partner receipt lacks the complete matching hero and development state collection.");
                foreach (var hero in response.HeroUpserts)
                {
                    var state = responseStatesById[hero.HeroInstanceId];
                    CultivationCatalog.ValidateShape(state, hero);
                    PartnerCatalog.ValidateMaterialShape(hero, state);
                    if (audit.RuleVersion == RuleVersion && PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) && !Pristine(hero, state))
                        throw new InvalidDataException("Legacy partner receipt material contains non-pristine actual frozen development state.");
                    if (audit.RuleVersion is MaterialRuleVersion or RefundRuleVersion && PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) &&
                        !state.Equals(GetSingleState(materialStatesById!, hero.HeroInstanceId)))
                        throw new InvalidDataException("Partner receipt material state differs from its frozen response.");
                }
                var target = request.HeroInstanceId == 0 ? null : response.HeroUpserts.SingleOrDefault(hero => hero.HeroInstanceId == request.HeroInstanceId);
                var valid = request.Action switch
                {
                    PartnerDevelopmentAction.FragmentCompose => audit.CreatedHeroIds.Length == request.Quantity && audit.ConsumedHeroIds.Length == 0 &&
                        response.ItemStacks.Count == 1 && response.ItemStacks[0].ItemId == request.DefinitionId && !response.Upgraded &&
                        response.PreviousLevel == 0 && response.Level == 0 && response.ExperienceGained == 0 && !response.Milestone && !response.QualityUpgrade,
                    PartnerDevelopmentAction.Upgrade => target is not null && target.HeroInstanceId > 1 && audit.CreatedHeroIds.Length == 0 &&
                        audit.ConsumedHeroIds.SequenceEqual(request.MaterialHeroInstanceIds) && (audit.RuleVersion==RefundRuleVersion || response.ItemStacks.Count==0) && response.ExperienceGained > 0 &&
                        response.PreviousLevel is >= 1 and <= 179 && response.Level == target.Level && response.Level >= response.PreviousLevel &&
                        response.Upgraded == (response.Level > response.PreviousLevel) && !response.Milestone && !response.QualityUpgrade,
                    PartnerDevelopmentAction.Sell => audit.RuleVersion==RefundRuleVersion && audit.CreatedHeroIds.Length==0 &&
                        audit.ConsumedHeroIds.SequenceEqual(request.TargetHeroInstanceIds) && response.Rewards.Count==1 &&
                        response.Rewards[0].RewardType==52 && response.Rewards[0].DefinitionId==0 && response.Rewards[0].Quantity>0 &&
                        !response.Upgraded && response.PreviousLevel==0 && response.Level==0 && response.ExperienceGained==0 && !response.Milestone && !response.QualityUpgrade,
                    PartnerDevelopmentAction.FengshenUpgrade => target is not null && target.HeroInstanceId > 1 && audit.CreatedHeroIds.Length == 0 &&
                        audit.ConsumedHeroIds.Length == 0 && response.ItemStacks.Count == 2 && response.ItemStacks.Any(item => item.ItemId == PartnerCatalog.FrozenFengshenV1ItemId) &&
                        response.PreviousLevel < 24 && response.Level == response.PreviousLevel + 1 && response.Level == target.AscensionLevel &&
                        response.Upgraded && response.ExperienceGained == 0 && response.Milestone == (response.Level % 4 == 0) &&
                        (!response.QualityUpgrade || response.Level == 12),
                    SelectProtagonistAuraAction => target is not null && target.HeroInstanceId == 1 &&
                        DivinitySourceCatalog.IsRainbowProtagonistDefinition(target.HeroDefinitionId) &&
                        DivinityWireProtocol.IsOffensiveAura(target) == (request.Method == 2u) &&
                        audit.CreatedHeroIds.Length == 0 && audit.ConsumedHeroIds.Length == 0 &&
                        response.ItemStacks.Count == 0 && !response.Upgraded &&
                        response.PreviousLevel == 0 && response.Level == 0 && response.ExperienceGained == 0 &&
                        !response.Milestone && !response.QualityUpgrade,
                    _ => false
                };
                if (!valid) throw new InvalidDataException("Partner receipt action result does not match its original request.");
            }
        }
        catch (InvalidProtocolBufferException error) { throw new InvalidDataException("Partner receipt protobuf is invalid.", error); }
        return audit;
    }
    private static Dictionary<ulong, PartnerDevelopmentState>? ValidateFormation(FormationBaseline formation, PartnerReceipt audit)
    {
        if (formation is null || formation.Heroes.Count(hero => hero.HeroInstanceId == 1) != 1)
            throw new InvalidDataException("Partner receipt formation lacks its unique protagonist.");
        HeroDevelopmentService.ValidateFormationReceipt(formation, formation.Heroes.Single(hero => hero.HeroInstanceId == 1));
        var formationHeroIds = new HashSet<ulong>(formation.Heroes.Count);
        foreach (var hero in formation.Heroes) formationHeroIds.Add(hero.HeroInstanceId);
        // Legacy73 has no aggregate development states; its hero must be pristine. Legacy228's complete actual states are checked above.
        if (formation.Heroes.Any(hero => hero.Attack == 0 || hero.Health == 0 ||
                !PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) && (hero.PhysicalDefense == 0 || hero.MagicDefense == 0) ||
                PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) && audit.RuleVersion == RuleVersion &&
                    (hero.HeroDefinitionId == 24511 || !PristineHero(hero))) ||
            audit.ConsumedHeroIds.Any(formationHeroIds.Contains) ||
            audit.CreatedHeroIds.Any(id => !formationHeroIds.Contains(id)))
            throw new InvalidDataException("Partner receipt formation contains incomplete or inconsistent hero identities.");
        if (audit.RuleVersion == RuleVersion && audit.MaterialStates is not null)
            throw new InvalidDataException("Legacy partner receipt carries an unknown material-state extension.");
        if (audit.RuleVersion is MaterialRuleVersion or RefundRuleVersion)
        {
            if (audit.MaterialStates is null || audit.MaterialStates.Any(bytes => bytes is not { Length: > 0 }))
                throw new InvalidDataException("Material-capable partner receipt lacks its explicit frozen material state collection.");
            var states = audit.MaterialStates.Select(PartnerDevelopmentState.Parser.ParseFrom).ToArray();
            var materials = formation.Heroes.Where(hero => PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)).ToArray();
            if (states.Length != materials.Length)
                throw new InvalidDataException("Partner receipt material state identities differ from its exact frozen hero collection.");
            var materialStatesById = new Dictionary<ulong, PartnerDevelopmentState>(states.Length);
            foreach (var state in states)
                if (!materialStatesById.TryAdd(state.HeroInstanceId, state))
                    throw new InvalidDataException("Partner receipt material state identities differ from its exact frozen hero collection.");
            foreach (var hero in materials)
                if (!materialStatesById.ContainsKey(hero.HeroInstanceId))
                    throw new InvalidDataException("Partner receipt material state identities differ from its exact frozen hero collection.");
            foreach (var hero in materials)
            {
                var state = materialStatesById[hero.HeroInstanceId];
                CultivationCatalog.ValidateShape(state, hero);
                PartnerCatalog.ValidateMaterialShape(hero, state);
            }
            return materialStatesById;
        }
        return null;
    }

    private sealed record PartnerReceipt(string RuleVersion, uint CommandId, byte[] Request, byte[] Response,
        ulong[] CreatedHeroIds, ulong[] ConsumedHeroIds, uint[] ActiveTalentIds, JsonElement TalentEffects, byte[][]? MaterialStates = null);
    private static string Key(ulong accountId, uint command, ByteString operation) => $"{accountId}/{command}/{Convert.ToHexString(operation.Span)}";
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
