using System.Security.Cryptography;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public const string SweepReceiptFeature = "dungeon-sweep-receipt-v1";

    public GetFeatureViewResponse SweepReceipt(ulong accountId, GetFeatureViewRequest query, ReadOnlySpan<byte> wire)
    {
        // 30 packed uint32 stage IDs require at most 150 bytes. Reject extra query fields and noncanonical encodings.
        Span<byte> buffer = stackalloc byte[256];
        if (query.Feature != SweepReceiptFeature || query.View.Length > 344 ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = SweepReceiptFeature, View = query.View }.ToByteArray()) ||
            !Convert.TryFromBase64String(query.View, buffer, out var length))
            throw new CommandRejectedException(ResultCode.BadPayload, "扫荡核单需要原始扫荡请求。");

        AdvanceDungeonSweepRequest request;
        try { request = AdvanceDungeonSweepRequest.Parser.ParseFrom(buffer[..length]); }
        catch (InvalidProtocolBufferException error)
        {
            throw new CommandRejectedException(ResultCode.BadPayload, "扫荡核单请求格式错误：" + error.Message);
        }
        RequireOperationId(request.ActionId);
        var bytes = request.ToByteArray();
        if (Convert.ToBase64String(bytes) != query.View)
            throw new CommandRejectedException(ResultCode.BadPayload, "扫荡核单请求编码与原单不符。");
        if (request.PrivilegePlan is not null)
            ValidatePrivilegePlan(request);
        else
        {
            if (request.StageId == 0 || !request.Equals(new AdvanceDungeonSweepRequest
                { ActionId = request.ActionId, StageId = request.StageId, DesiredTotal = 1, AutoSell = request.AutoSell }))
                throw new CommandRejectedException(ResultCode.BadPayload, "普通扫荡核单需要单关单次原单。");
            RequireStage(request.StageId);
        }

        // A missing operation must not turn into a paid replay. Never publish historical wallet snapshots.
        const CommandId command = CommandId.AdvanceDungeonSweep;
        var key = TransactionKey(accountId, command, request.ActionId);
        var data = _store.Read();
        ReadRole(data, accountId);
        if (!data.Operations.TryGetValue(key, out var record)) return Receipt(null);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (record.RequestSha256 != hash)
            throw new CommandRejectedException(ResultCode.RequestConflict, "扫荡操作号已绑定其他关卡或计划。");

        if (request.PrivilegePlan is not null)
        {
            ValidatePrivilegeSweepOperation(record, (ushort)command, key);
            return Receipt(ReadPrivilegeResponse(record));
        }

        var result = ReadTransaction(record, hash, bytes, command, AdvanceDungeonSweepResponse.Parser);
        BeastDiscoveryEvidence.ValidateSource(record, (ushort)command, accountId, Beasts.Catalog);
        if (!result.ActionId.Equals(request.ActionId) || result.SealedTotal != 1 || result.ProcessedTotal != 1 ||
            result.AppliedTotal != 1 || result.Runs.Count != 1 || result.Runs[0].Index != 1 ||
            result.Runs[0].StageId != request.StageId || result.Commit?.ChapterId != _catalog.GetStage(request.StageId).ChapterId)
            throw new InvalidDataException("普通扫荡原单的操作号、结算次数或关卡不符。");
        return Receipt(result);

        GetFeatureViewResponse Receipt(AdvanceDungeonSweepResponse? response) => new()
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
            {
                operation = request.ActionId.ToBase64(), committed = response is not null,
                stages = response?.Runs.Select(row => row.StageId).ToArray() ?? Array.Empty<uint>()
            }))
        };
    }
}
