namespace ScaleSet.Hosting.Runtime;

/// <summary>Describes GitHub message polling for one configured scale set.</summary>
/// <param name="ScaleSetKey">The local configuration key.</param>
/// <param name="IsConnected">Whether the current listener has successfully polled and has not entered recovery or stopped.</param>
/// <param name="LastSuccessfulPollAt">The most recent successful poll, including one that returned no messages.</param>
public sealed record ScaleSetListenerHealth(string ScaleSetKey, bool IsConnected, DateTimeOffset? LastSuccessfulPollAt);

internal interface IScaleSetListenerHealthSource
{
    ScaleSetListenerHealth ListenerHealth { get; }
}
