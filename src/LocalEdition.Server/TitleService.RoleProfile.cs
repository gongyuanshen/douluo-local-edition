using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.RoleInfo.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

internal sealed record RoleProfileAvatarRule(uint DefinitionId, string Name, uint AvatarType, uint RequiredVip, uint DurationDays, uint ItemDefinitionId);
internal sealed record RoleProfileFrameRule(uint DefinitionId, string Name, string Description, uint RequiredVip, uint Group);
internal sealed record RoleProfileGenderTransition(uint BeforeDefinitionId, uint AfterDefinitionId, RoleSex AfterSex, uint AfterFaceId);

internal sealed class RoleProfileCatalog
{
    public const string Version = "role-profile-rules-v1";
    public static RoleProfileCatalog Shared { get; } = new();

    public int RenameMaxLength { get; }
    public ulong[] RenameCosts { get; }
    public RoleProfileAvatarRule[] Avatars { get; }
    public RoleProfileFrameRule[] AvatarFrames { get; }
    public uint GenderItemId { get; }
    public uint GenderItemQuantity { get; }

    private readonly Dictionary<uint, RoleProfileAvatarRule> _avatarsById;
    private readonly Dictionary<uint, RoleProfileFrameRule> _framesById;
    private readonly Dictionary<uint, RoleProfileGenderTransition> _transitionsByBefore;
    private readonly Dictionary<uint, uint> _defaultFaceByDefinition;

    private RoleProfileCatalog()
    {
        using var stream = typeof(RoleProfileCatalog).Assembly.GetManifestResourceStream("RoleProfile.source.json")
            ?? throw new InvalidDataException("RoleProfile.source.json embedded resource is absent.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("RoleProfile.source.json version differs.");

        RenameMaxLength = root.GetProperty("renameMaxLength").GetInt32();
        RenameCosts = root.GetProperty("renameCosts").EnumerateArray().Select(x => x.GetUInt64()).ToArray();
        if (RenameMaxLength is < 1 or > 32 || RenameCosts.Length == 0 || RenameCosts.Any(x => x == 0))
            throw new InvalidDataException("RoleProfile rename rules are invalid.");

        Avatars = root.GetProperty("avatars").EnumerateArray().Select(row => new RoleProfileAvatarRule(
            row.GetProperty("definitionId").GetUInt32(),
            row.GetProperty("name").GetString() ?? throw new InvalidDataException("Avatar name missing."),
            row.GetProperty("avatarType").GetUInt32(),
            row.GetProperty("requiredVip").GetUInt32(),
            row.GetProperty("durationDays").GetUInt32(),
            row.GetProperty("itemDefinitionId").GetUInt32())).ToArray();

        AvatarFrames = root.GetProperty("avatarFrames").EnumerateArray().Select(row => new RoleProfileFrameRule(
            row.GetProperty("definitionId").GetUInt32(),
            row.GetProperty("name").GetString() ?? throw new InvalidDataException("Avatar frame name missing."),
            row.GetProperty("description").GetString() ?? throw new InvalidDataException("Avatar frame description missing."),
            row.GetProperty("requiredVip").GetUInt32(),
            row.GetProperty("group").GetUInt32())).ToArray();

        var gender = root.GetProperty("genderConversion");
        GenderItemId = gender.GetProperty("itemDefinitionId").GetUInt32();
        GenderItemQuantity = gender.GetProperty("itemQuantity").GetUInt32();
        var transitions = gender.GetProperty("transitions").EnumerateArray().Select(row =>
        {
            var sex = (RoleSex)row.GetProperty("afterSex").GetUInt32();
            if (sex is not (RoleSex.Male or RoleSex.Female))
                throw new InvalidDataException("Gender conversion transition has invalid target sex.");
            return new RoleProfileGenderTransition(
                row.GetProperty("beforeDefinitionId").GetUInt32(),
                row.GetProperty("afterDefinitionId").GetUInt32(),
                sex,
                row.GetProperty("afterFaceId").GetUInt32());
        }).ToArray();

        _avatarsById = Avatars.ToDictionary(x => x.DefinitionId);
        _framesById = AvatarFrames.ToDictionary(x => x.DefinitionId);
        _transitionsByBefore = transitions.ToDictionary(x => x.BeforeDefinitionId);
        _defaultFaceByDefinition = transitions.ToDictionary(x => x.AfterDefinitionId, x => x.AfterFaceId);

        if (Avatars.Length != 20 || AvatarFrames.Length != 6 || !_framesById.ContainsKey(0) ||
            GenderItemId != 40492 || GenderItemQuantity != 1 || transitions.Length != 16 ||
            !DivinitySourceCatalog.ProtagonistDefinitions.All(id => _transitionsByBefore.ContainsKey(id) && _defaultFaceByDefinition.ContainsKey(id)))
            throw new InvalidDataException("RoleProfile.source.json failed structural validation against two-version common catalog.");
    }

    public bool TryGetAvatar(uint id, out RoleProfileAvatarRule rule) => _avatarsById.TryGetValue(id, out rule!);
    public bool TryGetFrame(uint id, out RoleProfileFrameRule rule) => _framesById.TryGetValue(id, out rule!);
    public bool TryGetGenderTransition(uint beforeDefinitionId, out RoleProfileGenderTransition transition) =>
        _transitionsByBefore.TryGetValue(beforeDefinitionId, out transition!);
    public bool IsKnownDefaultFaceId(uint faceId) => _defaultFaceByDefinition.Values.Contains(faceId);
    public uint DefaultFaceId(uint protagonistDefinitionId, RoleSex fallbackSex) =>
        _defaultFaceByDefinition.TryGetValue(protagonistDefinitionId, out var faceId)
            ? faceId
            : fallbackSex == RoleSex.Female ? 10041u : 10011u;
}

public sealed partial class TitleService
{
    private const ulong MillisecondsPerDay = 86_400_000UL;

