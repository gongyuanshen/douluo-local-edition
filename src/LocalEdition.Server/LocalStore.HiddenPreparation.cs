using System.Diagnostics.Tracing;

namespace LocalEdition.Server;

internal sealed record HiddenWeaponProof(Action Replay, Action? RememberRemoval);

public sealed partial class LocalStore
{
    internal T ResolveHiddenWeaponMutation<T>(ulong accountId,
        Func<SaveData, IReadOnlyList<string>, T?> resolve,
        Func<SaveData, IReadOnlyList<string>, (T Result, HiddenWeaponProof? Proof)> mutate) where T : class
    {
        if (Monitor.IsEntered(_gate))
            throw new InvalidOperationException("Hidden-weapon preparation cannot enter under an existing store gate.");

        (SaveData Draft, HiddenWeaponProof Proof)? prepared = null;
        object predecessor;
        T result;
        lock (_gate)
        {
            CheckPredecessor();
            predecessor = _published.Version;
            result = Attempt(detach: true);
        }

        if (prepared is not { } ready) return result;
        if (HiddenWeaponPreparationEvents.Log.IsEnabled()) HiddenWeaponPreparationEvents.Log.VerifyDetached();
        ready.Proof.Replay();

        lock (_gate)
        {
            CheckPredecessor();
            if (!ReferenceEquals(predecessor, _published.Version))
            {
                // The accepted predecessor changed. Repeat the original operation, including its clocks
                // and proof, against the now-current state under the gate so contention cannot starve it.
                return Attempt(detach: false);
            }

            Volatile.Write(ref _activeMutationThreadId, Environment.CurrentManagedThreadId);
            _activeDraft = ready.Draft;
            try
            {
                ready.Proof.RememberRemoval?.Invoke();
                FinishMutation(ready.Draft);
                return result;
            }
            finally
            {
                _activeDraft = null;
                Volatile.Write(ref _activeMutationThreadId, -1);
            }
        }

        void CheckPredecessor()
        {
            if (IsCurrentThreadInMutationOrCapture())
                throw new InvalidOperationException("A store mutation or publication capture cannot reenter another mutation/capture.");
            var current = _published.Data;
            ValidateAuthorityOnDisk(current);
            RequireNoPendingCrossBatch(_path, current);
        }

        T Attempt(bool detach)
        {
            IReadOnlyList<string> EquipmentKeys(SaveData root) => ActivityReceiptReadIndex.PublishedEquipmentKeys(root, accountId);
            IReadOnlyList<string>? equipmentKeys = null;
            if (!HasAutomaticSettlementWorkLocked())
            {
                var current = _published.Data;
                equipmentKeys = EquipmentKeys(current);
                if (resolve(current, equipmentKeys) is { } replay) return replay;
            }

            HiddenWeaponProof? proof = null;
            return CommitCore(data =>
            {
                // A due prelude can bypass committed replay, but the paid-equipment keys still belong to its actual root.
                var (applied, sourceProof) = mutate(data, equipmentKeys ??= ReadUnsettledProjection(EquipmentKeys));
                if (detach) proof = sourceProof;
                else if (sourceProof is not null)
                {
                    sourceProof.Replay();
                    sourceProof.RememberRemoval?.Invoke();
                }
                return applied;
            }, holdForHiddenProof: detach ? pending =>
            {
                if (proof is null) return false;
                prepared = (pending, proof);
                return true;
            } : null);
        }
    }
}

[EventSource(Name = "Douluo-HiddenWeaponPreparation")]
internal sealed class HiddenWeaponPreparationEvents : EventSource
{
    internal static readonly HiddenWeaponPreparationEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void VerifyDetached() => WriteEvent(1);
}
