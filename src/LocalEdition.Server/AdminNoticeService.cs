using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record AdminNoticeRequest(string OpId, string Kind, string? Text = null, uint? TemplateId = null, string? PlayerId = null, string? TargetPlayerId = null);
public sealed record AdminNoticeActor(string PlayerId, string Name, uint Quality);
public sealed record AdminNoticeReceipt(string OpId, string Kind, string Sequence, uint TemplateId, string Text, string OccurredAtMs,
    AdminNoticeActor? Player, AdminNoticeActor? Target, uint? FestivalTemplateId, uint? Dmtype);
public sealed record AdminNoticeEntry(AdminNoticeRequest Request, AdminNoticeReceipt Receipt);
public sealed record AdminNoticeState(string Version, string SourceSha256, AdminNoticeEntry[] Entries, string Signature);

public sealed class AdminNoticeService(LocalStore store, TimeProvider clock, HeroGrowth growth)
{
    public const string Version = "admin-notice-local-v1";
    public static IReadOnlyList<FestivalNoticeTemplate> Templates() => FestivalNoticeCatalog.Rows;
    public AdminNoticeReceipt[] Receipts() => store.ReadAdminNoticeProjection(data => data.AdminNotices is { } state ? state.Entries.Select(row => row.Receipt).ToArray() : []);
    public AdminNoticeReceipt Publish(AdminNoticeRequest request)
    {
        ValidateRequest(request);
        request = request with { OpId = Guid.ParseExact(request.OpId, "D").ToString("D") };
        return store.ResolveOrCommit(data =>
        {
            var previous = data.AdminNotices?.Entries.SingleOrDefault(row => row.Request.OpId == request.OpId);
            if (previous is null) return null;
            if (previous.Request != request) throw new CommandRejectedException(ResultCode.RequestConflict, "opId already has different notice parameters.");
            return previous.Receipt;
        }, data =>
        {
            FormationReceiptPolicy.RequireOpenAuthority(data);
            var player = request.Kind == "festival" ? Actor(data, request.PlayerId!) : null;
            var target = request.TargetPlayerId is not null ? Actor(data, request.TargetPlayerId) : null;
            var entries = data.AdminNotices?.Entries ?? [];
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (at <= 0 || entries.Length != 0 && checked((ulong)at) < Parse(entries[^1].Receipt.OccurredAtMs)) throw new InvalidDataException("Notice clock is nonpositive or moved behind the committed notice tail.");
            var template = request.Kind == "festival" ? FestivalNoticeCatalog.Require(request.TemplateId!.Value) : null;
            var receipt = new AdminNoticeReceipt(request.OpId, request.Kind, checked((ulong)entries.Length + 1).ToString(CultureInfo.InvariantCulture),
                request.Kind switch { "top" => 20003, "bottom" => 20004, _ => 20005 },
                template is null ? request.Text! : FestivalNoticeCatalog.Render(template, player!.Name, target?.Name),
                at.ToString(CultureInfo.InvariantCulture), player, target, template?.Id, template?.Dmtype);
            var state = new AdminNoticeState(Version, FestivalNoticeCatalog.SourceSha256, [.. entries, new(request, receipt)], "");
            data.AdminNotices = state with { Signature = Signature(data, state) };
            return receipt;
        });
    }
    public ulong CurrentSequence(ulong accountId) => store.ReadAdminNoticeProjection(data => { RequireRole(data, accountId); return checked((ulong)(data.AdminNotices?.Entries.Length ?? 0)); });
    public SystemBarrageDelivery Poll(ulong accountId, ulong afterSequence)
    {
        var (batch, cursor) = PollForPush(accountId, afterSequence);
        return new(batch ?? new(), cursor);
    }
    internal (SystemBarrageBatchPush? Batch, ulong Cursor) PollForPush(ulong accountId, ulong afterSequence) => store.ReadAdminNoticeProjection<(SystemBarrageBatchPush?, ulong)>(data =>
    {
        RequireRole(data, accountId);
        var entries = data.AdminNotices?.Entries ?? []; var cursor = checked((ulong)entries.Length);
        if (afterSequence > cursor) throw new InvalidDataException("Admin-notice cursor exceeds its independent durable sequence.");
        if (afterSequence == cursor) return (null, cursor);
        var batch = new SystemBarrageBatchPush();
        // Open/Commit verify the complete domain; live polling is O(new notices), not O(global save).
        for (var index = checked((int)afterSequence); index < entries.Length; index++) batch.Messages.Add(Message(entries[index].Receipt));
        return (batch, cursor);
    });
    public static void ValidateState(SaveData data)
    {
        ValidateShape(data);
        if (data.AdminNotices is not { } state) return;
        // This domain requires its paired signer even on a legacy save with no formation domain.
        var expected = Signature(data, state);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.Signature), Convert.FromHexString(expected)))
            throw new InvalidDataException("Admin-notice HMAC differs from the independently loaded authority.");
    }
    internal static void ValidateShape(SaveData data)
    {
        if (data.AdminNotices is not { } state) return;
        if (state.Version != Version || state.SourceSha256 != FestivalNoticeCatalog.SourceSha256 || state.Entries is not { Length: > 0 } ||
            !(state.Signature is { Length: 64 } && state.Signature.All(char.IsAsciiHexDigit))) throw new InvalidDataException("Notice domain version, source, sequence or signature is invalid.");
        var ids = new HashSet<string>(StringComparer.Ordinal); ulong previousAt = 0;
        for (var index = 0; index < state.Entries.Length; index++)
        {
            var entry = state.Entries[index];
            if (entry is null || entry.Request is null || entry.Receipt is null) throw new InvalidDataException("Notice domain contains a null entry.");
            try { ValidateRequest(entry.Request); }
            catch (ArgumentException error) { throw new InvalidDataException("Saved notice has an invalid canonical request.", error); }
            var request = entry.Request; var receipt = entry.Receipt;
            if (!ids.Add(request.OpId) || receipt.OpId != request.OpId || receipt.Kind != request.Kind ||
                receipt.Sequence != checked((ulong)index + 1).ToString(CultureInfo.InvariantCulture) || !TryParse(receipt.OccurredAtMs, out var at) || at > long.MaxValue || at < previousAt)
                throw new InvalidDataException("Notice request/receipt identity, sequence or timestamp conflicts.");
            previousAt = at;
            var template = request.Kind == "festival" ? FestivalNoticeCatalog.Require(request.TemplateId!.Value) : null;
            if (template is null)
            {
                if (receipt.Player is not null || receipt.Target is not null || receipt.FestivalTemplateId is not null || receipt.Dmtype is not null || receipt.Text != request.Text ||
                    receipt.TemplateId != (request.Kind == "top" ? 20003 : 20004)) throw new InvalidDataException("Ordinary notice acquired an actor, festival source or different plain text.");
            }
            else
            {
                ValidateActor(data, receipt.Player, request.PlayerId!);
                if (request.TargetPlayerId is { } target) ValidateActor(data, receipt.Target, target);
                else if (receipt.Target is not null) throw new InvalidDataException("A single-actor festival notice has a target.");
                if (receipt.TemplateId != 20005 || receipt.FestivalTemplateId != template.Id || receipt.Dmtype != template.Dmtype ||
                    receipt.Text != FestivalNoticeCatalog.Render(template, receipt.Player!.Name, receipt.Target?.Name)) throw new InvalidDataException("Festival notice differs from its exact original template/frozen actors.");
            }
        }
    }
    public static void ValidateRequest(AdminNoticeRequest request)
    {
        if (!Guid.TryParseExact(request.OpId, "D", out var id) || id == Guid.Empty) throw new ArgumentException("opId must be a nonzero D-format UUID.");
        if (request.Kind is "top" or "bottom")
        {
            if (request.Text is null || request.Text.Length is < 1 or > 200 || string.IsNullOrWhiteSpace(request.Text) || request.TemplateId is not null || request.PlayerId is not null || request.TargetPlayerId is not null)
                throw new ArgumentException("top/bottom require only opId,kind,text of1–200 UTF16 units.");
            Plain(request.Text);
            return;
        }
        if (request.Kind != "festival" || request.Text is not null || request.TemplateId is null || !TryParse(request.PlayerId, out _)) throw new ArgumentException("festival requires templateId and a decimal real playerId; text is forbidden.");
        var template = FestivalNoticeCatalog.Require(request.TemplateId.Value);
        if (template.Dmtype == 3 ? request.TargetPlayerId is not null : !TryParse(request.TargetPlayerId, out _) || request.TargetPlayerId == request.PlayerId)
            throw new ArgumentException("Two-person templates require a different real targetPlayerId; single-person templates forbid targetPlayerId.");
    }
    public static void Plain(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (char.IsControl(c) || c is '<' or '>' or '\u2028' or '\u2029' || c is >= '\u202A' and <= '\u202E' || c is >= '\u2066' and <= '\u2069') throw new ArgumentException("Notice text must not contain markup, control or bidi override characters.");
            if (!char.IsSurrogate(c)) continue;
            if (!char.IsHighSurrogate(c) || index + 1 == text.Length || !char.IsLowSurrogate(text[++index])) throw new ArgumentException("Notice text contains an unpaired UTF16 surrogate.");
        }
    }
    private AdminNoticeActor Actor(SaveData data, string id)
    {
        var world = WorldService.ReadSavedWorld(RequireRole(data, Parse(id)));
        var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
        var quality = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel).DisplayQuality;
        var actor = new AdminNoticeActor(id, world.Profile.Baseline.Role.Name, quality); ValidateActor(data, actor, id); return actor;
    }
    private static AccountRecord RequireRole(SaveData data, ulong id)
    {
        var account = WorldService.RequireAccount(data, id);
        if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "Admin notices require an actual created role.");
        return account;
    }
    private static void ValidateActor(SaveData data, AdminNoticeActor? actor, string expectedId)
    {
        if (actor is null || actor.PlayerId != expectedId || actor.Quality == 0 || string.IsNullOrWhiteSpace(actor.Name)) throw new InvalidDataException("Festival notice lost its actual frozen role identity.");
        if (!data.Accounts.Any(account => account.AccountId == Parse(expectedId) && account.World is not null)) throw new InvalidDataException("Festival source references a missing real role.");
        try { Plain(actor.Name); } catch (ArgumentException error) { throw new InvalidDataException("Festival actor name is not plain valid UTF16.", error); }
    }
    private static string Signature(SaveData data, AdminNoticeState state) => Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Notice signing requires independently loaded authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" })));
    private static bool TryParse(string? value, out ulong number) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && value == number.ToString(CultureInfo.InvariantCulture);
    private static ulong Parse(string value) => TryParse(value, out var number) ? number : throw new InvalidDataException("Notice ID/timestamp is not a canonical positive decimal string.");
    private static SystemBarrageMessage Message(AdminNoticeReceipt receipt)
    {
        var message = new SystemBarrageMessage { EventId = Parse(receipt.Sequence), TemplateId = receipt.TemplateId, Text = receipt.Text, OccurredAtMs = Parse(receipt.OccurredAtMs) };
        if (receipt.Player is { } player) message.Player = new() { PlayerId = Parse(player.PlayerId), Name = player.Name, Quality = player.Quality };
        if (receipt.Target is { } target) message.Target = new() { PlayerId = Parse(target.PlayerId), Name = target.Name, Quality = target.Quality };
        return message;
    }
}
