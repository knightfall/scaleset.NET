using System.Collections.Immutable;
using ScaleSet.Hosting.Providers;

namespace ScaleSet.Hosting.State;

/// <summary>Optional lookup for journals that enforce unique runner names within a scope.</summary>
internal interface IActiveRunnerLookup
{
    Task<RunnerOperationState?> FindActiveByNameAsync(string runnerName, CancellationToken cancellationToken);

    Task<ActiveRunnerSnapshot> ReadActiveSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>Indexes one immutable journal read. The live lease registry is checked separately on every poll.</summary>
internal sealed class ActiveRunnerSnapshot
{
    internal ActiveRunnerSnapshot(ImmutableArray<RunnerOperationState> operations)
    {
        Operations = operations;
        HashSet<Guid> ids = new(operations.Length);
        ImmutableArray<RunnerOperationState>.Builder? cleanup = null;
        foreach (var operation in operations)
        {
            ids.Add(operation.Identity.OperationId);
            HasBusyRunner |= operation.Stage == RunnerLifecycleStage.Busy;
            if (NeedsCleanup(operation))
            {
                (cleanup ??= ImmutableArray.CreateBuilder<RunnerOperationState>()).Add(operation);
            }
        }

        OperationIds = ids;
        CleanupCandidates = cleanup?.ToImmutable() ?? [];
    }

    internal ImmutableArray<RunnerOperationState> Operations { get; }
    internal IReadOnlySet<Guid> OperationIds { get; }
    internal ImmutableArray<RunnerOperationState> CleanupCandidates { get; }
    internal bool HasBusyRunner { get; }

    internal static bool NeedsCleanup(RunnerOperationState operation) =>
        operation.Stage is RunnerLifecycleStage.Completed or RunnerLifecycleStage.Removing or RunnerLifecycleStage.Gone;

    internal static async Task<ActiveRunnerSnapshot> ReadAsync(IRunnerStateJournal journal, CancellationToken cancellationToken) =>
        journal is IActiveRunnerLookup lookup
            ? await lookup.ReadActiveSnapshotAsync(cancellationToken).ConfigureAwait(false)
            : new ActiveRunnerSnapshot(await journal.ReadActiveAsync(cancellationToken).ConfigureAwait(false));
}

/// <summary>Persists non-secret runner operation state for one ownership scope.</summary>
public interface IRunnerStateJournal : IAsyncDisposable
{
    RunnerOwnershipScope Scope { get; }

    Task<ImmutableArray<RunnerOperationState>> ReadAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads operations that may still own resources or unconfirmed effects.</summary>
    async Task<ImmutableArray<RunnerOperationState>> ReadActiveAsync(CancellationToken cancellationToken = default)
    {
        var operations = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return operations.Where(static operation => !IsTerminal(operation)).ToImmutableArray();
    }

    internal static bool IsTerminal(RunnerOperationState operation) =>
        operation.Stage == RunnerLifecycleStage.Gone
        || (operation.Stage == RunnerLifecycleStage.Failed && operation.ProviderResourceId is null);

    Task<RunnerOperationState?> FindAsync(Guid operationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the next operation revision. Use -1 as the expected revision when
    /// reserving a new operation.
    /// </summary>
    Task WriteAsync(
        RunnerOperationState state,
        long expectedRevision,
        CancellationToken cancellationToken = default);
}
