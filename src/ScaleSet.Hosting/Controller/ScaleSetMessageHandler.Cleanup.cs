using System.Collections.Immutable;
using ScaleSet.Hosting.Capacity;
using ScaleSet.Hosting.State;

namespace ScaleSet.Hosting.Controller;

public sealed partial class ScaleSetMessageHandler
{
    internal static async Task<ImmutableArray<RunnerOperationState>> ReadTrackedOperationsAsync(
        IRunnerStateJournal journal, ScaleSetDemandRegistry registry, CancellationToken cancellationToken, bool cleanupOnly = false)
    {
        var snapshot = await ActiveRunnerSnapshot.ReadAsync(journal, cancellationToken).ConfigureAwait(false);
        var active = cleanupOnly ? snapshot.CleanupCandidates : snapshot.Operations;
        Guid[] missingIds = registry.GetTrackedOperationIdsExcept(journal.Scope.ScaleSetKey, snapshot.OperationIds);

        ImmutableArray<RunnerOperationState>.Builder? operations = null;
        foreach (Guid id in missingIds)
        {
            if (await journal.FindAsync(id, cancellationToken).ConfigureAwait(false) is { } operation
                && (!cleanupOnly || ActiveRunnerSnapshot.NeedsCleanup(operation)))
            {
                (operations ??= active.ToBuilder()).Add(operation);
            }
        }

        return operations?.ToImmutable() ?? active;
    }

    private async Task ReconcileCompletedOperationsAsync(CancellationToken cancellationToken)
    {
        var operations = await ReadTrackedOperationsAsync(
            _journal, _capacity.DemandRegistry, cancellationToken, cleanupOnly: true).ConfigureAwait(false);

        foreach (RunnerOperationState operation in operations)
        {
            CapacityReservationLease? lease = _capacity.DemandRegistry.GetCapacityLease(operation.Identity.OperationId);
            if (operation.Stage == RunnerLifecycleStage.Gone && lease is null)
            {
                continue;
            }

            bool absent = await _provisioner.ReconcileCompletedAsync(operation.Identity, cancellationToken).ConfigureAwait(false);
            if (absent && lease is not null
                && _capacity.DemandRegistry.TryReleaseConfirmedAbsent(_capacity.Coordinator, lease) == CapacityReleaseStatus.VersionExhausted)
            {
                throw new InvalidOperationException("The capacity ledger cannot record the confirmed runner absence.");
            }
        }
    }
}
