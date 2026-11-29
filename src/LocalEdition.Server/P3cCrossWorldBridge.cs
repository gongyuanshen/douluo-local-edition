using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record P3cParticipantSnapshot(
    uint ZoneId,
    ulong RoleAccountId,
    ulong CrossPlayerId,
    string ZoneName,
    string RoleName,
    uint Level,
    uint VipLevel,
    uint AvatarId,
    uint AvatarFrameId,
    uint Quality,
    uint Sex,
    uint ModelId,
    ulong CombatPower,
    byte[] ArenaPlayerBytes,
    DungeonBattleActorSnapshot[] BattleActors);

public static class P3cActorSnapshotCodec
{
    public static DungeonBattleActorSnapshot Freeze(BattleCombatant a) => new(
        a.Hero.ToByteArray(),
        a.Position,
        a.Faction,
        a.ModelId,
        a.DisplayQuality,
        a.PhysicalDamage,
        a.Skills,
        a.InitialRage,
        a.RoundRage,
        a.Boss)
    {
        RageProfile = a.RageProfile,
        HitBonusPartsPerMillion = a.HitBonusPartsPerMillion,
        FusionIdentityId = a.FusionIdentityId,
        SuperCombinedActivation = a.SuperCombinedActivation,
        EquipmentPassiveSkillIds = a.EquipmentPassiveSkillIds.ToArray(),
        EquipmentPassiveRuleVersion = EquipmentBattlePassives.RuleVersion,
        EquipmentResonance = a.EquipmentResonance,
        SoulBonePassives = a.SoulBonePassives.ToArray(),
        SoulBonePassiveRuleVersion = SoulBoneBattlePassives.RuleVersion,
        SoulBonePassiveSourceSha256 = SoulBoneCatalog.ManifestSha256,
        InitialCurrentHp = a.InitialCurrentHp,
        EffectImmunities = a.EffectImmunities.ToArray(),
        NormalActionCycle = a.NormalActionCycle.Count == 0 ? null : a.NormalActionCycle.ToArray(),
        HiddenWeapon = a.HiddenWeapon,
        SoulCoreBase = a.SoulCoreBase,
        Title = a.Title,
        NightMarketBuffs = a.NightMarketBuffs,
        DivineWing = a.DivineWing,
        SoulWeapon = a.SoulWeapon,
        Dress = a.Dress
    };

    public static BattleCombatant Restore(DungeonBattleActorSnapshot a) => new(
        HeroSummary.Parser.ParseFrom(a.HeroSnapshot),
        a.Position,
        a.Faction,
        a.ModelId,
        a.DisplayQuality,
        a.PhysicalDamage,
        a.Skills,
        a.InitialRage,
        a.RoundRage,
        a.RageProfile!,
        a.HitBonusPartsPerMillion!.Value,
        a.FusionIdentityId!.Value,
        a.Boss)
    {
        SuperCombinedActivation = a.SuperCombinedActivation!.Value,
        EquipmentPassiveSkillIds = a.EquipmentPassiveSkillIds ?? [],
        EquipmentResonance = a.EquipmentResonance,
        SoulBonePassives = a.SoulBonePassives ?? [],
        InitialCurrentHp = a.InitialCurrentHp,
        EffectImmunities = a.EffectImmunities ?? [],
        NormalActionCycle = a.NormalActionCycle ?? [],
        HiddenWeapon = a.HiddenWeapon,
        SoulCoreBase = a.SoulCoreBase,
        Title = a.Title,
        NightMarketBuffs = a.NightMarketBuffs,
        DivineWing = a.DivineWing,
        SoulWeapon = a.SoulWeapon,
        Dress = a.Dress
    };

    public static BattleCombatant[] AsDefenderArmy(IEnumerable<DungeonBattleActorSnapshot> snapshots) =>
        snapshots.Select(Restore)
            .Select(x => x with { Position = x.HiddenWeapon is null ? checked(x.Position + 6u) : 14u })
            .ToArray();
}

public sealed record P3cHomeMailLink(
    uint ZoneId,
    ulong RoleAccountId,
    string HomeOperationKey,
    string HomeRecordSha256,
    ulong MailId);

public sealed record P3cOperationAudit(string SourceSha256, P3cHomeMailLink[] HomeDeliveries);

