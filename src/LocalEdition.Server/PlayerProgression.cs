using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class PlayerProgression
{
    public static void AddExperience(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        DungeonCatalog catalog, HeroGrowth growth, ulong earned, HeartMethodContext? heartMethods, AccountRecord? account = null)
    {
        var profile = world.Profile.Baseline;
        profile.Experience = checked(profile.Experience + earned);
        while (profile.Role.Level < 180 && profile.Experience >= RequiredExperience(catalog, profile.Role.Level))
        {
            profile.Experience -= RequiredExperience(catalog, profile.Role.Level);
            profile.Role.Level++;
            var bonus = catalog.LevelBonus(profile.Role.Level);
            var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5);
            var energy = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8);
            stamina.Balance = checked(stamina.Balance + bonus.Stamina);
            energy.Balance = checked(energy.Balance + bonus.Energy);
        }
        if (profile.Role.Level == 180)
        {
            if (account is not null && profile.Experience > 0)
                account.DivinityAvailableExperience = checked(account.DivinityAvailableExperience + profile.Experience);
            profile.Experience = 0;
        }
        world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1).Level = profile.Role.Level;
        growth.ApplyFormation(world, partners, heartMethods);
    }

    private static ulong RequiredExperience(DungeonCatalog catalog, uint level) =>
        catalog.Experience.Levels.Single(row => row.Level == level + 1).EffectiveExperience;
}
