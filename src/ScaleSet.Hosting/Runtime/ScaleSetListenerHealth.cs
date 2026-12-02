namespace ScaleSet.Hosting.Runtime;

/// <summary>Describes GitHub message polling for one configured scale set.</summary>
/// <param name="ScaleSetKey">The local configuration key.</param>
/// <param name="IsConnected">Whether the current listener has successfully polled and has not entered recovery or stopped.</param>
/// <param name="LastSuccessfulPollAt">The most recent successful poll, including one that returned no messages.</param>
public sealed record ScaleSetListenerHealth(string ScaleSetKey, bool IsConnected, DateTimeOffset? LastSuccessfulPollAt);

/// <summary>Allows a custom scale-set runtime to supply listener health to the autoscaler service.</summary>
public interface IScaleSetListenerHealthSource
{
    /// <summary>Gets a thread-safe snapshot for the runtime's local scale-set key.</summary>
    ScaleSetListenerHealth ListenerHealth { get; }
}
