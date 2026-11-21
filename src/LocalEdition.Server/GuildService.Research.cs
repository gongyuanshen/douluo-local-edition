using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private static uint EffectiveCapacity(SaveData data, ulong guildId) => checked(EconomyLevel(data, guildId).MemberCapacity + GuildResearchService.CapacityBonus(data, guildId));
    private EnterWorldResponse RefreshResearchWorld(SaveData data, AccountRecord account, EnterWorldResponse world, long at)
    {
        world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, account.AccountId));
        economyRewards.Value.Growth.ApplyFormation(world, GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState), HeartMethodService.Context(account, DateTimeOffset.FromUnixTimeMilliseconds(at)));
        return world;
    }
}
