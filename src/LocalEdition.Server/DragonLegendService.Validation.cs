using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.DragonLegend.V1;

namespace LocalEdition.Server;

public sealed partial class DragonLegendService
{
    private const string ContractSha256 = "61E0A2F78F67C1F0609511EF5C798E998A265BDDC885782C11FDFCFA7D83844D";
    private const string SourceSha256 = "BD26DB56222A087B737F58CF0982595C63620295CA9679581619EBE1FFF66C2F";

    internal static DragonLegendWorldState NewState(string beforeActivationSha256, long at) => new()
    {
        Version = Version, ContractSha256 = ContractSha256, SourceSha256 = SourceSha256,
        BeforeActivationSha256 = beforeActivationSha256, ActivatedAtMs = at, ObservedAtMs = at, Signature = ""
    };

    public static bool IsReceipt(OperationRecord operation) =>
        operation.DragonLegendReceipt is not null || operation.ReceiptFormat == Version;

    private static byte[] StatePayload(DragonLegendWorldState state) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        state.Version, state.ContractSha256, state.SourceSha256, state.BeforeActivationSha256, state.ActivatedAtMs, state.ObservedAtMs,
        state.Sequence, state.Teams, state.Invites, state.Memberships, state.Players, state.Battles
    });

    internal static string DomainHash(DragonLegendWorldState state) => FormationReceiptPolicy.Hash(StatePayload(state));
    private static byte[] Sign(SaveData data, DragonLegendWorldState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend requires the independent save authority.")).SigningKey,
        StatePayload(state));
    internal static void Seal(SaveData data) => data.DragonLegend!.Signature = Convert.ToHexString(Sign(data, data.DragonLegend));

    internal static void ValidateState(SaveData data)
    {
        var operations = data.Operations.Where(row => IsReceipt(row.Value) || HasCrossPersonalReceipt(row.Value)).ToArray();
        if (data.DragonLegend is not { } state)
        {
            ValidatePurchaseActivation(data, null, null);
            ValidateShopActivation(data, null, null);
            ValidateTitleActivation(data, null);
            ValidateTeamP2bActivation(data, null, null);
            ValidateBotFillActivation(data, null, null);
            if (operations.Length != 0 || data.Accounts.Any(account => account.DragonLegendRuleVersion is not null))
                throw new InvalidDataException("DragonLegend activation or receipts lost the signed domain.");
            return;
        }

        if (state.Version != Version || state.ContractSha256 != ContractSha256 || state.SourceSha256 != SourceSha256 ||
            !Hex(state.BeforeActivationSha256) || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)) ||
            state.Sequence != (ulong)operations.Length ||
            data.Accounts.Any(account => account.DragonLegendRuleVersion != (account.World is null ? null : Version)))
            throw new InvalidDataException("DragonLegend signed domain, activation or receipt count is inconsistent.");

        var expected = DomainHash(NewState(state.BeforeActivationSha256, state.ActivatedAtMs));
        var lastAt = state.ActivatedAtMs;
        var activation = data.DragonLegendPurchaseActivation;
        var shopActivation = data.DragonLegendShopActivation;
        var titleActivation = data.DragonLegendTitleActivation;
        var teamP2bActivation = data.DragonLegendTeamP2bActivation;
        (ulong Sequence, long AtMs, string DomainSha256)? purchaseBoundary = activation?.BeforeDragonSequence == 0
            ? (0, lastAt, expected) : null;
        (ulong Sequence, long AtMs, string DomainSha256)? shopBoundary = shopActivation?.BeforeDragonSequence == 0
            ? (0, lastAt, expected) : null;
        (ulong Sequence, long AtMs, string DomainSha256)? titleBoundary = titleActivation?.BeforeDragonSequence == 0
            ? (0, lastAt, expected) : null;
        (ulong Sequence, long AtMs, string DomainSha256)? teamP2bBoundary = teamP2bActivation?.BeforeDragonSequence == 0
            ? (0, lastAt, expected) : null;
        var botFillActivation = data.DragonLegendBotFillActivation;
        (ulong Sequence, long AtMs, string DomainSha256)? botFillBoundary = botFillActivation?.BeforeDragonSequence == 0
            ? (0, lastAt, expected) : null;
        ulong sequence = 0;
        ulong chatWatermark = 0;
        foreach (var (key, operation) in operations.OrderBy(row => row.Value.DragonLegendReceipt?.Sequence ?? row.Value.CrossDragonLegendMirror!.HomeSequence))
        {
            if (HasCrossPersonalReceipt(operation))
            {
                var fact = operation.CrossDragonLegendMirror!;
                if (IsReceipt(operation) || operation.CrossMirrorReceipt is not { Feature: CrossDragonLegendService.MirrorFeature } ||
                    fact.HomeSequence != ++sequence || fact.AtMs < lastAt || operation.CommittedAtMs != fact.AtMs ||
                    fact.BeforeDomainSha256 != expected || !Hex(fact.AfterDomainSha256!) ||
                    (fact.Kind is "buy-attempt" && (activation is null || sequence <= activation.BeforeDragonSequence || fact.AtMs < activation.AtMs)) ||
                    (fact.Kind is "buy-store-item" && (shopActivation is null || sequence <= shopActivation.BeforeDragonSequence || fact.AtMs < shopActivation.AtMs)))
                    throw new InvalidDataException($"CrossDragonLegend home receipt {key} differs from the signed DragonLegend sequence.");
                lastAt = fact.AtMs;
                expected = fact.AfterDomainSha256!;
                RememberBoundaries();
                continue;
            }
            var receipt = operation.DragonLegendReceipt ?? throw new InvalidDataException("DragonLegend operation has no source receipt.");
            var request = ExecuteDragonLegendRequest.Parser.ParseFrom(receipt.Request);
            if (operation.ReceiptFormat != Version || key != Key(receipt.AccountId, request.OperationId) ||
                receipt.Sequence != ++sequence || receipt.AtMs < lastAt || operation.CommittedAtMs != receipt.AtMs ||
                receipt.ChatWatermark < chatWatermark || receipt.ChatWatermark > ChatWatermark(data) ||
                operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request) || receipt.BeforeDomainSha256 != expected ||
                !operation.Response.AsSpan().SequenceEqual(ReceiptResponse(request.Action, receipt)) ||
                receipt.Online is null || !receipt.Online.SequenceEqual(receipt.Online.Distinct().Order()))
                throw new InvalidDataException($"DragonLegend operation {key} differs from the signed receipt sequence.");
            if ((request.Action == "buy-attempt") != (receipt.Purchase is not null) ||
                receipt.Purchase is not null && (activation is null || receipt.Battle is not null ||
                    receipt.Sequence <= activation.BeforeDragonSequence) ||
                activation is not null && receipt.Sequence > activation.BeforeDragonSequence && receipt.AtMs < activation.AtMs)
                throw new InvalidDataException($"DragonLegend purchase receipt {key} differs from its activation or action.");
            if ((request.Action == "buy-store-item") != (receipt.ShopPurchase is not null) ||
                receipt.ShopPurchase is not null && (shopActivation is null || receipt.Battle is not null ||
                    receipt.Sequence <= shopActivation.BeforeDragonSequence) ||
                shopActivation is not null && receipt.Sequence > shopActivation.BeforeDragonSequence && receipt.AtMs < shopActivation.AtMs)
                throw new InvalidDataException($"DragonLegend shop receipt {key} differs from its activation or action.");
            var titlesActive = titleActivation is not null && receipt.Sequence > titleActivation.BeforeDragonSequence;
            if (titlesActive && receipt.AtMs < titleActivation!.AtMs ||
                receipt.Battle is { } battle && battle.First.Concat(battle.Second).Where(row => row.Bot is null)
                    .Any(row => (row.Fighter.Title is not null) != titlesActive))
                throw new InvalidDataException($"DragonLegend match title presence differs from its activation at {key}.");
            var botFillActive = botFillActivation is not null && receipt.Sequence > botFillActivation.BeforeDragonSequence;
            if (botFillActive && receipt.AtMs < botFillActivation!.AtMs ||
                receipt.Battle is { } botBattle && (botBattle.BotFillRuleVersion is not null) &&
                    (!botFillActive || request.Action != "advance" || botBattle.BotFillRuleVersion != DragonLegendBotFill.Version) ||
                receipt.Battle is { BotFillRuleVersion: null } realBattle && realBattle.First.Concat(realBattle.Second).Any(row => row.Bot is not null))
                throw new InvalidDataException($"DragonLegend robot-fill match at {key} violates signed F29 activation chronology.");
            var teamP2bActive = teamP2bActivation is not null && receipt.Sequence > teamP2bActivation.BeforeDragonSequence;
            if (teamP2bActive && receipt.AtMs < teamP2bActivation!.AtMs ||
                !teamP2bActive && request.Action is "quick-invite" or "mute-invitations")
                throw new InvalidDataException($"DragonLegend Phase 2B action {request.Action} at {key} violates signed activation chronology.");
            expected = receipt.AfterDomainSha256;
            lastAt = receipt.AtMs;
            chatWatermark = receipt.ChatWatermark;
            RememberBoundaries();
        }

        void RememberBoundaries()
        {
            if (sequence == activation?.BeforeDragonSequence) purchaseBoundary = (sequence, lastAt, expected);
            if (sequence == shopActivation?.BeforeDragonSequence) shopBoundary = (sequence, lastAt, expected);
            if (sequence == titleActivation?.BeforeDragonSequence) titleBoundary = (sequence, lastAt, expected);
            if (sequence == teamP2bActivation?.BeforeDragonSequence) teamP2bBoundary = (sequence, lastAt, expected);
            if (sequence == botFillActivation?.BeforeDragonSequence) botFillBoundary = (sequence, lastAt, expected);
        }

        if (state.ObservedAtMs != lastAt || DomainHash(state) != expected)
            throw new InvalidDataException("DragonLegend state differs from the final receipt.");
        ValidatePurchaseActivation(data, state, purchaseBoundary);
        ValidateShopActivation(data, state, shopBoundary);
        ValidateTitleActivation(data, titleBoundary);
        ValidateTeamP2bActivation(data, state, teamP2bBoundary);
        ValidateBotFillActivation(data, state, botFillBoundary);
        if (teamP2bActivation is null && (state.Invites.Values.Any(i => i.Broadcast) ||
            state.Players.Any(p => p.Value.InvitationsMuted && !operations.Any(row => HasCrossPersonalReceipt(row.Value) &&
                row.Value.CrossDragonLegendMirror!.Kind == "mute-invitations" && row.Value.CrossMirrorReceipt!.RoleAccountId == p.Key))))
            throw new InvalidDataException("DragonLegend stored mute or broadcast-invite state exists without Phase 2B activation.");
        if (state.Players.Values.Any(player => player.Purchases is { } purchase &&
                (activation is null || purchase.Count is 0 or > 10 || purchase.Day > player.Day)))
            throw new InvalidDataException("DragonLegend stored purchased quota is outside its activation or date.");
        ValidateTeams(data, state);
    }

    internal static bool HasCrossPersonalReceipt(OperationRecord operation) =>
        operation.CrossDragonLegendMirror is { } fact &&
        (fact.HomeSequence != 0 || operation.CrossMirrorReceipt?.Feature == CrossDragonLegendService.MirrorFeature);

    internal static void ApplyCrossPersonal(DragonLegendWorldState state, ulong id, CrossDragonLegendMirrorReceipt fact)
    {
        var player = ReplayCrossPersonal(state.Players.GetValueOrDefault(id), fact);
        state.Players[id] = player;
        state.Sequence = checked(state.Sequence + 1);
        state.ObservedAtMs = fact.AtMs;
    }

    internal static DragonLegendPlayerRecord ReplayCrossPersonal(DragonLegendPlayerRecord? prior, CrossDragonLegendMirrorReceipt fact)
    {
        var player = prior ?? new DragonLegendPlayerRecord();
        var day = BusinessDayStatic(DateTimeOffset.FromUnixTimeMilliseconds(fact.AtMs));
        var remaining = player.Day == day ? player.Remaining : FreeAttempts;
        if (fact.Kind == "battle-award")
        {
            if (fact.BattleId is not { Length: > 0 } || fact.Request is not null || fact.BeforeAttempts != remaining || player.Pending is not null)
                throw new InvalidDataException("CrossDragonLegend battle has invalid pending/attempts replay input.");
            player.Day = day;
            player.Remaining = remaining == 0 ? 0 : remaining - 1;
            player.Pending = fact.BattleId;
            return player;
        }
        if (fact.Request is not { Length: > 0 } raw || fact.BattleId is not null || fact.BeforeAttempts is not null)
            throw new InvalidDataException("CrossDragonLegend personal action has invalid replay input.");
        var request = ExecuteDragonLegendRequest.Parser.ParseFrom(raw);
        if (request.Action != fact.Kind)
            throw new InvalidDataException("CrossDragonLegend personal replay action differs from its request.");
        _ = ValidateRequest(request);
        switch (request.Action)
        {
            case "buy-attempt":
                var bought = player.Purchases is { } purchase && purchase.Day == day ? purchase.Count : 0u;
                if (request.Selection != bought) throw new InvalidDataException("CrossDragonLegend purchase replay prefix is inconsistent.");
                player.Day = day;
                player.Remaining = checked(remaining + request.Count);
                player.Purchases = new DragonLegendPurchaseDay(day, checked(bought + request.Count));
                break;
            case "buy-store-item":
                var offer = DragonLegendShopCatalog.Get(request.Selection);
                var storeBought = CrossDragonLegendService.StoreBought(player.Shop, offer, day);
                if (request.TargetId != storeBought.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    throw new InvalidDataException("CrossDragonLegend shop replay prefix is inconsistent.");
                if (offer.Limit == 0) break;
                var book = player.Shop ??= new DragonLegendShopCounters();
                var after = checked(storeBought + request.Count);
                if (offer.LifetimeLimit != 0) book.Lifetime[offer.Id] = after;
                else
                {
                    if (book.DailyDay != day) { book.DailyDay = day; book.Daily.Clear(); }
                    book.Daily[offer.Id] = after;
                }
                break;
            case "mute-invitations":
                player.InvitationsMuted = request.Selection == 1;
                break;
            case "confirm-result":
                if (player.Pending != request.TargetId)
                    throw new InvalidDataException("CrossDragonLegend confirmation replay does not own its pending battle.");
                player.Pending = null;
                player.Confirmed.Add(request.TargetId, fact.AtMs);
                break;
            default:
                throw new InvalidDataException("Unsupported CrossDragonLegend personal replay action.");
        }
        return player;
    }

    internal ExecuteDragonLegendResponse ReadLocalCrossCutoverBattle(SaveData home, ulong id, ExecuteDragonLegendRequest request, long at) =>
        ReadBattleAction(home, id, request, at);

    internal static object ProjectLocalCrossCutoverBattle(DragonLegendWorldState home, ulong id, string battleId, long? confirmedAt = null) =>
        BattleSettlement(home.Battles[battleId], id, confirmedAt);

    private static void ValidateTeams(SaveData data, DragonLegendWorldState state)
    {
        var accounts = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet();
        HashSet<ulong> active = [];
        foreach (var (id, team) in state.Teams)
        {
            if (id == 0 || id > state.Sequence || team.Members.Count is < 1 or > TeamSize ||
                !team.Members.TryGetValue(team.Leader, out var leader) || leader.Ready ||
                team.Members.Values.Select(member => member.Position).Distinct().Count() != team.Members.Count ||
                team.CreatedAtMs < state.ActivatedAtMs || team.UpdatedAtMs < team.CreatedAtMs || team.UpdatedAtMs > state.ObservedAtMs ||
                team.FightDeadlineAtMs != 0 && (!AllReady(team) || team.Queue is not null) ||
                team.Queue is { } queue && (!DragonLegendBotFill.QueueReady(team, data.DragonLegendBotFillActivation is not null) ||
                    !NumberedId(queue.Id, "dl-queue-") ||
                    queue.EnqueuedAtMs < team.CreatedAtMs || queue.ExpiresAtMs != queue.EnqueuedAtMs + QueueLifetimeMs))
                throw new InvalidDataException($"DragonLegend team {id} has invalid leader, seats or timer.");
            foreach (var (account, member) in team.Members)
            {
                if (!active.Add(account) || !accounts.Contains(account) || member.Position is < 1 or > TeamSize ||
                    !state.Memberships.TryGetValue(member.Generation, out var membership) ||
                    membership.AccountId != account || membership.TeamId != id || membership.LeftAtMs is not null)
                    throw new InvalidDataException($"DragonLegend team {id} has invalid active membership for {account}.");
            }
        }
        foreach (var (generation, member) in state.Memberships)
        {
            if (generation == 0 || generation > state.Sequence || member.TeamId == 0 || member.TeamId > generation ||
                !accounts.Contains(member.AccountId) || member.JoinedAtMs < state.ActivatedAtMs ||
                member.JoinedAtMs > state.ObservedAtMs || member.JoinedAfterChatSequence > ChatWatermark(data) ||
                (member.LeftAtMs is null) != (member.LeftAfterChatSequence is null) ||
                member.LeftAtMs is { } left && (left < member.JoinedAtMs || left > state.ObservedAtMs ||
                    member.LeftAfterChatSequence < member.JoinedAfterChatSequence || member.LeftAfterChatSequence > ChatWatermark(data)) ||
                member.LeftAtMs is null && (!state.Teams.TryGetValue(member.TeamId, out var team) ||
                    !team.Members.TryGetValue(member.AccountId, out var seat) || seat.Generation != generation))
                throw new InvalidDataException($"DragonLegend membership generation {generation} is invalid.");
        }
        foreach (var (key, invite) in state.Invites)
        {
            if (!NumberedId(key, "dl-invite-") || !state.Teams.TryGetValue(invite.TeamId, out var team) ||
                !team.Members.TryGetValue(invite.Inviter, out var member) || member.Generation != invite.InviterGeneration ||
                !accounts.Contains(invite.Target) || active.Contains(invite.Target) ||
                invite.CreatedAtMs < team.CreatedAtMs || invite.CreatedAtMs > state.ObservedAtMs)
                throw new InvalidDataException($"DragonLegend invitation {key} is detached from its room.");
        }
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        if (data.DragonLegend is not { } state) return;
        var rebuilt = NewState(state.BeforeActivationSha256, state.ActivatedAtMs);
        ForbiddenFriendGraph? graph = null;
        FriendEnergyState? energy = null;
        ulong guildNextSequence = 1;
        ulong chatWatermark = 0;
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            var operation = data.Operations[entry.OperationKey];
            if (operation.ChatReceipt is { } chat) chatWatermark = chat.Sequence;
            if (operation.ForbiddenFriendReceipt is { } friendship) graph = friendship.After;
            if (operation.FriendEnergyReceipt is { } friendEnergy)
            {
                graph = friendEnergy.AfterGraph;
                energy = friendEnergy.After;
            }
            if (operation.GuildReceipt is { } guildReceipt)
                guildNextSequence = checked(guildReceipt.Sequence + 1);
            if (HasCrossPersonalReceipt(operation))
            {
                var fact = operation.CrossDragonLegendMirror!;
                if (DomainHash(rebuilt) != fact.BeforeDomainSha256 || fact.HomeSequence != rebuilt.Sequence + 1)
                    throw new InvalidDataException($"CrossDragonLegend source prefix differs at {entry.OperationKey}.");
                ApplyCrossPersonal(rebuilt, entry.AccountId, fact);
                if (DomainHash(rebuilt) != fact.AfterDomainSha256)
                    throw new InvalidDataException($"CrossDragonLegend source replay differs at {entry.OperationKey}.");
                continue;
            }
            if (operation.DragonLegendReceipt is not { } receipt) continue;
            if (receipt.ChatWatermark != chatWatermark || receipt.Sequence != rebuilt.Sequence + 1 ||
                DomainHash(rebuilt) != receipt.BeforeDomainSha256)
                throw new InvalidDataException($"DragonLegend source prefix differs at {entry.OperationKey}.");

            var request = ExecuteDragonLegendRequest.Parser.ParseFrom(receipt.Request);
            var expected = ValidateRequest(request, internalAction: true);
            var onlineSnapshot = receipt.Online.ToHashSet();
            var p2bActive = IsTeamP2bActiveAt(data, receipt.Sequence);
            var botFillActive = IsBotFillActiveAt(data, receipt.Sequence);
            switch (request.Action)
            {
                case "invite":
                {
                    var target = ParseId(request.TargetId);
                    if (!onlineSnapshot.Contains(target) || !WasFriend(receipt.AccountId, target))
                        throw new InvalidDataException("DragonLegend invite lacks an online real friend at its source prefix.");
                    break;
                }
                case "quick-invite":
                {
                    if (!p2bActive || receipt.Online.Any(peer => data.Accounts.All(a => a.AccountId != peer || a.World is null)))
                        throw new InvalidDataException("DragonLegend quick-invite lacks Phase 2B activation or valid online role identities.");
                    break;
                }
                case "mute-invitations":
                {
                    if (!p2bActive)
                        throw new InvalidDataException("DragonLegend mute-invitations predates Phase 2B activation.");
                    break;
                }
                case "respond-invite" when request.Selection == 1:
                {
                    var invitation = InviteFor(rebuilt, request.TargetUuid, receipt.AccountId);
                    if (invitation.Broadcast)
                    {
                        if (!p2bActive || IsBlocked(energy?.Blocks, invitation.Inviter, receipt.AccountId))
                            throw new InvalidDataException("DragonLegend accepted broadcast invitation violates activation or blocklist.");
                    }
                    else if (!WasFriend(invitation.Inviter, receipt.AccountId))
                    {
                        throw new InvalidDataException("DragonLegend accepted invitation has no valid source friendship.");
                    }
                    break;
                }
                case "start-battle":
                    if (!ScopedTeam(rebuilt, receipt.AccountId, expected, leader: true).Members.Keys.All(onlineSnapshot.Contains))
                        throw new InvalidDataException("DragonLegend queued room lacks its online source seats.");
                    break;
            }

            // Commit clones the persisted dictionaries before mutating them, including their removal slots.
            rebuilt = JsonSerializer.Deserialize<DragonLegendWorldState>(JsonSerializer.SerializeToUtf8Bytes(rebuilt))!;
            if (receipt.Purchase is { } purchase) ReplayPurchase(rebuilt, receipt, request, purchase);
            else if (receipt.ShopPurchase is { } shop) ReplayShopPurchase(rebuilt, receipt, request, shop);
            else ApplyRoomAction(rebuilt, receipt.AccountId, request, expected, receipt.Sequence, receipt.AtMs, chatWatermark, receipt.Online,
                energy?.Blocks, p2bActive, botFillActive);
            var pair = request.Action is "start-battle" or "advance" ? EligibleQueues(rebuilt, onlineSnapshot).Take(2).ToArray() : [];
            var robotTeam = pair.Length != 2 && request.Action == "advance"
                ? BotFillCandidate(data.DragonLegendBotFillActivation, receipt.Sequence, rebuilt, onlineSnapshot, receipt.AtMs) : null;
            if ((pair.Length == 2 || robotTeam is not null) != (receipt.Battle is not null))
                throw new InvalidDataException("DragonLegend source queue eligibility and committed match disagree.");
            if (receipt.Battle is { } battle)
            {
                if (battle.Sequence != receipt.Sequence || battle.AtMs != receipt.AtMs ||
                    (robotTeam is { } robots
                        ? battle.BotFillRuleVersion != DragonLegendBotFill.Version || battle.FirstTeamId != robots.Key || battle.SecondTeamId != 0
                        : battle.BotFillRuleVersion is not null || battle.FirstTeamId != pair[0].Key || battle.SecondTeamId != pair[1].Key))
                    throw new InvalidDataException("DragonLegend did not match the earliest two eligible teams or the earliest due robot-fill queue.");
                ValidateBattleTitles(data, rebuilt, battle);
                ValidateBattleTeamBonuses(data, battle, WasFriend, guildNextSequence);
                ValidateFrozenBattle(data, entry.OperationKey, battle);
                ApplyFrozenMatch(rebuilt, battle);
            }
            rebuilt.Sequence = receipt.Sequence;
            rebuilt.ObservedAtMs = receipt.AtMs;
            if (DomainHash(rebuilt) != receipt.AfterDomainSha256)
                throw new InvalidDataException($"DragonLegend room or settlement did not replay at {entry.OperationKey} ({request.Action}, sequence {receipt.Sequence}).");
        }
        if (DomainHash(rebuilt) != DomainHash(state))
            throw new InvalidDataException("DragonLegend did not rebuild the exact signed domain.");

        bool WasFriend(ulong from, ulong to) => graph is not null && graph.Accepted.Any(row =>
            row.FirstAccountId == Math.Min(from, to) && row.SecondAccountId == Math.Max(from, to)) &&
            energy?.Blocks.Any(row => row.AccountId == from && row.TargetId == to || row.AccountId == to && row.TargetId == from) != true;
    }

    private static byte[] ReceiptResponse(string action, DragonLegendReceipt receipt)
    {
        if (receipt.Purchase is { } purchase)
            return JsonSerializer.SerializeToUtf8Bytes(new { action, receipt.Sequence, receipt.AtMs, cost = purchase.Cost });
        if (receipt.ShopPurchase is { } shop)
            return JsonSerializer.SerializeToUtf8Bytes(new { action, receipt.Sequence, receipt.AtMs, offer_id = shop.OfferId, cost = shop.Cost });
        return JsonSerializer.SerializeToUtf8Bytes(new { action, receipt.Sequence, receipt.AtMs, battle_id = receipt.Battle?.Id });
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
