using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LocalEdition.Server;

// Pure source rules. Transactions, title-history capture, seed creation and persistence belong to the caller.
public sealed class MineRules(MineCatalog catalog)
{
    public MineMapState GenerateMap(MineMapRequest request, MineMapState? saved)
    {
        ValidateRequest(request);
        if (saved is not null)
        {
            if (saved.SourceSha256 != catalog.SourceSha256 || !SameIdentity(request, saved.Identity))
                throw new InvalidOperationException("Mine saved generation identity/source/seed differs from request; reroll refused.");
            ValidateMap(saved);
            return saved;
        }
        var source = catalog.Contexts[(request.Kind, checked((uint)(request.Band * 10000 + request.Floor)))];
        var random = new MineHmacRandom(request, catalog.SourceSha256);
        int Quantity(string domain, MineRange range) => checked(range.Min + (int)random.Below(domain, checked((uint)(range.Max - range.Min + 1))));
        var monsterCount = Quantity("quantity.monster", source.MonsterCount);
        var silverCount = Quantity("quantity.silver", source.SilverCount);
        var goldCount = Quantity("quantity.gold", source.GoldCount);
        var hasHighEntry = request.Kind == MineMapKind.Normal && random.Below("high-entry.one-of36", 36) == 0;
        var positions = Enumerable.Range(1, 36).ToArray();
        // Uniform Fisher-Yates permutation; each selection below consumes distinct remaining cells.
        for (var i = 35; i > 0; i--)
        {
            var j = (int)random.Below("layout.fisher-yates", (uint)(i + 1));
            (positions[i], positions[j]) = (positions[j], positions[i]);
        }
        var cells = Enumerable.Range(1, 36).Select(p => new MineCell(p, MineCellKind.Rock, 0, 0, -1, Array.Empty<MineReward>(), false, false, false, false)).ToArray();
        var cursor = 0;
        void Set(MineCellKind kind, uint formation, uint image, int branch, IReadOnlyList<MineReward> rewards)
        {
            var position = positions[cursor++];
            cells[position - 1] = new(position, kind, formation, image, branch, rewards, false, false, false, false);
        }
        for (var i = 0; i < monsterCount; i++)
        {
            var position = positions[cursor];
            var formation = source.FormationBranches[(int)random.Below($"formation.position{position}", (uint)source.FormationBranches.Count)];
            var branch = request.Kind == MineMapKind.High ? (int)random.Below($"monster-reward.position{position}", (uint)source.MonsterRewards.Count) : -1;
            Set(MineCellKind.Monster, formation.FormationId, formation.Image, branch, branch >= 0 ? source.MonsterRewards[branch] : Array.Empty<MineReward>());
        }
        Set(MineCellKind.Exit, 0, 0, -1, source.ExitRewards);
        for (var i = 0; i < silverCount; i++)
        {
            var branch = (int)random.Below($"silver-reward.position{positions[cursor]}", (uint)source.SilverRewards.Count);
            Set(MineCellKind.SilverBox, 0, 0, branch, source.SilverRewards[branch]);
        }
        for (var i = 0; i < goldCount; i++)
        {
            var branch = (int)random.Below($"gold-reward.position{positions[cursor]}", (uint)source.GoldRewards.Count);
            Set(MineCellKind.GoldBox, 0, 0, branch, source.GoldRewards[branch]);
        }
        if (hasHighEntry) Set(MineCellKind.HighEntry, 0, 0, -1, Array.Empty<MineReward>());
        return new(request with { Seed = request.Seed.ToArray() }, catalog.SourceSha256, Array.AsReadOnly(cells));
    }

    public bool IsBlocked(MineMapState map, int position)
    {
        ValidatePosition(position);
        return Blocked(map, position);
    }
    private static bool Blocked(MineMapState map, int position) => map.Cells.Any(cell => cell.Position != position && cell.Kind == MineCellKind.Monster && cell.Revealed && !cell.Dead && Math.Abs((cell.Position-1)/6-(position-1)/6) <= 1 && Math.Abs((cell.Position-1)%6-(position-1)%6) <= 1);

    public MineMapState Reveal(MineMapState map, int position)
    {
        ValidateMap(map); ValidatePosition(position);
        // Check blockers before touching the hidden cell. This permits all original adjacent hidden monsters.
        if (Blocked(map, position)) throw new InvalidOperationException($"Mine cell {position} is blocked by a revealed living monster.");
        var cell = map.Cells[position-1];
        if (cell.Revealed) throw new InvalidOperationException($"Mine cell {position} has already been revealed.");
        var cells = map.Cells.ToArray(); cells[position-1] = cell with { Revealed = true };
        return map with { Cells = Array.AsReadOnly(cells) };
    }

