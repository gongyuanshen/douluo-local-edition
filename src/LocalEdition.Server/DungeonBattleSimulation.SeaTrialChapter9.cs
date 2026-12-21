using DLHH.Protocol.Battle.V1;

namespace LocalEdition.Server;

public static partial class DungeonBattleSimulation
{
    private sealed partial class Engine
    {
        private readonly Dictionary<uint, uint> _enemyStunnedRounds = [];

        private bool IsSeaTrialChapter9 => _scenario.BattleType == 7 && SeaTrialChapter9Extension.IsStage(_scenario.StageId);
        private bool IsSeaTrial601001 => _scenario.BattleType == 7 && _scenario.StageId == 601001;
        private bool IsSeaTrial601002 => _scenario.BattleType == 7 && _scenario.StageId == 601002;
        private bool IsSeaTrial601004 => _scenario.BattleType == 7 && _scenario.StageId == 601004;
        private bool IsSeaTrial601005 => _scenario.BattleType == 7 && _scenario.StageId == 601005;
        private bool IsSeaTrial601007 => _scenario.BattleType == 7 && _scenario.StageId == 601007;

        private Fighter? FindSeaTrial601001EnvironmentSource() =>
            _actors.FirstOrDefault(actor => !actor.Friend && !actor.Weapon && actor.Hero.HeroDefinitionId == SeaTrialChapter9Extension.Stage1EnvironmentSourceDefId)
            ?? _actors.FirstOrDefault(actor => !actor.Friend && !actor.Weapon);

        private void SeaTrialChapter9Open(BattleStarted started)
        {
            if (!IsSeaTrial601001) return;
            var source = FindSeaTrial601001EnvironmentSource();
            if (source is null) return;
            BattleSkillEffectKind[] dotKinds = [BattleSkillEffectKind.Poison, BattleSkillEffectKind.Burn, BattleSkillEffectKind.Freeze];
            foreach (var friend in _actors.Where(actor => actor.Friend && !actor.Weapon && actor.Hp > 0))
            {
                var perDotDamage = Math.Max(1uL, checked((ulong)(((UInt128)friend.Hero.Health * 5u + 99u) / 100u)));
                foreach (var kind in dotKinds)
                {
                    var effect = new BattleSkillEffect(kind, new(BattleTargetKind.EnemiesAll, 6), 0, 5, 0, 100, 99,
                        BattleDurationSource.SourceExplicit, BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.SourceAttack, false, false,
                        "海神九考第一关开场全体持续扣血（每项5%最大生命，合计15%）");
                    var status = new Status(++_statusId, source, 601001u, effect, perDotDamage);
                    friend.Statuses.Add(status);
                    var effectType = EffectType(effect);
                    started.InitialStatuses.Add(new BattleStatusState
                    {
                        StatusInstanceId = status.Id,
                        StatusDefinitionId = checked(60100100u + (uint)effectType),
                        EffectType = effectType,
                        SourceActorId = source.Position,
                        TargetActorId = friend.Position,
                        StackCount = 1,
                        RemainingRounds = 99,
                        Dispellable = true,
                        VisualEffectId = 0,
                        AttributeId = 0,
                        ValueMilli = checked((long)perDotDamage * 1000L)
                    });
                }
            }
        }