public sealed record P3cHomeCrossReceipt(
    string RuleVersion,
    string Feature,
    string CrossOperationKey,
    string CrossOperationSha256,
    byte[] BeforeAccount,
    string AfterAccountSha256,
    byte[]? DeliveredMailBytes,
    int BeforeReceiptCount,
    string BeforeReceiptRegistrySha256);

public sealed record P3cFeatureActivation(
    string RuleVersion,
    string SourceSha256,
    long ActivatedAtMs,
    uint AnchorZoneId,
    string AnchorSaveSha256);

public sealed record P3cZoneEntry(
    uint ZoneId,
    string ZoneName,
    ulong OpensAtMs,
    LocalStore Store,
    ArenaService Arena,
    MailService Mails,
    ShopService Shop);


// Tournament services use this view of the single F14 store, not another
// cross-save file, writer, signing key, zone catalog, or session registry.
public sealed class P3cMultiZoneHost(ZoneRegistry registry)
{
    public TimeProvider Clock => registry.Clock;
    public string CatalogRoot => registry.CatalogRoot;
    public IReadOnlyList<P3cZoneEntry> Zones => registry.Zones.Select(View).ToArray();
    public P3cZoneEntry RequireZone(uint zoneId) => View(registry.RequireZone(zoneId));
    public CrossSessionHub Sessions => registry.Sessions;

    private static P3cZoneEntry View(ZoneRuntime zone) =>
        new(zone.Entry.ZoneId, zone.Summary.Name, zone.Summary.OpensAtMs, zone.Store, zone.Worlds.Arena, zone.Worlds.Mail, zone.Shop);

    public T ReadCross<T>(Func<CrossSaveData, T> reader) => reader(registry.CrossStore.Read());
    internal T ProjectCross<T>(Func<CrossSaveData, T> project) => registry.CrossStore.ReadProjection(project);
    internal CrossSaveData ReadCrossStartupSnapshot(ref (object? Version, CrossSaveData? Detached) cache) =>
        registry.CrossStore.ReadStartupSnapshot(ref cache);

    // Keep the zone plan based on the exact cross root the transaction will mutate.
    internal void AdvanceCross(Func<CrossSaveData, uint[]?> selectZones,
        Action<CrossSaveData, IReadOnlyDictionary<uint, SaveData>> advance)
    {
        lock (registry.CrossStore.SyncGate)
        {
            var zones = ProjectCross(selectZones);
            if (zones is not null)
                CommitCross(zones, (cross, homes) => { advance(cross, homes); return true; });
        }
    }

    public T CommitCross<T>(IEnumerable<uint> touchedZoneIds, Func<CrossSaveData, IReadOnlyDictionary<uint, SaveData>, T> mutator) =>
        registry.CrossStore.CommitWithZones(touchedZoneIds.Distinct().Select(id => (id, registry.RequireZone(id).Store)), mutator);

    public CrossOperationRecord AppendCrossOperation(
        CrossSaveData state, string opKey, string feature, string ruleVersion,
        string sourceSha256, long committedAtMs, object payload, P3cHomeMailLink[] deliveries) =>
        registry.CrossStore.RecordOperation(state, opKey, feature, ruleVersion, committedAtMs,
            JsonSerializer.SerializeToUtf8Bytes(payload), new P3cOperationAudit(sourceSha256, deliveries));

    public void BroadcastPeakArenaChanged(string seasonId, uint phase)
    {
        var message = new PeakArenaChangedPush { SeasonId = seasonId, Phase = phase };
        registry.Sessions.BroadcastPush((ushort)CommandId.PeakArenaChangedPush, message.ToByteArray());
    }

    public void BroadcastSystemBarrage(IReadOnlyList<SystemBarrageMessage> messages, uint minLevel)
    {
        if (messages.Count == 0) return;
        var batch = new SystemBarrageBatchPush();
        batch.Messages.Add(messages);
        registry.Sessions.BroadcastPush((ushort)CommandId.SystemBarrageBatchPush, batch.ToByteArray(), minimumLevel: minLevel);
    }

    public void SendSystemBarrageTo(ulong crossPlayerId, IReadOnlyList<SystemBarrageMessage> messages, Action? afterWrite = null)
    {
        if (messages.Count == 0) return;
        var batch = new SystemBarrageBatchPush();
        batch.Messages.Add(messages);
        registry.Sessions.EnqueuePush(crossPlayerId, (ushort)CommandId.SystemBarrageBatchPush, batch.ToByteArray(), afterWrite, minimumLevel: 15u);
    }