    public IReadOnlyList<MineVisibleCell> Project(MineMapState map)
    {
        ValidateMap(map);
        return Array.AsReadOnly(map.Cells.Select(cell => new MineVisibleCell(cell.Position, cell.Revealed ? cell.Kind : MineCellKind.Rock, cell.Revealed ? cell.Image : 0, cell.Revealed, Blocked(map,cell.Position), cell.Revealed && cell.Used, cell.Revealed && cell.Dead)).ToArray());
    }

    public static IReadOnlyDictionary<MineMeterKind, MineMeterState> InitialMeters(long initializedAtMs)
    {
        if (initializedAtMs < 0) throw new ArgumentOutOfRangeException(nameof(initializedAtMs));
        return new System.Collections.ObjectModel.ReadOnlyDictionary<MineMeterKind,MineMeterState>(Enum.GetValues<MineMeterKind>().ToDictionary(kind=>kind,_=>new MineMeterState(10,0,initializedAtMs)));
    }

    public static MineMeterState SettleMeter(MineMeterKind kind, MineMeterState state, long nowMs, IReadOnlyList<MineMeterSegment> titleSegments)
    {
        ValidateMeter(kind,state);
        if (nowMs < state.SettledAtMs) throw new InvalidOperationException($"Mine clock reversed: settled={state.SettledAtMs}, requested={nowMs}.");
        var cursor=state.SettledAtMs;
        foreach(var segment in titleSegments)
        {
            ValidatePolicy(segment.Cap,segment.CooldownReduction);
            if(segment.FromMs!=cursor || segment.ToMs<=segment.FromMs || segment.ToMs>nowMs)
                throw new ArgumentException("Mine title segments must exactly cover the settlement interval without gaps/overlap.",nameof(titleSegments));
            cursor=segment.ToMs;
        }
        if(cursor!=nowMs)throw new ArgumentException("Mine title segments do not cover the settlement interval; implicit title defaults are forbidden.",nameof(titleSegments));
        var balance=state.Balance;var work=state.Work;var threshold=Threshold(kind);
        foreach(var segment in titleSegments)
        {
            if(balance>=segment.Cap)continue; // Paid or cap-reduction surplus pauses, preserving the existing fraction.
            var units=(Int128)work+(Int128)(segment.ToMs-segment.FromMs)*Rate(segment.CooldownReduction);
            var recovered=units/threshold;
            if(recovered>=segment.Cap-balance) { balance=segment.Cap;work=0; }
            else { balance=checked(balance+(long)recovered);work=(long)(units%threshold); }
        }
        return new(balance,work,nowMs);
    }

    public static long NextRecoveryAt(MineMeterKind kind, MineMeterState state, int cap, decimal cooldownReduction)
    {
        ValidateMeter(kind,state);ValidatePolicy(cap,cooldownReduction);
        if(state.Balance>=cap)return 0;
        var remaining=Threshold(kind)-state.Work;var rate=Rate(cooldownReduction);
        return checked(state.SettledAtMs+(remaining+rate-1)/rate);
    }

    // Call only after settlement to the action's explicit real time; no free/paid split is invented.
    public static MineMeterState Spend(MineMeterState state, long quantity)
    {
        if(quantity<=0)throw new ArgumentOutOfRangeException(nameof(quantity));
        if(quantity>state.Balance)throw new InvalidOperationException("Mine meter balance is insufficient.");
        return state with { Balance=state.Balance-quantity };
    }
    public static MineMeterState AddPurchased(MineMeterState state, long quantity)
    {
        if(quantity<=0)throw new ArgumentOutOfRangeException(nameof(quantity));
        return state with { Balance=checked(state.Balance+quantity) };
    }

    public int DailyPurchaseLimit(MineMeterKind kind)
    {
        ValidateKind(kind);
        return catalog.PriceTiers[^1].Ranges[kind].Max;
    }
    public MinePurchaseQuote QuotePurchase(MineMeterKind kind, int alreadyPurchased, int quantity)
    {
        var limit=DailyPurchaseLimit(kind);
        if(alreadyPurchased<0 || quantity<=0 || alreadyPurchased>limit || quantity>limit-alreadyPurchased)throw new ArgumentOutOfRangeException(nameof(quantity),"Mine requested purchase is outside the complete source daily limit.");
        var start=alreadyPurchased+1;var end=alreadyPurchased+quantity;long total=0;
        foreach(var tier in catalog.PriceTiers)
        {
            var range=tier.Ranges[kind];var count=Math.Max(0,Math.Min(end,range.Max)-Math.Max(start,range.Min)+1);
            total=checked(total+(long)count*tier.Prices[kind]);
        }
        return new(quantity,total);
    }
    public MinePurchaseQuote PreviewNext50(MineMeterKind kind,int alreadyPurchased)
    {
        var limit=DailyPurchaseLimit(kind);
        if(alreadyPurchased<0 || alreadyPurchased>limit)throw new ArgumentOutOfRangeException(nameof(alreadyPurchased));
        return alreadyPurchased==limit?new(0,0):QuotePurchase(kind,alreadyPurchased,Math.Min(50,limit-alreadyPurchased));
    }

