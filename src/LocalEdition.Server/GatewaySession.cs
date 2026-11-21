using System.Diagnostics;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Auth.V1;
using DLHH.Protocol.Awakening.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Divinity.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.DragonTreasure.V1;
using DLHH.Protocol.SoulCore.V1;
using DLHH.Protocol.HeroBreakthrough.V1;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.HeroDestiny.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Voucher.V1;
using DLHH.Protocol.OpeningFund.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.ShenYu.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.PrivateShop.V1;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Midas.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.SeaTrial.V1;
using DLHH.Protocol.World.V1;
using Douluo.Reborn.ServerApi.NewServer;
using Google.Protobuf;
using CommandId = Douluo.Reborn.ServerApi.NewServer.CommandId;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace LocalEdition.Server;

public sealed class GatewaySession(TimeProvider clock, ILogger<GatewaySession> logger,
    AccountService accounts, WorldService worlds, ShopService shop, DungeonService dungeon, HeroDevelopmentService heroes)
{
    private bool _handshakeComplete;
    private ulong _accountId;
    private ulong _boundAccountId;
    private bool _zoneSelected;
    private bool _coreSent;
    private bool _optionalSent;
    private EnterWorldResponse? _pendingWorldCapture;
    private uint _pushSequence;
    private ArenaChangedPush? _lastArena;
    private ulong? _chatCursor;
    private ulong? _userBarrageCursor;
    private ulong? _systemBarrageCursor;
    private ulong? _adminNoticeCursor;
    private GuildEntrySnapshot? _lastGuild;
    private bool _timedDressCapable;
    private ulong? _lastTimedDressSequence;
    private LuckyDrawHomeStamp? _lastLuckyDrawHome;
    private (ulong Owner, uint Level, ulong Experience)? _lastTemporaryVipProfile;
    private DLHH.Protocol.GodKing.V1.GodKingChangedPush? _lastGodKing;
    private string? _lastGroupDupInvites;
    private string? _lastDragonLegend;
    private (string MailboxSha256, string FragmentsSha256)? _lastMailboxSync;
    private ulong _groupDupOnlineId;
    private ulong _guildOnlineAccountId;
    private long _guildOnlineToken;

    public async Task RunAsync(Stream stream, CancellationToken cancellationToken)
    {
        var hostToken = cancellationToken;
        using var sessionLifetime = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        cancellationToken = sessionLifetime.Token;
        using var writeGate = new SemaphoreSlim(1, 1);
        var requests = Channel.CreateUnbounded<SessionRequest>(new UnboundedChannelOptions
        {
            SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false
        });
        var failures = new List<Exception>();
        Exception? processorFailure = null;
        var processing = Task.Run(ProcessAsync);
        try { await ReadAsync(); }
        catch (OperationCanceledException error) when (IsSessionCancellation(error) && !ReferenceEquals(error, processorFailure))
        { logger.LogDebug(error, "Gateway reader canceled while joining the session"); }
        catch (Exception error) { Retain(error); }
        finally
        {
            requests.Writer.TryComplete();
            try { await processing; }
            catch (OperationCanceledException error) when (IsSessionCancellation(error) && !ReferenceEquals(error, processorFailure))
            { logger.LogDebug(error, "Gateway processor canceled while joining the session"); }
            catch (Exception error) { Retain(error); }
            ClearGroupDupSession();
            ClearGuildOnlineSession();
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("Gateway reader and processor failed; all original failures are retained.", failures);
        hostToken.ThrowIfCancellationRequested();

        void Retain(Exception error)
        {
            if (!failures.Any(existing => ReferenceEquals(existing, error))) failures.Add(error);
        }

        bool IsSessionCancellation(OperationCanceledException error) =>
            cancellationToken.IsCancellationRequested && error.CancellationToken == cancellationToken;

        async Task ReadAsync()
        {
            var headerBytes = new byte[FrameCodec.HeaderSize];
            while (await stream.ReadAsync(headerBytes.AsMemory(0, 1), cancellationToken) != 0)
            {
                if (!await ReadFramePartAsync(headerBytes.AsMemory(1), "header", null, null)) return;
                var header = FrameCodec.Decode(headerBytes);
                logger.LogInformation("TCP command={Command} sequence={Sequence} bytes={Length}", header.CommandId, header.Sequence, header.PayloadLength);
                if (header.Flags != 0)
                    throw new InvalidDataException($"Client request {header.CommandId}/{header.Sequence} has flags {header.Flags}.");
                var payload = new byte[header.PayloadLength];
                if (!await ReadFramePartAsync(payload, "payload", header.CommandId, header.Sequence)) return;
                if (header.CommandId == CommandId.Ping)
                {
                    IReadOnlyList<IMessage> messages;
                    try { messages = Dispatch(header.CommandId, payload); }
                    catch (CommandRejectedException error)
                    {
                        await RejectAsync(header, error);
                        continue;
                    }
                    var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await requests.Writer.WriteAsync(new(header, payload, Stopwatch.GetTimestamp(), PingAcknowledged: acknowledged.Task), cancellationToken);
                    try
                    {
                        await RespondAsync(header, messages);
                        acknowledged.SetResult();
                    }
                    catch (OperationCanceledException error) when (IsSessionCancellation(error))
                    { acknowledged.TrySetCanceled(cancellationToken); throw; }
                    catch (Exception error)
                    { acknowledged.TrySetException(error); _ = acknowledged.Task.Exception; throw; }
                    continue;
                }
                var hello = header.CommandId == CommandId.ClientHello
                    ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                await requests.Writer.WriteAsync(new(header, payload, Stopwatch.GetTimestamp(), HelloCompleted: hello), cancellationToken);
                if (hello is not null) await hello.Task.WaitAsync(cancellationToken);
            }
        }

        async ValueTask<bool> ReadFramePartAsync(Memory<byte> buffer, string part, CommandId? command, uint? sequence)
        {
            try { await stream.ReadExactlyAsync(buffer, cancellationToken); }
            catch (EndOfStreamException error)
            {
                // A truncated transport frame never reaches Dispatch; processor/storage errors remain fatal.
                logger.LogWarning(error, "TCP peer closed during partial {Part}; command={Command} sequence={Sequence} expectedBytes={ExpectedBytes}",
                    part, command?.ToString() ?? "undecoded", sequence?.ToString() ?? "undecoded", buffer.Length);
                return false;
            }
            return true;
        }

        async Task ProcessAsync()
        {
            using var arenaTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var arenaTick = arenaTimer.WaitForNextTickAsync(cancellationToken).AsTask();
            Task<bool>? waiting = null;
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!requests.Reader.TryRead(out var request))
                    {
                        waiting ??= requests.Reader.WaitToReadAsync(cancellationToken).AsTask();
                        if (await Task.WhenAny(waiting, arenaTick) == waiting)
                        {
                            if (!await waiting) break;
                            waiting = null;
                            continue;
                        }
                        if (!await arenaTick) break;
                        arenaTick = arenaTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                        if (!requests.Reader.TryPeek(out _))
                        {
                            await WriteArenaPushAsync(stream, writeGate, cancellationToken);
                            await WriteActivityPushAsync(stream, writeGate, cancellationToken);
                        }
                        continue;
                    }
                    var queueMs = Stopwatch.GetElapsedTime(request.EnqueuedAt).TotalMilliseconds;
                    try
                    {
                        if (request.PingAcknowledged is not null)
                        {
                            var ackStarted = Stopwatch.GetTimestamp();
                            await request.PingAcknowledged.WaitAsync(cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            var ackWaitMs = Stopwatch.GetElapsedTime(ackStarted).TotalMilliseconds;
                            var worldMs = 0d;
                            var pushStarted = Stopwatch.GetTimestamp();
                            if (_coreSent && _optionalSent)
                            {
                                var worldStarted = Stopwatch.GetTimestamp();
                                var world = worlds.ReadWorld(_boundAccountId);
                                worldMs = Stopwatch.GetElapsedTime(worldStarted).TotalMilliseconds;
                                pushStarted = Stopwatch.GetTimestamp();
                                var recoveryPush = new HomeChangedPush
                                {
                                    Home = world.Home.Clone(), ServerTimeMs = world.Ready.ServerTimeMs,
                                    RecoveredCurrencies = { world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId is 5 or 8 or 9).Select(row => row.Clone()) }
                                };
                                await WriteRecoveryPushAsync(stream, recoveryPush, writeGate, cancellationToken);
                                if (worlds.LuckyDraw.IsActivated) _lastLuckyDrawHome = LuckyDrawService.StampFromWorld(world);
                            }
                            await WriteArenaPushAsync(stream, writeGate, cancellationToken);
                            await WriteActivityPushAsync(stream, writeGate, cancellationToken);
                            logger.LogInformation("TCP result={Result} command={Command} sequence={Sequence} frames={Frames} queueMs={QueueMs:F3} ackWaitMs={AckWaitMs:F3} worldMs={WorldMs:F3} pushMs={PushMs:F3}",
                                ResultCode.Ok, request.Header.CommandId, request.Header.Sequence, 1, queueMs, ackWaitMs, worldMs, Stopwatch.GetElapsedTime(pushStarted).TotalMilliseconds);
                        }
                        else await ProcessOrdinaryAsync(request, queueMs);
                        request.HelloCompleted?.TrySetResult();
                    }
                    catch (Exception error)
                    {
                        request.HelloCompleted?.TrySetException(error);
                        _ = request.HelloCompleted?.Task.Exception;
                        throw;
                    }
                }
            }
            catch (OperationCanceledException error) when (IsSessionCancellation(error)) { throw; }
            catch (Exception error)
            {
                processorFailure = error;
                sessionLifetime.Cancel();
                throw;
            }
            finally
            {
                arenaTimer.Dispose();
                try { await arenaTick; }
                catch (OperationCanceledException error) when (IsSessionCancellation(error))
                { logger.LogDebug(error, "Gateway idle timer canceled while joining the processor"); }
                if (waiting is not null)
                {
                    try { await waiting; }
                    catch (OperationCanceledException error) when (IsSessionCancellation(error))
                    { logger.LogDebug(error, "Gateway queue wait canceled while joining the processor"); }
                }
            }
        }

        async Task ProcessOrdinaryAsync(SessionRequest request, double queueMs)
        {
            IReadOnlyList<IMessage> messages;
            var dispatchStarted = Stopwatch.GetTimestamp();
            try { messages = Dispatch(request.Header.CommandId, request.Payload); }
            catch (CommandRejectedException error) { await RejectAsync(request.Header, error); return; }
            var dispatchMs = Stopwatch.GetElapsedTime(dispatchStarted).TotalMilliseconds;
            var responseStarted = Stopwatch.GetTimestamp();
            await RespondAsync(request.Header, messages);
            await WriteArenaPushAsync(stream, writeGate, cancellationToken);
            await WriteActivityPushAsync(stream, writeGate, cancellationToken);
            logger.LogInformation("TCP result={Result} command={Command} sequence={Sequence} frames={Frames} queueMs={QueueMs:F3} dispatchMs={DispatchMs:F3} responseAndPushMs={ResponseAndPushMs:F3}",
                ResultCode.Ok, request.Header.CommandId, request.Header.Sequence, messages.Count, queueMs, dispatchMs, Stopwatch.GetElapsedTime(responseStarted).TotalMilliseconds);
        }

        async Task RespondAsync(FrameHeader header, IReadOnlyList<IMessage> messages)
        {
            for (var index = 0; index < messages.Count; index++)
                await WriteResponseAsync(stream, header, ResultCode.Ok, messages[index].ToByteArray(), index < messages.Count - 1, writeGate, cancellationToken);
        }

        async Task RejectAsync(FrameHeader header, CommandRejectedException error)
        {
            logger.LogWarning("TCP rejected command={Command} sequence={Sequence} result={Result}: {Reason}", header.CommandId, header.Sequence, error.ResultCode, error.Message);
            // GroupDup's enum definitions exceed the response envelope's one-byte result field.
            var result = (header.CommandId, error.ResultCode) switch
            {
                (CommandId.ExecuteGroupDupAction, ResultCode.GroupDupClosed) => ResultCode.ActivityUnavailable,
                (CommandId.ExecuteGroupDupAction, ResultCode.GroupDupStageInvalid) => ResultCode.DungeonStageInvalid,
                (CommandId.ExecuteGroupDupAction, ResultCode.GroupDupRoomInvalid or ResultCode.GroupDupRoomFull or
                    ResultCode.GroupDupNotLeader or ResultCode.GroupDupStateChanged) => ResultCode.RequestConflict,
                _ => error.ResultCode
            };
            await WriteResponseAsync(stream, header, result, [], false, writeGate, cancellationToken);
        }
    }

    private sealed record SessionRequest(FrameHeader Header, byte[] Payload, long EnqueuedAt, TaskCompletionSource? HelloCompleted = null, Task? PingAcknowledged = null);

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> frame, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(frame, cancellationToken);
        }
        finally { writeGate.Release(); }
    }

    private async Task WriteArenaPushAsync(Stream stream, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        if (!_coreSent || !_optionalSent) return;

        var push = worlds.Arena.Change(_boundAccountId);
        if (push is null || push.Equals(_lastArena)) return;
        var body = push.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
        FrameCodec.Encode(body.Length, CommandId.ArenaChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
        body.CopyTo(frame, FrameCodec.HeaderSize);
        await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
        _lastArena = push;
    }

    private async Task WriteActivityPushAsync(Stream stream, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        if (!_coreSent || !_optionalSent) return;
        if (_timedDressCapable)
        {
            var timed = worlds.Dresses.ReadTimedState(_boundAccountId);
            var sync = TimedDressSyncProtocol.Read(timed, _boundAccountId);
            if (_lastTimedDressSequence != sync.TimedSequence)
            {
                var body = timed.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)DressTimedWireSchema.PushCommand, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize); await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                _lastTimedDressSequence = sync.TimedSequence;
            }
        }
        if (worlds.LuckyDraw.IsActivated)
        {
            var (luckyHomePush, luckyStamp) = worlds.LuckyDraw.ObserveHomeChange(_boundAccountId, _lastLuckyDrawHome);
            if (luckyHomePush is not null)
                await WriteRecoveryPushAsync(stream, luckyHomePush, writeGate, cancellationToken);
            _lastLuckyDrawHome = luckyStamp;
        }
        var vipProfile = worlds.TemporaryVip.CurrentProfile(_boundAccountId);
        if (vipProfile is not null)
        {
            var vipIdentity = (_boundAccountId, vipProfile.Baseline.VipLevel, vipProfile.Baseline.VipExperience);
            if (_lastTemporaryVipProfile != vipIdentity)
            {
                var body = vipProfile.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)278, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                _lastTemporaryVipProfile = vipIdentity;
            }
        }
        if (worlds.Guilds.IsActivated)
        {
            var guild = worlds.Guilds.Entry(_boundAccountId);
            if (!guild.Equals(_lastGuild))
            {
                var body = new GuildChangedPush { Entry = guild }.ToByteArray();
                var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)32, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                _lastGuild = guild;
            }
        }
        var godKing = worlds.Arena.GodKingChange(_boundAccountId);
        if (godKing is not null && !godKing.Equals(_lastGodKing))
        {
            var godBody = godKing.ToByteArray(); var godFrame = new byte[FrameCodec.HeaderSize + godBody.Length];
            FrameCodec.Encode(godBody.Length, (CommandId)211, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(godFrame, 0);
            godBody.CopyTo(godFrame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, godFrame, writeGate, cancellationToken);
            _lastGodKing = godKing;
        }
        var invitations = dungeon.GroupDup.InvitationRevision(_boundAccountId);
        if (invitations is not null && invitations != _lastGroupDupInvites)
        {
            var frame = FrameCodec.Encode(0, CommandId.GroupDupChangedPush, FrameCodec.PushFlag, checked(++_pushSequence));
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            _lastGroupDupInvites = invitations;
        }
        dungeon.DragonLegend.Advance();
        var dragon = dungeon.DragonLegend.Revision(_boundAccountId);
        if (dragon is not null && dragon != _lastDragonLegend)
        {
            var frame = FrameCodec.Encode(0, (CommandId)204, FrameCodec.PushFlag, checked(++_pushSequence));
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            _lastDragonLegend = dragon;
        }
        if (_lastMailboxSync is not null)
        {
            var (mailPushBody, nextMailStamp) = worlds.ObserveMailboxChange(_boundAccountId, _lastMailboxSync);
            if (mailPushBody is not null)
            {
                var frame = new byte[FrameCodec.HeaderSize + mailPushBody.Length];
                FrameCodec.Encode(mailPushBody.Length, CommandId.MailboxChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                mailPushBody.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _lastMailboxSync = nextMailStamp;
        }
        if (_adminNoticeCursor is { } noticeCursor)
        {
            var notice = worlds.AdminNotices.Poll(_boundAccountId, noticeCursor);
            if (notice.Batch.Messages.Count != 0)
            {
                var body = notice.Batch.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)137, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _adminNoticeCursor = notice.Cursor;
        }
        if (_systemBarrageCursor is { } systemCursor)
        {
            var system = worlds.SystemBarrages.Poll(_boundAccountId, systemCursor);
            if (system.Batch.Messages.Count != 0)
            {
                var body = system.Batch.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)137, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _systemBarrageCursor = system.Cursor;
        }
        if (_userBarrageCursor is { } barrageCursor)
        {
            var barrage = worlds.UserBarrages.Poll(_boundAccountId, barrageCursor);
            if (barrage.Batch.Messages.Count != 0)
            {
                var body = barrage.Batch.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)136, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _userBarrageCursor = barrage.Cursor;
        }
        if (_chatCursor is not { } cursor) return;
        var delivery = worlds.Chat.Poll(_boundAccountId, cursor);
        if (delivery.Batch.Messages.Count != 0)
        {
            var body = delivery.Batch.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
            FrameCodec.Encode(body.Length, (CommandId)134, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
            body.CopyTo(frame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
        }
        _chatCursor = delivery.Cursor;
    }

    private IReadOnlyList<IMessage> Dispatch(CommandId command, byte[] payload)
    {
        if (command == CommandId.ClientHello)
        {
            _handshakeComplete = false;
            _accountId = 0;
            ResetBinding();
            var hello = ClientHello.Parser.ParseFrom(payload);
            if (hello.ShellAbi != 1 || hello.ClientReleaseId != 2 || !hello.ManifestSha256.IsEmpty)
                throw new CommandRejectedException(ResultCode.ProtocolMismatch, "Client Hello does not match the supported local release.");
            _handshakeComplete = true;
            return [new ServerHello
            {
                ServerTimeMs = checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()),
                MinimumClientReleaseId = 2, TargetClientReleaseId = 2, UpdateRequired = false
            }];
        }
        if (!_handshakeComplete)
            throw new CommandRejectedException(ResultCode.HandshakeRequired, "Client Hello is required before commands.");

        switch (command)
        {
            case (CommandId)217:
                RequireWorld();
                return [worlds.HorseRacing.GetState(_boundAccountId, DLHH.Protocol.HorseRacing.V1.GetHorseRacingStateRequest.Parser.ParseFrom(payload))];
            case (CommandId)218:
                RequireWorld();
                return [worlds.HorseRacing.GetHistory(_boundAccountId, DLHH.Protocol.HorseRacing.V1.GetHorseRacingHistoryRequest.Parser.ParseFrom(payload))];
            case (CommandId)219:
                RequireWorld();
                return [worlds.HorseRacing.Execute(_boundAccountId, DLHH.Protocol.HorseRacing.V1.ExecuteHorseRacingActionRequest.Parser.ParseFrom(payload), payload)];
            case (CommandId)202:
                RequireWorld();
                return [dungeon.DragonLegend.GetView(_boundAccountId, GetDragonLegendViewRequest.Parser.ParseFrom(payload))];
            case (CommandId)203:
                RequireWorld();
                return [dungeon.DragonLegend.Execute(_boundAccountId, ExecuteDragonLegendRequest.Parser.ParseFrom(payload))];
            case CommandId.GetGroupDupState:
                RequireWorld();
                if (!GetGroupDupStateRequest.Parser.ParseFrom(payload).Equals(new GetGroupDupStateRequest()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "GroupDup state request has unexpected fields.");
                return [dungeon.GroupDup.GetState(_boundAccountId)];
            case CommandId.ExecuteGroupDupAction:
            {
                RequireWorld();
                var request = ExecuteGroupDupActionRequest.Parser.ParseFrom(payload);
                GroupDupPurchaseProtocol.ValidateWire(request, payload);
                return [dungeon.GroupDup.Execute(_boundAccountId, request)];
            }
            case (CommandId)169:
                RequireWorld();return [dungeon.GuildWar.GetState(_boundAccountId,GuildWarStateRequest.Parser.ParseFrom(payload))];
            case (CommandId)170:
                RequireWorld();return [dungeon.GuildWar.GetCity(_boundAccountId,GuildWarCityRequest.Parser.ParseFrom(payload))];
            case (CommandId)171:
            case (CommandId)172:
            case (CommandId)173:
            case (CommandId)174:
            case (CommandId)175:
            case (CommandId)177:
                RequireWorld();var warMutation=dungeon.GuildWar.Mutate(_boundAccountId,(ushort)command,GuildWarTargetRequest.Parser.ParseFrom(payload));_lastGuild=null;return [warMutation];
            case (CommandId)176:
                RequireWorld();var warBattle=dungeon.GuildWar.Start(_boundAccountId,GuildWarTargetRequest.Parser.ParseFrom(payload));_lastGuild=null;return [warBattle];
            case (CommandId)178:
                RequireWorld();throw new CommandRejectedException(ResultCode.UnsupportedCommand,"War final rank rewards are delivered to the real mail center.");
            case (CommandId)165:
                RequireWorld(); return [dungeon.GuildBoss.GetState(_boundAccountId,GuildBossStateRequest.Parser.ParseFrom(payload))];
            case (CommandId)168:
                RequireWorld();
                var bossReward=worlds.GuildBossRewards.Claim(_boundAccountId,GuildBossTargetRequest.Parser.ParseFrom(payload));
                _lastGuild=null;return [bossReward];
            case (CommandId)166:
                RequireWorld();
                var bossPurchase=dungeon.GuildBoss.Buy(_boundAccountId,GuildBossTargetRequest.Parser.ParseFrom(payload));
                _lastGuild=null;return [bossPurchase];
            case (CommandId)167:
                RequireWorld();
                var bossBattle=dungeon.GuildBoss.Start(_boundAccountId,GuildBossTargetRequest.Parser.ParseFrom(payload));
                _lastGuild=null;return [bossBattle];
            case (CommandId)16:
                RequireWorld(); return [worlds.Guilds.Directory(_boundAccountId, ListGuildDirectoryRequest.Parser.ParseFrom(payload))];
            case (CommandId)17:
                RequireWorld(); return [worlds.Guilds.Search(_boundAccountId, SearchGuildRequest.Parser.ParseFrom(payload))];
            case (CommandId)18:
                RequireWorld(); return [GuildMutation(18, CreateGuildRequest.Parser.ParseFrom(payload))];
            case (CommandId)19:
            case (CommandId)20:
            case (CommandId)27:
            case (CommandId)30:
                RequireWorld(); return [GuildMutation((ushort)command, GuildTargetRequest.Parser.ParseFrom(payload))];
            case (CommandId)21:
                RequireWorld(); return [worlds.Guilds.Members(_boundAccountId, ListGuildMembersRequest.Parser.ParseFrom(payload))];
            case (CommandId)22:
                RequireWorld(); return [worlds.Guilds.Applications(_boundAccountId, ListGuildApplicationsRequest.Parser.ParseFrom(payload))];
            case (CommandId)23:
                RequireWorld(); return [GuildMutation(23, ReviewGuildApplicationRequest.Parser.ParseFrom(payload))];
            case (CommandId)24:
                RequireWorld(); return [GuildMutation(24, ChangeGuildRoleRequest.Parser.ParseFrom(payload))];
            case (CommandId)25:
                RequireWorld(); return [GuildMutation(25, ChangeGuildNoticeRequest.Parser.ParseFrom(payload))];
            case (CommandId)26:
                RequireWorld(); return [GuildMutation(26, ChangeGuildIconRequest.Parser.ParseFrom(payload))];
            case (CommandId)28:
            case (CommandId)29:
            case (CommandId)160:
                RequireWorld(); return [GuildMutation((ushort)command, GuildMemberCommandRequest.Parser.ParseFrom(payload))];
            case (CommandId)31:
                RequireWorld(); return [worlds.Guilds.Activity(_boundAccountId, ListGuildActivityRequest.Parser.ParseFrom(payload))];
            case (CommandId)159:
                RequireWorld(); return [GuildMutation(159, ChangeGuildNameRequest.Parser.ParseFrom(payload))];
            case (CommandId)233:
                RequireWorld(); return [worlds.Guilds.FeatureView(_boundAccountId, GuildFeatureViewRequest.Parser.ParseFrom(payload))];
            case (CommandId)235:
                RequireWorld();
                var guildBattle = GuildDungeonBattleRequest.Parser.ParseFrom(payload);
                var guildBattleResult = dungeon.GuildDungeon.Start(_boundAccountId,guildBattle,GuildProtocol.Read(guildBattle));
                _lastGuild = null;
                return [guildBattleResult];
            case (CommandId)146:
                RequireWorld();
                var flip = ExecuteGuildFlipRequest.Parser.ParseFrom(payload);
                var flipped = worlds.Guilds.ExecuteFlip(_boundAccountId, flip, GuildProtocol.Read(flip.Context));
                _lastGuild = null;
                return [flipped];
            case (CommandId)147:
                RequireWorld(); return [worlds.Guilds.FlipRank(_boundAccountId, ListGuildFlipRankRequest.Parser.ParseFrom(payload))];
            case (CommandId)234:
                RequireWorld();
                var guildFeatureAction = GuildFeatureActionRequest.Parser.ParseFrom(payload);
                var featureResult = worlds.Guilds.FeatureAction(_boundAccountId, guildFeatureAction, GuildProtocol.Read(guildFeatureAction));
                _lastGuild = null;
                return [featureResult];
            case (CommandId)133:
                RequireWorld();
                var chatSend = DLHH.Protocol.Chat.V1.SendChatMessageRequest.Parser.ParseFrom(payload);
                if ((int)chatSend.Channel == 4) dungeon.DragonLegend.Advance();
                return [worlds.Chat.Send(_boundAccountId, chatSend)];
            case (CommandId)135:
                RequireWorld(); return [worlds.UserBarrages.Send(_boundAccountId, DLHH.Protocol.Chat.V1.SendUserBarrageRequest.Parser.ParseFrom(payload))];
            case (CommandId)252:
                RequireWorld();
                var chatHistory = DLHH.Protocol.Chat.V1.GetChatHistoryRequest.Parser.ParseFrom(payload);
                if ((int)chatHistory.Channel == 4) dungeon.DragonLegend.Advance();
                return [worlds.Chat.History(_boundAccountId, chatHistory)];
            case (CommandId)205:
                RequireWorld(); return [worlds.Arena.GetGodKing(_boundAccountId, DLHH.Protocol.GodKing.V1.GetGodKingSnapshotRequest.Parser.ParseFrom(payload))];
            case (CommandId)206:
                RequireWorld(); return [worlds.Arena.GodKingRankings(_boundAccountId, DLHH.Protocol.GodKing.V1.ListGodKingRankingsRequest.Parser.ParseFrom(payload))];
            case (CommandId)208:
                RequireWorld(); return [worlds.Arena.GodKingBattle(_boundAccountId, DLHH.Protocol.GodKing.V1.StartGodKingBattleRequest.Parser.ParseFrom(payload))];
            case (CommandId)209:
                RequireWorld(); return [worlds.Arena.BuyGodKingMatches(_boundAccountId, DLHH.Protocol.GodKing.V1.BuyGodKingMatchCountRequest.Parser.ParseFrom(payload))];
            case (CommandId)210:
                RequireWorld(); return [worlds.Arena.ClaimGodKingDaily(_boundAccountId, DLHH.Protocol.GodKing.V1.ClaimGodKingDailyRewardRequest.Parser.ParseFrom(payload))];
            case (CommandId)142:
                RequireWorld();return [worlds.Mine.Execute(_boundAccountId,DLHH.Protocol.Mine.V1.ExecuteMineCommandRequest.Parser.ParseFrom(payload))];
            case (CommandId)143:
                RequireWorld();return [worlds.Mine.Rankings(_boundAccountId,DLHH.Protocol.Mine.V1.ListMineRankingsRequest.Parser.ParseFrom(payload))];
            case CommandId.OperateTitle:
                RequireWorld();return [worlds.Titles.Operate(_boundAccountId,DLHH.Protocol.Title.V1.OperateTitleRequest.Parser.ParseFrom(payload))];
            case (CommandId)265:
                RequireWorld();_ = DLHH.Protocol.RoleInfo.V1.GetRoleInfoRequest.Parser.ParseFrom(payload);return [worlds.Titles.ReadBadges(_boundAccountId)];
            case (CommandId)266:
                RequireWorld();return [worlds.Titles.OperateBadge(_boundAccountId,DLHH.Protocol.RoleInfo.V1.ExecuteRoleInfoActionRequest.Parser.ParseFrom(payload))];
            case CommandId.GetForbiddenLandConfig:
                RequireWorld(); _=GetForbiddenLandConfigRequest.Parser.ParseFrom(payload);
                return [worlds.Forbidden.GetConfig(_boundAccountId)];
            case CommandId.GetSocialOverview:
                RequireWorld(); _ = GetSocialOverviewRequest.Parser.ParseFrom(payload); return [worlds.Friends.Overview(_boundAccountId)];
            case CommandId.SendFriendRequest:
                RequireWorld(); return [worlds.Friends.Send(_boundAccountId, SendFriendRequestRequest.Parser.ParseFrom(payload))];
            case CommandId.ResolveFriendRequest:
                RequireWorld(); return [worlds.Friends.Resolve(_boundAccountId, ResolveFriendRequestRequest.Parser.ParseFrom(payload))];
            case CommandId.ChangeSocialRelation:
                RequireWorld(); return [worlds.Friends.Change(_boundAccountId, ChangeSocialRelationRequest.Parser.ParseFrom(payload))];
            case CommandId.SendFriendEnergy:
                RequireWorld(); return [worlds.Friends.SendEnergy(_boundAccountId, SendFriendEnergyRequest.Parser.ParseFrom(payload))];
            case CommandId.ClaimFriendEnergy:
                RequireWorld(); return [worlds.Friends.ClaimEnergy(_boundAccountId, ClaimFriendEnergyRequest.Parser.ParseFrom(payload))];
            case CommandId.RecommendFriends:
                RequireWorld(); _ = RecommendFriendsRequest.Parser.ParseFrom(payload); return [worlds.Friends.Recommend(_boundAccountId)];
            case CommandId.GetPublicPlayerCard:
                RequireWorld(); return [worlds.Friends.Card(_boundAccountId, GetPublicPlayerCardRequest.Parser.ParseFrom(payload))];
            case CommandId.ListForbiddenLandPatrolFriends:
                RequireWorld(); _=ListForbiddenLandPatrolFriendsRequest.Parser.ParseFrom(payload); return [worlds.Forbidden.ListPatrolFriends(_boundAccountId)];
            case CommandId.ExecuteForbiddenLandAction:
                RequireWorld(); return [worlds.Forbidden.Execute(_boundAccountId, ExecuteForbiddenLandActionRequest.Parser.ParseFrom(payload))];
            case CommandId.StartForbiddenLandBattle:
                RequireWorld(); return [worlds.Forbidden.StartBattle(_boundAccountId, StartForbiddenLandBattleRequest.Parser.ParseFrom(payload))];
            case CommandId.ChangeSoulToolPlacement:
                RequireWorld();return [worlds.SoulTools.ChangePlacement(_boundAccountId,ChangeSoulToolPlacementRequest.Parser.ParseFrom(payload))];
            case CommandId.StrengthenSoulTool:
                RequireWorld();return [worlds.SoulTools.Strengthen(_boundAccountId,StrengthenSoulToolRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewSoulToolDecompose:
                RequireWorld();return [worlds.SoulTools.PreviewDecompose(_boundAccountId,PreviewSoulToolDecomposeRequest.Parser.ParseFrom(payload))];
            case CommandId.ConfirmSoulToolDecompose:
                RequireWorld();return [worlds.SoulTools.ConfirmDecompose(_boundAccountId,ConfirmSoulToolDecomposeRequest.Parser.ParseFrom(payload))];
            case CommandId.Ping:
                _ = PingRequest.Parser.ParseFrom(payload);
                return [new PingResponse { ServerTimeMs = checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()) }];
            case CommandId.Register:
            {
                RequireUnauthenticated();
                var response = accounts.Register(RegisterRequest.Parser.ParseFrom(payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.Login:
            {
                RequireUnauthenticated();
                var response = accounts.Login(LoginRequest.Parser.ParseFrom(payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.ResumeAccount:
            {
                RequireUnauthenticated();
                var response = accounts.Resume(ResumeAccountRequest.Parser.ParseFrom(payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.BindAccountTicket:
            {
                RequireAuthenticated();
                var response = accounts.Bind(BindAccountTicketRequest.Parser.ParseFrom(payload).Ticket);
                if (response.AccountId != _accountId)
                    throw new CommandRejectedException(ResultCode.InvalidCredentials, "Ticket identity does not match the authenticated connection.");
                ResetBinding();
                _boundAccountId = response.AccountId;
                return [response];
            }
            case CommandId.RefreshAccountTicket:
                RequireAuthenticated();
                _ = RefreshAccountTicketRequest.Parser.ParseFrom(payload);
                return [accounts.Refresh(_accountId)];
            case CommandId.ListZones:
                RequireBound(selectedZone: false);
                _ = ListZonesRequest.Parser.ParseFrom(payload);
                return [worlds.ListZones(_boundAccountId)];
            case CommandId.SelectZone:
            {
                RequireBound(selectedZone: false);
                var response = worlds.SelectZone(_boundAccountId, SelectZoneRequest.Parser.ParseFrom(payload).ZoneId);
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                _zoneSelected = true;
                _coreSent = false;
                _optionalSent = false;
                _pendingWorldCapture = null;
                _lastMailboxSync = null;
                return [response];
            }
            case CommandId.RandomRoleName:
                RequireBound(selectedZone: true);
                return [worlds.RandomName(RandomRoleNameRequest.Parser.ParseFrom(payload).Sex)];
            case CommandId.CreateRole:
            {
                RequireBound(selectedZone: true);
                var response = worlds.CreateRole(_boundAccountId, CreateRoleRequest.Parser.ParseFrom(payload));
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                _coreSent = false;
                _optionalSent = false;
                _pendingWorldCapture = null;
                _lastMailboxSync = null;
                return [response];
            }
            case CommandId.EnterWorld:
            {
                RequireBound(selectedZone: true);
                _ = EnterWorldRequest.Parser.ParseFrom(payload);
                _pendingWorldCapture = worlds.ReadWorld(_boundAccountId, forSync: true);
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                var chunks = WorldService.CoreChunks(_pendingWorldCapture);
                _coreSent = true;
                _optionalSent = false;
                _lastMailboxSync = null;
                return chunks.Cast<IMessage>().ToArray();
            }
            case CommandId.GetPartnerDevelopmentState:
                RequireBound(selectedZone: true);
                _ = GetPartnerDevelopmentStateRequest.Parser.ParseFrom(payload);
                return [worlds.ReadPartnerState(_boundAccountId)];
            case CommandId.LoadOptionalWorld:
            {
                RequireBound(selectedZone: true);
                _ = EnterWorldRequest.Parser.ParseFrom(payload);
                if (!_coreSent || _pendingWorldCapture is null)
                    throw new CommandRejectedException(ResultCode.WorldSyncRequired, "Optional world requires the pending core capture; restart world synchronization.");
                var capturedWorld = _pendingWorldCapture;
                var chunks = WorldService.OptionalChunks(capturedWorld);
                _pendingWorldCapture = null;
                _optionalSent = true;
                dungeon.GroupDup.EnterSession(_boundAccountId);
                dungeon.DragonLegend.EnterSession(_boundAccountId);
                _groupDupOnlineId = _boundAccountId;
                ClearGuildOnlineSession();
                _guildOnlineAccountId = _boundAccountId;
                _guildOnlineToken = worlds.Guilds.EnterSession(_boundAccountId);
                _chatCursor = worlds.Chat.IsActivated ? worlds.Chat.CurrentSequence(_boundAccountId) : null;
                _userBarrageCursor = worlds.UserBarrages.IsActivated ? worlds.UserBarrages.CurrentSequence(_boundAccountId) : null;
                _systemBarrageCursor = worlds.SystemBarrages.CurrentSequence(_boundAccountId);
                _adminNoticeCursor = worlds.AdminNotices.CurrentSequence(_boundAccountId);
                _lastLuckyDrawHome = worlds.LuckyDraw.IsActivated ? LuckyDrawService.StampFromWorld(capturedWorld) : null;
                _lastMailboxSync = WorldService.MailboxSyncStamp(capturedWorld);
                return chunks.Cast<IMessage>().ToArray();
            }
            case CommandId.GetArenaSnapshot:
                RequireWorld(); _ = GetArenaSnapshotRequest.Parser.ParseFrom(payload); return [worlds.Arena.Snapshot(_boundAccountId)];
            case (CommandId)63:
                RequireWorld(); return [worlds.Arena.GetRuler(_boundAccountId, GetArenaRulerRequest.Parser.ParseFrom(payload))];
            case (CommandId)64:
                RequireWorld(); return [worlds.Arena.RulerBattle(_boundAccountId, StartArenaRulerBattleRequest.Parser.ParseFrom(payload))];
            case (CommandId)65:
                RequireWorld(); return [worlds.Arena.RulerRankings(_boundAccountId, ListArenaRulerRankingsRequest.Parser.ParseFrom(payload))];
            case CommandId.ListArenaRankings:
                RequireWorld(); _ = ListArenaRankingsRequest.Parser.ParseFrom(payload); return [worlds.Arena.Rankings(_boundAccountId)];
            case CommandId.StartArenaBattle:
                RequireWorld(); return [worlds.Arena.Battle(_boundAccountId, StartArenaBattleRequest.Parser.ParseFrom(payload))];
            case CommandId.RunArenaSeries:
                RequireWorld(); return [worlds.Arena.Series(_boundAccountId, RunArenaSeriesRequest.Parser.ParseFrom(payload))];
            case CommandId.GetPublicPlayerFormation:
                RequireWorld(); return [worlds.Arena.Formation(_boundAccountId, GetPublicPlayerFormationRequest.Parser.ParseFrom(payload))];
            case CommandId.PurchaseArenaPrestigeItem:
                RequireWorld(); return [worlds.Arena.Purchase(_boundAccountId, PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(payload))];
            case CommandId.GetShopConfig:
                RequireBound(selectedZone: true);
                _ = GetShopConfigRequest.Parser.ParseFrom(payload);
                return [shop.GetConfig(_boundAccountId)];
            case CommandId.ClaimCumulativeSpendTier:
                RequireWorld();
                var rebateClaim = ParseFeature(ClaimCumulativeSpendTierRequest.Parser, payload);
                SevenDayRebateService.ValidateWire(rebateClaim, payload);
                return [worlds.SevenDayRebate.Claim(_boundAccountId, rebateClaim)];
            case CommandId.GetHomeActivityDetail:
                RequireWorld();
                var activityDetail = ParseFeature(GetHomeActivityDetailRequest.Parser, payload);
                if (activityDetail.ActivityId == SevenDayRebateService.ActivityId && !payload.AsSpan().SequenceEqual(
                    new GetHomeActivityDetailRequest { ActivityId = SevenDayRebateService.ActivityId, WindowId = SevenDayRebateService.WindowId }.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Seven-day154 requires its exact canonical activity/window wire.");
                if (activityDetail.ActivityId == SourceMineService.ActivityId && !payload.AsSpan().SequenceEqual(
                    new GetHomeActivityDetailRequest { ActivityId = SourceMineService.ActivityId, WindowId = SourceMineService.WindowId }.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Source-mine154 requires its exact canonical activity/window wire.");
                FestivalActivityService.ValidateDetailWire(activityDetail, payload);
                return [activityDetail.ActivityId == SevenDayRebateService.ActivityId
                    ? worlds.SevenDayRebate.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SourceMineService.ActivityId
                    ? worlds.SourceMine.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SignInService.ActivityId
                    ? worlds.SignIn.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == PremiumRouletteService.ActivityId
                    ? worlds.PremiumRoulette.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SausageFeastService.ActivityId
                    ? worlds.SausageFeast.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == NightMarketService.ActivityId
                    ? worlds.NightMarket.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == PrivilegeInvestmentService.ActivityId
                    ? worlds.PrivilegeInvestments.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == FestivalActivityService.ActivityId
                    ? worlds.FestivalActivity.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId==SixBoxDependencyService.ActivityId
                    ? worlds.Dependencies.GetNativeDetail(_boundAccountId,activityDetail) : worlds.LevelGifts.GetDetail(_boundAccountId, activityDetail)];
            case CommandId.PurchaseValueSaleOffer:
                RequireWorld();
                var valueSale = PurchaseValueSaleOfferRequest.Parser.ParseFrom(payload);
                return [valueSale.ActivityId == FestivalActivityService.ActivityId
                    ? worlds.FestivalActivity.Purchase(_boundAccountId, ParseFeature(PurchaseValueSaleOfferRequest.Parser, payload), payload)
                    : worlds.Dependencies.PurchaseNative(_boundAccountId, valueSale)];
            case CommandId.LightDivinityNode:
                RequireWorld();
                return [worlds.Divinity.Light(_boundAccountId, LightDivinityNodeRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeDivineWing:
                RequireWorld(); return [worlds.DivineWings.Compose(_boundAccountId, ComposeDivineWingRequest.Parser.ParseFrom(payload))];
            case CommandId.OperateDress:
                RequireWorld();
                var dressRequest = TimedDressProtocol.ReadRequest(payload);
                if (dressRequest.SourceCommodityId is not null && !_timedDressCapable) throw new CommandRejectedException(ResultCode.BadPayload, "Timed dress capability has not been confirmed by ReadState7.");
                var dressResponse = worlds.Dresses.Operate(_boundAccountId, dressRequest.Request);
                if (_timedDressCapable && !TimedDressSyncProtocol.HasSync(dressResponse))
                    dressResponse = worlds.Dresses.PublishTimed(_boundAccountId, dressResponse, dressRequest.Request.DressId);
                if ((uint)dressRequest.Request.Operation == DressTimedWireSchema.ReadStateOperation)
                { _timedDressCapable = true; _lastTimedDressSequence = TimedDressSyncProtocol.Read(dressResponse, _boundAccountId).TimedSequence; }
                return [dressResponse];
            case CommandId.ChangeDivineWingLoadout:
                RequireWorld(); return [worlds.DivineWings.ChangeLoadout(_boundAccountId, ChangeDivineWingLoadoutRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceDivineWingStrength:
                RequireWorld(); return [worlds.DivineWings.AdvanceStrength(_boundAccountId, AdvanceDivineWingStrengthRequest.Parser.ParseFrom(payload))];
            case CommandId.RefineDivineWing:
                RequireWorld(); return [worlds.DivineWings.Refine(_boundAccountId, RefineDivineWingRequest.Parser.ParseFrom(payload))];
            case CommandId.EcloseDivineWing:
                RequireWorld(); return [worlds.DivineWings.Eclose(_boundAccountId, EcloseDivineWingRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceDivineWingQuality:
                RequireWorld(); return [worlds.DivineWings.AdvanceQuality(_boundAccountId, AdvanceDivineWingQualityRequest.Parser.ParseFrom(payload))];
            case CommandId.InlayDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.InlayGem(_boundAccountId, InlayDivineWingGemRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.ComposeGem(_boundAccountId, ComposeDivineWingGemRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewDivineWingLifecycle:
                RequireWorld(); return [worlds.DivineWings.PreviewLifecycle(_boundAccountId, PreviewDivineWingLifecycleRequest.Parser.ParseFrom(payload))];
            case CommandId.ConfirmDivineWingLifecycle:
                RequireWorld(); return [worlds.DivineWings.ConfirmLifecycle(_boundAccountId, ConfirmDivineWingLifecycleRequest.Parser.ParseFrom(payload))];
            case CommandId.DecomposeDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.DecomposeGem(_boundAccountId, DecomposeDivineWingGemRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeHiddenWeapon:
                RequireWorld();
                return [worlds.HiddenWeapons.Compose(_boundAccountId, ComposeHiddenWeaponRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceHiddenWeaponStage:
                RequireWorld();
                return [worlds.HiddenWeapons.Advance(_boundAccountId, AdvanceHiddenWeaponStageRequest.Parser.ParseFrom(payload))];
            case CommandId.StrengthenHiddenWeapon:
                RequireWorld();
                return [worlds.HiddenWeapons.Strengthen(_boundAccountId, StrengthenHiddenWeaponRequest.Parser.ParseFrom(payload))];
            case CommandId.ChangeHiddenWeaponLoadout:
                RequireWorld();
                return [worlds.HiddenWeapons.ChangeLoadout(_boundAccountId, ChangeHiddenWeaponLoadoutRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewHiddenWeaponLifecycle:
                RequireWorld();
                return [worlds.HiddenWeapons.PreviewLifecycle(_boundAccountId, PreviewHiddenWeaponLifecycleRequest.Parser.ParseFrom(payload))];
            case CommandId.GetHiddenWeaponMastery:
                RequireWorld();
                _ = GetHiddenWeaponMasteryRequest.Parser.ParseFrom(payload);
                return [worlds.HiddenWeapons.GetMastery(_boundAccountId)];
            case CommandId.ConfirmHiddenWeaponLifecycle:
                RequireWorld();
                return [worlds.HiddenWeapons.ConfirmLifecycle(_boundAccountId, ConfirmHiddenWeaponLifecycleRequest.Parser.ParseFrom(payload))];
            case CommandId.PurchaseHiddenWeaponAncientShop:
                RequireWorld();
                return [worlds.HiddenWeapons.Purchase(_boundAccountId, PurchaseHiddenWeaponAncientShopRequest.Parser.ParseFrom(payload))];
            case CommandId.ExecuteAncientRuins:
                RequireWorld();
                return [worlds.AncientRuins.Execute(_boundAccountId, DLHH.Protocol.AncientRuins.V1.ExecuteAncientRuinsRequest.Parser.ParseFrom(payload))];
            case CommandId.ListAncientRuinsRankings:
                RequireWorld();
                return [worlds.AncientRuins.ListRankings(_boundAccountId, DLHH.Protocol.AncientRuins.V1.ListAncientRuinsRankingsRequest.Parser.ParseFrom(payload))];
            case CommandId.ExecuteActivityAction:
                RequireWorld();
                var activityAction = ParseFeature(ExecuteActivityActionRequest.Parser, payload);
                SignInAdvancedProtocol.ValidateWire(activityAction, payload);
                PremiumRouletteService.ValidateWire(activityAction, payload);
                LevelGiftExchangeProtocol.ValidateWire(activityAction, payload);
                LevelGiftDiamondProtocol.ValidateWire(activityAction, payload);
                SausageFeastService.ValidateWire(activityAction, payload);
                NightMarketService.ValidateWire(activityAction, payload);
                if (activityAction.ActivityId == SourceMineService.ActivityId)
                    SourceMineService.ValidateWire(activityAction, payload);
                if (activityAction.ActivityId == PrivilegeInvestmentService.ActivityId)
                    PrivilegeInvestmentService.ValidateWire(payload, activityAction);
                return [activityAction.ActivityId == SourceMineService.ActivityId
                    ? worlds.SourceMine.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == SignInService.ActivityId
                    ? worlds.SignIn.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == PremiumRouletteService.ActivityId
                    ? worlds.PremiumRoulette.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == SausageFeastService.ActivityId
                    ? worlds.SausageFeast.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == NightMarketService.ActivityId
                    ? worlds.NightMarket.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == PrivilegeInvestmentService.ActivityId
                    ? worlds.PrivilegeInvestments.Execute(_boundAccountId, activityAction) : worlds.LevelGifts.Execute(_boundAccountId, activityAction)];
            case CommandId.GetTaskView:
                RequireWorld();
                _ = GetTaskViewRequest.Parser.ParseFrom(payload);
                return [worlds.Tasks.GetView(_boundAccountId)];
            case CommandId.ClaimTaskReward:
                RequireWorld();
                var taskClaim=ClaimTaskRewardRequest.Parser.ParseFrom(payload);
                return [taskClaim.DefinitionId is >=30001 and <=30008?dungeon.Trials.ClaimAchievement(_boundAccountId,taskClaim):worlds.Tasks.Claim(_boundAccountId,taskClaim)];
            case (CommandId)191:
                RequireWorld();
                return [dungeon.Trials.GetShop(_boundAccountId,GetSeaTrialShopRequest.Parser.ParseFrom(payload))];
            case (CommandId)192:
                RequireWorld();
                return [dungeon.Trials.PassRecords(_boundAccountId,GetSeaTrialPassRecordRequest.Parser.ParseFrom(payload))];
            case (CommandId)193:
                RequireWorld();
                return [dungeon.Trials.Purchase(_boundAccountId,PurchaseSeaTrialProductRequest.Parser.ParseFrom(payload))];
            case CommandId.GetDragonTreasureState:
                RequireWorld();
                DragonTreasureProtocol.ValidateStateRequest(payload);
                return [worlds.DragonTreasure.GetState(_boundAccountId)];
            case CommandId.ExecuteDragonTreasure:
                RequireWorld();
                return [worlds.DragonTreasure.Execute(_boundAccountId, DragonTreasureProtocol.ReadRequest(payload))];
            case CommandId.ListDragonTreasureRank:
            case CommandId.ClaimDragonTreasureRank:
                RequireWorld();
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Dragon-treasure multiplayer ranking and rank rewards (F15) are not implemented in DT-personal-local-v1.");
            case CommandId.MarkMailRead:
            {
                RequireWorld();
                var markRes = worlds.Mail.MarkRead(_boundAccountId, MarkMailReadRequest.Parser.ParseFrom(payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [markRes];
            }
            case CommandId.ClaimMail:
            {
                RequireWorld();
                var claimRes = worlds.Mail.Claim(_boundAccountId, ClaimMailRequest.Parser.ParseFrom(payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [claimRes];
            }
            case CommandId.ClaimAllMail:
            {
                RequireWorld();
                var claimAllRes = worlds.Mail.ClaimAll(_boundAccountId, ClaimAllMailRequest.Parser.ParseFrom(payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [claimAllRes];
            }
            case CommandId.PurchaseShopItem:
                RequireWorld();
                return [shop.Purchase(_boundAccountId, PurchaseShopItemRequest.Parser.ParseFrom(payload))];
            case CommandId.GetTianqiShopState:
                RequireWorld();
                return [worlds.PrivateShops.Get(_boundAccountId, GetTianqiShopStateRequest.Parser.ParseFrom(payload))];
            case CommandId.RefreshTianqiShop:
                RequireWorld();
                return [worlds.PrivateShops.Refresh(_boundAccountId, RefreshTianqiShopRequest.Parser.ParseFrom(payload))];
            case CommandId.PurchaseTianqiShopItem:
                RequireWorld();
                return [worlds.PrivateShops.Purchase(_boundAccountId, PurchaseTianqiShopItemRequest.Parser.ParseFrom(payload))];
            case CommandId.GetShenYuState:
                RequireWorld();
                return [shop.Recruitment.U06.Get(_boundAccountId,GetShenYuStateRequest.Parser.ParseFrom(payload))];
            case CommandId.PrayShenYu:
                RequireWorld();
                return [shop.Recruitment.U06.Pray(_boundAccountId,PrayShenYuRequest.Parser.ParseFrom(payload))];
            case CommandId.RedeemShenYu:
                RequireWorld();
                return [shop.Recruitment.U06.Redeem(_boundAccountId,RedeemShenYuRequest.Parser.ParseFrom(payload))];
            case CommandId.RecruitShop:
                RequireWorld();
                return [shop.Recruitment.Draw(_boundAccountId, RecruitShopRequest.Parser.ParseFrom(payload))];
            case CommandId.GetOpeningFundState:
                RequireWorld();
                var fundState = ParseOpeningFund(GetOpeningFundStateRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundState, payload);
                return [worlds.OpeningFund.GetState(_boundAccountId)];
            case CommandId.PurchaseOpeningFund:
                RequireWorld();
                var fundPurchase = ParseOpeningFund(PurchaseOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundPurchase, payload);
                return [worlds.OpeningFund.Purchase(_boundAccountId, fundPurchase)];
            case CommandId.ClaimOpeningFundReturn:
                RequireWorld();
                var fundReturn = ParseOpeningFund(ClaimOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundReturn, payload, 246);
                return [worlds.OpeningFund.ClaimLevel(_boundAccountId, fundReturn)];
            case CommandId.ClaimOpeningFundWelfare:
                RequireWorld();
                var fundWelfare = ParseOpeningFund(ClaimOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundWelfare, payload, 247);
                return [worlds.OpeningFund.ClaimWelfare(_boundAccountId, fundWelfare)];
            case CommandId.GetVoucherState:
                RequireWorld();
                var cardState = VoucherStateRequest.Parser.ParseFrom(payload);
                MonthCardService.ValidateWire(cardState, payload);
                return [worlds.MonthCards.GetState(_boundAccountId, cardState)];
            case CommandId.ClaimRechargeCard:
                RequireWorld();
                var cardClaim = ClaimRechargeCardRequest.Parser.ParseFrom(payload);
                MonthCardService.ValidateWire(cardClaim, payload);
                return [worlds.MonthCards.Claim(_boundAccountId, cardClaim)];
            case CommandId.UseDirectItem:
                RequireWorld();
                var directItem = UseDirectItemRequest.Parser.ParseFrom(payload);
                if (TemporaryVipCatalog.IsItem(directItem.ItemId))
                {
                    if (!payload.AsSpan().SequenceEqual(directItem.ToByteArray())) throw new CommandRejectedException(ResultCode.BadPayload, "Temporary-VIP53 requires canonical protobuf bytes.");
                    return [worlds.TemporaryVip.Use(_boundAccountId, directItem)];
                }
                if (directItem.ItemId == 40515)
                {
                    MonthCardService.ValidateWire(directItem, payload);
                    return [worlds.MonthCards.Activate(_boundAccountId, directItem)];
                }
                if (FestivalPlayerSendCatalog.IsHandledItem(directItem.ItemId))
                {
                    if (!payload.AsSpan().SequenceEqual(directItem.ToByteArray()))
                        throw new CommandRejectedException(ResultCode.BadPayload, "Festival53 requires canonical protobuf bytes.");
                    return [worlds.FestivalSend.Use(_boundAccountId, directItem)];
                }
                return [shop.Inventory.Use(_boundAccountId, directItem)];
            case CommandId.OpenFixedItemBox:
                RequireWorld();
                return [shop.Inventory.OpenFixed(_boundAccountId, OpenFixedItemBoxRequest.Parser.ParseFrom(payload))];
            case CommandId.OpenChoiceItemBox:
                RequireWorld();
                return [shop.Inventory.OpenChoice(_boundAccountId, OpenChoiceItemBoxRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceRandomItemBox:
                RequireWorld();
                return [shop.Inventory.OpenRandom(_boundAccountId, AdvanceRandomItemBoxRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewBagItemCompose:
                RequireWorld();
                return [shop.Inventory.PreviewCompose(_boundAccountId, PreviewBagItemComposeRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeBagItem:
                RequireWorld();
                return [shop.Inventory.Compose(_boundAccountId, ComposeBagItemRequest.Parser.ParseFrom(payload))];
            case CommandId.GetFragmentSaleRules:
                RequireWorld();
                _ = GetFragmentSaleRulesRequest.Parser.ParseFrom(payload);
                return [shop.Inventory.GetFragmentSaleRules(_boundAccountId)];
            case CommandId.SellFragments:
                RequireWorld();
                return [shop.Inventory.SellFragments(_boundAccountId, SellFragmentsRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeEquipment:
                RequireWorld();
                return [shop.Inventory.ComposeEquipment(_boundAccountId, ComposeEquipmentRequest.Parser.ParseFrom(payload))];
            case CommandId.UpdateFormation:
                RequireWorld();
                return [heroes.Formation.Update(_boundAccountId, UpdateFormationRequest.Parser.ParseFrom(payload))];
            case CommandId.ChangeEquipmentLoadout:
                RequireWorld();
                return [heroes.Equipment.ChangeLoadout(_boundAccountId, ChangeEquipmentLoadoutRequest.Parser.ParseFrom(payload))];
            case CommandId.SellEquipment:
                RequireWorld();
                return [heroes.Equipment.Sell(_boundAccountId, SellEquipmentRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewEquipmentRecovery:
                RequireWorld();
                return [heroes.Equipment.PreviewRecovery(_boundAccountId, PreviewEquipmentRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewHeroRecovery:
                RequireWorld();
                return [heroes.Recovery.PreviewPublished(_boundAccountId,PreviewHeroRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.ConfirmHeroRecovery:
                RequireWorld();
                return [heroes.Recovery.ConfirmPublished(_boundAccountId,ConfirmHeroRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.ConfirmEquipmentRecovery:
                RequireWorld();
                return [heroes.Equipment.ConfirmRecovery(_boundAccountId, ConfirmEquipmentRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceEquipmentGrowth:
                RequireWorld();
                return [heroes.Equipment.Grow(_boundAccountId, AdvanceEquipmentGrowthRequest.Parser.ParseFrom(payload))];
            case CommandId.RefineEquipmentBatch:
                RequireWorld();
                return [heroes.Equipment.RefineBatch(_boundAccountId, RefineEquipmentBatchRequest.Parser.ParseFrom(payload))];
            case CommandId.ChangeSoulBoneLoadout:
                RequireWorld();
                return [heroes.SoulBones.ChangeLoadout(_boundAccountId, ChangeSoulBoneLoadoutRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Compose(_boundAccountId, ComposeSoulBoneRequest.Parser.ParseFrom(payload))];
            case CommandId.StrengthenSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Strengthen(_boundAccountId, StrengthenSoulBoneRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceSoulBoneGrowth:
                RequireWorld();
                return [heroes.SoulBones.AdvanceGrowth(_boundAccountId, AdvanceSoulBoneGrowthRequest.Parser.ParseFrom(payload))];
            case CommandId.TransformSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Transform(_boundAccountId, TransformSoulBoneRequest.Parser.ParseFrom(payload))];
            case CommandId.SellSoulBones:
                RequireWorld();
                return [heroes.SoulBones.Sell(_boundAccountId, SellSoulBonesRequest.Parser.ParseFrom(payload))];
            case CommandId.ListSoulBoneRobOpponents:
                RequireWorld();
                return [worlds.SoulBoneRob.ListOpponents(_boundAccountId, ListSoulBoneRobOpponentsRequest.Parser.ParseFrom(payload))];
            case CommandId.RobSoulBone:
                RequireWorld();
                return [worlds.SoulBoneRob.Rob(_boundAccountId, RobSoulBoneRequest.Parser.ParseFrom(payload))];
            case CommandId.SetSoulBoneImmunity:
                RequireWorld();
                return [worlds.SoulBoneRob.SetImmunity(_boundAccountId, SetSoulBoneImmunityRequest.Parser.ParseFrom(payload))];
            case CommandId.ClaimSoulBoneAchievement:
                RequireWorld();
                return [worlds.SoulBoneRob.ClaimAchievement(_boundAccountId, ClaimSoulBoneAchievementRequest.Parser.ParseFrom(payload))];
            case CommandId.PreviewSoulBoneRecovery:
                RequireWorld();
                return [heroes.SoulBones.PreviewRecovery(_boundAccountId, PreviewSoulBoneRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.ConfirmSoulBoneRecovery:
                RequireWorld();
                return [heroes.SoulBones.ConfirmRecovery(_boundAccountId, ConfirmSoulBoneRecoveryRequest.Parser.ParseFrom(payload))];
            case CommandId.GetDungeonChapterView:
                RequireWorld();
                return [dungeon.GetChapterView(_boundAccountId, GetDungeonChapterViewRequest.Parser.ParseFrom(payload))];
            case CommandId.MarkDungeonStoryViewed:
                RequireWorld();
                return [dungeon.MarkStoryViewed(_boundAccountId, MarkDungeonStoryViewedRequest.Parser.ParseFrom(payload))];
            case CommandId.StartDungeonBattle:
                RequireWorld();
                return [dungeon.StartBattle(_boundAccountId, StartDungeonBattleRequest.Parser.ParseFrom(payload))];
            case CommandId.ClaimDungeonBox:
                RequireWorld();
                return [dungeon.ClaimBox(_boundAccountId, ClaimDungeonBoxRequest.Parser.ParseFrom(payload))];
            case CommandId.PurchaseDungeonAttempts:
                RequireWorld();
                return [dungeon.PurchaseAttempts(_boundAccountId, PurchaseDungeonAttemptsRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceDungeonSweep:
                RequireWorld();
                return [dungeon.AdvanceSweep(_boundAccountId, AdvanceDungeonSweepRequest.Parser.ParseFrom(payload))];
            case CommandId.GetDungeonPrivilegeSweepPlans:
                RequireWorld();
                _ = GetDungeonPrivilegeSweepPlansRequest.Parser.ParseFrom(payload);
                return [dungeon.GetPrivilegeSweepPlans(_boundAccountId)];
            case CommandId.UpdateDungeonPrivilegeSweepPlan:
                RequireWorld();
                return [dungeon.UpdatePrivilegeSweepPlan(_boundAccountId, UpdateDungeonPrivilegeSweepPlanRequest.Parser.ParseFrom(payload))];
            case (CommandId)241:
                RequireWorld();
                _ = GetMidasStateRequest.Parser.ParseFrom(payload);
                return [worlds.Midas.GetState(_boundAccountId)];
            case (CommandId)242:
                RequireWorld();
                return [worlds.Midas.Draw(_boundAccountId, DrawMidasRequest.Parser.ParseFrom(payload))];
            case (CommandId)243:
                RequireWorld();
                return [worlds.Midas.Claim(_boundAccountId, ClaimMidasBoxRequest.Parser.ParseFrom(payload))];
            case (CommandId)256:
                RequireWorld();
                var centerView = ParseFeature(DLHH.Protocol.Community.V1.GetRedPacketsRequest.Parser, payload);
                if (!payload.AsSpan().SequenceEqual(centerView.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Claim-center256 requires canonical protobuf.");
                return [worlds.ClaimCenter.Get(_boundAccountId, centerView)];
            case (CommandId)257:
                RequireWorld();
                var centerAction = ParseFeature(DLHH.Protocol.Community.V1.ExecuteRedPacketActionRequest.Parser, payload);
                ClaimCenterService.ValidateWire(centerAction, payload);
                return [worlds.ClaimCenter.Execute(_boundAccountId, centerAction)];
            case (CommandId)258:
                RequireWorld();
                var featureView=ParseFeature(Dlhh.FeatureView.V1.GetFeatureViewRequest.Parser, payload);
                if (featureView.Feature == SixBoxDependencyService.Feature && featureView.View == "wonderland")
                {
                    SixBoxDependencyService.ValidateWorkshopViewWire(featureView, payload);
                    return [worlds.Dependencies.GetView(_boundAccountId, featureView)];
                }
                if (featureView.Feature == FieldFightService.Feature)
                {
                    FieldFightService.ValidateViewWire(featureView, payload);
                    return [dungeon.FieldFight.Get(_boundAccountId, featureView)];
                }
                if (featureView.Feature == WonderlandCheckpointService.GatheringFeature)
                {
                    WonderlandCheckpointService.ValidateGatheringViewWire(featureView, payload);
                    return [dungeon.WonderlandCheckpoints.GetGathering(_boundAccountId, featureView)];
                }
                if (featureView.Feature == WonderlandCheckpointService.ExplorationFeature)
                {
                    WonderlandCheckpointService.ValidateExplorationViewWire(featureView, payload);
                    return [dungeon.WonderlandCheckpoints.GetExploration(_boundAccountId, featureView)];
                }
                if (featureView.Feature == WonderlandCheckpointService.Feature)
                {
                    WonderlandCheckpointService.ValidateRegionalViewWire(featureView, payload);
                    return [dungeon.WonderlandCheckpoints.Get(_boundAccountId, featureView)];
                }
                if (featureView.Feature == LuckyDrawService.Feature)
                {
                    LuckyDrawService.ValidateViewWire(featureView, payload);
                    return [worlds.LuckyDraw.Get(_boundAccountId, featureView)];
                }
                if (featureView.Feature == ZeroPurchaseService.Feature)
                {
                    var canonicalView = new Dlhh.FeatureView.V1.GetFeatureViewRequest { Feature = ZeroPurchaseService.Feature, View = "main" };
                    if (!payload.AsSpan().SequenceEqual(canonicalView.ToByteArray()))
                        throw new CommandRejectedException(ResultCode.BadPayload, "Zero-purchase view requires canonical main protobuf.");
                    return [worlds.ZeroPurchase.Get(_boundAccountId, featureView)];
                }
                if (featureView.Feature == FunAnswerService.Feature) return [worlds.FunAnswer.Get(_boundAccountId, featureView)];
                if (featureView.Feature == ArenaService.PeakRoadFeature) return [worlds.Arena.GetPeakRoad(_boundAccountId, featureView)];
                if(featureView.Feature==PartnerStarService.Feature)return [heroes.Stars.GetView(_boundAccountId,featureView)];
                if(featureView.Feature==TitleAcquisitionService.Feature)return [worlds.TitleSources.GetView(_boundAccountId,featureView)];
                if(featureView.Feature==SourceSalesService.Feature)return [worlds.Sales.GetView(_boundAccountId,featureView)];
                return [featureView.Feature==SixBoxDependencyService.Feature?worlds.Dependencies.GetView(_boundAccountId,featureView):dungeon.Beasts.GetView(_boundAccountId,featureView)];
            case (CommandId)259:
                RequireWorld();
                var featureAction=ParseFeature(Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser, payload);
                if (featureAction.Feature == SixBoxDependencyService.Feature && featureAction.Action is "exchange-protection" or "occult-batch")
                {
                    SixBoxDependencyService.ValidateWorkshopWire(featureAction, payload);
                    return [worlds.Dependencies.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == FieldFightService.Feature)
                {
                    FieldFightService.ValidateWire(featureAction, payload);
                    return [dungeon.FieldFight.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == WonderlandCheckpointService.GatheringFeature)
                {
                    WonderlandCheckpointService.ValidateGatheringWire(featureAction, payload);
                    return [dungeon.WonderlandCheckpoints.ExecuteGathering(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == WonderlandCheckpointService.ExplorationFeature)
                {
                    WonderlandCheckpointService.ValidateExplorationWire(featureAction, payload);
                    return [dungeon.WonderlandCheckpoints.ExecuteExploration(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == WonderlandCheckpointService.Feature)
                {
                    WonderlandCheckpointService.ValidateWire(featureAction, payload);
                    return [dungeon.WonderlandCheckpoints.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == LuckyDrawService.Feature)
                {
                    _ = LuckyDrawService.ValidateActionWire(featureAction, payload);
                    return [worlds.LuckyDraw.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == ZeroPurchaseService.Feature)
                {
                    ZeroPurchaseService.ValidateWire(featureAction, payload);
                    return [worlds.ZeroPurchase.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == FunAnswerService.Feature)
                {
                    FunAnswerService.ValidateWire(featureAction, payload);
                    return [worlds.FunAnswer.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == ArenaService.PeakRoadFeature)
                {
                    ArenaService.ValidatePeakRoadWire(featureAction, payload);
                    return [worlds.Arena.ExecutePeakRoad(_boundAccountId, featureAction)];
                }
                if(featureAction.Feature=="large-pve" && WorldBossService.IsAction(featureAction.Action))return [dungeon.WorldBosses.Execute(_boundAccountId,featureAction)];
                if(featureAction.Feature==PartnerStarService.Feature)return [heroes.Stars.Execute(_boundAccountId,featureAction)];
                if(featureAction.Feature==TitleAcquisitionService.Feature)return [worlds.TitleSources.Execute(_boundAccountId,featureAction)];
                if(featureAction.Feature==PartnerDevelopmentService.SalePreviewFeature)return [heroes.Partners.PreviewSale(_boundAccountId,featureAction)];
                if(featureAction.Feature==SourceSalesService.Feature)return [worlds.Sales.SellWingGems(_boundAccountId,featureAction)];
                return [featureAction.Feature==SixBoxDependencyService.Feature?worlds.Dependencies.Execute(_boundAccountId,featureAction):dungeon.Beasts.Execute(_boundAccountId,featureAction)];
            case CommandId.BreakthroughHero:
                RequireWorld();
                return [heroes.Breakthrough(_boundAccountId, BreakthroughHeroRequest.Parser.ParseFrom(payload))];
            case (CommandId)97:
                RequireWorld();
                return [worlds.SoulWeapons.ChangeLoadout(_boundAccountId,ChangeSoulWeaponLoadoutRequest.Parser.ParseFrom(payload))];
            case (CommandId)98:
                RequireWorld();
                return [worlds.SoulWeapons.Compose(_boundAccountId,ComposeSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)99:
                RequireWorld();
                return [worlds.SoulWeapons.Strengthen(_boundAccountId,StrengthenSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)100:
                RequireWorld();
                return [worlds.SoulWeapons.Advance(_boundAccountId,AdvanceSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)101:
                RequireWorld();
                return [worlds.SoulWeapons.Star(_boundAccountId,StarSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)102:
                RequireWorld();
                return [worlds.SoulWeapons.SetWashLock(_boundAccountId,ToggleSoulWeaponWashLockRequest.Parser.ParseFrom(payload))];
            case (CommandId)103:
                RequireWorld();
                return [worlds.SoulWeapons.ProposeWash(_boundAccountId,ProposeSoulWeaponWashRequest.Parser.ParseFrom(payload))];
            case (CommandId)104:
                RequireWorld();
                return [worlds.SoulWeapons.ReplaceWash(_boundAccountId,AcceptSoulWeaponWashRequest.Parser.ParseFrom(payload))];
            case (CommandId)105:
                RequireWorld();
                return [worlds.SoulWeapons.CastSoul(_boundAccountId,CastSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)106:
                RequireWorld();
                return [worlds.SoulWeapons.Forge(_boundAccountId,ForgeSoulWeaponRequest.Parser.ParseFrom(payload))];
            case (CommandId)108:
                RequireWorld();
                return [worlds.SoulWeapons.Purchase(_boundAccountId,PurchaseSoulWeaponShopRequest.Parser.ParseFrom(payload))];
            case (CommandId)186:
                RequireWorld();
                return [worlds.SoulWeapons.Rankings(_boundAccountId,ListSoulWeaponRankingsRequest.Parser.ParseFrom(payload))];
            case (CommandId)187:
                RequireWorld();
                return [worlds.SoulWeapons.PreviewLifecycle(_boundAccountId,PreviewSoulWeaponLifecycleRequest.Parser.ParseFrom(payload))];
            case (CommandId)188:
                RequireWorld();
                return [worlds.SoulWeapons.ConfirmLifecycle(_boundAccountId,ConfirmSoulWeaponLifecycleRequest.Parser.ParseFrom(payload))];
            case (CommandId)107:
                RequireWorld();
                return [worlds.Sales.SellResidue(_boundAccountId,DLHH.Protocol.SoulWeapon.V1.SellSoulWeaponResidueRequest.Parser.ParseFrom(payload))];
            case CommandId.ExecutePartnerDevelopment:
                RequireWorld();
                var development = ExecutePartnerDevelopmentRequest.Parser.ParseFrom(payload);
                return [development.Action switch
                {
                    PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel or
                        PartnerDevelopmentAction.SoulGridUpgrade or PartnerDevelopmentAction.SoulGridWash => heroes.Soul.Execute(_boundAccountId, development),
                    PartnerDevelopmentAction.TrainingPropose or PartnerDevelopmentAction.TrainingConfirm => heroes.Training.Execute(_boundAccountId, development),
                    PartnerDevelopmentAction.SoulSpiritUpgrade or PartnerDevelopmentAction.SoulSpiritResetPreview or PartnerDevelopmentAction.SoulSpiritResetConfirm => heroes.SoulSpirit.Execute(_boundAccountId, development),
                    PartnerDevelopmentAction.PromotionTalentUpgrade or PartnerDevelopmentAction.PromotionResetPreview or
                        PartnerDevelopmentAction.PromotionResetConfirm => heroes.Promotion.Execute(_boundAccountId, development),
                    _ => heroes.Partners.Execute(_boundAccountId, development)
                }];
            case CommandId.GetGrowthState:
                RequireWorld();
                var growthRead=GetGrowthStateRequest.Parser.ParseFrom(payload);
                if(growthRead.HeroInstanceId==0&&!worlds.SoulCore.IsActivated(_boundAccountId))return [heroes.DomainAura.Read(_boundAccountId,growthRead)];
                return [growthRead.HeroInstanceId==0?worlds.SoulCore.Read(_boundAccountId,growthRead):heroes.HeartMethods.Read(_boundAccountId,growthRead)];
            case CommandId.ExecuteGrowthAction:
                RequireWorld();
                var growthAction=ExecuteGrowthActionRequest.Parser.ParseFrom(payload);
                if((uint)growthAction.Action is >=10 and <=17)return [heroes.HeartMethods.Execute(_boundAccountId,growthAction)];
                if(growthAction.Action==GrowthAction.SoulCoreBuyShopOffer){var quote=ReadCoreGeneration(growthAction,1);return [worlds.SoulCore.Execute(_boundAccountId,ExecuteGrowthActionRequest.Parser.ParseFrom(quote.Original),quote.Generation)];}
                return [worlds.SoulCore.Execute(_boundAccountId,growthAction)];
            case CommandId.ListSoulCoreRankings:
                RequireWorld();return [worlds.SoulCore.Rankings(_boundAccountId,ListSoulCoreRankingsRequest.Parser.ParseFrom(payload))];
            case CommandId.StartSoulCoreChallenge:
                RequireWorld();var challenge=ReadCoreGeneration(StartSoulCoreChallengeRequest.Parser.ParseFrom(payload),2);
                return [worlds.SoulCore.Challenge(_boundAccountId,StartSoulCoreChallengeRequest.Parser.ParseFrom(challenge.Original),challenge.Generation)];
            case CommandId.AdvanceHeroDestiny:
                RequireWorld();
                return [heroes.Destiny.Advance(_boundAccountId, AdvanceHeroDestinyRequest.Parser.ParseFrom(payload))];
            case CommandId.EquipHeroAwakeningSlot:
                RequireWorld();
                return [heroes.Awakening.Equip(_boundAccountId, EquipHeroAwakeningSlotRequest.Parser.ParseFrom(payload))];
            case CommandId.ComposeHeroAwakeningItem:
                RequireWorld();
                return [heroes.Awakening.Compose(_boundAccountId, ComposeHeroAwakeningItemRequest.Parser.ParseFrom(payload))];
            case CommandId.DecomposeHeroAwakeningItem:
                RequireWorld();
                return [heroes.Awakening.Decompose(_boundAccountId, DecomposeHeroAwakeningItemRequest.Parser.ParseFrom(payload))];
            case CommandId.SetHeroAwakeningItemMark:
                RequireWorld();
                return [heroes.Awakening.SetMark(_boundAccountId, SetHeroAwakeningItemMarkRequest.Parser.ParseFrom(payload))];
            case CommandId.AdvanceHeroAwakening:
                RequireWorld();
                return [heroes.Awakening.Advance(_boundAccountId, AdvanceHeroAwakeningRequest.Parser.ParseFrom(payload))];
            default:
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Command {command} is not implemented by the local server.");
        }
    }

    private static T ParseFeature<T>(MessageParser<T> parser, byte[] payload) where T : class, IMessage<T>
    {
        try { return parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException error)
        { throw new CommandRejectedException(ResultCode.BadPayload, "Feature request has malformed protobuf: " + error.Message); }
    }

    private static T ParseOpeningFund<T>(MessageParser<T> parser, byte[] payload) where T : class, IMessage<T>
    {
        try { return parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException error)
        { throw new CommandRejectedException(ResultCode.BadPayload, "Opening-fund request has malformed protobuf: " + error.Message); }
    }

    private GuildMutationResponse GuildMutation(ushort command, IMessage request)
    {
        var context = request switch
        {
            CreateGuildRequest value => value.Context,
            GuildTargetRequest value => value.Context,
            ReviewGuildApplicationRequest value => value.Context,
            ChangeGuildRoleRequest value => value.Context,
            ChangeGuildNoticeRequest value => value.Context,
            ChangeGuildIconRequest value => value.Context,
            GuildMemberCommandRequest value => value.Context,
            ChangeGuildNameRequest value => value.Context,
            _ => throw new InvalidDataException("Unsupported native guild mutation message.")
        };
        if (context is null) throw new CommandRejectedException(ResultCode.BadPayload, "Guild mutation requires its bound operation context.");
        var response = worlds.Guilds.Mutate(_boundAccountId, command, request, GuildProtocol.Read(context));
        _lastGuild = null;
        return response;
    }

    private (byte[] Original,ulong Generation) ReadCoreGeneration(IMessage request,uint kind)
    {
        try{return GrowthDomainProtocol.ReadGeneration(request,kind,_boundAccountId);}
        catch(InvalidDataException error){throw new CommandRejectedException(ResultCode.BadPayload,error.Message);}
    }
    private void RequireUnauthenticated()
    {
        if (_accountId != 0)
            throw new CommandRejectedException(ResultCode.AlreadyAuthenticated, "This connection already has an authenticated account.");
    }

    private void RequireWorld()
    {
        RequireBound(selectedZone: true);
        if (!_coreSent || !_optionalSent)
            throw new CommandRejectedException(ResultCode.WorldSyncRequired, "This command requires completed core and optional world synchronization.");
    }

    private void RequireAuthenticated()
    {
        if (_accountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "This connection requires account authentication.");
    }

    private void RequireBound(bool selectedZone)
    {
        if (_boundAccountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "This connection requires an authenticated account ticket binding.");
        if (selectedZone && !_zoneSelected)
            throw new CommandRejectedException(ResultCode.ZoneNotSelected, "Select the local zone before this command.");
    }

    private void ResetBinding()
    {
        ClearGroupDupSession();
        ClearGuildOnlineSession();
        _boundAccountId = 0;
        _zoneSelected = false;
        _coreSent = false;
        _optionalSent = false;
        _pendingWorldCapture = null;
        _lastArena = null;
        _chatCursor = null;
        _userBarrageCursor = null;
        _systemBarrageCursor = null;
        _adminNoticeCursor = null;
        _lastGuild = null;
        _lastGodKing = null;
        _lastGroupDupInvites = null;
        _lastTemporaryVipProfile = null; _timedDressCapable = false; _lastTimedDressSequence = null; _lastLuckyDrawHome = null; _lastMailboxSync = null;
    }

    private void ClearGroupDupSession()
    {
        if (_groupDupOnlineId == 0) return;
        dungeon.GroupDup.LeaveSession(_groupDupOnlineId);
        dungeon.DragonLegend.LeaveSession(_groupDupOnlineId);
        _lastDragonLegend = null;
        _groupDupOnlineId = 0;
        _lastGroupDupInvites = null;
    }

    private void ClearGuildOnlineSession()
    {
        if (_guildOnlineAccountId == 0 || _guildOnlineToken == 0) return;
        worlds.Guilds.LeaveSession(_guildOnlineAccountId, _guildOnlineToken);
        _guildOnlineAccountId = 0;
        _guildOnlineToken = 0;
    }

    private static async Task WriteResponseAsync(Stream stream, FrameHeader header, ResultCode result, byte[] body,
        bool more, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        var response = new byte[FrameCodec.HeaderSize + 1 + body.Length];
        var flags = (ushort)(FrameCodec.ResponseFlag | (more ? FrameCodec.MoreResponseFlag : 0));
        FrameCodec.Encode(body.Length + 1, header.CommandId, flags, header.Sequence).CopyTo(response, 0);
        response[FrameCodec.HeaderSize] = checked((byte)result);
        body.CopyTo(response, FrameCodec.HeaderSize + 1);
        await WriteFrameAsync(stream, response, writeGate, cancellationToken);
    }

    private async Task WriteRecoveryPushAsync(Stream stream, HomeChangedPush push, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        var body = push.ToByteArray();
        var frame = new byte[FrameCodec.HeaderSize + body.Length];
        FrameCodec.Encode(body.Length, CommandId.HomeChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
        body.CopyTo(frame, FrameCodec.HeaderSize);
        await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
    }
}
