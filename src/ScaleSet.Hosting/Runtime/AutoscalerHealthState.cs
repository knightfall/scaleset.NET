namespace ScaleSet.Hosting.Runtime;

/// <summary>Tracks whether startup ownership and provider reconciliation have completed.</summary>
public sealed class AutoscalerHealthState
{
    private int _ready;
    private int _failed;
    private int _stopping;
    private (string Key, IScaleSetListenerHealthSource? Source)[] _listeners = [];

    /// <summary>Gets whether the worker has not faulted.</summary>
    public bool IsLive => Volatile.Read(ref _failed) == 0;

    /// <summary>Gets whether all configured scale sets completed initial reconciliation.</summary>
    public bool IsReady => Volatile.Read(ref _ready) == 1 && Volatile.Read(ref _stopping) == 0 && IsLive;

    /// <summary>Returns the latest listener connectivity and successful poll time for each tracked scale set.</summary>
    /// <remarks>The service reports disconnected when a runtime is still starting or supplies no health source.</remarks>
    public IReadOnlyList<ScaleSetListenerHealth> GetListenerHealth() => Volatile.Read(ref _listeners)
        .Select(static listener => listener.Source?.ListenerHealth
            ?? new ScaleSetListenerHealth(listener.Key, IsConnected: false, LastSuccessfulPollAt: null))
        .ToArray();

    internal void InitializeListeners(IEnumerable<string> keys) => Volatile.Write(ref _listeners,
        keys.Select(static key => (key, (IScaleSetListenerHealthSource?)null)).ToArray());

    internal void TrackListeners(IEnumerable<IScaleSetRuntime> runtimes) => Volatile.Write(ref _listeners,
        runtimes.Select(static runtime => (runtime.ScaleSetKey, runtime as IScaleSetListenerHealthSource)).ToArray());

    /// <summary>Marks the process ready after every runtime has initialized successfully.</summary>
    public void MarkReady() => Interlocked.Exchange(ref _ready, 1);

    /// <summary>Marks the process not ready during startup, failure, or shutdown.</summary>
    public void MarkNotReady() => Interlocked.Exchange(ref _ready, 0);

    /// <summary>Marks the process failed so liveness checks can report the worker fault.</summary>
    public void MarkFailed()
    {
        MarkNotReady();
        Interlocked.Exchange(ref _failed, 1);
    }

    /// <summary>Marks normal host shutdown so readiness stops succeeding during the drain.</summary>
    public void MarkStopping()
    {
        Interlocked.Exchange(ref _stopping, 1);
        MarkNotReady();
    }
}