    private void ValidateMap(MineMapState map)
    {
        ValidateRequest(map.Identity);
        if(map.SourceSha256!=catalog.SourceSha256 || map.Cells.Count!=36 || !map.Cells.Select(x=>x.Position).SequenceEqual(Enumerable.Range(1,36)))
            throw new InvalidDataException("Mine saved map source or36-cell ordering is invalid.");
    }
    private static void ValidateRequest(MineMapRequest request)
    {
        if(string.IsNullOrWhiteSpace(request.AccountId) || string.IsNullOrWhiteSpace(request.WeekId) || string.IsNullOrWhiteSpace(request.GenerationId))throw new ArgumentException("Mine map requires explicit account/week/generation identities.");
        if(request.Band is <1 or >3 || request.Floor is <1 or >100 || !Enum.IsDefined(request.Kind))throw new ArgumentOutOfRangeException(nameof(request));
        if(request.Seed.Length!=32)throw new ArgumentException("Mine map seed must contain exactly32 bytes.",nameof(request));
    }
    private static bool SameIdentity(MineMapRequest a,MineMapRequest b) => a.AccountId==b.AccountId && a.WeekId==b.WeekId && a.GenerationId==b.GenerationId && a.Band==b.Band && a.Floor==b.Floor && a.Kind==b.Kind && a.Seed.SequenceEqual(b.Seed);
    private static void ValidatePosition(int position) { if(position is <1 or >36)throw new ArgumentOutOfRangeException(nameof(position)); }
    private static void ValidateKind(MineMeterKind kind) { if(!Enum.IsDefined(kind))throw new ArgumentOutOfRangeException(nameof(kind)); }
    private static long Threshold(MineMeterKind kind) => kind is MineMeterKind.NormalDig or MineMeterKind.HighDig?5400000L:10800000L;
    private static int Rate(decimal reduction) => reduction==0m?3:4;
    private static void ValidatePolicy(int cap,decimal reduction) { if(cap<1 || reduction is not (0m or .25m))throw new ArgumentException("Mine policy requires a positive actual capacity and explicit supported reduction0 or0.25."); }
    internal static void ValidateMeter(MineMeterKind kind,MineMeterState state)
    {
        ValidateKind(kind);
        if(state.Balance<0 || state.Work<0 || state.Work>=Threshold(kind) || state.SettledAtMs<0)throw new ArgumentException("Mine meter has invalid persisted balance/work/time.",nameof(state));
    }
}

internal sealed class MineHmacRandom
{
    private readonly byte[] _seed;
    private readonly byte[] _identity;
    private readonly Dictionary<string,ulong> _draws=[];
    public MineHmacRandom(MineMapRequest request,string sourceSha)
    {
        _seed=request.Seed;
        using var stream=new MemoryStream();using var writer=new BinaryWriter(stream,Encoding.UTF8,true);
        writer.Write("mine-map-hmac-sha256-v1");writer.Write(request.AccountId);writer.Write(request.WeekId);writer.Write(request.GenerationId);
        writer.Write(request.Band);writer.Write(request.Floor);writer.Write((int)request.Kind);writer.Write(sourceSha);writer.Flush();_identity=stream.ToArray();
    }
    public uint Below(string domain,uint bound)
    {
        if(bound==0)throw new ArgumentOutOfRangeException(nameof(bound));
        var limit=(1UL<<32)-((1UL<<32)%bound);
        while(true)
        {
            var index=_draws.GetValueOrDefault(domain);_draws[domain]=checked(index+1);
            using var stream=new MemoryStream();stream.Write(_identity);
            using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)) { writer.Write(domain);writer.Write(index); }
            var digest=HMACSHA256.HashData(_seed,stream.ToArray());var sample=BinaryPrimitives.ReadUInt32LittleEndian(digest);
            if(sample<limit)return sample%bound;
        }
    }
}
