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
        var operations = data.Operations.Where(row => IsReceipt(row.Value)).ToArray();
        if (data.DragonLegend is not { } state)
        {
            ValidatePurchaseActivation(data, null, null);
            ValidateShopActivation(data, null, null);
            ValidateTitleActivation(data, null);
            ValidateTeamP2bActivation(data, null, null);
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
        ulong sequence = 0;
        ulong chatWatermark = 0;
        foreach (var (key, operation) in operations.OrderBy(row => row.Value.DragonLegendReceipt?.Sequence))
        {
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
                receipt.Battle is { } battle && battle.First.Concat(battle.Second).Any(row => (row.Fighter.Title is not null) != titlesActive))
                throw new InvalidDataException($"DragonLegend match title presence differs from its activation at {key}.");
            var teamP2bActive = teamP2bActivation is not null && receipt.Sequence > teamP2bActivation.BeforeDragonSequence;
            if (teamP2bActive && receipt.AtMs < teamP2bActivation!.AtMs ||
                !teamP2bActive && request.Action is "quick-invite" or "mute-invitations")
                throw new InvalidDataException($"DragonLegend Phase 2B action {request.Action} at {key} violates signed activation chronology.");
            expected = receipt.AfterDomainSha256;
            lastAt = receipt.AtMs;
            chatWatermark = receipt.ChatWatermark;
            if (receipt.Sequence == activation?.BeforeDragonSequence)
                purchaseBoundary = (receipt.Sequence, lastAt, expected);
            if (receipt.Sequence == shopActivation?.BeforeDragonSequence)
                shopBoundary = (receipt.Sequence, lastAt, expected);
            if (receipt.Sequence == titleActivation?.BeforeDragonSequence)
                titleBoundary = (receipt.Sequence, lastAt, expected);
            if (receipt.Sequence == teamP2bActivation?.BeforeDragonSequence)
                teamP2bBoundary = (receipt.Sequence, lastAt, expected);
        }
        if (state.ObservedAtMs != lastAt || DomainHash(state) != expected)
            throw new InvalidDataException("DragonLegend state differs from the final receipt.");
        ValidatePurchaseActivation(data, state, purchaseBoundary);
        ValidateShopActivation(data, state, shopBoundary);
        ValidateTitleActivation(data, titleBoundary);
        ValidateTeamP2bActivation(data, state, teamP2bBoundary);
        if (teamP2bActivation is null && (state.Players.Values.Any(p => p.InvitationsMuted) || state.Invites.Values.Any(i => i.Broadcast)))
            throw new InvalidDataException("DragonLegend stored mute or broadcast-invite state exists without Phase 2B activation.");
        if (state.Players.Values.Any(player => player.Purchases is { } purchase &&
                (activation is null || purchase.Count is 0 or > 10 || purchase.Day > player.Day)))
            throw new InvalidDataException("DragonLegend stored purchased quota is outside its activation or date.");
        ValidateTeams(data, state);
    }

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
                team.Queue is { } queue && (!AllReady(team) || !NumberedId(queue.Id, "dl-queue-") ||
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
            if (operation.DragonLegendReceipt is not { } receipt) continue;
            if (receipt.ChatWatermark != chatWatermark || receipt.Sequence != rebuilt.Sequence + 1 ||
                DomainHash(rebuilt) != receipt.BeforeDomainSha256)
                throw new InvalidDataException($"DragonLegend source prefix differs at {entry.OperationKey}.");

            var request = ExecuteDragonLegendRequest.Parser.ParseFrom(receipt.Request);
            var expected = ValidateRequest(request, internalAction: true);
            var onlineSnapshot = receipt.Online.ToHashSet();
            var p2bActive = IsTeamP2bActiveAt(data, receipt.Sequence);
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
            else ApplyRoomAction(rebuilt, receipt.AccountId, request, expected, receipt.Sequence, receipt.AtMs, chatWatermark, receipt.Online, energy?.Blocks, p2bActive);
            var pair = request.Action is "start-battle" or "advance" ? EligibleQueues(rebuilt, onlineSnapshot).Take(2).ToArray() : [];
            if ((pair.Length == 2) != (receipt.Battle is not null))
                throw new InvalidDataException("DragonLegend source queue eligibility and committed match disagree.");
            if (receipt.Battle is { } battle)
            {
                if (battle.Sequence != receipt.Sequence || battle.AtMs != receipt.AtMs ||
                    battle.FirstTeamId != pair[0].Key || battle.SecondTeamId != pair[1].Key)
                    throw new InvalidDataException("DragonLegend did not match the earliest two eligible teams.");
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