        private void SeaTrialChapter9RoundStart()
        {
            if (!IsSeaTrial601001 || _round == 0 || _round % 3 != 0) return;
            var source = FindSeaTrial601001EnvironmentSource();
            if (source is null) return;
            var stunEffect = new BattleSkillEffect(BattleSkillEffectKind.Stun, new(BattleTargetKind.EnemiesAll, 6), 0, 0, 0, 100, 1,
                BattleDurationSource.SourceExplicit, BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.None, false, false,
                "海神九考第一关每3回合全体眩晕1回合");
            foreach (var friend in _actors.Where(actor => actor.Friend && !actor.Weapon && actor.Hp > 0))
            {
                if (friend.Has(BattleSkillEffectKind.Invincible) || friend.Has(BattleSkillEffectKind.Immunity) ||
                    friend.Input.EffectImmunities.Contains(BattleEffectType.Stun))
                    continue;
                var previous = friend.Statuses.SingleOrDefault(status => status.Effect.Kind == BattleSkillEffectKind.Stun);
                var status = new Status(previous?.Id ?? ++_statusId, source, 601001u, stunEffect, 0);
                if (previous is not null)
                {
                    status.Remaining = Math.Max(status.Remaining, previous.Remaining);
                    friend.Statuses.Remove(previous);
                }
                friend.Statuses.Add(status);
                _script.Events.Add(new BattleEvent
                {
                    StatusUpserted = new BattleStatusUpserted
                    {
                        RequiresSuccessfulHit = false,
                        Status = new BattleStatusState
                        {
                            StatusInstanceId = status.Id,
                            StatusDefinitionId = checked(60100100u + (uint)BattleEffectType.Stun),
                            EffectType = BattleEffectType.Stun,
                            SourceActorId = source.Position,
                            TargetActorId = friend.Position,
                            StackCount = 1,
                            RemainingRounds = 1,
                            Dispellable = true,
                            VisualEffectId = 901u,
                            AttributeId = 0,
                            ValueMilli = 0
                        }
                    }
                });
                Audit(source, friend, 601001u, "SeaTrial601001RoundStun", 0, 0, friend.Hp, friend.Anger, status.Id);
            }
        }

        private long SeaTrialChapter9CriticalChancePpm(Fighter actor, Fighter target, BattleSkillDefinition skill) =>
            IsSeaTrial601002
                ? 200_000L + (actor.Modifier(BattleSkillAttribute.Critical) + skill.CriticalBonusPercent) * 10_000L
                : (long)actor.Hero.CriticalChancePartsPerMillion - target.Hero.AntiCriticalChancePartsPerMillion +
                  (actor.Modifier(BattleSkillAttribute.Critical) + skill.CriticalBonusPercent -
                   target.Modifier(BattleSkillAttribute.AntiCritical)) * 10_000L;

        private decimal SeaTrialChapter9CriticalMultiplier(bool critical) =>
            !critical ? 1m : IsSeaTrial601002 ? 3.0m : 1.5m;

        private ulong SeaTrialChapter9DotMagnitude(Status status) =>
            IsSeaTrial601004 && IsDot(status.Effect.Kind) ? checked(status.Magnitude * 2uL) : status.Magnitude;

        private ulong SeaTrialChapter9ClampDamage(ulong damage) =>
            IsSeaTrial601005 ? Math.Min(damage, SeaTrialChapter9Extension.Stage5DamageCap) : damage;

        private bool SeaTrialChapter9NegativeImmune(Fighter target, BattleSkillEffect effect) =>
            IsSeaTrial601007 && !target.Friend && Negative(effect);

        private void RecordSeaTrialStunnedTurn(Fighter actor)
        {
            if (!actor.Friend && !actor.Weapon && actor.Hp > 0 && actor.Has(BattleSkillEffectKind.Stun))
                _enemyStunnedRounds[actor.Position] = _enemyStunnedRounds.GetValueOrDefault(actor.Position) + 1u;
        }

        private uint ComputeSeaTrialStarMask(int deaths)
        {
            if (!IsSeaTrialChapter9)
                return 1u | (_round <= 5 ? 2u : 0u) | (deaths == 0 ? 4u : 0u);
            var friends = _actors.Where(actor => actor.Friend && !actor.Weapon).ToArray();
            var alive = friends.Count(actor => actor.Hp > 0);
            var totalHp = friends.Aggregate(0uL, (sum, actor) => checked(sum + actor.Hp));
            var totalMaxHp = friends.Aggregate(0uL, (sum, actor) => checked(sum + actor.Hero.Health));
            var maxEnemyStun = _enemyStunnedRounds.Count == 0 ? 0u : _enemyStunnedRounds.Values.Max();
            return SeaTrialChapter9Extension.EvaluateStarMask(_scenario.StageId, _round, alive, deaths, totalHp, totalMaxHp, maxEnemyStun);
        }
    }
}