    // The normal home-zone mailbox revision path already publishes the full
    // mailbox/protected fragments; do not duplicate it with a second stream.
    public void NotifyMailboxChanged(uint zoneId, ulong roleAccountId, P3cZoneEntry zone)
    {
        _ = zoneId; _ = roleAccountId; _ = zone;
    }

    public P3cHomeMailLink DeliverProtectedCrossMail(
        SaveData zoneData,
        uint zoneId,
        ulong roleAccountId,
        string feature,
        string eventHex,
        string ruleVersion,
        string crossOpKey,
        string crossPayloadSha256,
        long nowMs,
        Func<ulong, MailEntry> buildMail)
    {
        var account = WorldService.RequireAccount(zoneData, roleAccountId);
        if (account.World is null)
            throw new InvalidDataException($"Target role {roleAccountId} on Zone {zoneId} has no initialized world.");
        var beforeAccount = JsonSerializer.SerializeToUtf8Bytes(account);
        var prefix = zoneData.FormationReceiptAudit?.CurrentReceipts ?? [];
        var world = WorldService.ReadSavedWorld(account);
        var nextMailId = checked(world.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty().Max() + 1UL);
        var mail = buildMail(nextMailId);
        world.Mailbox.Baseline.Mails.Add(mail);
        MailService.ValidateMailbox(world.Mailbox);
        account.World = world.ToByteArray();

        var afterAccountSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
        var homeKey = $"{roleAccountId}/cross.{feature}/{eventHex}";
        if (zoneData.Operations.ContainsKey(homeKey))
            throw new InvalidDataException("Duplicate home-zone cross delivery receipt: " + homeKey);

        var homeFact = new P3cHomeCrossReceipt(
            ruleVersion,
            feature,
            crossOpKey,
            crossPayloadSha256,
            beforeAccount,
            afterAccountSha,
            mail.ToByteArray(),
            prefix.Length,
            FormationReceiptPolicy.RegistryHash(prefix));

        var record = new OperationRecord
        {
            ReceiptFormat = ruleVersion,
            RequestSha256 = crossPayloadSha256,
            Response = JsonSerializer.SerializeToUtf8Bytes(homeFact),
            CommittedAtMs = nowMs,
            P3cHomeCrossReceipt = homeFact
        };
        zoneData.Operations.Add(homeKey, record);
        if (zoneData.FormationReceiptAudit is not null)
            FormationReceiptPolicy.AddCurrent(zoneData, homeKey, record);

        return new P3cHomeMailLink(
            zoneId,
            roleAccountId,
            homeKey,
            FormationReceiptPolicy.RecordHash(record),
            nextMailId);
    }

    internal ArenaPlayer CaptureParticipantDisplay(P3cZoneEntry zone, SaveData zoneData, AccountRecord account,
        EnterWorldResponse callerWorld, DateTimeOffset now)
    {
        // Arena preparation mutates its working world, not the caller's projection or pending save.
        var world = callerWorld.Clone();
        ResourceRecovery.Settle(world, now);
        var player = zone.Arena.CaptureCrossPlayerDisplay(zoneData, account, world, now);
        player.PlayerId = CrossRoleKey.ForHomeRole(zone.ZoneId, account.AccountId);
        player.ZoneId = zone.ZoneId;
        player.ZoneName = zone.ZoneName;
        return player;
    }