    internal static uint CurrentAvatarFrameId(AccountRecord account) =>
        account.Titles?.Profile?.AvatarFrameId ?? 0u;

    private static bool IsRoleProfileAction(string action) =>
        action is "rename" or "avatar" or "frame" or "change_sex";

    private static RoleProfileState? CopyProfile(RoleProfileState? profile) =>
        profile is null
            ? null
            : new(profile.RenameCount, profile.AvatarFrameId,
                (profile.AvatarUnlocks ?? []).Select(x => new RoleProfileAvatarUnlock(x.AvatarId, x.ExpiresAtMs)).ToArray());

    private static void ValidateProfileState(RoleProfileState? profile)
    {
        if (profile is null) return;
        var catalog = RoleProfileCatalog.Shared;
        if (!catalog.TryGetFrame(profile.AvatarFrameId, out _))
            throw new InvalidDataException("Saved role profile avatar frame ID is unknown.");
        if (profile.AvatarUnlocks is null)
            throw new InvalidDataException("Saved role profile avatar unlocks array is null.");
        uint previousId = 0;
        foreach (var unlock in profile.AvatarUnlocks)
        {
            if (unlock is null || unlock.AvatarId <= previousId || unlock.ExpiresAtMs == 0 ||
                !catalog.TryGetAvatar(unlock.AvatarId, out var rule) || rule.AvatarType != 3)
                throw new InvalidDataException("Saved role profile avatar unlock entry is invalid or unsorted.");
            previousId = unlock.AvatarId;
        }
    }

    private static uint DefaultAvatarId(EnterWorldResponse world)
    {
        var protagonist = world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).SingleOrDefault(x => x.HeroInstanceId == 1);
        var fallbackSex = world.Profile.Baseline.Role.Sex;
        return protagonist is null
            ? fallbackSex == RoleSex.Female ? 10041u : 10011u
            : RoleProfileCatalog.Shared.DefaultFaceId(protagonist.HeroDefinitionId, fallbackSex);
    }

    private static bool IsActiveSpecialAvatar(uint avatarId, TitleState state, EnterWorldResponse world, ulong nowMs)
    {
        if (!RoleProfileCatalog.Shared.TryGetAvatar(avatarId, out var rule)) return false;
        if (rule.AvatarType == 2) return world.Profile.Baseline.VipLevel >= rule.RequiredVip;
        if (rule.AvatarType == 3)
            return state.Profile?.AvatarUnlocks?.Any(x => x.AvatarId == avatarId && x.ExpiresAtMs > nowMs) == true;
        return false;
    }

    internal static uint EffectiveAvatarId(TitleState state, EnterWorldResponse world, DateTimeOffset now)
    {
        var current = world.Profile.Baseline.Role.AvatarId;
        if (!RoleProfileCatalog.Shared.TryGetAvatar(current, out var rule) || rule.AvatarType != 3)
            return current;
        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        return state.Profile?.AvatarUnlocks?.Any(x => x.AvatarId == current && x.ExpiresAtMs > nowMs) == true
            ? current
            : DefaultAvatarId(world);
    }

