using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public static class HeroCombatPower
{
    // FormationRumtime.lua:1679-1688. Hit on the wire is the bonus above base1.0.
    public static ulong Calculate(HeroSummary hero)
    {
        var dimensions = hero.Attack * 3m + hero.Health / 4m + (hero.PhysicalDefense + (decimal)hero.MagicDefense) * 5m;
        var ordinary = 1_000_000m + hero.HitPartsPerMillion + hero.DodgePartsPerMillion +
            hero.CriticalChancePartsPerMillion + hero.AntiCriticalChancePartsPerMillion +
            hero.DamageAddPartsPerMillion + hero.DamageReducePartsPerMillion;
        var factions = hero.GoodDamageAddPartsPerMillion + (decimal)hero.GoodDamageReducePartsPerMillion +
            hero.BeastDamageAddPartsPerMillion + hero.BeastDamageReducePartsPerMillion +
            hero.EvilDamageAddPartsPerMillion + hero.EvilDamageReducePartsPerMillion +
            hero.NeutralDamageAddPartsPerMillion + hero.NeutralDamageReducePartsPerMillion;
        var pvp = hero.PvpDamageAddPartsPerMillion + (decimal)hero.PvpDamageReducePartsPerMillion;
        return checked((ulong)decimal.Floor(dimensions * (ordinary + factions / 4m + pvp / 2m) / 1_000_000m));
    }
}