    public P3cParticipantSnapshot CaptureParticipant(uint zoneId, SaveData zoneData, ulong roleAccountId, DateTimeOffset now)
    {
        var zone = RequireZone(zoneId);
        var account = WorldService.RequireAccount(zoneData, roleAccountId);
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "Cross-server participation requires an initialized role.");
        return CaptureParticipantFromWorld(zone, zoneData, account, WorldService.ReadSavedWorld(account), now);
    }

    // Battle preparation owns this decoded world and never changes the caller's pending world.
    internal static P3cParticipantSnapshot CaptureParticipantFromWorld(P3cZoneEntry zone, SaveData zoneData, AccountRecord account,
        EnterWorldResponse world, DateTimeOffset now, IReadOnlyList<string>? equipmentKeys = null)
    {
        ResourceRecovery.Settle(world, now);
        var player = zone.Arena.CaptureCrossPlayerSnapshot(zoneData, account, world, zone.ZoneId, zone.ZoneName, now,
            out var actors, equipmentKeys);
        ulong crossId = CrossRoleKey.ForHomeRole(zone.ZoneId, account.AccountId);
        player.PlayerId = crossId;
        player.ZoneId = zone.ZoneId;
        player.ZoneName = zone.ZoneName;
        return new P3cParticipantSnapshot(
            zone.ZoneId,
            account.AccountId,
            crossId,
            zone.ZoneName,
            player.Name,
            player.Level,
            world.Profile.Baseline.VipLevel,
            player.AvatarId,
            0u,
            player.Quality,
            player.Sex,
            player.ModelId,
            player.CombatPower,
            player.ToByteArray(),
            actors);
    }


    public void ValidateReceipts() => ValidateReceipts(registry.CrossStore.Read(), CaptureValidationHomes());

    internal IReadOnlyDictionary<uint, SaveData> CaptureValidationHomes() =>
        registry.Zones.ToDictionary(z => z.Entry.ZoneId, z => z.Store.Read());

    internal void ValidateReceipts(CrossSaveData cross, IReadOnlyDictionary<uint, SaveData> zones)
    {
        foreach (var zone in zones.Values) ValidateHomeCrossReceipts(zone);
        var linked = new HashSet<(uint ZoneId, string HomeKey)>();
        foreach (var op in cross.Operations.Values.Where(o => o.TourneyAudit is not null ||
                     o.Feature is "peakarena" or "hegemony" or "champion-notice"))
        {
            var audit = op.TourneyAudit ?? throw new InvalidDataException("Tournament operation has no source audit: " + op.Key);
            var source = op.Feature switch
            {
                "peakarena" => (PeakArenaCatalog.Version, PeakArenaCatalog.SourceSha256),
                "hegemony" => (CrossServerHegemonyCatalog.Version, CrossServerHegemonyCatalog.SourceSha256),
                "champion-notice" => (CrossChampionNoticeService.Version, CrossChampionNoticeService.SourceSha256),
                _ => throw new InvalidDataException("Unknown tournament operation feature: " + op.Feature)
            };
            if (source != (op.RuleVersion, audit.SourceSha256) || audit.HomeDeliveries is null)
                throw new InvalidDataException("Tournament operation differs from its frozen rule/source: " + op.Key);
            foreach (var link in audit.HomeDeliveries)
            {
                if (!linked.Add((link.ZoneId, link.HomeOperationKey)) ||
                    !zones.TryGetValue(link.ZoneId, out var zone) ||
                    !zone.Operations.TryGetValue(link.HomeOperationKey, out var homeRec) ||
                    FormationReceiptPolicy.RecordHash(homeRec) != link.HomeRecordSha256 ||
                    homeRec.P3cHomeCrossReceipt is not { DeliveredMailBytes.Length: > 0 } fact ||
                    fact.Feature != op.Feature || fact.RuleVersion != op.RuleVersion ||
                    fact.CrossOperationKey != op.Key || fact.CrossOperationSha256 != op.PayloadSha256 ||
                    homeRec.CommittedAtMs != op.CommittedAtMs ||
                    !link.HomeOperationKey.StartsWith($"{link.RoleAccountId.ToString(CultureInfo.InvariantCulture)}/cross.{op.Feature}/", StringComparison.Ordinal) ||
                    !CrossRoleKey.TryDecode(link.RoleAccountId, out var homeZone, out _, out _) || homeZone != link.ZoneId ||
                    MailEntry.Parser.ParseFrom(fact.DeliveredMailBytes).MailId != link.MailId)
                    throw new InvalidDataException($"Tournament home-zone receipt link broken: {link.HomeOperationKey}.");
            }
        }
        foreach (var (zoneId, zone) in zones)
        foreach (var (key, record) in zone.Operations)
            if (record.P3cHomeCrossReceipt is not null && !linked.Contains((zoneId, key)))
                throw new InvalidDataException($"Orphan tournament home delivery: {zoneId}/{key}.");

        foreach (var (zoneId, zone) in zones)
        foreach (var (key, home) in zone.Operations.Where(o => o.Value.PeakArenaHomeTx is not null || o.Value.HegemonyHomeAction is not null))
        {
            var parts = key.Split('/');
            var owner = ulong.Parse(parts[0], CultureInfo.InvariantCulture);
            if (CrossRoleKey.Decode(owner).ZoneId != zoneId)
                throw new InvalidDataException("Tournament action receipt belongs to another home: " + key);
            if (home.PeakArenaHomeTx is { } peak)
            {
                var action = peak.Action == "settle" ? "settle-cmd" : peak.Action;
                var middle = action == "cheer" ? $"{peak.SeasonId}/{peak.MatchId}" : peak.SeasonId;
                var crossKey = $"peakarena/{action}/{middle}/{owner}/{parts[2]}";
                if (!cross.Operations.TryGetValue(crossKey, out var op) || op.CommittedAtMs != home.CommittedAtMs)
                    throw new InvalidDataException("Peak Arena action is missing its shared receipt: " + key);
            }
            else if (home.HegemonyHomeAction is { } heg)
            {
                var suffix = $"/{heg.Action}/{owner}/{parts[2]}";
                var matches = cross.Operations.Values.Count(o => o.Feature == "hegemony" && o.Key.EndsWith(suffix, StringComparison.Ordinal) &&
                    o.CommittedAtMs == home.CommittedAtMs);
                if (matches != 1) throw new InvalidDataException("Hegemony action is missing its shared receipt: " + key);
            }
        }
    }

    public static void ValidateHomeCrossReceipts(SaveData data)
    {
        foreach (var (key, rec) in data.Operations)
            if (rec.P3cHomeCrossReceipt is not null)
                ValidateHomeCrossOperation(data, key, rec, 0);
    }

    private static IEnumerable<(string Owner, string Feature, MailEntry Mail)> ProtectedMailSources(SaveData data)
    {
        foreach (var (key, op) in data.Operations)
        {
            if (op.P3cHomeCrossReceipt is not { DeliveredMailBytes: { Length: > 0 } bytes } fact) continue;
            var slash = key.IndexOf('/');
            if (slash > 0 && key.IndexOf("/cross.", slash, StringComparison.Ordinal) == slash)
                yield return (key[..slash], fact.Feature, MailEntry.Parser.ParseFrom(bytes));
        }
    }

    internal static ILookup<(string Owner, ulong MailId), (string Feature, MailEntry Mail)> IndexProtectedMailSources(SaveData data) =>
        ProtectedMailSources(data).ToLookup(row => (row.Owner, row.Mail.MailId), row => (row.Feature, row.Mail));

    internal static void ValidateClaimMail(ulong accountId, MailEntry mail, IEnumerable<(string Feature, MailEntry Mail)> sources)
    {
        var feature = PeakArenaService.IsProtectedMail(mail) ? "peakarena" : CrossServerHegemonyService.IsProtectedMail(mail) ? "hegemony" : null;
        var source = sources.Where(row => feature is null || row.Feature == feature).Select(row => row.Mail).SingleOrDefault();
        VerifyProtectedMail(accountId, mail, feature, source);
    }

    internal static void ValidateProtectedMail(SaveData data, ulong accountId, MailEntry mail, string? requiredFeature = null)
    {
        string ownerPrefix = $"{accountId.ToString(CultureInfo.InvariantCulture)}/cross.";
        var source = data.Operations
            .Where(op => op.Value.P3cHomeCrossReceipt?.DeliveredMailBytes is { Length: > 0 } &&
                         op.Key.StartsWith(ownerPrefix, StringComparison.Ordinal) &&
                         (requiredFeature is null || op.Value.P3cHomeCrossReceipt.Feature == requiredFeature))
            .Select(op => MailEntry.Parser.ParseFrom(op.Value.P3cHomeCrossReceipt!.DeliveredMailBytes))
            .SingleOrDefault(entry => entry.MailId == mail.MailId);
        VerifyProtectedMail(accountId, mail, requiredFeature, source);
    }

    private static void VerifyProtectedMail(ulong accountId, MailEntry mail, string? requiredFeature, MailEntry? source)
    {
        if (source is null)
        {
            if (requiredFeature is not null)
                throw new InvalidDataException($"Protected {requiredFeature} mail {mail.MailId} lacks a signed receipt for account {accountId}.");
            return;
        }

        if (!SameImmutableMail(source, mail))
            throw new InvalidDataException($"Protected cross mail {mail.MailId} on account {accountId} differs from the original delivery.");
    }

    private static bool SameImmutableMail(MailEntry source, MailEntry current)
    {
        var immutable = current.Clone();
        immutable.Read = false;
        immutable.Claimed = false;
        return source.Equals(immutable);
    }

    internal static void ValidateTournamentAction(SaveData data, string key, OperationRecord record, ushort command)
    {
        var owner = ulong.Parse(key.AsSpan(0, key.IndexOf('/')), CultureInfo.InvariantCulture);
        var homeZone = data.FormationReceiptAudit?.CrossHomeZone?.ZoneId ?? 1u;
        if (data.FormationReceiptAudit is not { } audit ||
            (audit.CrossFoundation is null && audit.CrossHomeZone is null) ||
            !CrossRoleKey.TryDecode(owner, out var actualZone, out _, out _) || actualZone != homeZone)
            throw new InvalidDataException("Tournament action has no bound home zone: " + key);
        if (record.PeakArenaHomeTx is not null)
            PeakArenaService.ValidateHomeAction(owner, command, key, record);
        else
            CrossServerHegemonyService.ValidateHomeAction(owner, command, key, record);
    }

    internal static string HomeReceiptNamespace(OperationRecord record) => record.P3cHomeCrossReceipt switch
    {
        { Feature: "peakarena", RuleVersion: PeakArenaCatalog.Version } when record.ReceiptFormat == PeakArenaCatalog.Version => "cross.peakarena",
        { Feature: "hegemony", RuleVersion: CrossServerHegemonyCatalog.Version } when record.ReceiptFormat == CrossServerHegemonyCatalog.Version => "cross.hegemony",
        _ => throw new InvalidDataException("Unknown P3C home cross-receipt namespace or rule version.")
    };

    internal static void ValidateHomeCrossOperation(SaveData data, string key, OperationRecord rec, ushort command)
    {
        var fact = rec.P3cHomeCrossReceipt ?? throw new InvalidDataException("Missing home tournament fact.");
        var parts = key.Split('/');
        var activation = data.FormationReceiptAudit;
        var zoneId = activation?.CrossFoundation is not null ? 1u : activation?.CrossHomeZone?.ZoneId ?? 0;
        if (command != 0 || parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
            !CrossRoleKey.TryDecode(owner, out var ownerZone, out _, out _) || zoneId == 0 || ownerZone != zoneId ||
            parts[1] != HomeReceiptNamespace(rec) || parts[2].Length != 32 || !parts[2].All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(fact.CrossOperationKey) || rec.RequestSha256 != fact.CrossOperationSha256 ||
            fact.BeforeAccount is not { Length: > 0 } || fact.DeliveredMailBytes is not { Length: > 0 } ||
            !rec.Response.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(fact)))
            throw new InvalidDataException("Invalid home-zone cross receipt envelope: " + key);
        var prefix = activation!.CurrentReceipts;
        if (fact.BeforeReceiptCount < 0 || fact.BeforeReceiptCount >= prefix.Length ||
            prefix[fact.BeforeReceiptCount].OperationKey != key ||
            FormationReceiptPolicy.RegistryHash(prefix[..fact.BeforeReceiptCount]) != fact.BeforeReceiptRegistrySha256)
            throw new InvalidDataException("Tournament home mail receipt prefix was altered: " + key);

        var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount);
        if (before?.AccountId != owner || before.World is null)
            throw new InvalidDataException("Home-zone cross receipt owner mismatch: " + key);
        var world = WorldService.ReadSavedWorld(before);
        var mail = MailEntry.Parser.ParseFrom(fact.DeliveredMailBytes);
        if (mail.Read || mail.Claimed)
            throw new InvalidDataException("Home-zone cross mail must be signed before any read or claim: " + key);
        world.Mailbox.Baseline.Mails.Add(mail);
        MailService.ValidateMailbox(world.Mailbox);
        before.World = world.ToByteArray();
        if (FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(before)) != fact.AfterAccountSha256)
            throw new InvalidDataException("Home-zone cross mail replay AfterAccount hash mismatch: " + key);
        var current = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner)).Mailbox.Baseline.Mails
            .SingleOrDefault(row => row.MailId == mail.MailId);
        if (current is null || !SameImmutableMail(mail, current))
            throw new InvalidDataException("Home-zone cross mail no longer matches its original delivery: " + key);
    }

}
