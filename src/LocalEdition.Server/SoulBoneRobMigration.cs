using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class SoulBoneRobMigration
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-soul-bone-rob", StringComparer.Ordinal)) return false;
        if (args.Length != 2 || args[0] != "--migrate-soul-bone-rob" || string.IsNullOrWhiteSpace(args[1]))
            throw new ArgumentException("Soul-bone migration requires exactly --migrate-soul-bone-rob <explicit-save-path>.");
        var catalog = new SoulBoneRobCatalog(catalogRoot);
        var path = Path.GetFullPath(args[1]);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path);
        if (store.Read().SoulBoneRob is not null)
        {
            SoulBoneRobService.RequireCurrent(store.Read());
            Console.WriteLine($"Soul-bone rob already uses {SoulBoneRobCatalog.Version}; no migration or backup added: {path}");
            return true;
        }
        // Validate the retained source ledger before creating the requested complete backup.
        _ = HistoricalCounts(store.Read(), catalog);
        var backups = Path.Combine(Path.GetDirectoryName(path)!, "backups");
        var backup = new SaveManagement(store, backups, TimeProvider.System).CreateBackup();
        var audit = Apply(store, TimeProvider.System, catalog);
        Console.WriteLine(JsonSerializer.Serialize(new { save = path, backup = Path.Combine(backups, backup.BackupId),
            ruleVersion = SoulBoneRobCatalog.Version, sourceSha256 = SoulBoneRobCatalog.ManifestSha256, audit,
            contract = "Preserve accounts/resources/cultivation and all old receipt bytes. Restore compose achievement counts only from retained validated command42 receipts; never infer from current inventory, giveaways, strengthening or missing records." }));
        return true;
    }

    public static SoulBoneRobActivationAudit? Apply(LocalStore store, TimeProvider clock, SoulBoneRobCatalog catalog)
    {
        var snapshot = store.Read();
        if (snapshot.SoulBoneRob is not null) { SoulBoneRobService.RequireCurrent(snapshot); return null; }
        catalog.ValidateSource();
        MigrationStoreLoader.BindTemporaryVipClock(store, clock);
        var beforeHash = Convert.ToHexString(SHA256.HashData(store.ExportSnapshot()));
        return store.Commit(data =>
        {
            var history = HistoricalCounts(data, catalog);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                var block = world.SoulBones.Single(row => row.RobState is not null);
                if (block.Achievements.Count != 0 || block.RobState.RobCount != 0 || account.SoulBoneRob is not null)
                    throw new InvalidDataException("Historical soul-bone migration found partial achievement/rob activation; no historical progress was guessed.");
                SoulBoneRobService.InitializeAchievements(world);
                var counted = history.Single(row => row.AccountId == account.AccountId);
                foreach (var row in block.Achievements)
                    row.Progress = (row.AchievementDefinitionId / 1000) switch
                    { 101 => 0, 102 => counted.Quality3, 103 => counted.Quality4, 104 => counted.Quality5,
                        _ => throw new InvalidDataException("Unknown soul-bone source achievement group.") };
                account.SoulBoneRob = SoulBoneRobService.NewAccount();
                account.World = world.ToByteArray();
            }
            var audit = new SoulBoneRobActivationAudit(SoulBoneRobCatalog.Version, SoulBoneRobCatalog.ManifestSha256,
                clock.GetUtcNow().ToUnixTimeMilliseconds(), beforeHash, history);
            data.SoulBoneRob = SoulBoneRobService.NewWorld(); data.SoulBoneRob.ActivationAudit = audit;
            SoulBoneRobService.ValidateShape(data);
            return audit;
        });
    }

    private static SoulBoneRobHistoricalCount[] HistoricalCounts(SaveData data, SoulBoneRobCatalog catalog)
    {
        if (data.SoulBoneRob is not null || data.Accounts.Any(row => row.SoulBoneRob is not null))
            throw new InvalidDataException("Only a fully unactivated historical soul-bone save can be migrated.");
        var result = new List<SoulBoneRobHistoricalCount>();
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var counts = new Dictionary<uint, ulong> { [3] = 0, [4] = 0, [5] = 0 };
            var keys = new List<string>(); var hashes = new List<string>();
            foreach (var (key, operation) in data.Operations.Where(pair => pair.Key.StartsWith($"{account.AccountId}/42/", StringComparison.Ordinal)).OrderBy(pair => pair.Key))
            {
                var id = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2]));
                SoulBoneService.ValidateCommitted(operation, id, 42);
                using var receipt = JsonDocument.Parse(operation.Response);
                var request = ComposeSoulBoneRequest.Parser.ParseFrom(receipt.RootElement.GetProperty("Request").GetBytesFromBase64());
                var response = ComposeSoulBoneResponse.Parser.ParseFrom(receipt.RootElement.GetProperty("Response").GetBytesFromBase64());
                if (!catalog.SoulBones.ComposeRules.ContainsKey(request.SoulBoneDefinitionId) || request.ComposeCount == 0 ||
                    response.Mutation.SoulBoneUpserts.Count != request.ComposeCount || response.Mutation.SoulBoneUpserts.Any(row => row.SoulBoneDefinitionId != request.SoulBoneDefinitionId))
                    throw new InvalidDataException("A retained historical compose receipt lost its actual source quantity or created definitions.");
                var requiredFragments = catalog.SoulBones.ComposeRules[request.SoulBoneDefinitionId].FragmentItemIds.Order();
                if (!response.Mutation.ItemStacks.Select(row => row.ItemId).Order().SequenceEqual(requiredFragments))
                    throw new InvalidDataException("A retained historical compose receipt lacks its complete unique source recipe material balance rows; no consumption history was inferred.");
                var quality = catalog.SoulBones.Definitions[request.SoulBoneDefinitionId].Quality;
                if (quality is >= 3 and <= 5) counts[quality] = checked(counts[quality] + request.ComposeCount);
                keys.Add(key); hashes.Add(operation.RequestSha256);
            }
            result.Add(new(account.AccountId, counts[3], counts[4], counts[5], keys.ToArray(), hashes.ToArray()));
        }
        return result.ToArray();
    }
}
