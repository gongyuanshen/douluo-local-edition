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
using DLHH.Protocol.Handbook.V1;
using DLHH.Protocol.HeroMirror.V1;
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
using DLHH.Protocol.Redeem.V1;
using DLHH.Protocol.OpeningFund.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.ShrekAcademy.V1;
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

public sealed class GatewaySession
{
    private readonly TimeProvider clock;
    private readonly ILogger<GatewaySession> logger;
    private readonly AccountService accounts;
    private readonly WorldService primaryWorlds;
    private readonly ShopService primaryShop;
    private readonly DungeonService primaryDungeon;
    private readonly HeroDevelopmentService primaryHeroes;
    private WorldService worlds;
    private ShopService shop;
    private DungeonService dungeon;
    private HeroDevelopmentService heroes;

    public GatewaySession(TimeProvider clock, ILogger<GatewaySession> logger,
        AccountService accounts, WorldService worlds, ShopService shop, DungeonService dungeon, HeroDevelopmentService heroes)
    {
        this.clock = clock;
        this.logger = logger;
        this.accounts = accounts;
        primaryWorlds = worlds;
        primaryShop = shop;
        primaryDungeon = dungeon;
        primaryHeroes = heroes;
        primaryWorlds.AttachZone1Peers(shop, dungeon, heroes);
        this.worlds = worlds;
        this.shop = shop;
        this.dungeon = dungeon;
        this.heroes = heroes;
    }
    private bool _handshakeComplete;
    private ulong _accountId;
    private ulong _boundBaseAccountId;
    private ulong _boundAccountId;
    private uint _selectedZoneId;
    private bool _zoneSelected;
    private bool _coreSent;
    private bool _optionalSent;
    private EnterWorldResponse? _pendingWorldCapture;
    private uint _pushSequence;
    private ArenaChangedPush? _lastArena;
    private object? _lastIdleArenaVersion;
    private ulong? _chatCursor;
    private ulong? _userBarrageCursor;
    private UserBarrageService.PollRole? _userBarrageRole;
    private ulong? _systemBarrageCursor;
    private ulong? _adminNoticeCursor;
    private GuildEntrySnapshot? _lastGuild;
    private bool _timedDressCapable;
    private ulong? _lastTimedDressSequence;
    private object? _lastTimedDressPollVersion;
    private LuckyDrawHomeStamp? _lastLuckyDrawHome;
    private LuckyDrawService.HomePollPoint? _lastLuckyDrawPoll;
    private uint _lastPublishedDestinyDay;
    private (ulong Owner, uint Level, ulong Experience)? _lastTemporaryVipProfile;
    private DLHH.Protocol.GodKing.V1.GodKingChangedPush? _lastGodKing;
    private ArenaService.GodKingPollPoint? _lastGodKingPoll;
    private string? _lastGroupDupInvites;
    private string? _lastDragonLegend;
    private (string MailboxSha256, string FragmentsSha256)? _lastMailboxSync;
    private WorldService.MailboxPollPoint? _lastMailboxPoll;
    private ulong _mailPushSnapshotId;
    private HorseRacingService.HorseRacingPushCursor? _lastHorseRacingPush;
    private bool _horseRacingWatched;
    private TianMaRacingService.TianMaPushCursor? _lastTianMaRacingPush;
    private bool _tianMaRacingWatched;
    private ulong _groupDupOnlineId;
    private ulong _guildOnlineAccountId;
    private long _guildOnlineToken;
    private long _crossSessionToken;
    private ulong _lastCrossSettlementEventId;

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
        // Tracks only the latest queued heartbeat in a contiguous run of Pings.
        TaskCompletionSource? pendingTailHeartbeat = null;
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
            ClearCrossOnlineSession();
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
                FrameHeader header;
                try { header = FrameCodec.Decode(headerBytes); }
                catch (Exception error) when (error is InvalidOperationException or OverflowException)
                { throw new GatewayClientFrameException("Invalid client frame header.", error); }
                logger.LogInformation("TCP command={Command} sequence={Sequence} bytes={Length}", header.CommandId, header.Sequence, header.PayloadLength);
                if (header.Flags != 0)
                    throw new GatewayClientFrameException($"Client request {header.CommandId}/{header.Sequence} has flags {header.Flags}.");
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
                    if (Volatile.Read(ref pendingTailHeartbeat) is not null)
                    {
                        await RespondAsync(header, messages);
                        logger.LogInformation("TCP heartbeat follow-up coalesced sequence={Sequence}", header.Sequence);
                        continue;
                    }
                    var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref pendingTailHeartbeat, acknowledged);
                    await requests.Writer.WriteAsync(new(header, payload, Stopwatch.GetTimestamp(), PingAcknowledged: acknowledged), cancellationToken);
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
                // Ordinary requests are barriers: never merge a later Ping across one.
                Volatile.Write(ref pendingTailHeartbeat, null);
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
                            try
                            {
                                await WriteArenaPushAsync(stream, writeGate, cancellationToken, idle: true);
                                await WriteActivityPushAsync(stream, writeGate, cancellationToken);
                            }
                            catch (StoreWriteUnavailableException error)
                            {
                                logger.LogError(error, "Save write refused during an idle push; store unchanged, session continues");
                            }
                            catch (DurableClockBehindException error)
                            {
                                logger.LogError(error, "Idle push deferred for account={AccountId}; UTC is behind the committed time",
                                    _boundAccountId);
                            }
                        }
                        continue;
                    }
                    var queueMs = Stopwatch.GetElapsedTime(request.EnqueuedAt).TotalMilliseconds;
                    try
                    {
                        if (request.PingAcknowledged is { } acknowledged)
                        {
                            // Once this work starts, a later Ping can queue another observation.
                            // Clearing an older marker must not erase a newer one after a request barrier.
                            Interlocked.CompareExchange(ref pendingTailHeartbeat, null, acknowledged);
                            var ackStarted = Stopwatch.GetTimestamp();
                            await acknowledged.Task.WaitAsync(cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            var ackWaitMs = Stopwatch.GetElapsedTime(ackStarted).TotalMilliseconds;
                            var worldMs = 0d;
                            var pushStarted = Stopwatch.GetTimestamp();
                            if (_coreSent && _optionalSent)
                            {
                                var worldStarted = Stopwatch.GetTimestamp();
                                var world = worlds.ReadHeartbeatWorld(_boundAccountId);
                                worldMs = Stopwatch.GetElapsedTime(worldStarted).TotalMilliseconds;
                                pushStarted = Stopwatch.GetTimestamp();
                                var recoveryPush = new HomeChangedPush
                                {
                                    Home = world.Home.Clone(), ServerTimeMs = world.Ready.ServerTimeMs,
                                    RecoveredCurrencies = { world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId is 5 or 8 or 9).Select(row => row.Clone()) }
                                };
                                var destinyDay = DestinyBusinessDay(world.Ready.ServerTimeMs);
                                // Only current-day rows belong in this publication; storage may retain untouched/legacy day markers.
                                var destinyRows = destinyDay == _lastPublishedDestinyDay ? null :
                                    world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Where(hero => hero.DestinyDay == destinyDay);
                                await WriteRecoveryPushAsync(stream, recoveryPush, writeGate, cancellationToken, destinyRows);
                                _lastPublishedDestinyDay = destinyDay;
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
                    catch (StoreWriteUnavailableException error)
                    {
                        // Raised by a settlement read or push after this request was answered; the store is unchanged.
                        logger.LogError(error, "Save write refused after command={Command} sequence={Sequence}; store unchanged, session continues",
                            request.Header.CommandId, request.Header.Sequence);
                        request.HelloCompleted?.TrySetResult();
                    }
                    catch (DurableClockBehindException error) when (request.PingAcknowledged is not null)
                    {
                        // Ping already answered. Publish no recovery push until the next valid observation.
                        logger.LogError(error, "Heartbeat world update deferred for account={AccountId} sequence={Sequence}",
                            _boundAccountId, request.Header.Sequence);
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
            catch (DurableClockBehindException error)
            {
                logger.LogError(error, "TCP clock blocked command={Command} sequence={Sequence}",
                    request.Header.CommandId, request.Header.Sequence);
                await RejectAsync(request.Header, new CommandRejectedException(ResultCode.Retry, error.Message));
                return;
            }
            catch (StoreWriteUnavailableException error)
            {
                logger.LogError(error, "Save write refused for command={Command} sequence={Sequence}; store unchanged, answering Retry",
                    request.Header.CommandId, request.Header.Sequence);
                await RejectAsync(request.Header, new CommandRejectedException(ResultCode.Retry, "The save file was held by another process; nothing was written."));
                return;
            }
            var dispatchMs = Stopwatch.GetElapsedTime(dispatchStarted).TotalMilliseconds;
            var responseStarted = Stopwatch.GetTimestamp();
            await RespondAsync(request.Header, messages);
            if (request.Header.CommandId == CommandId.LoadOptionalWorld)
                _lastPublishedDestinyDay = DestinyBusinessDay(((EnterWorldChunk)messages[^1]).Ready.ServerTimeMs);
            try
            {
                await WriteArenaPushAsync(stream, writeGate, cancellationToken);
                await WriteActivityPushAsync(stream, writeGate, cancellationToken);
            }
            catch (DurableClockBehindException error)
            {
                logger.LogError(error, "Push deferred after command={Command} for account={AccountId} sequence={Sequence}",
                    request.Header.CommandId, _boundAccountId, request.Header.Sequence);
            }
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
                (_, var rc) when (uint)rc > 255u => rc == ResultCode.PeakArenaClosed ? ResultCode.ActivityUnavailable : ResultCode.RequestConflict,
                _ => error.ResultCode
            };
            await WriteResponseAsync(stream, header, result, error.Payload ?? [], false, writeGate, cancellationToken);
        }
    }

    private sealed record SessionRequest(FrameHeader Header, byte[] Payload, long EnqueuedAt, TaskCompletionSource? HelloCompleted = null, TaskCompletionSource? PingAcknowledged = null);

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> frame, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(frame, cancellationToken);
        }
        finally { writeGate.Release(); }
    }

    private async Task WriteArenaPushAsync(Stream stream, SemaphoreSlim writeGate, CancellationToken cancellationToken,
        bool idle = false)
    {
        if (!_coreSent || !_optionalSent) return;

        object? idleVersion = null;
        ArenaChangedPush? push;
        if (idle)
        {
            var observation = worlds.ObserveIdleArena(_boundAccountId, _lastIdleArenaVersion);
            idleVersion = observation.Version;
            push = observation.Push;
            IdlePublishedPushEvents.Log.Arena(_boundAccountId, !ReferenceEquals(idleVersion, _lastIdleArenaVersion));
        }
        else push = worlds.Arena.Change(_boundAccountId);

        if (push is not null && !push.Equals(_lastArena))
        {
            var body = push.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
            FrameCodec.Encode(body.Length, CommandId.ArenaChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
            body.CopyTo(frame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            _lastArena = push;
        }
        // Credit only the root used by the read, never the latest root after an asynchronous send.
        if (idle) _lastIdleArenaVersion = idleVersion;
    }

    private async Task WriteActivityPushAsync(Stream stream, SemaphoreSlim writeGate, CancellationToken cancellationToken)
    {
        if (!_coreSent || !_optionalSent) return;
        if (_timedDressCapable)
        {
            var (version, timed) = worlds.Dresses.PollTimedState(_boundAccountId, _lastTimedDressPollVersion);
            if (timed is not null)
            {
                var sync = TimedDressSyncProtocol.Read(timed, _boundAccountId);
                if (_lastTimedDressSequence != sync.TimedSequence)
                {
                    var body = timed.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                    FrameCodec.Encode(body.Length, (CommandId)DressTimedWireSchema.PushCommand, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                    body.CopyTo(frame, FrameCodec.HeaderSize); await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                    _lastTimedDressSequence = sync.TimedSequence;
                }
            }
            _lastTimedDressPollVersion = version;
        }
        var (luckyHomePush, luckyPoint) = worlds.LuckyDraw.PollHomeChange(_boundAccountId, _lastLuckyDrawHome, _lastLuckyDrawPoll);
        if (luckyHomePush is not null)
            await WriteRecoveryPushAsync(stream, luckyHomePush, writeGate, cancellationToken);
        if (luckyPoint is not null)
        {
            _lastLuckyDrawHome = luckyPoint.Stamp;
        }
        _lastLuckyDrawPoll = luckyPoint;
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
        var (godKing, godKingPoint) = worlds.Arena.PollGodKingChange(_boundAccountId, _lastGodKingPoll);
        if (godKing is not null && !godKing.Equals(_lastGodKing))
        {
            var godBody = godKing.ToByteArray(); var godFrame = new byte[FrameCodec.HeaderSize + godBody.Length];
            FrameCodec.Encode(godBody.Length, (CommandId)211, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(godFrame, 0);
            godBody.CopyTo(godFrame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, godFrame, writeGate, cancellationToken);
            _lastGodKing = godKing;
        }
        _lastGodKingPoll = godKingPoint;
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
        var (horsePushBody, nextHorseCursor) = worlds.HorseRacing.PollPush(_boundAccountId, _lastHorseRacingPush, _horseRacingWatched);
        if (horsePushBody is not null)
        {
            var frame = new byte[FrameCodec.HeaderSize + horsePushBody.Length];
            FrameCodec.Encode(horsePushBody.Length, (CommandId)LocalEdition.PlayerActions.HorseRacingWire.ChangedPushCommand, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
            horsePushBody.CopyTo(frame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
        }
        _lastHorseRacingPush = nextHorseCursor;
        var (tianMaPushBody, nextTianMaCursor) = worlds.TianMaRacing.PollPush(_boundAccountId, _lastTianMaRacingPush, _tianMaRacingWatched);
        if (tianMaPushBody is not null)
        {
            var frame = new byte[FrameCodec.HeaderSize + tianMaPushBody.Length];
            FrameCodec.Encode(tianMaPushBody.Length, (CommandId)LocalEdition.PlayerActions.TianMaRacingWire.ChangedPushCommand, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
            tianMaPushBody.CopyTo(frame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
        }
        _lastTianMaRacingPush = nextTianMaCursor;
        if (_lastMailboxSync is not null)
        {
            var nextSnapshotId = checked(_mailPushSnapshotId + 1);
            var (mailPushBodies, mailScope) = worlds.ObserveMailboxChangeChunks(_boundAccountId, _lastMailboxSync, _lastMailboxPoll, nextSnapshotId);
            if (mailPushBodies is { Length: > 0 })
            {
                _mailPushSnapshotId = nextSnapshotId;
                foreach (var mailPushBody in mailPushBodies)
                {
                    var frame = new byte[FrameCodec.HeaderSize + mailPushBody.Length];
                    FrameCodec.Encode(mailPushBody.Length, CommandId.MailboxChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                    mailPushBody.CopyTo(frame, FrameCodec.HeaderSize);
                    await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                }
            }
            _lastMailboxSync = mailScope.Stamp;
            _lastMailboxPoll = mailScope;
        }
        if (_coreSent && _optionalSent && _crossSessionToken != 0 && primaryWorlds.TryResolveZoneRegistry() is { } pushReg)
        {
            foreach (var (pushCommand, queuedPayload, afterWrite) in pushReg.Sessions.DrainPendingPushes(_crossSessionToken))
            {
                var pushPayload = queuedPayload;
                var writtenCursor = _lastCrossSettlementEventId;
                if (pushCommand == (ushort)CommandId.SystemBarrageBatchPush && afterWrite is not null)
                {
                    // Back-to-back settlements can queue overlapping unread batches before the first write.
                    var batch = DLHH.Protocol.Chat.V1.SystemBarrageBatchPush.Parser.ParseFrom(queuedPayload);
                    int firstUnwritten = 0;
                    while (firstUnwritten < batch.Messages.Count && batch.Messages[firstUnwritten].EventId <= writtenCursor)
                        firstUnwritten++;
                    if (firstUnwritten == batch.Messages.Count) continue;
                    writtenCursor = batch.Messages[^1].EventId;
                    if (firstUnwritten != 0)
                    {
                        var remaining = new DLHH.Protocol.Chat.V1.SystemBarrageBatchPush();
                        remaining.Messages.Add(batch.Messages.Skip(firstUnwritten));
                        pushPayload = remaining.ToByteArray();
                    }
                }
                var frame = new byte[FrameCodec.HeaderSize + pushPayload.Length];
                FrameCodec.Encode(pushPayload.Length, (CommandId)pushCommand, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                pushPayload.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
                _lastCrossSettlementEventId = writtenCursor;
                afterWrite?.Invoke();
            }
        }
        if (_adminNoticeCursor is { } noticeCursor)
        {
            var (notice, nextNotice) = worlds.AdminNotices.PollForPush(_boundAccountId, noticeCursor);
            if (notice is { Messages.Count: > 0 })
            {
                var body = notice.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)137, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _adminNoticeCursor = nextNotice;
        }
        if (_systemBarrageCursor is { } systemCursor)
        {
            var (body, cursorAfterSystem) = worlds.SystemBarrages.PollWire(_boundAccountId, systemCursor);
            if (body is not null)
            {
                var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)137, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.Span.CopyTo(frame.AsSpan(FrameCodec.HeaderSize));
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _systemBarrageCursor = cursorAfterSystem;
        }
        if (_userBarrageCursor is { } barrageCursor)
        {
            var (batch, next, role) = worlds.UserBarrages.PollForPush(_boundAccountId, barrageCursor, _userBarrageRole);
            if (batch is not null)
            {
                var body = batch.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
                FrameCodec.Encode(body.Length, (CommandId)136, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
                body.CopyTo(frame, FrameCodec.HeaderSize);
                await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
            }
            _userBarrageCursor = next;
            _userBarrageRole = role;
        }
        if (_chatCursor is not { } cursor) return;
        var (chat, nextChat) = worlds.Chat.PollForPush(_boundAccountId, cursor);
        if (chat is { Messages.Count: > 0 })
        {
            var body = chat.ToByteArray(); var frame = new byte[FrameCodec.HeaderSize + body.Length];
            FrameCodec.Encode(body.Length, (CommandId)134, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
            body.CopyTo(frame, FrameCodec.HeaderSize);
            await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
        }
        _chatCursor = nextChat;
    }

    private IReadOnlyList<IMessage> Dispatch(CommandId command, byte[] payload)
    {
        if (command == CommandId.ClientHello)
        {
            var hello = ParseRequest(ClientHello.Parser, payload);
            _handshakeComplete = false;
            _accountId = 0;
            ResetBinding();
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
            {
                RequireWorld();
                var horseState = worlds.HorseRacing.GetState(_boundAccountId, ParseRequest(DLHH.Protocol.HorseRacing.V1.GetHorseRacingStateRequest.Parser, payload));
                _horseRacingWatched = true;
                _lastHorseRacingPush = worlds.HorseRacing.ObserveCursor(_boundAccountId);
                return [horseState];
            }
            case (CommandId)218:
                RequireWorld();
                return [worlds.HorseRacing.GetHistory(_boundAccountId, ParseRequest(DLHH.Protocol.HorseRacing.V1.GetHorseRacingHistoryRequest.Parser, payload))];
            case (CommandId)219:
            {
                RequireWorld();
                var horseReply = worlds.HorseRacing.Execute(_boundAccountId, ParseRequest(DLHH.Protocol.HorseRacing.V1.ExecuteHorseRacingActionRequest.Parser, payload), payload);
                _horseRacingWatched = true;
                if (!horseReply.Replayed)
                    _lastHorseRacingPush = worlds.HorseRacing.ObserveCursor(_boundAccountId, useOwnActionSequence: true);
                return [horseReply];
            }
            case (CommandId)202:
                RequireWorld();
                return [dungeon.DragonLegend.GetView(_boundAccountId, ParseRequest(GetDragonLegendViewRequest.Parser, payload))];
            case (CommandId)203:
                RequireWorld();
                return [dungeon.DragonLegend.Execute(_boundAccountId, ParseRequest(ExecuteDragonLegendRequest.Parser, payload))];
            case CommandId.GetGroupDupState:
                RequireWorld();
                if (!ParseRequest(GetGroupDupStateRequest.Parser, payload).Equals(new GetGroupDupStateRequest()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "GroupDup state request has unexpected fields.");
                return [dungeon.GroupDup.GetState(_boundAccountId)];
            case CommandId.ExecuteGroupDupAction:
            {
                RequireWorld();
                var request = ParseRequest(ExecuteGroupDupActionRequest.Parser, payload);
                GroupDupPurchaseProtocol.ValidateWire(request, payload);
                return [dungeon.GroupDup.Execute(_boundAccountId, request)];
            }
            case CommandId.GetShrekAcademyState:
                RequireWorld();
                if (!ParseRequest(GetShrekAcademyStateRequest.Parser, payload).Equals(new GetShrekAcademyStateRequest()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "ShrekAcademy state request has unexpected fields.");
                return [worlds.ShrekAcademy.GetState(_boundAccountId)];
            case CommandId.ExecuteShrekAcademyAction:
            {
                RequireWorld();
                var shrekReq = ParseRequest(ExecuteShrekAcademyActionRequest.Parser, payload);
                return [worlds.ShrekAcademy.Execute(_boundAccountId, shrekReq, payload)];
            }
            case (CommandId)169:
                RequireWorld();return [dungeon.GuildWar.GetState(_boundAccountId,ParseRequest(GuildWarStateRequest.Parser, payload))];
            case (CommandId)170:
                RequireWorld();return [dungeon.GuildWar.GetCity(_boundAccountId,ParseRequest(GuildWarCityRequest.Parser, payload))];
            case (CommandId)171:
            case (CommandId)172:
            case (CommandId)173:
            case (CommandId)174:
            case (CommandId)175:
            case (CommandId)177:
                RequireWorld();var warMutation=dungeon.GuildWar.Mutate(_boundAccountId,(ushort)command,ParseRequest(GuildWarTargetRequest.Parser, payload));_lastGuild=null;return [warMutation];
            case (CommandId)176:
                RequireWorld();var warBattle=dungeon.GuildWar.Start(_boundAccountId,ParseRequest(GuildWarTargetRequest.Parser, payload));_lastGuild=null;return [warBattle];
            case (CommandId)178:
                RequireWorld();throw new CommandRejectedException(ResultCode.UnsupportedCommand,"War final rank rewards are delivered to the real mail center.");
            case (CommandId)165:
                RequireWorld(); return [dungeon.GuildBoss.GetState(_boundAccountId,ParseRequest(GuildBossStateRequest.Parser, payload))];
            case (CommandId)168:
                RequireWorld();
                var bossReward=worlds.GuildBossRewards.Claim(_boundAccountId,ParseRequest(GuildBossTargetRequest.Parser, payload));
                _lastGuild=null;return [bossReward];
            case (CommandId)166:
                RequireWorld();
                var bossPurchase=dungeon.GuildBoss.Buy(_boundAccountId,ParseRequest(GuildBossTargetRequest.Parser, payload));
                _lastGuild=null;return [bossPurchase];
            case (CommandId)167:
                RequireWorld();
                var bossBattle=dungeon.GuildBoss.Start(_boundAccountId,ParseRequest(GuildBossTargetRequest.Parser, payload));
                _lastGuild=null;return [bossBattle];
            case (CommandId)16:
                RequireWorld(); return [worlds.Guilds.Directory(_boundAccountId, ParseRequest(ListGuildDirectoryRequest.Parser, payload))];
            case (CommandId)17:
                RequireWorld(); return [worlds.Guilds.Search(_boundAccountId, ParseRequest(SearchGuildRequest.Parser, payload))];
            case (CommandId)18:
                RequireWorld(); return [GuildMutation(18, ParseRequest(CreateGuildRequest.Parser, payload))];
            case (CommandId)19:
            case (CommandId)20:
            case (CommandId)27:
            case (CommandId)30:
                RequireWorld(); return [GuildMutation((ushort)command, ParseRequest(GuildTargetRequest.Parser, payload))];
            case (CommandId)21:
                RequireWorld(); return [worlds.Guilds.Members(_boundAccountId, ParseRequest(ListGuildMembersRequest.Parser, payload))];
            case (CommandId)22:
                RequireWorld(); return [worlds.Guilds.Applications(_boundAccountId, ParseRequest(ListGuildApplicationsRequest.Parser, payload))];
            case (CommandId)23:
                RequireWorld(); return [GuildMutation(23, ParseRequest(ReviewGuildApplicationRequest.Parser, payload))];
            case (CommandId)24:
                RequireWorld(); return [GuildMutation(24, ParseRequest(ChangeGuildRoleRequest.Parser, payload))];
            case (CommandId)25:
                RequireWorld(); return [GuildMutation(25, ParseRequest(ChangeGuildNoticeRequest.Parser, payload))];
            case (CommandId)26:
                RequireWorld(); return [GuildMutation(26, ParseRequest(ChangeGuildIconRequest.Parser, payload))];
            case (CommandId)28:
            case (CommandId)29:
            case (CommandId)160:
                RequireWorld(); return [GuildMutation((ushort)command, ParseRequest(GuildMemberCommandRequest.Parser, payload))];
            case (CommandId)31:
                RequireWorld(); return [worlds.Guilds.Activity(_boundAccountId, ParseRequest(ListGuildActivityRequest.Parser, payload))];
            case (CommandId)159:
                RequireWorld(); return [GuildMutation(159, ParseRequest(ChangeGuildNameRequest.Parser, payload))];
            case (CommandId)233:
                RequireWorld(); return [worlds.Guilds.FeatureView(_boundAccountId, ParseRequest(GuildFeatureViewRequest.Parser, payload))];
            case (CommandId)235:
                RequireWorld();
                var guildBattle = ParseRequest(GuildDungeonBattleRequest.Parser, payload);
                var guildBattleResult = dungeon.GuildDungeon.Start(_boundAccountId,guildBattle,GuildProtocol.Read(guildBattle));
                _lastGuild = null;
                return [guildBattleResult];
            case (CommandId)146:
                RequireWorld();
                var flip = ParseRequest(ExecuteGuildFlipRequest.Parser, payload);
                var flipped = worlds.Guilds.ExecuteFlip(_boundAccountId, flip, GuildProtocol.Read(flip.Context));
                _lastGuild = null;
                return [flipped];
            case (CommandId)147:
                RequireWorld(); return [worlds.Guilds.FlipRank(_boundAccountId, ParseRequest(ListGuildFlipRankRequest.Parser, payload))];
            case (CommandId)234:
                RequireWorld();
                var guildFeatureAction = ParseRequest(GuildFeatureActionRequest.Parser, payload);
                var featureResult = worlds.Guilds.FeatureAction(_boundAccountId, guildFeatureAction, GuildProtocol.Read(guildFeatureAction));
                _lastGuild = null;
                return [featureResult];
            case (CommandId)133:
                RequireWorld();
                var chatSend = ParseRequest(DLHH.Protocol.Chat.V1.SendChatMessageRequest.Parser, payload);
                if ((int)chatSend.Channel == 4)
                {
                    if (dungeon.DragonLegend.TryCrossService() is { } crossChat)
                        return [crossChat.SendTeamChat(_selectedZoneId == 0 ? 1u : _selectedZoneId, _boundAccountId, chatSend)];
                    dungeon.DragonLegend.Advance();
                }
                return [worlds.Chat.Send(_boundAccountId, chatSend)];
            case (CommandId)135:
                RequireWorld(); return [worlds.UserBarrages.Send(_boundAccountId, ParseRequest(DLHH.Protocol.Chat.V1.SendUserBarrageRequest.Parser, payload))];
            case (CommandId)252:
                RequireWorld();
                var chatHistory = ParseRequest(DLHH.Protocol.Chat.V1.GetChatHistoryRequest.Parser, payload);
                if ((int)chatHistory.Channel == 4)
                {
                    if (dungeon.DragonLegend.TryCrossService() is { } crossHist)
                        return [crossHist.GetTeamChatHistory(_selectedZoneId == 0 ? 1u : _selectedZoneId, _boundAccountId, chatHistory)];
                    dungeon.DragonLegend.Advance();
                }
                return [worlds.Chat.History(_boundAccountId, chatHistory)];
            case (CommandId)205:
                RequireWorld(); return [worlds.Arena.GetGodKing(_boundAccountId, ParseRequest(DLHH.Protocol.GodKing.V1.GetGodKingSnapshotRequest.Parser, payload))];
            case (CommandId)206:
                RequireWorld(); return [worlds.Arena.GodKingRankings(_boundAccountId, ParseRequest(DLHH.Protocol.GodKing.V1.ListGodKingRankingsRequest.Parser, payload))];
            case (CommandId)208:
                RequireWorld(); return [worlds.Arena.GodKingBattle(_boundAccountId, ParseRequest(DLHH.Protocol.GodKing.V1.StartGodKingBattleRequest.Parser, payload))];
            case (CommandId)209:
                RequireWorld(); return [worlds.Arena.BuyGodKingMatches(_boundAccountId, ParseRequest(DLHH.Protocol.GodKing.V1.BuyGodKingMatchCountRequest.Parser, payload))];
            case (CommandId)210:
                RequireWorld(); return [worlds.Arena.ClaimGodKingDaily(_boundAccountId, ParseRequest(DLHH.Protocol.GodKing.V1.ClaimGodKingDailyRewardRequest.Parser, payload))];
            case (CommandId)142:
                RequireWorld();return [worlds.Mine.Execute(_boundAccountId,ParseRequest(DLHH.Protocol.Mine.V1.ExecuteMineCommandRequest.Parser, payload))];
            case (CommandId)143:
                RequireWorld();return [worlds.Mine.Rankings(_boundAccountId,ParseRequest(DLHH.Protocol.Mine.V1.ListMineRankingsRequest.Parser, payload))];
            case CommandId.OperateTitle:
                RequireWorld();return [worlds.Titles.Operate(_boundAccountId,ParseRequest(DLHH.Protocol.Title.V1.OperateTitleRequest.Parser, payload))];
            case (CommandId)265:
                RequireWorld();_ = ParseRequest(DLHH.Protocol.RoleInfo.V1.GetRoleInfoRequest.Parser, payload);return [worlds.Titles.ReadBadges(_boundAccountId)];
            case (CommandId)266:
                RequireWorld();return [worlds.Titles.OperateBadge(_boundAccountId,ParseRequest(DLHH.Protocol.RoleInfo.V1.ExecuteRoleInfoActionRequest.Parser, payload))];
            case CommandId.GetForbiddenLandConfig:
                RequireWorld(); _=ParseRequest(GetForbiddenLandConfigRequest.Parser, payload);
                return [worlds.Forbidden.GetConfig(_boundAccountId)];
            case CommandId.GetSocialOverview:
                RequireWorld(); _ = ParseRequest(GetSocialOverviewRequest.Parser, payload); return [worlds.Friends.Overview(_boundAccountId)];
            case CommandId.SendFriendRequest:
                RequireWorld(); return [worlds.Friends.Send(_boundAccountId, ParseRequest(SendFriendRequestRequest.Parser, payload))];
            case CommandId.ResolveFriendRequest:
                RequireWorld(); return [worlds.Friends.Resolve(_boundAccountId, ParseRequest(ResolveFriendRequestRequest.Parser, payload))];
            case CommandId.ChangeSocialRelation:
                RequireWorld(); return [worlds.Friends.Change(_boundAccountId, ParseRequest(ChangeSocialRelationRequest.Parser, payload))];
            case CommandId.SendFriendEnergy:
                RequireWorld(); return [worlds.Friends.SendEnergy(_boundAccountId, ParseRequest(SendFriendEnergyRequest.Parser, payload))];
            case CommandId.ClaimFriendEnergy:
                RequireWorld(); return [worlds.Friends.ClaimEnergy(_boundAccountId, ParseRequest(ClaimFriendEnergyRequest.Parser, payload))];
            case CommandId.RecommendFriends:
                RequireWorld(); _ = ParseRequest(RecommendFriendsRequest.Parser, payload); return [worlds.Friends.Recommend(_boundAccountId)];
            case CommandId.GetPublicPlayerCard:
                RequireWorld(); return [worlds.Friends.Card(_boundAccountId, ParseRequest(GetPublicPlayerCardRequest.Parser, payload))];
            case CommandId.ListForbiddenLandPatrolFriends:
                RequireWorld(); _=ParseRequest(ListForbiddenLandPatrolFriendsRequest.Parser, payload); return [worlds.Forbidden.ListPatrolFriends(_boundAccountId)];
            case CommandId.ExecuteForbiddenLandAction:
                RequireWorld(); return [worlds.Forbidden.Execute(_boundAccountId, ParseRequest(ExecuteForbiddenLandActionRequest.Parser, payload))];
            case CommandId.StartForbiddenLandBattle:
                RequireWorld(); return [worlds.Forbidden.StartBattle(_boundAccountId, ParseRequest(StartForbiddenLandBattleRequest.Parser, payload))];
            case CommandId.ListForbiddenLandRankings:
                RequireWorld(); return [worlds.Forbidden.ListRankings(_boundAccountId, ParseRequest(ListForbiddenLandRankingsRequest.Parser, payload))];
            case CommandId.StartFriendlyBattle:
                RequireWorld(); return [worlds.FriendlyBattle.Start(_boundAccountId, ParseRequest(StartFriendlyBattleRequest.Parser, payload))];
            case CommandId.ChangeSoulToolPlacement:
                RequireWorld();return [worlds.SoulTools.ChangePlacement(_boundAccountId,ParseRequest(ChangeSoulToolPlacementRequest.Parser, payload))];
            case CommandId.StrengthenSoulTool:
                RequireWorld();return [worlds.SoulTools.Strengthen(_boundAccountId,ParseRequest(StrengthenSoulToolRequest.Parser, payload))];
            case CommandId.PreviewSoulToolDecompose:
                RequireWorld();return [worlds.SoulTools.PreviewDecompose(_boundAccountId,ParseRequest(PreviewSoulToolDecomposeRequest.Parser, payload))];
            case CommandId.ConfirmSoulToolDecompose:
                RequireWorld();return [worlds.SoulTools.ConfirmDecompose(_boundAccountId,ParseRequest(ConfirmSoulToolDecomposeRequest.Parser, payload))];
            case CommandId.Ping:
                _ = ParseRequest(PingRequest.Parser, payload);
                return [new PingResponse { ServerTimeMs = checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()) }];
            case CommandId.Register:
            {
                RequireUnauthenticated();
                var response = accounts.Register(ParseRequest(RegisterRequest.Parser, payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.Login:
            {
                RequireUnauthenticated();
                var response = accounts.Login(ParseRequest(LoginRequest.Parser, payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.ResumeAccount:
            {
                RequireUnauthenticated();
                var response = accounts.Resume(ParseRequest(ResumeAccountRequest.Parser, payload));
                _accountId = response.AccountId;
                return [response];
            }
            case CommandId.BindAccountTicket:
            {
                RequireAuthenticated();
                var response = accounts.Bind(ParseRequest(BindAccountTicketRequest.Parser, payload).Ticket);
                if (response.AccountId != _accountId)
                    throw new CommandRejectedException(ResultCode.InvalidCredentials, "Ticket identity does not match the authenticated connection.");
                ResetBinding();
                _boundBaseAccountId = response.AccountId;
                _boundAccountId = response.AccountId;
                return [response];
            }
            case CommandId.RefreshAccountTicket:
                RequireAuthenticated();
                _ = ParseRequest(RefreshAccountTicketRequest.Parser, payload);
                return [accounts.Refresh(_accountId)];
            case CommandId.ListZones:
                RequireBound(selectedZone: false);
                _ = ParseRequest(ListZonesRequest.Parser, payload);
                return [primaryWorlds.ListZones(_boundBaseAccountId)];
            case CommandId.GetZoneInfo:
                RequireBound(selectedZone: false);
                return [primaryWorlds.GetZoneInfo(ParseRequest(GetZoneInfoRequest.Parser, payload).ZoneId)];
            case CommandId.SelectZone:
            {
                RequireBound(selectedZone: false);
                var targetZoneId = ParseRequest(SelectZoneRequest.Parser, payload).ZoneId;
                var (zone, response) = primaryWorlds.SelectZoneWithRuntime(_boundBaseAccountId, targetZoneId);
                var zoneId = zone?.Entry.ZoneId ?? 1u;
                var accountId = zone is null ? _boundBaseAccountId : CrossRoleKey.Encode(zoneId, _boundBaseAccountId);
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                ClearCrossOnlineSession();
                worlds = zone?.Worlds ?? primaryWorlds;
                shop = zone?.Shop ?? primaryShop;
                dungeon = zone?.Dungeon ?? primaryDungeon;
                heroes = zone?.Heroes ?? primaryHeroes;
                _selectedZoneId = zoneId;
                _boundAccountId = accountId;
                _zoneSelected = true;
                _coreSent = false;
                _optionalSent = false;
                _pendingWorldCapture = null;
                _lastMailboxSync = null;
                _lastArena = null;
                _lastIdleArenaVersion = null;
                _lastGuild = null;
                _lastTimedDressSequence = null;
                _lastTimedDressPollVersion = null;
                _lastGodKing = null; _lastGodKingPoll = null;
                return [response];
            }
            case CommandId.RandomRoleName:
                RequireBound(selectedZone: true);
                return [worlds.RandomName(ParseRequest(RandomRoleNameRequest.Parser, payload).Sex)];
            case CommandId.CreateRole:
            {
                RequireBound(selectedZone: true);
                var createReq = ParseRequest(CreateRoleRequest.Parser, payload);
                if (_selectedZoneId >= 2u && primaryWorlds.TryResolveZoneRegistry() is { } regCreate)
                    _boundAccountId = regCreate.EnsureZoneAccountProvisioned(_selectedZoneId, _boundBaseAccountId);
                var response = worlds.CreateRole(_boundAccountId, createReq);
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                ClearCrossOnlineSession();
                _coreSent = false;
                _optionalSent = false;
                _pendingWorldCapture = null;
                _lastMailboxSync = null;
                return [response];
            }
            case CommandId.EnterWorld:
            {
                RequireBound(selectedZone: true);
                _ = ParseRequest(EnterWorldRequest.Parser, payload);
                _pendingWorldCapture = worlds.ReadWorld(_boundAccountId, forSync: true);
                ClearGroupDupSession();
                ClearGuildOnlineSession();
                ClearCrossOnlineSession();
                var chunks = WorldService.CoreChunks(_pendingWorldCapture);
                _coreSent = true;
                _optionalSent = false;
                _lastMailboxSync = null;
                return chunks.Cast<IMessage>().ToArray();
            }
            case CommandId.GetPartnerDevelopmentState:
                RequireBound(selectedZone: true);
                _ = ParseRequest(GetPartnerDevelopmentStateRequest.Parser, payload);
                return [worlds.ReadPartnerState(_boundAccountId)];
            case CommandId.LoadOptionalWorld:
            {
                RequireBound(selectedZone: true);
                _ = ParseRequest(EnterWorldRequest.Parser, payload);
                if (!_coreSent || _pendingWorldCapture is null)
                    throw new CommandRejectedException(ResultCode.WorldSyncRequired, "Optional world requires the pending core capture; restart world synchronization.");
                var capturedWorld = _pendingWorldCapture;
                ulong? chatCursor = worlds.Chat.IsActivated ? worlds.Chat.CurrentSequence(_boundAccountId) : null;
                ulong? userBarrageCursor = worlds.UserBarrages.IsActivated ? worlds.UserBarrages.CurrentSequence(_boundAccountId) : null;
                var systemBarrageCursor = worlds.SystemBarrages.CurrentSequence(_boundAccountId);
                var adminNoticeCursor = worlds.AdminNotices.CurrentSequence(_boundAccountId);
                LuckyDrawHomeStamp? luckyDrawHome = worlds.LuckyDraw.IsActivated ? LuckyDrawService.StampFromWorld(capturedWorld) : null;
                var level = capturedWorld.Profile.Baseline.Role.Level;
                if (primaryWorlds.TryResolveZoneRegistry() is { } optReg)
                    _crossSessionToken = optReg.Sessions.Enter(_selectedZoneId, _boundAccountId, level);
                try
                {
                    // The notice queues to the registered cross session, but a refused commit must leave the capture retryable.
                    if (worlds.ChampionNotices is { } notices && notices.IsActivated())
                        notices.OnPlayerEnteredMainCity(_selectedZoneId, _boundAccountId, level,
                            DateTimeOffset.FromUnixTimeMilliseconds(checked((long)capturedWorld.Ready.ServerTimeMs)));
                }
                catch (StoreWriteUnavailableException)
                {
                    ClearCrossOnlineSession();
                    throw;
                }

                SocialMailService.HideExpired(capturedWorld.Mailbox, clock);
                var chunks = WorldService.OptionalChunks(capturedWorld);
                dungeon.GroupDup.EnterSession(_boundAccountId);
                dungeon.DragonLegend.EnterSession(_boundAccountId);
                _groupDupOnlineId = _boundAccountId;
                _guildOnlineToken = worlds.Guilds.EnterSession(_boundAccountId);
                _guildOnlineAccountId = _boundAccountId;
                _chatCursor = chatCursor;
                _userBarrageCursor = userBarrageCursor;
                _userBarrageRole = null;
                _systemBarrageCursor = systemBarrageCursor;
                _adminNoticeCursor = adminNoticeCursor;
                _lastIdleArenaVersion = null;
                _lastLuckyDrawHome = luckyDrawHome;
                _lastMailboxSync = WorldService.MailboxSyncStamp(capturedWorld);
                _pendingWorldCapture = null;
                _optionalSent = true;
                return chunks.Cast<IMessage>().ToArray();
            }
            case CommandId.GetArenaSnapshot:
                RequireWorld(); _ = ParseRequest(GetArenaSnapshotRequest.Parser, payload); return [worlds.Arena.Snapshot(_boundAccountId)];
            case CommandId.GetPeakArenaState:
                RequireWorld();
                if (worlds.PeakArena is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用。");
                return [worlds.PeakArena.GetState(_selectedZoneId, _boundAccountId, ParseRequest(GetPeakArenaStateRequest.Parser, payload))];
            case CommandId.RegisterPeakArena:
                RequireWorld();
                if (worlds.PeakArena is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用。");
                return [worlds.PeakArena.Register(_selectedZoneId, _boundAccountId, ParseRequest(RegisterPeakArenaRequest.Parser, payload))];
            case CommandId.CheerPeakArena:
                RequireWorld();
                if (worlds.PeakArena is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用。");
                return [worlds.PeakArena.Cheer(_selectedZoneId, _boundAccountId, ParseRequest(CheerPeakArenaRequest.Parser, payload))];
            case CommandId.GetPeakArenaReplay:
                RequireWorld();
                if (worlds.PeakArena is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用。");
                return [worlds.PeakArena.GetReplay(_selectedZoneId, _boundAccountId, ParseRequest(GetPeakArenaReplayRequest.Parser, payload))];
            case CommandId.SettlePeakArena:
                RequireWorld();
                if (worlds.PeakArena is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用。");
                return [worlds.PeakArena.Settle(_selectedZoneId, _boundAccountId, ParseRequest(SettlePeakArenaRequest.Parser, payload))];
            case (CommandId)63:
                RequireWorld(); return [worlds.Arena.GetRuler(_boundAccountId, ParseRequest(GetArenaRulerRequest.Parser, payload))];
            case (CommandId)64:
                RequireWorld(); return [worlds.Arena.RulerBattle(_boundAccountId, ParseRequest(StartArenaRulerBattleRequest.Parser, payload))];
            case (CommandId)65:
                RequireWorld(); return [worlds.Arena.RulerRankings(_boundAccountId, ParseRequest(ListArenaRulerRankingsRequest.Parser, payload))];
            case CommandId.ListArenaRankings:
                RequireWorld(); _ = ParseRequest(ListArenaRankingsRequest.Parser, payload); return [worlds.Arena.Rankings(_boundAccountId)];
            case CommandId.StartArenaBattle:
                RequireWorld(); return [worlds.Arena.Battle(_boundAccountId, ParseRequest(StartArenaBattleRequest.Parser, payload))];
            case CommandId.RunArenaSeries:
                RequireWorld(); return [worlds.Arena.Series(_boundAccountId, ParseRequest(RunArenaSeriesRequest.Parser, payload))];
            case CommandId.GetPublicPlayerFormation:
                RequireWorld(); return [worlds.GetPublicPlayerFormation(_boundAccountId, ParseRequest(GetPublicPlayerFormationRequest.Parser, payload))];
            case CommandId.PurchaseArenaPrestigeItem:
                RequireWorld(); return [worlds.Arena.Purchase(_boundAccountId, ParseRequest(PurchaseArenaPrestigeItemRequest.Parser, payload))];
            case CommandId.GetShopConfig:
                RequireBound(selectedZone: true);
                _ = ParseRequest(GetShopConfigRequest.Parser, payload);
                return [shop.GetConfig(_boundAccountId)];
            case CommandId.ClaimCumulativeSpendTier:
                RequireWorld();
                var rebateClaim = ParseRequest(ClaimCumulativeSpendTierRequest.Parser, payload);
                SevenDayRebateService.ValidateWire(rebateClaim, payload);
                return [worlds.SevenDayRebate.Claim(_boundAccountId, rebateClaim)];
            case CommandId.GetHomeActivityDetail:
                RequireWorld();
                var activityDetail = ParseRequest(GetHomeActivityDetailRequest.Parser, payload);
                if (VoucherCampaignService.Owns(activityDetail.ActivityId) || VoucherCommerceService.OwnsDirectActivity(activityDetail.ActivityId))
                {
                    if (!payload.AsSpan().SequenceEqual(new GetHomeActivityDetailRequest
                        { ActivityId = activityDetail.ActivityId, WindowId = activityDetail.WindowId }.ToByteArray()))
                        throw new CommandRejectedException(ResultCode.BadPayload, "券活动 154 请求不符合原生参数。");
                    return [VoucherCampaignService.Owns(activityDetail.ActivityId)
                        ? worlds.VoucherCampaigns.GetDetail(_boundAccountId, activityDetail)
                        : worlds.VoucherOffers.GetDetail(_boundAccountId, activityDetail)];
                }
                if (activityDetail.ActivityId == SevenDayRebateService.ActivityId && !payload.AsSpan().SequenceEqual(
                    new GetHomeActivityDetailRequest { ActivityId = SevenDayRebateService.ActivityId, WindowId = SevenDayRebateService.WindowId }.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Seven-day154 requires its exact canonical activity/window wire.");
                if (activityDetail.ActivityId == SourceMineService.ActivityId && !payload.AsSpan().SequenceEqual(
                    new GetHomeActivityDetailRequest { ActivityId = SourceMineService.ActivityId, WindowId = SourceMineService.WindowId }.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Source-mine154 requires its exact canonical activity/window wire.");
                FestivalActivityService.ValidateDetailWire(activityDetail, payload);
                LuckyCarnivalService.ValidateDetailWire(activityDetail, payload);
                WeekTargetService.ValidateDetailWire(activityDetail, payload);
                return [activityDetail.ActivityId == SevenDayRebateService.ActivityId
                    ? worlds.SevenDayRebate.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SourceMineService.ActivityId
                    ? worlds.SourceMine.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SignInService.ActivityId
                    ? worlds.SignIn.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == PremiumRouletteService.ActivityId
                    ? worlds.PremiumRoulette.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == SausageFeastService.ActivityId
                    ? worlds.SausageFeast.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == NightMarketService.ActivityId
                    ? worlds.NightMarket.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == PrivilegeInvestmentService.ActivityId
                    ? worlds.PrivilegeInvestments.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == FestivalActivityService.ActivityId
                    ? worlds.FestivalActivity.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == LuckyCarnivalService.ActivityId
                    ? worlds.LuckyCarnival.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId == WeekTargetService.ActivityId
                    ? worlds.WeekTarget.GetDetail(_boundAccountId, activityDetail) : activityDetail.ActivityId==SixBoxDependencyService.ActivityId
                    ? worlds.Dependencies.GetNativeDetail(_boundAccountId,activityDetail) : worlds.LevelGifts.GetDetail(_boundAccountId, activityDetail)];
            case CommandId.PurchaseValueSaleOffer:
                RequireWorld();
                var valueSale = ParseRequest(PurchaseValueSaleOfferRequest.Parser, payload);
                return [valueSale.ActivityId == FestivalActivityService.ActivityId
                    ? worlds.FestivalActivity.Purchase(_boundAccountId, ParseRequest(PurchaseValueSaleOfferRequest.Parser, payload), payload)
                    : worlds.Dependencies.PurchaseNative(_boundAccountId, valueSale)];
            case CommandId.LightDivinityNode:
                RequireWorld();
                return [worlds.Divinity.Light(_boundAccountId, ParseRequest(LightDivinityNodeRequest.Parser, payload))];
            case CommandId.ComposeDivineWing:
                RequireWorld(); return [worlds.DivineWings.Compose(_boundAccountId, ParseRequest(ComposeDivineWingRequest.Parser, payload))];
            case CommandId.OperateDress:
                RequireWorld();
                TimedDressRequest dressRequest;
                try { dressRequest = TimedDressProtocol.ReadRequest(payload); }
                catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
                { throw new CommandRejectedException(ResultCode.BadPayload, error.Message); }
                if (dressRequest.SourceCommodityId is not null && !_timedDressCapable) throw new CommandRejectedException(ResultCode.BadPayload, "Timed dress capability has not been confirmed by ReadState7.");
                var dressResponse = worlds.Dresses.Operate(_boundAccountId, dressRequest.Request);
                if (_timedDressCapable && !TimedDressSyncProtocol.HasSync(dressResponse))
                    dressResponse = worlds.Dresses.PublishTimed(_boundAccountId, dressResponse, dressRequest.Request.DressId);
                if ((uint)dressRequest.Request.Operation == DressTimedWireSchema.ReadStateOperation)
                { _timedDressCapable = true; _lastTimedDressSequence = TimedDressSyncProtocol.Read(dressResponse, _boundAccountId).TimedSequence; }
                return [dressResponse];
            case CommandId.ChangeDivineWingLoadout:
                RequireWorld(); return [worlds.DivineWings.ChangeLoadout(_boundAccountId, ParseRequest(ChangeDivineWingLoadoutRequest.Parser, payload))];
            case CommandId.AdvanceDivineWingStrength:
                RequireWorld(); return [worlds.DivineWings.AdvanceStrength(_boundAccountId, ParseRequest(AdvanceDivineWingStrengthRequest.Parser, payload))];
            case CommandId.RefineDivineWing:
                RequireWorld(); return [worlds.DivineWings.Refine(_boundAccountId, ParseRequest(RefineDivineWingRequest.Parser, payload))];
            case CommandId.EcloseDivineWing:
                RequireWorld(); return [worlds.DivineWings.Eclose(_boundAccountId, ParseRequest(EcloseDivineWingRequest.Parser, payload))];
            case CommandId.AdvanceDivineWingQuality:
                RequireWorld(); return [worlds.DivineWings.AdvanceQuality(_boundAccountId, ParseRequest(AdvanceDivineWingQualityRequest.Parser, payload))];
            case CommandId.InlayDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.InlayGem(_boundAccountId, ParseRequest(InlayDivineWingGemRequest.Parser, payload))];
            case CommandId.ComposeDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.ComposeGem(_boundAccountId, ParseRequest(ComposeDivineWingGemRequest.Parser, payload))];
            case CommandId.PreviewDivineWingLifecycle:
                RequireWorld(); return [worlds.DivineWings.PreviewLifecycle(_boundAccountId, ParseRequest(PreviewDivineWingLifecycleRequest.Parser, payload))];
            case CommandId.ConfirmDivineWingLifecycle:
                RequireWorld(); return [worlds.DivineWings.ConfirmLifecycle(_boundAccountId, ParseRequest(ConfirmDivineWingLifecycleRequest.Parser, payload))];
            case CommandId.DecomposeDivineWingGem:
                RequireWorld(); return [worlds.DivineWings.DecomposeGem(_boundAccountId, ParseRequest(DecomposeDivineWingGemRequest.Parser, payload))];
            case (CommandId)DivineWingService.ConvertGemCommand:
                RequireWorld(); return [worlds.DivineWings.ConvertBagGemWire(_boundAccountId, payload)];
            case CommandId.ComposeHiddenWeapon:
                RequireWorld();
                return [worlds.HiddenWeapons.Compose(_boundAccountId, ParseRequest(ComposeHiddenWeaponRequest.Parser, payload))];
            case CommandId.AdvanceHiddenWeaponStage:
                RequireWorld();
                return [worlds.HiddenWeapons.Advance(_boundAccountId, ParseRequest(AdvanceHiddenWeaponStageRequest.Parser, payload))];
            case CommandId.StrengthenHiddenWeapon:
                RequireWorld();
                return [worlds.HiddenWeapons.Strengthen(_boundAccountId, ParseRequest(StrengthenHiddenWeaponRequest.Parser, payload))];
            case CommandId.ChangeHiddenWeaponLoadout:
                RequireWorld();
                return [worlds.HiddenWeapons.ChangeLoadout(_boundAccountId, ParseRequest(ChangeHiddenWeaponLoadoutRequest.Parser, payload))];
            case CommandId.PreviewHiddenWeaponLifecycle:
                RequireWorld();
                return [worlds.HiddenWeapons.PreviewLifecycle(_boundAccountId, ParseRequest(PreviewHiddenWeaponLifecycleRequest.Parser, payload))];
            case CommandId.GetHiddenWeaponMastery:
                RequireWorld();
                _ = ParseRequest(GetHiddenWeaponMasteryRequest.Parser, payload);
                return [worlds.HiddenWeapons.GetMastery(_boundAccountId)];
            case CommandId.ConfirmHiddenWeaponLifecycle:
                RequireWorld();
                return [worlds.HiddenWeapons.ConfirmLifecycle(_boundAccountId, ParseRequest(ConfirmHiddenWeaponLifecycleRequest.Parser, payload))];
            case CommandId.PurchaseHiddenWeaponAncientShop:
                RequireWorld();
                return [worlds.HiddenWeapons.Purchase(_boundAccountId, ParseRequest(PurchaseHiddenWeaponAncientShopRequest.Parser, payload))];
            case CommandId.ExecuteAncientRuins:
                RequireWorld();
                return [worlds.AncientRuins.Execute(_boundAccountId, ParseRequest(DLHH.Protocol.AncientRuins.V1.ExecuteAncientRuinsRequest.Parser, payload))];
            case CommandId.ListAncientRuinsRankings:
                RequireWorld();
                return [worlds.AncientRuins.ListRankings(_boundAccountId, ParseRequest(DLHH.Protocol.AncientRuins.V1.ListAncientRuinsRankingsRequest.Parser, payload))];
            case CommandId.ExecuteActivityAction:
                RequireWorld();
                var activityAction = ParseRequest(ExecuteActivityActionRequest.Parser, payload);
                if (VoucherCampaignService.Owns(activityAction.ActivityId))
                    return [worlds.VoucherCampaigns.Execute(_boundAccountId, activityAction, payload)];
                SignInAdvancedProtocol.ValidateWire(activityAction, payload);
                PremiumRouletteService.ValidateWire(activityAction, payload);
                LuckyCarnivalService.ValidateWire(activityAction, payload);
                WeekTargetService.ValidateActionWire(activityAction, payload);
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
                    ? worlds.PrivilegeInvestments.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == LuckyCarnivalService.ActivityId
                    ? worlds.LuckyCarnival.Execute(_boundAccountId, activityAction) : activityAction.ActivityId == WeekTargetService.ActivityId
                    ? worlds.WeekTarget.Execute(_boundAccountId, activityAction) : worlds.LevelGifts.Execute(_boundAccountId, activityAction)];
            case CommandId.GetTaskView:
                RequireWorld();
                _ = ParseRequest(GetTaskViewRequest.Parser, payload);
                return [worlds.Tasks.GetView(_boundAccountId)];
            case CommandId.ClaimTaskReward:
                RequireWorld();
                var taskClaim=ParseRequest(ClaimTaskRewardRequest.Parser, payload);
                return [taskClaim.DefinitionId is >=30001 and <=30008?dungeon.Trials.ClaimAchievement(_boundAccountId,taskClaim):worlds.Tasks.Claim(_boundAccountId,taskClaim)];
            case (CommandId)191:
                RequireWorld();
                return [dungeon.Trials.GetShop(_boundAccountId,ParseRequest(GetSeaTrialShopRequest.Parser, payload))];
            case (CommandId)192:
                RequireWorld();
                return [dungeon.Trials.PassRecords(_boundAccountId,ParseRequest(GetSeaTrialPassRecordRequest.Parser, payload))];
            case (CommandId)193:
                RequireWorld();
                return [dungeon.Trials.Purchase(_boundAccountId,ParseRequest(PurchaseSeaTrialProductRequest.Parser, payload))];
            case CommandId.GetDragonTreasureState:
                RequireWorld();
                DragonTreasureProtocol.ValidateStateRequest(payload);
                return [worlds.DragonTreasure.GetState(_boundAccountId)];
            case CommandId.ExecuteDragonTreasure:
                RequireWorld();
                return [worlds.DragonTreasure.Execute(_boundAccountId, DragonTreasureProtocol.ReadRequest(payload))];
            case CommandId.ListDragonTreasureRank:
                RequireDragonTreasureRank();
                return [worlds.DragonTreasure.ListRank(_boundAccountId, DragonTreasureProtocol.ReadListRankRequest(payload))];
            case CommandId.ClaimDragonTreasureRank:
                RequireDragonTreasureRank();
                return [worlds.DragonTreasure.ClaimRank(_boundAccountId, DragonTreasureProtocol.ReadClaimRankRequest(payload))];
            case (CommandId)SocialMailService.Command:
                RequireWorld();
                return [worlds.SocialMail.Send(_boundAccountId,
                    ParseRequest(DLHH.Protocol.Chat.V1.SendChatMessageRequest.Parser, payload))];
            case CommandId.MarkMailRead:
            {
                RequireWorld();
                var markRes = worlds.Mail.MarkRead(_boundAccountId, ParseRequest(MarkMailReadRequest.Parser, payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [markRes];
            }
            case CommandId.ClaimMail:
            {
                RequireWorld();
                var claimRes = worlds.Mail.Claim(_boundAccountId, ParseRequest(ClaimMailRequest.Parser, payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [claimRes];
            }
            case CommandId.ClaimAllMail:
            {
                RequireWorld();
                var claimAllRes = worlds.Mail.ClaimAll(_boundAccountId, ParseRequest(ClaimAllMailRequest.Parser, payload));
                _lastMailboxSync = worlds.CurrentMailboxSyncStamp(_boundAccountId);
                return [claimAllRes];
            }
            case CommandId.PurchaseShopItem:
                RequireWorld();
                return [shop.Purchase(_boundAccountId, ParseRequest(PurchaseShopItemRequest.Parser, payload))];
            case CommandId.ClaimShopVipGift:
                RequireWorld();
                return [shop.ClaimVipGift(_boundAccountId, ParseRequest(ClaimShopVipGiftRequest.Parser, payload))];
            case CommandId.GetTianqiShopState:
                RequireWorld();
                return [worlds.PrivateShops.Get(_boundAccountId, ParseRequest(GetTianqiShopStateRequest.Parser, payload))];
            case CommandId.RefreshTianqiShop:
                RequireWorld();
                return [worlds.PrivateShops.Refresh(_boundAccountId, ParseRequest(RefreshTianqiShopRequest.Parser, payload))];
            case CommandId.PurchaseTianqiShopItem:
                RequireWorld();
                return [worlds.PrivateShops.Purchase(_boundAccountId, ParseRequest(PurchaseTianqiShopItemRequest.Parser, payload))];
            case CommandId.GetShenYuState:
                RequireWorld();
                return [shop.Recruitment.U06.Get(_boundAccountId,ParseRequest(GetShenYuStateRequest.Parser, payload))];
            case CommandId.PrayShenYu:
                RequireWorld();
                return [shop.Recruitment.U06.Pray(_boundAccountId,ParseRequest(PrayShenYuRequest.Parser, payload))];
            case CommandId.RedeemShenYu:
                RequireWorld();
                return [shop.Recruitment.U06.Redeem(_boundAccountId,ParseRequest(RedeemShenYuRequest.Parser, payload))];
            case CommandId.RecruitShop:
                RequireWorld();
                return [shop.Recruitment.Draw(_boundAccountId, ParseRequest(RecruitShopRequest.Parser, payload))];
            case CommandId.GetOpeningFundState:
                RequireWorld();
                var fundState = ParseRequest(GetOpeningFundStateRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundState, payload);
                return [worlds.OpeningFund.GetState(_boundAccountId)];
            case CommandId.PurchaseOpeningFund:
                RequireWorld();
                var fundPurchase = ParseRequest(PurchaseOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundPurchase, payload);
                return [worlds.OpeningFund.Purchase(_boundAccountId, fundPurchase)];
            case CommandId.ClaimOpeningFundReturn:
                RequireWorld();
                var fundReturn = ParseRequest(ClaimOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundReturn, payload, 246);
                return [worlds.OpeningFund.ClaimLevel(_boundAccountId, fundReturn)];
            case CommandId.ClaimOpeningFundWelfare:
                RequireWorld();
                var fundWelfare = ParseRequest(ClaimOpeningFundRequest.Parser, payload);
                OpeningFundService.ValidateWire(fundWelfare, payload, 247);
                return [worlds.OpeningFund.ClaimWelfare(_boundAccountId, fundWelfare)];
            case CommandId.RedeemCode:
                RequireWorld();
                return [worlds.VoucherRedemption.Redeem(_boundAccountId, worlds.ZoneId, ParseRequest(RedeemCodeRequest.Parser, payload), payload)];
            case CommandId.GetVoucherState:
                RequireWorld();
                var cardState = ParseRequest(VoucherStateRequest.Parser, payload);
                MonthCardService.ValidateWire(cardState, payload);
                return [worlds.MonthCards.GetState(_boundAccountId, cardState)];
            case CommandId.PurchaseWithVouchers:
                RequireWorld();
                var voucherPurchase = ParseRequest(PurchaseWithVouchersRequest.Parser, payload);
                return [voucherPurchase.ProductId == MonthCardService.ProductId
                    ? worlds.MonthCards.Purchase(_boundAccountId, voucherPurchase, payload)
                    : worlds.VoucherCommerce.Purchase(_boundAccountId, voucherPurchase, payload)];
            case CommandId.ClaimRechargeCard:
                RequireWorld();
                var cardClaim = ParseRequest(ClaimRechargeCardRequest.Parser, payload);
                MonthCardService.ValidateWire(cardClaim, payload);
                return [worlds.MonthCards.Claim(_boundAccountId, cardClaim)];
            case CommandId.UseDirectItem:
                RequireWorld();
                var directItem = ParseRequest(UseDirectItemRequest.Parser, payload);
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
                return [shop.Inventory.OpenFixed(_boundAccountId, ParseRequest(OpenFixedItemBoxRequest.Parser, payload))];
            case CommandId.OpenChoiceItemBox:
                RequireWorld();
                return [shop.Inventory.OpenChoice(_boundAccountId, ParseRequest(OpenChoiceItemBoxRequest.Parser, payload))];
            case CommandId.AdvanceRandomItemBox:
                RequireWorld();
                return [shop.Inventory.OpenRandom(_boundAccountId, ParseRequest(AdvanceRandomItemBoxRequest.Parser, payload))];
            case CommandId.PreviewBagItemCompose:
                RequireWorld();
                return [shop.Inventory.PreviewCompose(_boundAccountId, ParseRequest(PreviewBagItemComposeRequest.Parser, payload))];
            case CommandId.ComposeBagItem:
                RequireWorld();
                return [shop.Inventory.Compose(_boundAccountId, ParseRequest(ComposeBagItemRequest.Parser, payload))];
            case CommandId.GetFragmentSaleRules:
                RequireWorld();
                _ = ParseRequest(GetFragmentSaleRulesRequest.Parser, payload);
                return [shop.Inventory.GetFragmentSaleRules(_boundAccountId)];
            case CommandId.SellFragments:
                RequireWorld();
                return [shop.Inventory.SellFragments(_boundAccountId, ParseRequest(SellFragmentsRequest.Parser, payload))];
            case CommandId.ComposeEquipment:
                RequireWorld();
                return [shop.Inventory.ComposeEquipment(_boundAccountId, ParseRequest(ComposeEquipmentRequest.Parser, payload))];
            case CommandId.UpdateFormation:
                RequireWorld();
                return [heroes.Formation.Update(_boundAccountId, ParseRequest(UpdateFormationRequest.Parser, payload))];
            case CommandId.ChangeEquipmentLoadout:
                RequireWorld();
                return [heroes.Equipment.ChangeLoadout(_boundAccountId, ParseRequest(ChangeEquipmentLoadoutRequest.Parser, payload))];
            case CommandId.SellEquipment:
                RequireWorld();
                return [heroes.Equipment.Sell(_boundAccountId, ParseRequest(SellEquipmentRequest.Parser, payload))];
            case CommandId.PreviewEquipmentRecovery:
                RequireWorld();
                return [heroes.Equipment.PreviewRecovery(_boundAccountId, ParseRequest(PreviewEquipmentRecoveryRequest.Parser, payload))];
            case CommandId.PreviewHeroRecovery:
                RequireWorld();
                return [heroes.Recovery.PreviewPublished(_boundAccountId,ParseRequest(PreviewHeroRecoveryRequest.Parser, payload))];
            case CommandId.ConfirmHeroRecovery:
                RequireWorld();
                return [heroes.Recovery.ConfirmPublished(_boundAccountId,ParseRequest(ConfirmHeroRecoveryRequest.Parser, payload))];
            case CommandId.ConfirmEquipmentRecovery:
                RequireWorld();
                return [heroes.Equipment.ConfirmRecovery(_boundAccountId, ParseRequest(ConfirmEquipmentRecoveryRequest.Parser, payload))];
            case CommandId.AdvanceEquipmentGrowth:
                RequireWorld();
                return [heroes.Equipment.Grow(_boundAccountId, ParseRequest(AdvanceEquipmentGrowthRequest.Parser, payload))];
            case CommandId.RefineEquipmentBatch:
                RequireWorld();
                return [heroes.Equipment.RefineBatch(_boundAccountId, ParseRequest(RefineEquipmentBatchRequest.Parser, payload))];
            case CommandId.ChangeSoulBoneLoadout:
                RequireWorld();
                return [heroes.SoulBones.ChangeLoadout(_boundAccountId, ParseRequest(ChangeSoulBoneLoadoutRequest.Parser, payload))];
            case CommandId.ComposeSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Compose(_boundAccountId, ParseRequest(ComposeSoulBoneRequest.Parser, payload))];
            case CommandId.StrengthenSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Strengthen(_boundAccountId, ParseRequest(StrengthenSoulBoneRequest.Parser, payload))];
            case CommandId.AdvanceSoulBoneGrowth:
                RequireWorld();
                return [heroes.SoulBones.AdvanceGrowth(_boundAccountId, ParseRequest(AdvanceSoulBoneGrowthRequest.Parser, payload))];
            case CommandId.TransformSoulBone:
                RequireWorld();
                return [heroes.SoulBones.Transform(_boundAccountId, ParseRequest(TransformSoulBoneRequest.Parser, payload))];
            case CommandId.SellSoulBones:
                RequireWorld();
                return [heroes.SoulBones.Sell(_boundAccountId, ParseRequest(SellSoulBonesRequest.Parser, payload))];
            case CommandId.ListSoulBoneRobOpponents:
                RequireWorld();
                return [worlds.SoulBoneRob.ListOpponents(_boundAccountId, ParseRequest(ListSoulBoneRobOpponentsRequest.Parser, payload))];
            case CommandId.RobSoulBone:
                RequireWorld();
                return [worlds.SoulBoneRob.Rob(_boundAccountId, ParseRequest(RobSoulBoneRequest.Parser, payload))];
            case CommandId.SetSoulBoneImmunity:
                RequireWorld();
                return [worlds.SoulBoneRob.SetImmunity(_boundAccountId, ParseRequest(SetSoulBoneImmunityRequest.Parser, payload))];
            case CommandId.ClaimSoulBoneAchievement:
                RequireWorld();
                return [worlds.SoulBoneRob.ClaimAchievement(_boundAccountId, ParseRequest(ClaimSoulBoneAchievementRequest.Parser, payload))];
            case CommandId.PreviewSoulBoneRecovery:
                RequireWorld();
                return [heroes.SoulBones.PreviewRecovery(_boundAccountId, ParseRequest(PreviewSoulBoneRecoveryRequest.Parser, payload))];
            case CommandId.ConfirmSoulBoneRecovery:
                RequireWorld();
                return [heroes.SoulBones.ConfirmRecovery(_boundAccountId, ParseRequest(ConfirmSoulBoneRecoveryRequest.Parser, payload))];
            case CommandId.GetDungeonChapterView:
                RequireWorld();
                return [dungeon.GetChapterView(_boundAccountId, ParseRequest(GetDungeonChapterViewRequest.Parser, payload))];
            case CommandId.MarkDungeonStoryViewed:
                RequireWorld();
                return [dungeon.MarkStoryViewed(_boundAccountId, ParseRequest(MarkDungeonStoryViewedRequest.Parser, payload))];
            case CommandId.StartDungeonBattle:
                RequireWorld();
                var battleReq = ParseRequest(StartDungeonBattleRequest.Parser, payload);
                bool hasTeamBinding;
                try
                {
                    hasTeamBinding = LocalEdition.PlayerActions.SeaTrialTeamWire.TryReadTeamBinding(battleReq, out _, out _);
                }
                catch (InvalidDataException error)
                {
                    throw new CommandRejectedException(ResultCode.BadPayload, error.Message);
                }
                if (hasTeamBinding)
                {
                    if (!SeaTrialService.IsStage(battleReq.StageId))
                        throw new CommandRejectedException(ResultCode.BadPayload, "非海神试炼关卡不允许携带海神试炼组队绑定字段。");
                    var teamReg = primaryWorlds.TryResolveZoneRegistry()
                        ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "海神试炼跨服组队需要启用跨服基础。");
                    return [teamReg.CrossSeaTrialTeam.BattleOrClaim(_selectedZoneId, _boundAccountId, battleReq)];
                }
                return [dungeon.StartBattle(_boundAccountId, battleReq)];
            case CommandId.ClaimDungeonBox:
                RequireWorld();
                return [dungeon.ClaimBox(_boundAccountId, ParseRequest(ClaimDungeonBoxRequest.Parser, payload))];
            case CommandId.PurchaseDungeonAttempts:
                RequireWorld();
                return [dungeon.PurchaseAttempts(_boundAccountId, ParseRequest(PurchaseDungeonAttemptsRequest.Parser, payload))];
            case CommandId.AdvanceDungeonSweep:
                RequireWorld();
                return [dungeon.AdvanceSweep(_boundAccountId, ParseRequest(AdvanceDungeonSweepRequest.Parser, payload))];
            case CommandId.GetDungeonPrivilegeSweepPlans:
                RequireWorld();
                _ = ParseRequest(GetDungeonPrivilegeSweepPlansRequest.Parser, payload);
                return [dungeon.GetPrivilegeSweepPlans(_boundAccountId)];
            case CommandId.UpdateDungeonPrivilegeSweepPlan:
                RequireWorld();
                return [dungeon.UpdatePrivilegeSweepPlan(_boundAccountId, ParseRequest(UpdateDungeonPrivilegeSweepPlanRequest.Parser, payload))];
            case (CommandId)241:
                RequireWorld();
                _ = ParseRequest(GetMidasStateRequest.Parser, payload);
                return [worlds.Midas.GetState(_boundAccountId)];
            case (CommandId)242:
                RequireWorld();
                return [worlds.Midas.Draw(_boundAccountId, ParseRequest(DrawMidasRequest.Parser, payload))];
            case (CommandId)243:
                RequireWorld();
                return [worlds.Midas.Claim(_boundAccountId, ParseRequest(ClaimMidasBoxRequest.Parser, payload))];
            case (CommandId)256:
                RequireWorld();
                var centerView = ParseRequest(DLHH.Protocol.Community.V1.GetRedPacketsRequest.Parser, payload);
                if (!payload.AsSpan().SequenceEqual(centerView.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "Claim-center256 requires canonical protobuf.");
                return [worlds.ClaimCenter.Get(_boundAccountId, centerView)];
            case (CommandId)257:
                RequireWorld();
                var centerAction = ParseRequest(DLHH.Protocol.Community.V1.ExecuteRedPacketActionRequest.Parser, payload);
                ClaimCenterService.ValidateWire(centerAction, payload);
                return [worlds.ClaimCenter.Execute(_boundAccountId, centerAction)];
            case (CommandId)258:
                RequireWorld();
                var featureView=ParseRequest(Dlhh.FeatureView.V1.GetFeatureViewRequest.Parser, payload);
                if (featureView.Feature == ArenaService.LineupFeature)
                    return [worlds.Arena.ReadBattleLineup(_boundAccountId, featureView, payload)];
                if (featureView.Feature == DivineBlessing.Feature)
                    return [worlds.BlessingView(_boundAccountId, featureView, payload)];
                if (featureView.Feature == DivinityService.ExtendedFeatureName)
                    return [worlds.Divinity.GetExtendedView(_boundAccountId, featureView)];
                if (featureView.Feature == HeroMirrorService.BatchFeature)
                    return [heroes.Mirror.BatchView(_boundAccountId, featureView, payload)];
                if (featureView.Feature == DungeonService.MaterialDropFeature)
                    return [dungeon.MaterialDrops(_boundAccountId, featureView, payload)];
                if (featureView.Feature == DungeonService.SweepReceiptFeature)
                    return [dungeon.SweepReceipt(_boundAccountId, featureView, payload)];
                if (featureView.Feature == PartnerRecoveryService.BatchFeature)
                    return [heroes.Recovery.BatchView(_boundAccountId, featureView, payload)];
                if (featureView.Feature == WanFaQuickEntriesService.Feature)
                    return [WanFaQuickEntriesService.GetView(worlds, dungeon, clock, _selectedZoneId, _boundAccountId, featureView, payload)];
                if (featureView.Feature == HeroAwakeningService.ResetFeature)
                    return [heroes.Awakening.ResetView(_boundAccountId, featureView, payload)];
                if (featureView.Feature == SoulWeaponService.SyncMirrorFeature)
                    return [worlds.SoulWeapons.SyncMirrorPreview(_boundAccountId, featureView, payload)];
                if (featureView.Feature == SoulToolService.OneKeyFeature)
                    return [worlds.SoulTools.OneKeyView(_boundAccountId, featureView, payload)];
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
                if (featureView.Feature == TianMaRacingService.Feature)
                {
                    var tianMaView = worlds.TianMaRacing.GetView(_boundAccountId, featureView, payload);
                    if (featureView.View == "state")
                    {
                        _tianMaRacingWatched = true;
                        _lastTianMaRacingPush = worlds.TianMaRacing.ObserveCursor(_boundAccountId);
                    }
                    return [tianMaView];
                }
                if (featureView.Feature == FunAnswerService.Feature) return [worlds.FunAnswer.Get(_boundAccountId, featureView)];
                if (featureView.Feature == CrossServerHegemonyCatalog.FeatureName)
                {
                    if (worlds.CrossHegemony is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "跨服争霸尚未启用。");
                    return [worlds.CrossHegemony.GetView(_selectedZoneId, _boundAccountId, featureView)];
                }
                if (featureView.Feature == ArenaService.PeakRoadFeature) return [worlds.Arena.GetPeakRoad(_boundAccountId, featureView)];
                if(featureView.Feature==PartnerStarService.Feature)return [heroes.Stars.GetView(_boundAccountId,featureView)];
                if(featureView.Feature==TitleAcquisitionService.Feature)return [worlds.TitleSources.GetView(_boundAccountId,featureView)];
                if(featureView.Feature==SourceSalesService.Feature)return [worlds.Sales.GetView(_boundAccountId,featureView)];
                if (featureView.Feature == MedalShopService.Feature) return [worlds.MedalShop.GetView(_boundAccountId, featureView, payload)];
                if (featureView.Feature == ScopedPurchaseLimitService.Feature) return [worlds.ScopedLimits.GetView(_boundAccountId, featureView, payload)];
                if(featureView.Feature==LocalEdition.PlayerActions.SeaTrialTeamWire.Feature)
                {
                    var teamReg = primaryWorlds.TryResolveZoneRegistry()
                        ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "海神试炼跨服组队需要启用跨服基础。");
                    return [teamReg.CrossSeaTrialTeam.GetView(_selectedZoneId, _boundAccountId, featureView)];
                }
                return [featureView.Feature==SixBoxDependencyService.Feature?worlds.Dependencies.GetView(_boundAccountId,featureView):dungeon.Beasts.GetView(_boundAccountId,featureView)];
            case (CommandId)259:
                RequireWorld();
                var featureAction=ParseRequest(Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser, payload);
                if (featureAction.Feature == DungeonService.FoeFeature)
                    return [dungeon.StartFoeBattle(_boundAccountId,featureAction,payload)];
                if (featureAction.Feature == HeroAwakeningService.ResetFeature)
                    return [heroes.Awakening.Reset(_boundAccountId, featureAction, payload)];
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
                if (featureAction.Feature == TianMaRacingService.Feature)
                {
                    var (tianMaReply, tianMaReplayed) = worlds.TianMaRacing.ExecuteDetailed(_boundAccountId, featureAction, payload);
                    _tianMaRacingWatched = true;
                    if (!tianMaReplayed)
                        _lastTianMaRacingPush = worlds.TianMaRacing.ObserveCursor(_boundAccountId, useOwnActionSequence: true);
                    return [tianMaReply];
                }
                if (featureAction.Feature == FunAnswerService.Feature)
                {
                    FunAnswerService.ValidateWire(featureAction, payload);
                    return [worlds.FunAnswer.Execute(_boundAccountId, featureAction)];
                }
                if (featureAction.Feature == CrossServerHegemonyCatalog.FeatureName)
                {
                    if (worlds.CrossHegemony is null) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "跨服争霸尚未启用。");
                    return [worlds.CrossHegemony.ExecuteAction(_selectedZoneId, _boundAccountId, featureAction)];
                }
                if (featureAction.Feature == ArenaService.PeakRoadFeature)
                {
                    ArenaService.ValidatePeakRoadWire(featureAction, payload);
                    return [worlds.Arena.ExecutePeakRoad(_boundAccountId, featureAction)];
                }
                if(featureAction.Feature=="large-pve" && WorldBossService.IsAction(featureAction.Action))return [dungeon.WorldBosses.Execute(_boundAccountId,featureAction)];
                if(featureAction.Feature==PartnerStarService.Feature)return [heroes.Stars.Execute(_boundAccountId,featureAction)];
                if(featureAction.Feature==SoulWeaponService.CastUpgradeFeature)return [worlds.SoulWeapons.CastUpgrade(_boundAccountId,featureAction,payload)];
                if(featureAction.Feature==SoulWeaponService.SyncMirrorFeature)return [worlds.SoulWeapons.SyncMirrorConfirm(_boundAccountId,featureAction,payload)];
                if(featureAction.Feature==SoulSpiritService.BatchFeature)return [heroes.SoulSpirit.ExecuteBatch(_boundAccountId,featureAction,payload)];
                if(featureAction.Feature==TitleAcquisitionService.Feature)return [worlds.TitleSources.Execute(_boundAccountId,featureAction)];
                if (featureAction.Feature == MedalShopService.Feature) return [worlds.MedalShop.Execute(_boundAccountId, featureAction, payload)];
                if(featureAction.Feature==PartnerDevelopmentService.SalePreviewFeature)return [heroes.Partners.PreviewSale(_boundAccountId,featureAction)];
                if(featureAction.Feature==SourceSalesService.Feature)return [worlds.Sales.SellWingGems(_boundAccountId,featureAction)];
                if (featureAction.Feature == DivineWingService.GemConvertFeature) return [worlds.DivineWings.ConvertBagGem(_boundAccountId, featureAction, payload)];
                if (featureAction.Feature == DressService.StrengthenAllFeature) return [worlds.Dresses.StrengthenAll(_boundAccountId, featureAction, payload)];
                if(featureAction.Feature==LocalEdition.PlayerActions.SeaTrialTeamWire.Feature)
                {
                    var teamReg = primaryWorlds.TryResolveZoneRegistry()
                        ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "海神试炼跨服组队需要启用跨服基础。");
                    return [teamReg.CrossSeaTrialTeam.ExecuteAction(_selectedZoneId, _boundAccountId, featureAction)];
                }
                return [featureAction.Feature==SixBoxDependencyService.Feature?worlds.Dependencies.Execute(_boundAccountId,featureAction):dungeon.Beasts.Execute(_boundAccountId,featureAction)];
            case CommandId.BreakthroughHero:
                RequireWorld();
                return [heroes.Breakthrough(_boundAccountId, ParseRequest(BreakthroughHeroRequest.Parser, payload))];
            case (CommandId)97:
                RequireWorld();
                return [worlds.SoulWeapons.ChangeLoadout(_boundAccountId,ParseRequest(ChangeSoulWeaponLoadoutRequest.Parser, payload))];
            case (CommandId)98:
                RequireWorld();
                return [worlds.SoulWeapons.Compose(_boundAccountId,ParseRequest(ComposeSoulWeaponRequest.Parser, payload))];
            case (CommandId)99:
                RequireWorld();
                return [worlds.SoulWeapons.Strengthen(_boundAccountId,ParseRequest(StrengthenSoulWeaponRequest.Parser, payload))];
            case (CommandId)100:
                RequireWorld();
                return [worlds.SoulWeapons.Advance(_boundAccountId,ParseRequest(AdvanceSoulWeaponRequest.Parser, payload))];
            case (CommandId)101:
                RequireWorld();
                return [worlds.SoulWeapons.Star(_boundAccountId,ParseRequest(StarSoulWeaponRequest.Parser, payload))];
            case (CommandId)102:
                RequireWorld();
                return [worlds.SoulWeapons.SetWashLock(_boundAccountId,ParseRequest(ToggleSoulWeaponWashLockRequest.Parser, payload))];
            case (CommandId)103:
                RequireWorld();
                return [worlds.SoulWeapons.ProposeWash(_boundAccountId,ParseRequest(ProposeSoulWeaponWashRequest.Parser, payload))];
            case (CommandId)104:
                RequireWorld();
                return [worlds.SoulWeapons.ReplaceWash(_boundAccountId,ParseRequest(AcceptSoulWeaponWashRequest.Parser, payload))];
            case (CommandId)105:
                RequireWorld();
                return [worlds.SoulWeapons.CastSoul(_boundAccountId,ParseRequest(CastSoulWeaponRequest.Parser, payload))];
            case (CommandId)106:
                RequireWorld();
                return [worlds.SoulWeapons.Forge(_boundAccountId,ParseRequest(ForgeSoulWeaponRequest.Parser, payload))];
            case (CommandId)108:
                RequireWorld();
                return [worlds.SoulWeapons.Purchase(_boundAccountId,ParseRequest(PurchaseSoulWeaponShopRequest.Parser, payload))];
            case (CommandId)186:
                RequireWorld();
                return [worlds.SoulWeapons.Rankings(_boundAccountId,ParseRequest(ListSoulWeaponRankingsRequest.Parser, payload))];
            case (CommandId)187:
                RequireWorld();
                return [worlds.SoulWeapons.PreviewLifecycle(_boundAccountId,ParseRequest(PreviewSoulWeaponLifecycleRequest.Parser, payload))];
            case (CommandId)188:
                RequireWorld();
                return [worlds.SoulWeapons.ConfirmLifecycle(_boundAccountId,ParseRequest(ConfirmSoulWeaponLifecycleRequest.Parser, payload))];
            case (CommandId)107:
                RequireWorld();
                return [worlds.Sales.SellResidue(_boundAccountId,ParseRequest(DLHH.Protocol.SoulWeapon.V1.SellSoulWeaponResidueRequest.Parser, payload))];
            case CommandId.ExecutePartnerDevelopment:
                RequireWorld();
                var development = ParseRequest(ExecutePartnerDevelopmentRequest.Parser, payload);
                return [development.Action switch
                {
                    PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel or
                        PartnerDevelopmentAction.SoulGridUpgrade or PartnerDevelopmentAction.SoulGridWash => heroes.Soul.Execute(_boundAccountId, development),
                    PartnerDevelopmentAction.TrainingPropose or PartnerDevelopmentAction.TrainingConfirm => throw new CommandRejectedException(ResultCode.UnsupportedCommand, "独立训练已关闭，请使用原魂格页面。"),
                    PartnerDevelopmentAction.SoulSpiritUpgrade or PartnerDevelopmentAction.SoulSpiritResetPreview or PartnerDevelopmentAction.SoulSpiritResetConfirm => heroes.SoulSpirit.Execute(_boundAccountId, development),
                    PartnerDevelopmentAction.PromotionTalentUpgrade or PartnerDevelopmentAction.PromotionResetPreview or
                        PartnerDevelopmentAction.PromotionResetConfirm => heroes.Promotion.Execute(_boundAccountId, development),
                    _ => heroes.Partners.Execute(_boundAccountId, development)
                }];
            case CommandId.GetGrowthState:
                RequireWorld();
                var growthRead=ParseRequest(GetGrowthStateRequest.Parser, payload);
                if(growthRead.HeroInstanceId==0&&!worlds.SoulCore.IsActivated(_boundAccountId))return [heroes.DomainAura.Read(_boundAccountId,growthRead)];
                return [growthRead.HeroInstanceId==0?worlds.SoulCore.Read(_boundAccountId,growthRead):heroes.HeartMethods.Read(_boundAccountId,growthRead)];
            case CommandId.ExecuteGrowthAction:
                RequireWorld();
                var growthAction=ParseRequest(ExecuteGrowthActionRequest.Parser, payload);
                if((uint)growthAction.Action is (>=10 and <=17) or (uint)HeartMethodService.AutoWashAction or (uint)HeartMethodService.ResetAction)return [heroes.HeartMethods.Execute(_boundAccountId,growthAction)];
                if(growthAction.Action==GrowthAction.SoulCoreBuyShopOffer){var quote=ReadCoreGeneration(payload,1);return [worlds.SoulCore.Execute(_boundAccountId,ParseRequest(ExecuteGrowthActionRequest.Parser,quote.Original),quote.Generation)];}
                return [worlds.SoulCore.Execute(_boundAccountId,growthAction)];
            case CommandId.ListSoulCoreRankings:
                RequireWorld();return [worlds.SoulCore.Rankings(_boundAccountId,ParseRequest(ListSoulCoreRankingsRequest.Parser, payload))];
            case CommandId.StartSoulCoreChallenge:
                RequireWorld();var challenge=ReadCoreGeneration(payload,2);
                return [worlds.SoulCore.Challenge(_boundAccountId,ParseRequest(StartSoulCoreChallengeRequest.Parser,challenge.Original),challenge.Generation)];
            case CommandId.AdvanceHeroDestiny:
                RequireWorld();
                return [heroes.Destiny.Advance(_boundAccountId, ParseRequest(AdvanceHeroDestinyRequest.Parser, payload))];
            case CommandId.EquipHeroAwakeningSlot:
                RequireWorld();
                return [heroes.Awakening.Equip(_boundAccountId, ParseRequest(EquipHeroAwakeningSlotRequest.Parser, payload))];
            case CommandId.ComposeHeroAwakeningItem:
                RequireWorld();
                return [heroes.Awakening.Compose(_boundAccountId, ParseRequest(ComposeHeroAwakeningItemRequest.Parser, payload))];
            case CommandId.DecomposeHeroAwakeningItem:
                RequireWorld();
                return [heroes.Awakening.Decompose(_boundAccountId, ParseRequest(DecomposeHeroAwakeningItemRequest.Parser, payload))];
            case CommandId.SetHeroAwakeningItemMark:
                RequireWorld();
                return [heroes.Awakening.SetMark(_boundAccountId, ParseRequest(SetHeroAwakeningItemMarkRequest.Parser, payload))];
            case CommandId.AdvanceHeroAwakening:
                RequireWorld();
                return [heroes.Awakening.Advance(_boundAccountId, ParseRequest(AdvanceHeroAwakeningRequest.Parser, payload))];
            case CommandId.PreviewHeroMirror:
                RequireWorld();
                return [heroes.Mirror.Preview(_boundAccountId, ParseRequest(PreviewHeroMirrorRequest.Parser, payload))];
            case CommandId.ConfirmHeroMirror:
                RequireWorld();
                return [heroes.Mirror.Confirm(_boundAccountId, ParseRequest(ConfirmHeroMirrorRequest.Parser, payload))];
            // B08: player-reachable commands the client already sends; read views return the real save state, empty where the source has no data.
            case CommandId.ChangePassword:
                RequireAuthenticated();
                return [accounts.ChangePassword(_accountId, ParseRequest(ChangePasswordRequest.Parser, payload))];
            case CommandId.GetHandbookState:
                RequireWorld();
                _ = ParseRequest(GetHandbookStateRequest.Parser, payload);
                return [worlds.ReadHandbook(_boundAccountId)];
            case CommandId.ClaimHandbookReward:
                RequireWorld();
                return [worlds.ClaimHandbookReward(_boundAccountId, ParseRequest(ClaimHandbookRewardRequest.Parser, payload))];
            case CommandId.SwapSausages:
                RequireWorld();
                return [worlds.SwapSausages(_boundAccountId, ParseRequest(DLHH.Protocol.ItemUse.V1.SwapSausagesRequest.Parser, payload))];
            case CommandId.ExecuteHallAction:
                RequireWorld();
                return [worlds.ExecuteHallAction(_boundAccountId, ParseRequest(DLHH.Protocol.Community.V1.ExecuteHallActionRequest.Parser, payload))];
            case CommandId.GetHallOfFame:
                RequireWorld();
                _ = ParseRequest(GetHallOfFameRequest.Parser, payload);
                return [worlds.ReadHallOfFame(_boundAccountId)];
            case CommandId.ListDungeonStarRankings:
                RequireWorld();
                return [dungeon.ReadStarRankings(_boundAccountId, ParseRequest(ListDungeonStarRankingsRequest.Parser, payload).DungeonType)];
            case CommandId.GetDungeonFoeInvasions:
                RequireWorld();
                _ = ParseRequest(GetDungeonFoeInvasionsRequest.Parser, payload);
                return [dungeon.ReadFoeInvasions(_boundAccountId)];
            default:
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Command {command} is not implemented by the local server.");
        }
    }

    // Only client bytes cross this boundary; durable protobuf failures must still surface.
    private static T ParseRequest<T>(MessageParser<T> parser, byte[] payload) where T : class, IMessage<T>
    {
        try { return parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException error)
        { throw new CommandRejectedException(ResultCode.BadPayload, "Request has malformed protobuf: " + error.Message); }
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

    private (byte[] Original,ulong Generation) ReadCoreGeneration(byte[] payload,uint kind)
    {
        try{return GrowthDomainProtocol.ReadGeneration(payload,kind,_boundAccountId);}
        catch(Exception error) when(error is InvalidDataException or InvalidProtocolBufferException)
        {throw new CommandRejectedException(ResultCode.BadPayload,error.Message);}
    }
    private void RequireUnauthenticated()
    {
        if (_accountId != 0)
            throw new CommandRejectedException(ResultCode.AlreadyAuthenticated, "This connection already has an authenticated account.");
    }

    private void RequireDragonTreasureRank()
    {
        RequireWorld();
        // Gate F15 before reading its additive wire fields; older clients have no 197 window ID.
        if (worlds.TryResolveZoneRegistry() is not { } registry ||
            !registry.RequireZone(worlds.ZoneId).Store.ReadUnsettledProjection(DragonTreasureService.IsRankActivated))
            throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                "Dragon-treasure multiplayer ranking and rank rewards (F15) are not activated.");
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
        if (_boundBaseAccountId == 0 || _boundAccountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "This connection requires an authenticated account ticket binding.");
        if (selectedZone && !_zoneSelected)
            throw new CommandRejectedException(ResultCode.ZoneNotSelected, "Select the local zone before this command.");
    }

    private void ResetBinding()
    {
        ClearGroupDupSession();
        ClearGuildOnlineSession();
        ClearCrossOnlineSession();
        worlds = primaryWorlds;
        shop = primaryShop;
        dungeon = primaryDungeon;
        heroes = primaryHeroes;
        _boundBaseAccountId = 0;
        _boundAccountId = 0;
        _selectedZoneId = 0;
        _zoneSelected = false;
        _coreSent = false;
        _optionalSent = false;
        _pendingWorldCapture = null;
        _lastArena = null;
        _lastIdleArenaVersion = null;
        _chatCursor = null;
        _userBarrageCursor = null;
        _userBarrageRole = null;
        _systemBarrageCursor = null;
        _adminNoticeCursor = null;
        _lastGuild = null;
        _lastGodKing = null; _lastGodKingPoll = null;
        _lastGroupDupInvites = null;
        _lastLuckyDrawPoll = null;
        _lastTemporaryVipProfile = null; _timedDressCapable = false; _lastTimedDressSequence = null; _lastTimedDressPollVersion = null; _lastLuckyDrawHome = null; _lastMailboxSync = null; _lastMailboxPoll = null; _mailPushSnapshotId = 0;
        _lastHorseRacingPush = null; _horseRacingWatched = false;
        _lastTianMaRacingPush = null; _tianMaRacingWatched = false;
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

    private void ClearCrossOnlineSession()
    {
        if (_crossSessionToken == 0) return;
        primaryWorlds.TryResolveZoneRegistry()?.Sessions.Leave(_crossSessionToken);
        _crossSessionToken = 0;
        _lastCrossSettlementEventId = 0;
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

    private static uint DestinyBusinessDay(ulong worldTimeMs) =>
        HeroDestinyService.BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)worldTimeMs)));

    private async Task WriteRecoveryPushAsync(Stream stream, HomeChangedPush push, SemaphoreSlim writeGate,
        CancellationToken cancellationToken, IEnumerable<HeroSummary>? destinyRows = null)
    {
        var body = destinyRows is null ? push.ToByteArray() : EncodeHomeDestiny(push, destinyRows);
        var frame = new byte[FrameCodec.HeaderSize + body.Length];
        FrameCodec.Encode(body.Length, CommandId.HomeChangedPush, FrameCodec.PushFlag, checked(++_pushSequence)).CopyTo(frame, 0);
        body.CopyTo(frame, FrameCodec.HeaderSize);
        await WriteFrameAsync(stream, frame, writeGate, cancellationToken);
    }

    private static byte[] EncodeHomeDestiny(HomeChangedPush push, IEnumerable<HeroSummary> destinyRows)
    {
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, leaveOpen: true))
        {
            push.WriteTo(output);
            // CMD14's existing fields 1–3 remain unchanged; old clients skip repeated field 4.
            foreach (var hero in destinyRows)
            {
                var length = CodedOutputStream.ComputeTagSize(1) + CodedOutputStream.ComputeUInt64Size(hero.HeroInstanceId)
                    + CodedOutputStream.ComputeTagSize(2) + CodedOutputStream.ComputeUInt32Size(hero.DestinyDay);
                if (hero.DestinyProgress != 0)
                    length += CodedOutputStream.ComputeTagSize(3) + CodedOutputStream.ComputeUInt32Size(hero.DestinyProgress);
                output.WriteTag(4, WireFormat.WireType.LengthDelimited);
                output.WriteLength(length);
                output.WriteTag(1, WireFormat.WireType.Varint);
                output.WriteUInt64(hero.HeroInstanceId);
                output.WriteTag(2, WireFormat.WireType.Varint);
                output.WriteUInt32(hero.DestinyDay);
                if (hero.DestinyProgress != 0)
                {
                    output.WriteTag(3, WireFormat.WireType.Varint);
                    output.WriteUInt32(hero.DestinyProgress);
                }
            }
        }
        return body.ToArray();
    }
}
