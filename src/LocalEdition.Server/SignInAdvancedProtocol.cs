using System.Globalization;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class SignInAdvancedProtocol
{
    private const int VersionField = 23;
    private static readonly string Prefix = SignInAdvancedMigration.Version + "/";

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == SignInService.ActivityId && request.ActionKind == ActivityActionKind.SignInAdvanced &&
            !wire.SequenceEqual(KnownFields(request).ToByteArray()))
            throw BadRequest();
    }

    internal static uint ReadQuote(ExecuteActivityActionRequest request)
    {
        var raw = request.ToByteArray();
        ValidateWire(request, raw);
        if (request.OpId.Length != 16 || request.ActionId != 1 || request.TargetType is < 1 or > 30 ||
            request.Quantity != 1 || request.Choice != 0 || !request.RuleId.StartsWith(Prefix, StringComparison.Ordinal) ||
            !DateOnly.TryParseExact(request.RuleId.AsSpan(Prefix.Length), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            throw BadRequest();
        return DayNumber(day);
    }

    public static string Quote(DateTimeOffset now) => Prefix + LocalDay(now).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    internal static uint BusinessDay(DateTimeOffset now) => DayNumber(LocalDay(now));

    internal static string TaskDay(long atMs) =>
        LocalDay(DateTimeOffset.FromUnixTimeMilliseconds(atMs)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly LocalDay(DateTimeOffset now) => DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).DateTime);

    private static uint DayNumber(DateOnly day) => checked((uint)(day.Year * 10000 + day.Month * 100 + day.Day));

    internal static SignInDetail BindVersion(SignInDetail detail)
    {
        using var bytes = new MemoryStream();
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
        {
            output.WriteRawMessage(detail);
            output.WriteTag(VersionField, WireFormat.WireType.LengthDelimited);
            output.WriteString(SignInAdvancedMigration.Version);
        }
        return SignInDetail.Parser.ParseFrom(bytes.ToArray());
    }

    public static string? ReadVersion(SignInDetail detail)
    {
        string? version = null;
        using var input = new CodedInputStream(detail.ToByteArray());
        while (input.ReadTag() is var tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != VersionField) { input.SkipLastField(); continue; }
            if (version is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Advanced sign-in detail has a malformed or repeated rule tag.");
            version = input.ReadString();
        }
        return version;
    }

    private static ExecuteActivityActionRequest KnownFields(ExecuteActivityActionRequest request) => new()
    {
        OpId = request.OpId, ActivityId = request.ActivityId, WindowId = request.WindowId, ActionKind = request.ActionKind,
        ActionId = request.ActionId, TargetType = request.TargetType, RuleId = request.RuleId, Quantity = request.Quantity,
        Choice = request.Choice
    };

    private static CommandRejectedException BadRequest() => new(ResultCode.BadPayload,
        "豪华签到需要原领取参数及当前高级签到日期和奖励行。");
}