    private static void PopulateRoleProfileView(RoleInfoView view, TitleState state, EnterWorldResponse world, DateTimeOffset now)
    {
        var catalog = RoleProfileCatalog.Shared;
        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        var vipLevel = world.Profile.Baseline.VipLevel;

        view.AvatarFrameId = state.Profile?.AvatarFrameId ?? 0u;
        view.RenameCount = state.Profile?.RenameCount ?? 0u;

        foreach (var avatar in catalog.Avatars)
        {
            view.Avatars.Add(new RoleInfoAvatarDefinition
            {
                DefinitionId = avatar.DefinitionId,
                Name = avatar.Name,
                AvatarType = avatar.AvatarType,
                RequiredVip = avatar.RequiredVip,
                DurationDays = avatar.DurationDays,
                ItemDefinitionId = avatar.ItemDefinitionId
            });
        }

        foreach (var frame in catalog.AvatarFrames)
        {
            view.AvatarFrames.Add(new RoleInfoAvatarFrameDefinition
            {
                DefinitionId = frame.DefinitionId,
                Name = frame.Name,
                Description = frame.Description,
                RequiredVip = frame.RequiredVip
            });
        }

        view.RenameCosts.Add(catalog.RenameCosts);

        // Always publish unlocked avatars: default protagonist face + unlocked VIP avatars + active timed activity avatars.
        view.AvatarUnlocks.Add(new RoleInfoAvatarUnlock { AvatarId = DefaultAvatarId(world), ExpiresAtMs = 0 });
        foreach (var avatar in catalog.Avatars)
        {
            if (avatar.AvatarType == 2 && vipLevel >= avatar.RequiredVip)
                view.AvatarUnlocks.Add(new RoleInfoAvatarUnlock { AvatarId = avatar.DefinitionId, ExpiresAtMs = 0 });
        }
        if (state.Profile?.AvatarUnlocks is { Length: > 0 } unlocks)
        {
            foreach (var unlock in unlocks)
            {
                if (unlock.ExpiresAtMs > nowMs)
                    view.AvatarUnlocks.Add(new RoleInfoAvatarUnlock { AvatarId = unlock.AvatarId, ExpiresAtMs = unlock.ExpiresAtMs });
            }
        }
    }

