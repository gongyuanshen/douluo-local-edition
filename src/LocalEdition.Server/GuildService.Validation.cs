using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private static GuildCommandContext ValidateRequest(ushort command, IMessage request)
    {
        var context = request switch
        {
            CreateGuildRequest value when command == 18 => value.Context,
            GuildTargetRequest value when command is 19 or 20 or 27 or 30 => value.Context,
            ReviewGuildApplicationRequest value when command == 23 => value.Context,
            ChangeGuildRoleRequest value when command == 24 => value.Context,
            ChangeGuildNoticeRequest value when command == 25 => value.Context,
            ChangeGuildIconRequest value when command == 26 => value.Context,
            GuildMemberCommandRequest value when command is 28 or 29 or 160 => value.Context,
            ChangeGuildNameRequest value when command == 159 => value.Context,
            _ => throw Reject(ResultCode.BadPayload, "Guild command does not match its original protobuf request type.")
        };
        if (context is null || context.OpId.Length != 16) throw Reject(ResultCode.BadPayload, "Guild mutations require an exact16-byte op_id.");
        var expected = GuildProtocol.Read(context);
        var canonicalContext = GuildProtocol.Bind(new GuildCommandContext { OpId = context.OpId }, expected);
        if (!canonicalContext.Equals(context)) throw Reject(ResultCode.BadPayload, "Guild context contains unknown fields beyond its canonical membership envelope.");
        IMessage canonical;
        switch (request)
        {
            case CreateGuildRequest value:
                Text(value.Name, 6, false, (ResultCode)30);
                if (value.EmblemId is < 1 or > 3) throw Reject(ResultCode.BadPayload, "Original guild emblems range from1 through3.");
                canonical = new CreateGuildRequest { Context = canonicalContext, Name = value.Name, EmblemId = value.EmblemId }; break;
            case GuildTargetRequest value:
                if (value.GuildId == 0) throw Reject(ResultCode.BadPayload, "Guild target requires a positive actual guild ID.");
                canonical = new GuildTargetRequest { Context = canonicalContext, GuildId = value.GuildId }; break;
            case ReviewGuildApplicationRequest value:
                if (value.ApplicantPlayerId == 0 || value.Decision is not (GuildReviewDecision.Approve or GuildReviewDecision.Reject)) throw Reject(ResultCode.BadPayload, "Review requires an actual applicant and explicit approve/reject decision.");
                canonical = new ReviewGuildApplicationRequest { Context = canonicalContext, ApplicantPlayerId = value.ApplicantPlayerId, Decision = value.Decision }; break;
            case ChangeGuildRoleRequest value:
                if (value.TargetPlayerId == 0 || value.TargetRole is not (GuildRole.Deputy or GuildRole.Member)) throw Reject(ResultCode.BadPayload, "Role assignment supports deputy/member for an actual member only.");
                canonical = new ChangeGuildRoleRequest { Context = canonicalContext, TargetPlayerId = value.TargetPlayerId, TargetRole = value.TargetRole }; break;
            case ChangeGuildNoticeRequest value:
                if (value.NoticeType is not (GuildNoticeType.Internal or GuildNoticeType.Declaration)) throw Reject(ResultCode.BadPayload, "Notice type must select internal notice or public declaration.");
                Text(value.Text, value.NoticeType == GuildNoticeType.Internal ? 40 : 20, true, ResultCode.BadPayload);
                canonical = new ChangeGuildNoticeRequest { Context = canonicalContext, NoticeType = value.NoticeType, Text = value.Text }; break;
            case ChangeGuildIconRequest value:
                if (value.Icon is null || value.Icon.EmblemId is < 1 or > 3 || value.Icon.BorderId is < 1 or > 3 ||
                    !value.Icon.Equals(new GuildIcon { EmblemId = value.Icon.EmblemId, BorderId = value.Icon.BorderId })) throw Reject(ResultCode.BadPayload, "Guild icon requires original emblem/border IDs1–3 and no hidden fields.");
                canonical = new ChangeGuildIconRequest { Context = canonicalContext, Icon = value.Icon.Clone() }; break;
            case GuildMemberCommandRequest value:
                if (value.TargetPlayerId == 0) throw Reject(ResultCode.BadPayload, "Guild member command requires a positive actual player ID.");
                canonical = new GuildMemberCommandRequest { Context = canonicalContext, TargetPlayerId = value.TargetPlayerId }; break;
            case ChangeGuildNameRequest value:
                Text(value.Name, 6, false, (ResultCode)30); canonical = new ChangeGuildNameRequest { Context = canonicalContext, Name = value.Name }; break;
            default: throw Reject(ResultCode.BadPayload, "Unknown guild mutation body.");
        }
        if (!request.Equals(canonical)) throw Reject(ResultCode.BadPayload, "Guild mutation contains fields outside its exact published protobuf contract.");
        return context;
    }

    private static void Text(string value, int maximum, bool allowEmpty, ResultCode code)
    {
        if (value.Length > maximum || !allowEmpty && (value.Length == 0 || string.IsNullOrWhiteSpace(value)))
            throw Reject(code, $"Guild text must contain{(allowEmpty ? 0 : 1)}–{maximum} UTF16 code units.");
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 == value.Length || !char.IsLowSurrogate(value[++index])) throw Reject(code, "Guild text has an unpaired UTF16 surrogate.");
            }
            else if (char.IsLowSurrogate(current) || char.IsControl(current)) throw Reject(code, "Guild text has a control character or unpaired UTF16 surrogate.");
        }
    }

    public static bool IsReceipt(OperationRecord operation) => operation.GuildReceipt is not null || operation.ReceiptFormat == Version;
    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if (IsMutation(command) != IsReceipt(operation) || IsReceipt(operation) && (operation.GuildReceipt is null || operation.ReceiptFormat != Version || operation.GuildReceipt.Command != command))
            throw new InvalidDataException("Guild organization mutation and complete protected guild receipt must occur together.");
    }
    public static void ValidateCommitted(SaveData data, string key, OperationRecord operation)
    {
        if (operation.GuildReceipt is not { } receipt) throw new InvalidDataException("Missing guild receipt.");
        ValidateOperationSource(operation, receipt.Command);
        if (receipt.Version != Version || receipt.AccountId == 0 || receipt.Sequence == 0 || receipt.AtMs <= 0 ||
            receipt.Request is null || receipt.Response is null || receipt.Expected is null || receipt.BeforeMembership is null || receipt.AfterMembership is null ||
            receipt.Expected.MembershipGeneration == 0 || receipt.BeforeMembership.Generation == 0 || receipt.AfterMembership.Generation == 0 ||
            receipt.BeforeMembership.GuildId != receipt.Expected.GuildId || receipt.BeforeMembership.Generation != receipt.Expected.MembershipGeneration ||
            !Hex(receipt.BeforeStateSha256) || !Hex(receipt.AfterStateSha256) || operation.CommittedAtMs != receipt.AtMs ||
            operation.RequestSha256 != Hash(receipt.Request) || !operation.Response.AsSpan().SequenceEqual(receipt.Response))
            throw new InvalidDataException("Guild receipt lost its original exact request/response, real identity, time or state transition hashes.");
        IMessage request = receipt.Command switch
        {
            18 => CreateGuildRequest.Parser.ParseFrom(receipt.Request),
            19 or 20 or 27 or 30 => GuildTargetRequest.Parser.ParseFrom(receipt.Request),
            23 => ReviewGuildApplicationRequest.Parser.ParseFrom(receipt.Request),
            24 => ChangeGuildRoleRequest.Parser.ParseFrom(receipt.Request),
            25 => ChangeGuildNoticeRequest.Parser.ParseFrom(receipt.Request),
            26 => ChangeGuildIconRequest.Parser.ParseFrom(receipt.Request),
            28 or 29 or 160 => GuildMemberCommandRequest.Parser.ParseFrom(receipt.Request),
            159 => ChangeGuildNameRequest.Parser.ParseFrom(receipt.Request),
            _ => throw new InvalidDataException("Unexpected protected guild command.")
        };
        GuildCommandContext context;
        try { context = ValidateRequest(receipt.Command, request); }
        catch (CommandRejectedException error) { throw new InvalidDataException("Committed guild request violates the published organization contract.", error); }
        var response = GuildMutationResponse.Parser.ParseFrom(receipt.Response);
        var debit = receipt.Command switch { 18 => 500uL, 159 or 160 => 200uL, _ => 0uL };
        var expectation = response.Entry is null ? null : GuildProtocol.Read(response.Entry);
        if (key != Key(receipt.AccountId, receipt.Command, context.OpId) || GuildProtocol.Read(context) != receipt.Expected ||
            receipt.DiamondBefore < debit || receipt.DiamondAfter != receipt.DiamondBefore - debit || response.DiamondBalance != receipt.DiamondAfter ||
            expectation != new GuildExpectation(receipt.AfterMembership.GuildId, receipt.AfterMembership.Generation) ||
            response.Entry?.Membership?.GuildId != receipt.AfterMembership.GuildId || !data.Accounts.Any(account => account.AccountId == receipt.AccountId && account.World is not null))
            throw new InvalidDataException("Guild receipt altered its charged diamond amount, captured membership or actual account identity.");
    }

    public static void ValidateState(SaveData data)
    {
        GuildAutoDissolveMigration.ValidateState(data);
        var operations = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray();
        if (data.Guilds is not { } state)
        {
            if (operations.Length != 0) throw new InvalidDataException("Guild receipts exist without their original activated organization domain."); return;
        }
        if (state.AutoDissolveReceipts is { Count: 0 })
            throw new InvalidDataException("Empty guild auto-dissolve receipt list must remain null.");
        var autoReceipts = state.AutoDissolveReceipts ?? [];
        if (state.Version != Version || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs || !Hex(state.ActivationBeforeSha256) ||
            state.Guilds is null || state.Accounts is null || state.MembershipHistory is null ||
            state.NextSequence != checked((ulong)(operations.Length + autoReceipts.Count) + 1) ||
            state.NextGuildId != checked((ulong)state.Guilds.Count + 1) || !state.Guilds.Keys.Order().SequenceEqual(Enumerable.Range(1, state.Guilds.Count).Select(id => (ulong)id)))
            throw new InvalidDataException("Guild activation, retained organization IDs or actual operation sequence is invalid.");
        var previousHash = StateHash(NewState(state.ActivatedAtMs, state.ActivationBeforeSha256)); var previousAt = state.ActivatedAtMs;
        var userSteps = operations.Select(pair =>
        {
            ValidateCommitted(data, pair.Key, pair.Value);
            var r = pair.Value.GuildReceipt!;
            return (r.Sequence, r.AtMs, r.BeforeStateSha256, r.AfterStateSha256, User: (GuildReceipt?)r, Auto: (GuildAutoDissolveReceipt?)null);
        });
        var autoSteps = autoReceipts.Select(auto =>
        {
            ValidateAutoDissolveCommitted(data, auto);
            return (auto.Sequence, auto.AtMs, auto.BeforeStateSha256, auto.AfterStateSha256, User: (GuildReceipt?)null, Auto: (GuildAutoDissolveReceipt?)auto);
        });
        var steps = userSteps.Concat(autoSteps).OrderBy(row => row.Sequence).ToArray();
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            if (step.Sequence != checked((ulong)index + 1) || step.AtMs < previousAt || step.BeforeStateSha256 != previousHash)
                throw new InvalidDataException("Guild organization history lost its contiguous signed transition chain.");
            previousHash = step.AfterStateSha256; previousAt = step.AtMs;
        }
        if (state.ObservedAtMs != previousAt || StateHash(state) != previousHash)
            throw new InvalidDataException("Guild organization or membership state differs from its last actual protected transition.");
        foreach (var (id, guild) in state.Guilds)
        {
            var level = EconomyLevel(data, id);
            if (guild is null || id != guild.GuildId || guild.CreatedAtMs < state.ActivatedAtMs || guild.CreatedAtMs > state.ObservedAtMs ||
                guild.LastRenamedAtMs != 0 && (guild.LastRenamedAtMs < guild.CreatedAtMs || guild.LastRenamedAtMs > state.ObservedAtMs) ||
                guild.EmblemId is < 1 or > 3 || guild.BorderId is < 1 or > 3 || guild.BorderId == 2 && level.Level < 3 || guild.BorderId == 3 && level.Level < 5 || guild.Members is null || guild.Applications is null || guild.Activity is null ||
                guild.DisbandedAtMs is null && (guild.Members.Count < 1 || guild.Members.Count > EffectiveCapacity(data, id) || guild.Members.Values.Count(value => value.Role == 1) != 1 || guild.Members.Values.Count(value => value.Role == 2) > 2) ||
                guild.DisbandedAtMs is not null && (guild.Members.Count != 0 || guild.Applications.Count != 0 || guild.DisbandedAtMs < guild.CreatedAtMs || guild.DisbandedAtMs > state.ObservedAtMs))
                throw new InvalidDataException("Guild real members, leadership, limits or retained tombstone is invalid.");
            try { Text(guild.Name, 6, false, (ResultCode)30); Text(guild.InternalNotice, 40, true, ResultCode.BadPayload); Text(guild.Declaration, 20, true, ResultCode.BadPayload); }
            catch (CommandRejectedException error) { throw new InvalidDataException("Guild persisted text violates the original UTF16 contract.", error); }
            foreach (var (memberId, member) in guild.Members)
                if (member is null || member.Role is < 1 or > 3 || !state.Accounts.TryGetValue(memberId, out var account) || account.GuildId != id || account.JoinedAtMs != member.JoinedAtMs)
                    throw new InvalidDataException("Guild member and authoritative account membership disagree.");
            foreach (var (applicant, appliedAt) in guild.Applications)
                if (appliedAt < guild.CreatedAtMs || appliedAt > state.ObservedAtMs || CurrentMembership(data, applicant).GuildId != 0 || state.Guilds.Values.Count(value => value.Applications.ContainsKey(applicant)) > 5)
                    throw new InvalidDataException("Guild pending application has no actual eligible unaffiliated role or exceeds the source limit.");
            var activity = guild.Activity.Select(GuildActivityEntry.Parser.ParseFrom).ToArray();
            if (activity.Any(row => row.ActivitySeq == 0 || row.ActivitySeq >= state.NextSequence || row.OccurredAtMs < checked((ulong)guild.CreatedAtMs) ||
                    row.OccurredAtMs > checked((ulong)state.ObservedAtMs) || row.ActorPlayerId == 0 || row.TargetPlayerId == 0 || row.ActivityType is < GuildActivityType.MemberJoined or > GuildActivityType.LeaderImpeached) ||
                !activity.Select(row => row.ActivitySeq).SequenceEqual(activity.Select(row => row.ActivitySeq).Distinct().Order()))
                throw new InvalidDataException("Guild retained activity is not a real ordered organization event stream.");
        }
        if (state.Guilds.Values.Where(guild => guild.DisbandedAtMs is null).Select(guild => guild.Name).Distinct(StringComparer.Ordinal).Count() != state.Guilds.Values.Count(guild => guild.DisbandedAtMs is null))
            throw new InvalidDataException("Active guild names are not exact-unique.");
        foreach (var (id, account) in state.Accounts)
        {
            _ = Account(data, id);
            if (account is null || account.MembershipGeneration < 2 || account.RejoinAllowedAtMs < 0 ||
                account.GuildId == 0 && (account.JoinedAtMs != 0 || account.JoinedChatSequence != 0) ||
                account.GuildId != 0 && (!state.Guilds.TryGetValue(account.GuildId, out var guild) || guild.DisbandedAtMs is not null || !guild.Members.ContainsKey(id) || account.JoinedAtMs < state.ActivatedAtMs || account.JoinedAtMs > state.ObservedAtMs || account.RejoinAllowedAtMs != 0))
                throw new InvalidDataException("Guild account membership generation or voluntary-departure cooldown is invalid.");
            var periods = state.MembershipHistory.Where(row => row.AccountId == id).ToArray();
            if (periods.Length == 0 || periods.Select(row => row.Generation).Distinct().Count() != periods.Length ||
                periods.Count(row => row.LeftAtMs is null) != (account.GuildId == 0 ? 0 : 1) ||
                account.GuildId != 0 && !periods.Any(row => row.Generation == account.MembershipGeneration && row.GuildId == account.GuildId && row.JoinedAtMs == account.JoinedAtMs && row.JoinedChatSequence == account.JoinedChatSequence && row.LeftAtMs is null))
                throw new InvalidDataException("Guild membership history does not preserve the current actual membership period.");
        }
        foreach (var period in state.MembershipHistory)
            if (period is null || !state.Accounts.ContainsKey(period.AccountId) || !state.Guilds.ContainsKey(period.GuildId) || period.Generation < 2 ||
                period.JoinedAtMs < state.ActivatedAtMs || period.JoinedAtMs > state.ObservedAtMs || period.LeftAtMs is not null && (period.LeftAtMs < period.JoinedAtMs || period.LeftAtMs > state.ObservedAtMs))
                throw new InvalidDataException("Guild membership history references an absent role/guild or impossible actual interval.");
    }
    private static void ValidateAutoDissolveCommitted(SaveData data, GuildAutoDissolveReceipt auto)
    {
        var activation = data.FormationReceiptAudit?.GuildAutoDissolve
            ?? throw new InvalidDataException("Guild auto-dissolve receipt lacks explicit signed GD-autodissolve-local-v1 activation.");
        if (auto is null || auto.Version != AutoDissolveVersion || auto.Sequence == 0 || auto.Sequence < activation.GuildSequenceFloor ||
            auto.GuildId == 0 || auto.CreatedAtMs <= 0 || auto.UnqualifiedSinceMs < auto.CreatedAtMs || auto.DueAtMs <= 0 ||
            auto.AtMs < activation.AtMs || auto.AtMs < auto.DueAtMs ||
            auto.DepartedMemberIds is not { Length: >= 1 and < 3 } ||
            !auto.DepartedMemberIds.SequenceEqual(auto.DepartedMemberIds.Distinct().Order()) ||
            auto.BeforeState is not { Length: > 0 } || auto.AfterState is not { Length: > 0 } ||
            !Hex(auto.BeforeStateSha256) || !Hex(auto.AfterStateSha256) || !Hex(auto.Signature))
            throw new InvalidDataException("Guild auto-dissolve receipt has invalid header, bounds, roster or hash metadata.");
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(auto.Signature), Convert.FromHexString(SignAutoDissolve(data, auto))))
            throw new InvalidDataException("Guild auto-dissolve receipt failed authority HMAC verification.");
        if (auto.EconomyNextSequence > 0 && data.Operations.Values.Select(op => op.GuildEconomyReceipt).OfType<GuildEconomyReceipt>()
                .Any(row => row.Sequence < auto.EconomyNextSequence && row.AtMs > auto.AtMs) ||
            auto.ResearchNextSequence > 0 && data.Operations.Values.Select(op => op.GuildResearchReceipt).OfType<GuildResearchReceipt>()
                .Any(row => row.Sequence < auto.ResearchNextSequence && row.AtMs > auto.AtMs) ||
            auto.DungeonNextSequence > 0 && data.Operations.Values.Select(op => op.GuildDungeonReceipt).OfType<GuildDungeonReceipt>()
                .Any(row => row.Sequence < auto.DungeonNextSequence && row.AtMs > auto.AtMs) ||
            auto.WarNextSequence > 0 && data.Operations.Values.Select(op => op.GuildWarReceipt).OfType<GuildWarReceipt>()
                .Any(row => row.Sequence < auto.WarNextSequence && row.AtMs > auto.AtMs))
            throw new InvalidDataException("Guild auto-dissolve frozen income prefix includes a later observation.");
        if (LevelAtPrefix(data, auto.GuildId, auto.EconomyNextSequence, auto.ResearchNextSequence, auto.DungeonNextSequence, auto.WarNextSequence) != 1)
            throw new InvalidDataException("Guild auto-dissolve target exceeded source level1 eligibility at its frozen prefix.");

        var replay = ParseStateBytes(auto.BeforeState);
        if (replay.AutoDissolveReceipts is not null || Hash(auto.BeforeState) != auto.BeforeStateSha256 ||
            !StateBytes(replay).AsSpan().SequenceEqual(auto.BeforeState) || replay.NextSequence != auto.Sequence || auto.AtMs < replay.ObservedAtMs ||
            !replay.Guilds.TryGetValue(auto.GuildId, out var beforeGuild) || beforeGuild.DisbandedAtMs is not null ||
            beforeGuild.CreatedAtMs != auto.CreatedAtMs || !beforeGuild.Members.Keys.Order().SequenceEqual(auto.DepartedMemberIds))
            throw new InvalidDataException("Guild auto-dissolve before-state snapshot differs from canonical active guild state.");
        var reconstructedSince = ReconstructUnqualifiedSinceMs(replay, beforeGuild);
        var expectedDue = reconstructedSince is null ? 0 : checked(Math.Max(reconstructedSince.Value, activation.AtMs) + AutoDissolveGraceMs);
        if (reconstructedSince != auto.UnqualifiedSinceMs || expectedDue != auto.DueAtMs || auto.AtMs < expectedDue)
            throw new InvalidDataException("Guild auto-dissolve 7-day timer anchor or maturity deadline disagrees with membership history.");
        var appliedDeparted = ApplyAutoDissolveState(replay, auto.GuildId, auto.AtMs, auto.Sequence);
        if (!appliedDeparted.SequenceEqual(auto.DepartedMemberIds) || !StateBytes(replay).AsSpan().SequenceEqual(auto.AfterState) ||
            Hash(auto.AfterState) != auto.AfterStateSha256)
            throw new InvalidDataException("Guild auto-dissolve after-state snapshot differs from deterministic dissolution replay.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateState(data);
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
