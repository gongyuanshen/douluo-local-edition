using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Divinity.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.Title.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record InitialWorld(EnterWorldResponse World, GetPartnerDevelopmentStateResponse PartnerState);

public static class WorldInitializer
{
    // APK ClientItemCatalog: 1637 definitions, SHA256
    // b3781dfc29dacde1f9d2429d7d8de9301633d2cbe1e76221f3635b6fa22b1d88.
    // Other source values: research/initialization/recovered-required-metadata.json.
    // Local choices: docs/initialization-decisions.md. No gameplay grant or mutation runs here.
    public static InitialWorld Create(ulong playerId, string name, RoleSex sex, DateTimeOffset now)
    {
        if (playerId == 0) throw new ArgumentOutOfRangeException(nameof(playerId));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (definitionId, avatarId, physicalDefense, magicDefense) = sex switch
        {
            RoleSex.Male => (20001u, 10011u, 61uL, 51uL),
            RoleSex.Female => (20101u, 10041u, 51uL, 61uL),
            _ => throw new ArgumentOutOfRangeException(nameof(sex), sex, "A starter requires Male or Female.")
        };
        var localDate = now.ToOffset(TimeSpan.FromHours(8)).Date;
        var monday = localDate.AddDays(-(((int)localDate.DayOfWeek + 6) % 7));
        if (monday.Year < 2000)
            throw new ArgumentOutOfRangeException(nameof(now), "World domain weeks must start on or after 2000-01-01.");
        var businessDay = (uint)(localDate.Year * 10000 + localDate.Month * 100 + localDate.Day);
        var weekId = (uint)(monday.Year * 10000 + monday.Month * 100 + monday.Day);
        var serverTimeMs = checked((ulong)now.ToUnixTimeMilliseconds());

        var hero = new HeroSummary
        {
            HeroInstanceId = 1,
            HeroDefinitionId = definitionId,
            Level = 1,
            DestinyLevel = 1,
            Attack = 99,
            Health = 1129,
            PhysicalDefense = physicalDefense,
            MagicDefense = magicDefense,
            AwakeningItemIds = { 0u, 0u, 0u, 0u },
            // All naked additional attributes are zero. The client adds 1.0 to Hit ppm.
            AdvancedAttributesConfirmed = true
        };
        hero.CombatPower = HeroCombatPower.Calculate(hero);

        var world = new EnterWorldResponse
        {
            Profile = new ProfileDomainBlock
            {
                Baseline = new ProfileBaseline
                {
                    Role = new RoleSummary
                    {
                        PlayerId = playerId, Name = name, Sex = sex, AvatarId = avatarId, Level = 1
                    }
                }
            },
            Home = new HomeDomainBlock { Baseline = new HomeBaseline() },
            Ready = new WorldReadyBarrier { Cursor = new PlayerCursor(), ServerTimeMs = serverTimeMs },
            Inventory = new InventoryDomainBlock
            {
                Baseline = new InventoryBaseline(), CatalogDefinitionCount = 1637
            },
            Wallet = new WalletDomainBlock
            {
                Baseline = new WalletBaseline
                {
                    // Canonical IDs from MainCityUserAdapter.ApplyWallet; other owned items are empty.
                    Currencies =
                    {
                        new CurrencyBalance { CurrencyId = 2, Balance = 0 },
                        new CurrencyBalance { CurrencyId = 59, Balance = 0 },
                        new CurrencyBalance { CurrencyId = 3, Balance = 0 },
                        new CurrencyBalance { CurrencyId = 5, Balance = 100 },
                        new CurrencyBalance { CurrencyId = 8, Balance = 20, RecoveryAnchorMs = serverTimeMs },
                        new CurrencyBalance { CurrencyId = 9, Balance = 10 }
                    }
                }
            },
            Heroes =
            {
                new HeroDomainBlock
                {
                    BaselineChunk = new HeroBaselineChunk { ChunkCount = 1, Heroes = { hero } }
                }
            },
            Formation = new FormationDomainBlock
            {
                Baseline = new FormationBaseline
                {
                    CombatPower = hero.CombatPower,
                    Formations =
                    {
                        new FormationSnapshot
                        {
                            FormationId = 1,
                            MainHeroInstanceIds = { 1uL, 0uL, 0uL, 0uL, 0uL, 0uL },
                            ReinforcementHeroInstanceIds = { 0uL, 0uL, 0uL, 0uL, 0uL, 0uL },
                            BattlePositions = { 1u, 2u, 3u, 4u, 5u, 6u }
                        }
                    }
                }
            },
            Title = new TitleDomainBlock { Baseline = new TitleBaseline() },
            Divinity = new DivinityDomainBlock { Baseline = new DivinityBaseline() },
            Dress = new DressDomainBlock { Baseline = new DressBaseline() },
            Equipment =
            {
                new EquipmentDomainBlock
                {
                    BagCapacity = 500, BaselineChunk = new EquipmentBaselineChunk { ChunkCount = 1 }
                }
            },
            SoulBones =
            {
                new SoulBoneDomainBlock
                {
                    BaselineChunk = new SoulBoneBaselineChunk { ChunkCount = 1 }, RobState = new SoulBoneRobState()
                }
            },
            HiddenWeapons =
            {
                new HiddenWeaponDomainBlock { BaselineChunk = new HiddenWeaponBaselineChunk { ChunkCount = 1 } }
            },
            SoulTools =
            {
                new SoulToolDomainBlock { BaselineChunk = new SoulToolBaselineChunk { ChunkCount = 1 } }
            },
            DivineWings =
            {
                new DivineWingDomainBlock { BaselineChunk = new DivineWingBaselineChunk { ChunkCount = 1 } }
            },
            SoulWeapons =
            {
                new SoulWeaponDomainBlock
                {
                    BaselineChunk = new SoulWeaponBaselineChunk { ChunkCount = 1 },
                    ForgeState = new SoulWeaponForgeState { CurrentSmith = 1 }, BagCapacity = 270
                }
            },
            StageProgress =
            {
                new StageProgressDomainBlock
                {
                    BaselineChunk = new StageProgressBaselineChunk { ChunkCount = 1 },
                    StoryAttempts = new StoryDungeonAttempts { BusinessDay = businessDay, DailyLimit = 5 }
                }
            },
            Shop = new ShopDomainBlock { Baseline = new ShopBaseline { BusinessDay = businessDay } },
            Mailbox = new MailDomainBlock { Baseline = new MailboxBaseline { ChunkCount = 1 } },
            Social = new SocialBaseline
            {
                BusinessDay = businessDay, FriendLimit = 70, EnergyClaimRemaining = 20, EnergyClaimTotal = 20,
                ChatAccess = new ChatAccess { Allowed = false, Reason = ChatAccessReason.LevelLocked, RequiredLevel = 20 }
            },
            Guild = new GuildEntryBlock
            {
                Snapshot = new GuildEntrySnapshot
                {
                    Membership = new GuildMembershipSnapshot(),
                    BaseRules = new GuildBaseRules
                    {
                        CreateDiamondCost = 500, RenameDiamondCost = 200, RenameCooldownSeconds = 2592000,
                        ImpeachDiamondCost = 200, DeputyImpeachInactivitySeconds = 432000,
                        MemberImpeachInactivitySeconds = 604800, UnlockPlayerLevel = 38,
                        // faction.lua-derived per-level maxima, not cumulative experience thresholds.
                        Levels =
                        {
                            new GuildLevelRule { Level = 1, MaximumExperience = 5000, MemberCapacity = 30 },
                            new GuildLevelRule { Level = 2, MaximumExperience = 20000, MemberCapacity = 32 },
                            new GuildLevelRule { Level = 3, MaximumExperience = 50000, MemberCapacity = 34 },
                            new GuildLevelRule { Level = 4, MaximumExperience = 150000, MemberCapacity = 36 },
                            new GuildLevelRule { Level = 5, MaximumExperience = 300000, MemberCapacity = 38 },
                            new GuildLevelRule { Level = 6, MaximumExperience = 600000, MemberCapacity = 40 },
                            new GuildLevelRule { Level = 7, MaximumExperience = 900000, MemberCapacity = 42 },
                            new GuildLevelRule { Level = 8, MaximumExperience = 1200000, MemberCapacity = 44 },
                            new GuildLevelRule { Level = 9, MaximumExperience = 1500000, MemberCapacity = 46 },
                            new GuildLevelRule { Level = 10, MaximumExperience = 2000000, MemberCapacity = 48 }
                        }
                    }
                }
            },
            ForbiddenLand = new ForbiddenLandDomainBlock
            {
                Baseline = new ForbiddenLandState { BusinessDay = businessDay }
            },
            Mine = new MineDomainBlock
            {
                Baseline = new MineBaseline
                {
                    BusinessDay = businessDay, WeekId = weekId,
                    Normal = new MineState
                    {
                        Mode = MineMode.Normal, DigRemaining = 10, AttackRemaining = 10,
                        DigLimit = 10, AttackLimit = 10
                    },
                    High = new MineState
                    {
                        Mode = MineMode.High, DigRemaining = 10, AttackRemaining = 10,
                        DigLimit = 10, AttackLimit = 10
                    }
                }
            }
        };
        var partnerState = new GetPartnerDevelopmentStateResponse
        {
            States = { new PartnerDevelopmentState { HeroInstanceId = 1 } }
        };
        return new InitialWorld(world, partnerState);
    }
}