    private static void ValidateRoleName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw Reject(ResultCode.InvalidRoleName, "角色名不能为空。");
        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
            throw Reject(ResultCode.InvalidRoleName, "角色名首尾不能包含空白字符。");
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsControl(c))
                throw Reject(ResultCode.InvalidRoleName, "角色名不能包含控制字符。");
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1]))
                    throw Reject(ResultCode.InvalidRoleName, "角色名包含无效编码字符。");
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw Reject(ResultCode.InvalidRoleName, "角色名包含无效编码字符。");
            }
        }
        if (name.Length > RoleProfileCatalog.Shared.RenameMaxLength)
            throw Reject(ResultCode.RoleNameTooLong, $"角色名长度不能超过{RoleProfileCatalog.Shared.RenameMaxLength}个字符。");
    }

    private static void EnsureRoleNameAvailable(SaveData data, string targetName)
    {
        foreach (var candidate in data.Accounts)
        {
            if (candidate.World is null) continue;
            var candidateName = EnterWorldResponse.Parser.ParseFrom(candidate.World).Profile.Baseline.Role.Name;
            if (string.Equals(candidateName, targetName, StringComparison.Ordinal))
                throw Reject(ResultCode.RoleNameTaken, "角色名已被使用。");
        }
    }

    private static void ValidateRoleProfileRequest(ExecuteRoleInfoActionRequest request)
    {
        if (request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "RoleInfo action requires a 16-byte OperationId.");
        var catalog = RoleProfileCatalog.Shared;
        switch (request.Action)
        {
            case "rename":
                if (request.DefinitionId != 0 || request.AvatarState != 0 ||
                    !request.Equals(new ExecuteRoleInfoActionRequest { OperationId = request.OperationId, Action = "rename", Name = request.Name }))
                    throw Reject(ResultCode.BadPayload, "Rename request carries unexpected fields.");
                ValidateRoleName(request.Name);
                break;

            case "avatar":
                if (request.Name.Length != 0 || request.AvatarState > 2 ||
                    !request.Equals(new ExecuteRoleInfoActionRequest
                    {
                        OperationId = request.OperationId,
                        Action = "avatar",
                        DefinitionId = request.DefinitionId,
                        AvatarState = request.AvatarState
                    }))
                    throw Reject(ResultCode.BadPayload, "Avatar request carries unexpected fields.");
                if (request.AvatarState == 0)
                {
                    if (request.DefinitionId is not (0 or 1 or 2) && !catalog.IsKnownDefaultFaceId(request.DefinitionId))
                        throw Reject(ResultCode.BadPayload, "Default avatar target ID is invalid.");
                }
                else if (request.AvatarState == 1)
                {
                    if (!catalog.TryGetAvatar(request.DefinitionId, out _))
                        throw Reject(ResultCode.BadPayload, "Unknown avatar definition ID.");
                }
                else
                {
                    if (!catalog.TryGetAvatar(request.DefinitionId, out var rule) || rule.AvatarType != 3 || rule.ItemDefinitionId == 0 || rule.DurationDays == 0)
                        throw Reject(ResultCode.BadPayload, "Only timed activity avatars can be activated.");
                }
                break;

            case "frame":
                if (request.Name.Length != 0 || request.AvatarState != 0 || !catalog.TryGetFrame(request.DefinitionId, out _) ||
                    !request.Equals(new ExecuteRoleInfoActionRequest
                    {
                        OperationId = request.OperationId,
                        Action = "frame",
                        DefinitionId = request.DefinitionId
                    }))
                    throw Reject(ResultCode.BadPayload, "Avatar frame request requires a known frame ID.");
                break;

            case "change_sex":
                if (request.Name.Length != 0 || request.AvatarState != 0 || request.DefinitionId != catalog.GenderItemId ||
                    !request.Equals(new ExecuteRoleInfoActionRequest
                    {
                        OperationId = request.OperationId,
                        Action = "change_sex",
                        DefinitionId = catalog.GenderItemId
                    }))
                    throw Reject(ResultCode.BadPayload, "Gender conversion requires item definition 40492.");
                break;

            default:
                throw Reject(ResultCode.BadPayload, "Unsupported RoleInfo action.");
        }
    }

    private static (TitleState, ExecuteRoleInfoActionResponse) ApplyRoleProfile(
        TitleState before,
        EnterWorldResponse world,
        ExecuteRoleInfoActionRequest request,
        DateTimeOffset now)
    {
        var catalog = RoleProfileCatalog.Shared;
        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        if (nowMs == 0) throw new InvalidDataException("RoleInfo action requires positive server time.");

        var currentProfile = before.Profile;
        var renameCount = currentProfile?.RenameCount ?? 0u;
        var frameId = currentProfile?.AvatarFrameId ?? 0u;
        var activeUnlocks = (currentProfile?.AvatarUnlocks ?? [])
            .Where(x => x.ExpiresAtMs > nowMs)
            .OrderBy(x => x.AvatarId)
            .Select(x => new RoleProfileAvatarUnlock(x.AvatarId, x.ExpiresAtMs))
            .ToList();

        var role = world.Profile.Baseline.Role;
        var response = new ExecuteRoleInfoActionResponse
        {
            OperationId = request.OperationId,
            Action = request.Action
        };

        switch (request.Action)
        {
            case "rename":
            {
                if (string.Equals(role.Name, request.Name, StringComparison.Ordinal))
                    throw Reject(ResultCode.RoleNameTaken, "角色名已被使用。");
                var cost = catalog.RenameCosts[Math.Min((int)renameCount, catalog.RenameCosts.Length - 1)];
                var diamonds = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3);
                if (diamonds.Balance < cost)
                    throw Reject(ResultCode.DungeonDiamondNotEnough, "钻石不足，请充值。");
                diamonds.Balance = checked(diamonds.Balance - cost);
                role.Name = request.Name;
                renameCount = checked(renameCount + 1);
                break;
            }

            case "avatar":
            {
                if (request.AvatarState == 0)
                {
                    var target = DefaultAvatarId(world);
                    response.Result = role.AvatarId == target ? 2u : 1u;
                    role.AvatarId = target;
                }
                else if (request.AvatarState == 1)
                {
                    if (!catalog.TryGetAvatar(request.DefinitionId, out var rule))
                        throw Reject(ResultCode.BadPayload, "Unknown avatar definition ID.");
                    if (rule.AvatarType == 2)
                    {
                        if (world.Profile.Baseline.VipLevel < rule.RequiredVip)
                            throw Reject(ResultCode.RequestConflict, "VIP等级不足，无法使用该头像。");
                    }
                    else if (rule.AvatarType == 3)
                    {
                        if (!activeUnlocks.Any(x => x.AvatarId == rule.DefinitionId && x.ExpiresAtMs > nowMs))
                            throw Reject(ResultCode.RequestConflict, "该活动头像尚未激活或已过期。");
                    }
                    else
                    {
                        throw Reject(ResultCode.BadPayload, "Unsupported avatar type.");
                    }
                    response.Result = role.AvatarId == rule.DefinitionId ? 2u : 1u;
                    role.AvatarId = rule.DefinitionId;
                }
                else
                {
                    if (!catalog.TryGetAvatar(request.DefinitionId, out var rule) || rule.AvatarType != 3 || rule.ItemDefinitionId == 0 || rule.DurationDays == 0)
                        throw Reject(ResultCode.BadPayload, "Only timed activity avatars can be activated.");
                    var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == rule.ItemDefinitionId);
                    if (stack is null || stack.Quantity == 0)
                        throw Reject(ResultCode.ItemNotEnough, "活动头像道具不足。");
                    stack.Quantity--;
                    response.ItemId = rule.ItemDefinitionId;
                    response.ItemQuantity = stack.Quantity;
                    if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);

                    var existingIndex = activeUnlocks.FindIndex(x => x.AvatarId == rule.DefinitionId);
                    var baseMs = existingIndex >= 0 && activeUnlocks[existingIndex].ExpiresAtMs > nowMs
                        ? activeUnlocks[existingIndex].ExpiresAtMs
                        : nowMs;
                    var expiresAtMs = checked(baseMs + rule.DurationDays * MillisecondsPerDay);
                    if (existingIndex >= 0) activeUnlocks[existingIndex] = new(rule.DefinitionId, expiresAtMs);
                    else activeUnlocks.Add(new(rule.DefinitionId, expiresAtMs));
                    activeUnlocks.Sort((a, b) => a.AvatarId.CompareTo(b.AvatarId));
                    response.Result = 3u;
                }
                break;
            }

            case "frame":
            {
                if (!catalog.TryGetFrame(request.DefinitionId, out var frame))
                    throw Reject(ResultCode.BadPayload, "Unknown avatar frame ID.");
                if (world.Profile.Baseline.VipLevel < frame.RequiredVip)
                    throw Reject(ResultCode.RequestConflict, "VIP等级不足，无法使用该头像框。");
                if (frameId == frame.DefinitionId)
                {
                    response.Result = 3u;
                }
                else
                {
                    frameId = frame.DefinitionId;
                    response.Result = 0u;
                }
                break;
            }

            case "change_sex":
            {
                var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == catalog.GenderItemId);
                if (stack is null || stack.Quantity < catalog.GenderItemQuantity)
                    throw Reject(ResultCode.ItemNotEnough, "性别转换符不足。");
                var protagonist = world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).SingleOrDefault(x => x.HeroInstanceId == 1)
                    ?? throw new InvalidDataException("Saved world lacks protagonist hero 1.");
                if (!catalog.TryGetGenderTransition(protagonist.HeroDefinitionId, out var transition))
                    throw new InvalidDataException($"Protagonist definition {protagonist.HeroDefinitionId} lacks a gender conversion rule.");
                if (transition.AfterSex == role.Sex ||
                    DivinitySourceCatalog.DefinitionFor(transition.AfterSex, world.Divinity.Baseline.LitNodeCount) != transition.AfterDefinitionId)
                    throw new InvalidDataException("Protagonist sex, divinity progress and gender conversion rule disagree.");

                var keepSpecialAvatar = IsActiveSpecialAvatar(role.AvatarId, before, world, nowMs);
                stack.Quantity = checked(stack.Quantity - catalog.GenderItemQuantity);
                response.ItemId = catalog.GenderItemId;
                response.ItemQuantity = stack.Quantity;
                if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);

                role.Sex = transition.AfterSex;
                protagonist.HeroDefinitionId = transition.AfterDefinitionId;
                if (!keepSpecialAvatar) role.AvatarId = transition.AfterFaceId;
                DivinitySourceCatalog.ValidateWorld(world);
                break;
            }

            default:
                throw Reject(ResultCode.BadPayload, "Unsupported RoleInfo action.");
        }

        RoleProfileState? nextProfile = currentProfile is null && renameCount == 0 && frameId == 0 && activeUnlocks.Count == 0
            ? null
            : new(renameCount, frameId, activeUnlocks.ToArray());
        var after = before with { Profile = nextProfile };
        role.AvatarId = EffectiveAvatarId(after, world, now);
        world.Title.Baseline = Project(after, now);
        ResourceRecovery.AfterMutation(world);
        response.View = BadgeView(after, world, now);
        response.Formation = world.Formation.Baseline.Clone();
        return (after, response);
    }
}
