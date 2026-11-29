using System.Diagnostics.Tracing;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.ShenYu.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SystemBarrageDelivery(SystemBarrageBatchPush Batch, ulong Cursor);

public sealed class SystemBarrageService
{
    public const string Version = "SE-roulette-local-v1";
    public const string LuckyDrawVersion = FestivalPlayerSendCatalog.LuckyDrawBarrageVersion;
    public const uint LocalTemplateId = 20001;
    public const uint ShenyuTemplateId = 20002;
    public const uint LuckyDrawTemplateId = FestivalPlayerSendCatalog.LuckyDrawTemplateId;
    public const uint FestivalPlayerTemplateId = FestivalPlayerSendCatalog.FestivalPlayerTemplateId;
    public const uint MinimumLevel = 15;

    private readonly LocalStore _store;
    private readonly HeroGrowth _growth;
    private readonly IReadOnlyDictionary<uint, string>? _itemNames;
    private (object Version, ulong AfterSequence, Lazy<ByteString>? Payload)? _latestSuffix;

    public SystemBarrageService(LocalStore store, HeroGrowth growth, string? catalogRoot = null)
    {
        _store = store;
        _growth = growth;
        if (!string.IsNullOrWhiteSpace(catalogRoot))
            _itemNames = LoadItemNames(catalogRoot);
    }

    private static IReadOnlyDictionary<uint, string> LoadItemNames(string catalogRoot)
    {
        var map = new Dictionary<uint, string>();
        var itemBytes = File.ReadAllBytes(Path.Combine(catalogRoot, "ItemCatalog.bytes"));
        foreach (var item in ClientItemCatalog.Parser.ParseFrom(itemBytes).Definitions)
            map[item.DefinitionId] = item.Name;
        foreach (var item in new SixBoxDependencyCatalog(catalogRoot).Definitions)
            map[item.DefinitionId] = item.Name;
        foreach (var item in new TitleSourceGiftCatalog(catalogRoot).Definitions)
            map[item.DefinitionId] = item.Name;
        foreach (var item in DivineWingSourceCatalog.Shared.ExtraDefinitions)
            map[item.DefinitionId] = item.Name;
        var mediumPack = WonderlandMediumResourcePackCatalog.Definition();
        map[mediumPack.DefinitionId] = mediumPack.Name;
        return map;
    }

