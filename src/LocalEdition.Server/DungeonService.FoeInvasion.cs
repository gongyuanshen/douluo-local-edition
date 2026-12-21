using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed class FoeInvasionProgress
{
    // Earliest proven full stars, or explicit upgrade time for unproven legacy chapters.
    public Dictionary<uint,long> QualifiedAtMs { get; set; } = [];
    public int Day { get; set; }
    public int Slots { get; set; }
    public Dictionary<uint,uint> ActiveByChapter { get; set; } = [];
    public HashSet<uint> Defeated { get; set; } = [];

    internal void Validate()
    {
        if (QualifiedAtMs is null || QualifiedAtMs.Count == 0 || ActiveByChapter is null || Defeated is null ||
            QualifiedAtMs.Any(x => x.Key is < 12001 or > 12128 || x.Value <= 0) || Slots is < 0 or > 3 ||
            Day == 0 && Slots != 0 || Slots == 0 && ActiveByChapter.Count != 0 ||
            Day != 0 && !DateOnly.TryParseExact(Day.ToString(System.Globalization.CultureInfo.InvariantCulture), "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _) ||
            ActiveByChapter.Any(x => !QualifiedAtMs.ContainsKey(x.Key) || x.Value is < 500101 or > 500484) ||
            ActiveByChapter.Values.Distinct().Count() != ActiveByChapter.Count || !Defeated.IsSubsetOf(ActiveByChapter.Values))
            throw new InvalidDataException("Invalid saved foe eligibility, processed slots, or encounters.");
    }
}

public sealed partial class DungeonService
{
    private sealed record FoeRow(uint Id, uint Chapter, uint Color, int Weight, uint Stamina, uint Partner,
        string Name, string Dialog, string Background, uint Item, uint Min, uint Max);
    private sealed record FoeDirectory(Dictionary<uint,FoeRow> ById, ILookup<uint,FoeRow> ByChapter);
    private readonly Lazy<FoeDirectory> _foes;
    private readonly Func<int,int> _foeDraw;
    private static FoeDirectory LoadFoes(string root)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root,"foe-invasion-v1","foes.json"));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != "37C4C5D5443E77BE1243E60F5E8455E138F85ABB109A1B7AA2258824F696BAC2")
            throw new InvalidDataException("External invasion source digest differs from the tested rules.");
        using var json = JsonDocument.Parse(bytes);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var rows = json.RootElement.GetProperty("foes").Deserialize<FoeRow[]>(options)!
            .Concat(EliteChapterExtension.Rows("foes").Select(row => row.Deserialize<FoeRow>(options)!))
            .ToArray();
        return new(rows.ToDictionary(r => r.Id), rows.ToLookup(r => r.Chapter));
    }

    private bool FullElite(ChapterStageProgress chapter) =>
        _catalog.StagesForChapter(chapter.ChapterId).All(stage =>
            chapter.Checkpoints.Any(p => p.StageId == stage.StageId && p.PassedStarMask == 7));

    private IEnumerable<uint> MissingFoeChapters(AccountRecord account)
    {
        var world = WorldService.ReadSavedWorld(account);
        return world.StageProgress.SelectMany(x => x.BaselineChunk.Chapters)
            .Where(c => _catalog.ContainsChapter(c.ChapterId) && _catalog.GetChapter(c.ChapterId).ChapterType == 2 &&
                account.FoeInvasions?.QualifiedAtMs.ContainsKey(c.ChapterId) != true && FullElite(c))
            .Select(c => c.ChapterId);
    }

    public void UpgradeFoeEligibility()
    {
        _store.ReadUnsettledProjection(data =>
        {
            foreach (var p in data.Accounts.Select(a => a.FoeInvasions).OfType<FoeInvasionProgress>())
                foreach (var (chapter,id) in p.ActiveByChapter)
                    if (_foes.Value.ById[id].Chapter != chapter) throw new InvalidDataException("Saved foe chapter differs from its source.");
            var progressByOwner=data.Accounts.ToDictionary(x=>x.AccountId,x=>x.FoeInvasions);
            var victories=new HashSet<(ulong Owner,int Day,uint Foe)>();
            foreach (var (key,op) in data.Operations.Where(x => x.Value.FoeBattle is not null))
            {
                var fact=op.FoeBattle!;
                var rule=_foes.Value.ById[fact.FoeId];
                var window=FoeWindow(DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs));
                var p=progressByOwner[fact.Owner];
                if (p is null || p.Day<window.Day || p.Day==window.Day &&
                    (p.Slots<window.Slots || p.ActiveByChapter.GetValueOrDefault(rule.Chapter)!=fact.FoeId))
                    throw new InvalidDataException("Saved foe progress predates or contradicts the committed encounter: "+key);
                var result=BattleResult.Parser.ParseFrom(op.Response);
                var commit=DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
                ulong bonus=0;
                for (var level=fact.Level+1;level<=commit.PlayerLevel;level++) bonus=checked(bonus+_catalog.LevelBonus(level).Stamina);
                if (rule.Stamina!=fact.Cost || rule.Min!=fact.Min || rule.Max!=fact.Max || rule.Item!=40043 || bonus!=fact.LevelUpStamina)
                    throw new InvalidDataException("Saved foe reward/cost differs from source: "+key);
                var actors=ReadFoeScript(result).Events[0].Started.Actors.Where(x=>x.Army==BattleArmy.Enemy).OrderBy(x=>x.ActorId)
                    .Select(x=>(x.ActorId,x.DefinitionId,x.ModelId,x.CurrentHp,x.MaximumHp));
                if (!actors.SequenceEqual(FoeCombat.Enemies(fact.FoeId).Select(x=>((ulong)x.Position,x.Hero.HeroDefinitionId,x.ModelId,x.Hero.Health,x.Hero.Health))))
                    throw new InvalidDataException("Saved foe actors or starting HP differ from their source: "+key);
                if (result.Settlement.Completion==BattleCompletionReason.Victory &&
                    !victories.Add((fact.Owner,window.Day,fact.FoeId)))
                    throw new InvalidDataException("Duplicated foe victory: "+key);
            }
            foreach (var a in data.Accounts.Where(x=>x.FoeInvasions is not null))
                if (!a.FoeInvasions!.Defeated.SetEquals(victories.Where(x=>x.Owner==a.AccountId && x.Day==a.FoeInvasions.Day).Select(x=>x.Foe)))
                    throw new InvalidDataException("Current foe victory flags disagree with the committed battles.");
            return true;
        });
        if (!_store.ReadSettlementDecision(data => data.Accounts.Any(a => a.World is not null && MissingFoeChapters(a).Any()))) return;
        var upgrade = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        _store.Commit(data =>
        {
            foreach (var a in data.Accounts.Where(a => a.World is not null))
            {
                var dates = MissingFoeChapters(a).ToDictionary(c => c, _ => upgrade);
                if (dates.Count == 0) continue;
                var prefix = a.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/33/";
                foreach (var (key, op) in data.Operations.Where(p => p.Key.StartsWith(prefix,StringComparison.Ordinal)
                    && p.Value.EliteRuleVersion is not null))
                {
                    if (op.EliteRuleVersion != EliteDungeonCatalog.Version || !EliteChapterExtension.IsAcceptedEliteSource(op.EliteSourceSha256))
                        throw new InvalidDataException("Unknown elite battle source in " + key);
                    var saved = JsonSerializer.Deserialize<SavedDungeonBattle>(op.Response) ?? throw new InvalidDataException(key);
                    var result = BattleResult.Parser.ParseFrom(saved.Response);
                    var commit = DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
                    if (commit.StageType != 2 || commit.ChapterProgress?.ChapterId != commit.ChapterId || saved.ChapterId != commit.ChapterId ||
                        op.CommittedAtMs <= 0 || op.CommittedAtMs > upgrade) throw new InvalidDataException("Invalid elite battle evidence in " + key);
                    if (dates.ContainsKey(commit.ChapterId) && FullElite(commit.ChapterProgress))
                        dates[commit.ChapterId] = Math.Min(dates[commit.ChapterId],op.CommittedAtMs);
                }
                a.FoeInvasions ??= new();
                foreach (var pair in dates) a.FoeInvasions.QualifiedAtMs.Add(pair.Key,pair.Value);
            }
            return true;
        });
    }

    private static (int Day,int Slots,DateTimeOffset Midnight,long Next) FoeWindow(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var midnight = new DateTimeOffset(local.Date,local.Offset);
        var slots = Math.Min(3,local.Hour / 6);
        return (local.Year*10000+local.Month*100+local.Day,slots,midnight,midnight.AddHours(6*(slots+1)).ToUnixTimeMilliseconds());
    }

    private void AdvanceFoes(FoeInvasionProgress p, (int Day,int Slots,DateTimeOffset Midnight,long Next) window)
    {
        if (p.Day > window.Day || p.Day == window.Day && p.Slots > window.Slots)
            throw new InvalidDataException("Invasion clock moved backwards across a processed slot.");
        if (p.Day != window.Day)
        {
            p.Day = window.Day; p.Slots = 0; p.ActiveByChapter.Clear(); p.Defeated.Clear();
        }
        while (p.Slots < window.Slots)
        {
            var slot = window.Midnight.AddHours(6 * ++p.Slots).ToUnixTimeMilliseconds();
            foreach (var (chapter,qualified) in p.QualifiedAtMs.OrderBy(pair => pair.Key))
            {
                if (qualified >= slot || p.ActiveByChapter.ContainsKey(chapter) || _foeDraw(10000) >= 1000) continue;
                var ticket = _foeDraw(1000);
                var winner = _foes.Value.ByChapter[chapter].First(row => (ticket -= row.Weight) < 0);
                p.ActiveByChapter.Add(chapter,winner.Id);
            }
        }
    }

    private static ulong FoeExperience(uint level,uint stamina) => checked((ulong)level*10*(stamina/5));
    private static ulong FoeCoins(uint level,uint stamina) => checked(((54UL*level+325)/10)*10*(stamina/5));

    public GetDungeonFoeInvasionsResponse ReadFoeInvasions(ulong accountId)
    {
        DateTimeOffset now = default;
        (int Day,int Slots,DateTimeOffset Midnight,long Next) window = default;
        return _store.ResolveOrCommit(data =>
        {
            now = _clock.GetUtcNow();
            window = FoeWindow(now);
            var a = WorldService.RequireAccount(data,accountId);
            var p = a.FoeInvasions;
            return p is null || (p.Day == window.Day && p.Slots == window.Slots) ? View(a) : null;
        }, data =>
        {
            var a = WorldService.RequireAccount(data,accountId);
            var p = a.FoeInvasions!;
            AdvanceFoes(p,window);
            return View(a);
        });
        GetDungeonFoeInvasionsResponse View(AccountRecord account)
        {
            var level = WorldService.ReadSavedWorld(account).Profile.Baseline.Role.Level;
            var response = new GetDungeonFoeInvasionsResponse { ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()), NextTriggerAtMs = checked((ulong)window.Next) };
            if (account.FoeInvasions is not { } p) return response;
            foreach (var (chapter, id) in p.ActiveByChapter.OrderBy(entry => entry.Key))
            {
                var f = _foes.Value.ById[id];
                if (f.Chapter != chapter) throw new InvalidDataException("Saved foe belongs to a different chapter.");
                response.List.Add(new DungeonFoeInvasionView { FoeId=id, ChapterId=chapter, ChallengeTime=p.Defeated.Contains(id)?1u:0,
                    ShowPartnerId=f.Partner,BattleBackground=f.Background,Stamina=f.Stamina,Color=f.Color,Name=f.Name,Dialog=f.Dialog,
                    Experience=FoeExperience(level,f.Stamina), SoulCoins=FoeCoins(level,f.Stamina),
                    RewardPreview=new DungeonRewardSummary { RewardType=4, DefinitionId=f.Item, Quantity=f.Min } });
            }
            return response;
        }
    }
}
