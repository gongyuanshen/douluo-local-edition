using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    private static void ValidateRegionalOperation(OperationRecord record, string key, ushort command)
    {
        try
        {
            var fact = record.WonderlandCheckpointTransaction ?? throw new InvalidDataException("Wonderland receipt lost its complete source transaction.");
            var version = RegionsVersion;
            var legacy = false;
            if (record.ReceiptFormat != version || fact.SourceSha256 != WonderlandCheckpointCatalog.RegionsSourceSha256 || fact.Exploration is not null || command != 259 || fact.AccountId == 0 || fact.Request is not { Length: > 0 } ||
                fact.BeforeAccount is not { Length: > 0 } || fact.BeforeProgress is null || fact.BeforeProgress.AccountId != fact.AccountId ||
                fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) || record.CommittedAtMs <= 0 ||
                record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
                throw new InvalidDataException("Wonderland receipt command, version, owner, source or frozen prefix is invalid.");
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            var action = ParseRegionalRequest(request);
            if (!fact.Request.AsSpan().SequenceEqual(request.ToByteArray()))
                throw new InvalidDataException("Wonderland frozen request is not canonical protobuf.");
            if (key != Key(fact.AccountId, request.OperationId) || record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
                throw new InvalidDataException("Wonderland source request and exact operation identity disagree.");
            var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)
                ?? throw new InvalidDataException("Wonderland before-account is null.");
            if (before.AccountId != fact.AccountId || before.CreationRequestHash != fact.BeforeProgress.CreationRequestHash)
                throw new InvalidDataException("Wonderland frozen before-account belongs to a different created role.");
            var world = WorldService.ReadSavedWorld(before);
            if (fact.BeforeProgress.Completed > 10 ||
                fact.BeforeProgress.Box2Claimed && (legacy ? fact.BeforeProgress.Completed != 2 : fact.BeforeProgress.Completed < 2) ||
                fact.BeforeProgress.Box4Claimed && (legacy || fact.BeforeProgress.Completed < 4) ||
                fact.BeforeProgress.Box8Claimed && (fact.BeforeProgress.Completed < 8) ||
                fact.BeforeProgress.Box10Claimed && (fact.BeforeProgress.Completed < 10))
                throw new InvalidDataException("Wonderland frozen progress exceeds its exact receipt version.");
            CheckRegionalProgress(fact.BeforeProgress);
            RequireRegionalAction(fact.BeforeProgress, world, action);
            if (world.Ready.ServerTimeMs != (ulong)record.CommittedAtMs || before.ObservedWorldInteractionAtMs > (ulong)record.CommittedAtMs)
                throw new InvalidDataException("Wonderland before-account does not carry its actual accepted recovery clock.");
            var response = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
            if (response.Grant is null || response.ResultJson.IsEmpty ||
                !response.Equals(new ExecuteFeatureActionResponse { Grant = response.Grant, ResultJson = response.ResultJson }) ||
                response.Grant.Rewards.Count != (action.Action == "challenge" ? 0 : action.BoxId == 8 ? 3 : 2))
                throw new InvalidDataException("Wonderland response lost its actual Grant or exact feature response shape.");
            if (action.Action == "claim-box")
            {
                if (fact.Battle is not null) throw new InvalidDataException("Wonderland box receipt acquired a battle.");
            }
            else
            {
                var battle = fact.Battle ?? throw new InvalidDataException("Wonderland challenge lacks its actual battle.");
                if (battle.RegionId != action.RegionId || battle.CheckpointId != action.CheckpointId || battle.AtMs != record.CommittedAtMs ||
                    battle.BattleId != BattleId(fact.AccountId, request.OperationId) || battle.Actors is not { Length: > 0 } ||
                    battle.Draws is null || battle.Script is not { Length: > 0 } || battle.ScriptGzip is not { Length: > 0 } || battle.Result is not { Length: > 0 })
                    throw new InvalidDataException("Wonderland battle lost its real identity, actors, tape or payload.");
                var script = BattleFrozenScript.Parser.ParseFrom(battle.Script);
                var result = BattleResult.Parser.ParseFrom(battle.Result);
                using var zipped = new GZipStream(new MemoryStream(battle.ScriptGzip), CompressionMode.Decompress);
                using var raw = new MemoryStream();
                zipped.CopyTo(raw);
                if (!raw.ToArray().AsSpan().SequenceEqual(battle.Script) || script.BattleId != battle.BattleId ||
                    script.Events.Count == 0 || script.Events[0].Started is not { BattleType: 28 } started || started.StageId != WonderlandCheckpointCatalog.GlobalStage(action.RegionId,battle.CheckpointId) ||
                    result.BattleId != battle.BattleId || result.Compression != BattleScriptCompression.Gzip ||
                    !result.FrozenScript.Span.SequenceEqual(battle.ScriptGzip) || result.FrozenScriptUncompressedSize != battle.Script.Length ||
                    !result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(battle.Script)) || result.Settlement is null ||
                    result.Settlement.Completion != script.Completion || result.Settlement.Rounds != script.Rounds ||
                    result.Settlement.Rewards.Count != 0 || !result.StateOps.IsEmpty)
                    throw new InvalidDataException("Wonderland frozen Type28 script and original BattleResult disagree.");
            }
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or JsonException or CommandRejectedException)
        {
            throw new InvalidDataException($"Wonderland protected source payload at {key} is malformed.", error);
        }
    }

}