    public ulong CurrentSequence(ulong accountId) => _store.ReadActivityProjection(data =>
    {
        var account = WorldService.RequireAccount(data, accountId);
        if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "System barrage requires an actual created role.");
        // An unactivated legacy save has no signed current receipts and therefore no system-event history.
        return data.FormationReceiptAudit is null ? 0UL : checked((ulong)data.FormationReceiptAudit.CurrentReceipts.Length);
    });

    public SystemBarrageDelivery Poll(ulong accountId, ulong afterSequence)
    {
        var (payload, cursor) = PollWire(accountId, afterSequence);
        return new SystemBarrageDelivery(payload is null ? new SystemBarrageBatchPush() : SystemBarrageBatchPush.Parser.ParseFrom(payload), cursor);
    }

    internal (ByteString? Payload, ulong Cursor) PollWire(ulong accountId, ulong afterSequence)
    {
        var (payload, cursor) = _store.ReadActivityProjectionWithVersion<(Lazy<ByteString>? Payload, ulong Cursor)>((data, version) =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "System barrage requires an actual created role.");
            var rows = data.FormationReceiptAudit?.CurrentReceipts;
            var cursor = checked((ulong)(rows?.Length ?? 0));
            if (afterSequence > cursor)
                throw new InvalidDataException(rows is null ? "System-barrage cursor exceeds an unactivated legacy receipt history."
                    : "System-barrage cursor exceeds the durable signed receipt history.");
            if (afterSequence == cursor) return (null, cursor);

            // Cache only the latest exact committed root and receipt range, never viewer eligibility.
            if (_latestSuffix is not { } suffix || !ReferenceEquals(suffix.Version, version) || suffix.AfterSequence != afterSequence)
            {
                var batch = ProjectSuffix(data, rows!, afterSequence);
                var bytes = batch.Messages.Count == 0 ? null : new Lazy<ByteString>(() => batch.ToByteString());
                _latestSuffix = suffix = (version, afterSequence, bytes);
                SuffixEvents.Log.Projected(checked((int)(cursor - afterSequence)), batch.Messages.Count);
            }
            return (suffix.Payload is not null && WorldService.ReadSavedWorld(account).Profile.Baseline.Role.Level >= MinimumLevel
                ? suffix.Payload : null, cursor);
        });
        // The temporary batch never escapes, and encoding stays outside the store lock.
        return (payload?.Value, cursor);
    }

    private SystemBarrageBatchPush ProjectSuffix(SaveData data, LegacyFormationReceipt[] rows, ulong afterSequence)
    {
        var batch = new SystemBarrageBatchPush();
        // Open/Commit validate the signed append order and owning draw source. Poll inspects only the new suffix, O(new receipts).
        for (var index = checked((int)afterSequence); index < rows.Length; index++)
        {
            var row = rows[index];
            var operation = data.Operations[row.OperationKey];
            if (RecruitU06Service.IsReceipt(operation))
            {
                // The store validates signatures/source replay; recheck each claimed new source, never replay all history per poll.
                RecruitU06Service.ValidateCommitted(operation, row.OperationKey);
                var fact = operation.RecruitU06Receipt!;
                if (row.AccountId != fact.AccountId || row.Command != fact.Command)
                    throw new InvalidDataException("A system-barrage U06 source conflicts with its protected owner or command.");
                if (fact.Command != 251) continue;
                var world = EnterWorldResponse.Parser.ParseFrom(fact.WorldBefore);
                var shenyuName = world.Profile.Baseline.Role.Name;
                var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1);
                var shenyuColor = _growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId, protagonist.BreakthroughLevel, protagonist.AscensionLevel).DisplayQuality;
                var request = RedeemShenYuRequest.Parser.ParseFrom(fact.Request);
                var target = _growth.Partners.ByDefinition(request.PartnerDefinitionId).Name;
                if (operation.CommittedAtMs <= 0 || string.IsNullOrWhiteSpace(shenyuName) || shenyuColor == 0 || string.IsNullOrWhiteSpace(target))
                    throw new InvalidDataException("A Shenyu system event lost its actual timestamp or frozen player/target identity.");
                batch.Messages.Add(new SystemBarrageMessage
                {
                    EventId = checked((ulong)index + 1), TemplateId = ShenyuTemplateId,
                    Player = new SystemBarrageActor { PlayerId = fact.AccountId, Name = shenyuName, Quality = shenyuColor },
                    OccurredAtMs = checked((ulong)operation.CommittedAtMs),
                    Text = FormattableString.Invariant($"修罗【{shenyuName}】在神谕中成功兑换红色魂师【{target}】x1")
                });
                continue;
            }
            if (LuckyDrawService.IsReceipt(operation))
            {
                LuckyDrawService.ValidateOperation(operation, row.OperationKey, row.Command, _growth);
                var fact = operation.LuckyDrawTransaction!;
                if (row.AccountId != fact.AccountId || row.Command != 259 || fact.SourceSha256 != LuckyDrawCatalog.SourceSha256)
                    throw new InvalidDataException("A system-barrage LuckyDraw source conflicts with its protected owner, command or source digest.");
                if (operation.CommittedAtMs <= 0 || string.IsNullOrWhiteSpace(fact.RoleName) || fact.RoleColor == 0)
                    throw new InvalidDataException("A LuckyDraw system event lost its actual timestamp or frozen player identity.");
                AdminNoticeService.Plain(fact.RoleName);

                var names = _itemNames ?? throw new InvalidDataException("SystemBarrageService requires catalogRoot to resolve LuckyDraw featured item names.");
                foreach (var entry in fact.Draws)
                {
                    if (!entry.Featured) continue;
                    if (entry.Ordinal < 0 || entry.Ordinal >= 10 || entry.RewardType != 4 || entry.Quantity == 0 ||
                        !names.TryGetValue(entry.DefinitionId, out var itemName) || string.IsNullOrWhiteSpace(itemName))
                        throw new InvalidDataException($"LuckyDraw featured prize {entry.RewardType}/{entry.DefinitionId} has an invalid ordinal or unresolved item name.");
                    var text = FormattableString.Invariant($"玩家{fact.RoleName}抽中了道具{itemName}x{entry.Quantity}");
                    AdminNoticeService.Plain(text);
                    batch.Messages.Add(new SystemBarrageMessage
                    {
                        EventId = checked(((ulong)index + 1UL) * 10UL + (ulong)entry.Ordinal),
                        TemplateId = LuckyDrawTemplateId,
                        Player = new SystemBarrageActor { PlayerId = fact.AccountId, Name = fact.RoleName, Quality = fact.RoleColor },
                        OccurredAtMs = checked((ulong)operation.CommittedAtMs),
                        Text = text
                    });
                }
                continue;
            }
            if (FestivalPlayerSendService.IsSendReceipt(operation))
            {
                FestivalPlayerSendService.ValidateSendOperation(operation, row.OperationKey, row.Command, _growth);
                var fact = operation.FestivalSendUseReceipt!;
                if (row.AccountId != fact.SenderAccountId || row.Command != 53)
                    throw new InvalidDataException("A system-barrage festival-send source conflicts with its protected owner or command.");
                var template = FestivalNoticeCatalog.Require(fact.FestivalTemplateId);
                var text = FestivalNoticeCatalog.Render(template, fact.SenderActor.Name, fact.TargetActor?.Name);
                AdminNoticeService.Plain(text);
                var msg = new SystemBarrageMessage
                {
                    EventId = checked((ulong)index + 1UL),
                    TemplateId = FestivalPlayerTemplateId,
                    Player = new SystemBarrageActor
                    {
                        PlayerId = fact.SenderActor.PlayerId,
                        Name = fact.SenderActor.Name,
                        Quality = fact.SenderActor.Quality
                    },
                    OccurredAtMs = checked((ulong)operation.CommittedAtMs),
                    Text = text
                };
                if (fact.TargetActor is { } target)
                {
                    msg.Target = new SystemBarrageActor
                    {
                        PlayerId = target.PlayerId,
                        Name = target.Name,
                        Quality = target.Quality
                    };
                }
                batch.Messages.Add(msg);
                continue;
            }
            var weekday = PremiumRouletteService.IsReceipt(operation);
            var weekend = PremiumRouletteService.IsWeekendReceipt(operation);
            var weekendDiamond = PremiumRouletteService.IsWeekendDiamondReceipt(operation);
            if (!weekday && !weekend && !weekendDiamond) continue;
            if (row.Command != 179 || (weekday ? 1 : 0) + (weekend ? 1 : 0) + (weekendDiamond ? 1 : 0) != 1)
                throw new InvalidDataException("A system-barrage roulette source has a conflicting command or draw format.");
            string name; uint color; PremiumRoulettePrize prize;
            if (weekday)
            {
                if (operation.ReceiptFormat != PremiumRouletteService.Version || operation.PremiumRouletteDraw is not { } fact ||
                    fact.SourceSha256 != PremiumRouletteCatalog.SourceSha256)
                    throw new InvalidDataException("A weekday roulette receipt claims its source without the exact original draw fact.");
                prize = PremiumRouletteCatalog.Shared.ForLevel(fact.Level).Slots[checked((int)fact.Slot - 1)];
                name = fact.PlayerName; color = fact.PlayerColor;
            }
            else if (weekendDiamond)
            {
                if (operation.ReceiptFormat != PremiumRouletteService.WeekendDiamondVersion || operation.WeekendDiamondRouletteDraw is not { TierId: >= 2 and <= 4 } fact ||
                    fact.SourceSha256 != PremiumRouletteService.WeekendDiamondSourceSha256)
                    throw new InvalidDataException("A paid weekend roulette receipt claims its source without the exact paid-tier fact.");
                prize = WeekendRouletteCatalog.Shared.Pools[checked((int)fact.TierId - 1)].Slots[checked((int)fact.Slot - 1)];
                name = fact.PlayerName; color = fact.PlayerColor;
            }
            else
            {
                if (operation.ReceiptFormat != PremiumRouletteService.WeekendVersion || operation.WeekendRouletteDraw is not { } fact ||
                    fact.SourceSha256 != WeekendRouletteCatalog.SourceSha256)
                    throw new InvalidDataException("A weekend roulette receipt claims its source without the exact original free draw fact.");
                prize = WeekendRouletteCatalog.Shared.Pools[0].Slots[checked((int)fact.Slot - 1)];
                name = fact.PlayerName; color = fact.PlayerColor;
            }
            if (!prize.Announce) continue;
            if (operation.CommittedAtMs <= 0 || string.IsNullOrWhiteSpace(name) || color == 0)
                throw new InvalidDataException("A roulette system event lost its actual timestamp or frozen player identity.");
            var rewardName = prize.Reward.RewardType switch
            {
                95 when prize.Reward.CurrencyId == 3 => "钻石",
                52 when prize.Reward.CurrencyId == 2 => "魂币",
                _ => throw new InvalidDataException("The published roulette announcement source contains an unsupported reward identity.")
            };
            batch.Messages.Add(new SystemBarrageMessage
            {
                EventId = checked((ulong)index + 1), TemplateId = LocalTemplateId,
                Player = new SystemBarrageActor { PlayerId = row.AccountId, Name = name, Quality = color },
                OccurredAtMs = checked((ulong)operation.CommittedAtMs),
                Text = FormattableString.Invariant($"修罗【{name}】在豪华轮盘中好运爆发，抽到了{rewardName}x{prize.Reward.Quantity}")
            });
        }
        return batch;
    }

    [EventSource(Name = "Douluo-SystemBarrageProjection")]
    private sealed class SuffixEvents : EventSource
    {
        internal static readonly SuffixEvents Log = new();

        [NonEvent]
        internal void Projected(int receiptRows, int messages)
        {
            if (IsEnabled()) Write("ProjectedSuffix", new EventSourceOptions { Level = EventLevel.Verbose },
                new { ReceiptRows = receiptRows, Messages = messages });
        }
    }
}
