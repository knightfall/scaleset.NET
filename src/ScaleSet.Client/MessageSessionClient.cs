using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace ScaleSet.Client;

/// <summary>Uses an initialized runner scale set session to poll and acknowledge queue messages.</summary>
/// <remarks>The caller owns this client and must call <see cref="CloseAsync"/> when the session is no longer needed.</remarks>
public sealed class MessageSessionClient : IMessageSession
{
    private const string ScaleSetPath = "/_apis/runtime/runnerscalesets";
    private readonly ScaleSetClient _client;
    private readonly long _scaleSetId;
    private readonly string _ownerName;
    private readonly object _lifecycleSync = new();
    private readonly object _refreshSync = new();
    private QueueSession _session;
    private TaskCompletionSource? _operationsDrained;
    private TaskCompletionSource? _closeCompletion;
    private RefreshFlight? _refreshFlight;
    private int _activeOperations;
    private SessionLifecycleState _lifecycleState;

    internal MessageSessionClient(
        ScaleSetClient client,
        long scaleSetId,
        string ownerName,
        RunnerScaleSetSession session)
    {
        _client = client;
        _scaleSetId = scaleSetId;
        _ownerName = ownerName;
        _session = new QueueSession(session);
    }

    /// <inheritdoc />
    public RunnerScaleSetSession Session => Volatile.Read(ref _session).Snapshot;

    /// <inheritdoc />
    public Task<RunnerScaleSetMessage?> GetMessageAsync(
        long lastMessageId,
        int maxCapacity,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCapacity);
        return ExecuteWithQueueRefreshAsync(
            (session, token) =>
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-ScaleSetMaxCapacity"] = maxCapacity.ToString(CultureInfo.InvariantCulture),
                };
                return _client.SendQueueAsync<RunnerScaleSetMessage>(
                    HttpMethod.Get,
                    session.PollUri(lastMessageId),
                    session.Snapshot.MessageQueueAccessToken!,
                    body: null,
                    headers: headers,
                    allowAccepted: true,
                    token,
                    static response => RunnerScaleSetMessageParser.ParseOwned(response));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteMessageAsync(long messageId, CancellationToken cancellationToken)
    {
        return ExecuteWithQueueRefreshAsync(
            async (session, token) =>
            {
                await _client.SendQueueAsync(
                    HttpMethod.Delete,
                    session.MessageUri(messageId),
                    session.Snapshot.MessageQueueAccessToken!,
                    body: null,
                    headers: null,
                    allowAccepted: false,
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<long>> AcquireJobsAsync(
        IReadOnlyList<long> runnerRequestIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runnerRequestIds);
        var requestIds = runnerRequestIds.ToArray();
        var body = JsonSerializer.SerializeToUtf8Bytes(requestIds);

        return ExecuteWithQueueRefreshAsync<IReadOnlyList<long>>(
            async (session, token) =>
            {
                var result = await _client.SendActionsAsync<AcquireJobsResponse>(
                    HttpMethod.Post,
                    $"{ScaleSetPath}/{_scaleSetId.ToString(CultureInfo.InvariantCulture)}/acquirejobs",
                    body,
                    query: null,
                    expectedStatus: 200,
                    token,
                    response => DeserializeResponse<AcquireJobsResponse>(response),
                    bearerTokenOverride: session.Snapshot.MessageQueueAccessToken).ConfigureAwait(false);
                return result.Value is null ? Array.Empty<long>() : Array.AsReadOnly(result.Value.ToArray());
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource completion;
        Task operationsDrained = Task.CompletedTask;
        var ownsClose = false;
        lock (_lifecycleSync)
        {
            if (_lifecycleState == SessionLifecycleState.Closed)
            {
                return;
            }

            if (_lifecycleState == SessionLifecycleState.Closing)
            {
                completion = _closeCompletion!;
            }
            else
            {
                _lifecycleState = SessionLifecycleState.Closing;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeCompletion = completion;
                if (_activeOperations != 0)
                {
                    _operationsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    operationsDrained = _operationsDrained.Task;
                }
                ownsClose = true;
            }
        }

        if (!ownsClose)
        {
            await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await operationsDrained.WaitAsync(cancellationToken).ConfigureAwait(false);
            var session = Session;
            await _client.DeleteMessageSessionCoreAsync(_scaleSetId, session.SessionId, cancellationToken).ConfigureAwait(false);

            lock (_lifecycleSync)
            {
                _lifecycleState = SessionLifecycleState.Closed;
                _closeCompletion = null;
            }

            completion.TrySetResult();
        }
        catch (OperationCanceledException exception)
        {
            ResetCloseAfterFailure(completion);
            completion.TrySetCanceled(exception.CancellationToken);
            await completion.Task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ResetCloseAfterFailure(completion);
            completion.TrySetException(exception);
            await completion.Task.ConfigureAwait(false);
        }
    }

    internal static RunnerScaleSetSession ParseAndValidateSession(byte[] response, string ownerName, ScaleSetClient client)
    {
        var json = Encoding.UTF8.GetString(TrimUtf8Bom(response)).TrimStart('\uFEFF');
        var session = ScaleSetJson.Deserialize<RunnerScaleSetSession>(json)
            ?? throw new JsonException("The message session response was empty.");
        return ValidateSession(session, ownerName, client);
    }

    private async Task<TResult> ExecuteWithQueueRefreshAsync<TResult>(
        Func<QueueSession, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        BeginOperation();
        try
        {
            var expiredSession = Volatile.Read(ref _session);
            try
            {
                return await operation(expiredSession, cancellationToken).ConfigureAwait(false);
            }
            catch (ScaleSetApiException exception) when (IsQueueUnauthorized(exception))
            {
                await RefreshSessionAsync(expiredSession.Snapshot, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return await operation(Volatile.Read(ref _session), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RefreshSessionAsync(
        RunnerScaleSetSession expiredSession,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RefreshFlight flight;
            var ownsRefresh = false;
            lock (_refreshSync)
            {
                var currentSession = Session;
                if (!ReferenceEquals(currentSession, expiredSession) ||
                    currentSession.SessionId != expiredSession.SessionId ||
                    !string.Equals(
                        currentSession.MessageQueueAccessToken,
                        expiredSession.MessageQueueAccessToken,
                        StringComparison.Ordinal))
                {
                    return;
                }

                if (_refreshFlight is not null && ReferenceEquals(_refreshFlight.Snapshot, expiredSession))
                {
                    flight = _refreshFlight;
                }
                else
                {
                    flight = new RefreshFlight(expiredSession);
                    _refreshFlight = flight;
                    ownsRefresh = true;
                }
            }

            if (ownsRefresh)
            {
                await CompleteRefreshAsync(flight, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await flight.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (
                !ownsRefresh && !cancellationToken.IsCancellationRequested &&
                flight.OwnerCanceled && flight.Completion.Task.IsCanceled)
            {
                // Another operation owned this refresh and canceled its request. Retry under this caller's token.
            }
        }
    }

    private async Task CompleteRefreshAsync(RefreshFlight flight, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        OperationCanceledException? cancellationFailure = null;
        try
        {
            var session = flight.Snapshot;
            var refreshedSession = await _client.SendActionsAsync<RunnerScaleSetSession>(
                HttpMethod.Patch,
                $"{ScaleSetPath}/{_scaleSetId.ToString(CultureInfo.InvariantCulture)}/sessions/{session.SessionId:D}",
                body: null,
                query: null,
                expectedStatus: 200,
                cancellationToken,
                response => ParseAndValidateSession(response, _ownerName, _client)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (refreshedSession.SessionId != session.SessionId)
            {
                throw new InvalidDataException("A queue token refresh returned a different message session.");
            }

            Volatile.Write(ref _session, new QueueSession(refreshedSession));
        }
        catch (OperationCanceledException exception)
        {
            cancellationFailure = exception;
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        lock (_refreshSync)
        {
            if (ReferenceEquals(_refreshFlight, flight))
            {
                _refreshFlight = null;
            }

            if (cancellationFailure is not null)
            {
                flight.OwnerCanceled = cancellationToken.IsCancellationRequested
                    && cancellationFailure.CancellationToken == cancellationToken;
                flight.Completion.TrySetCanceled(cancellationFailure.CancellationToken);
            }
            else if (failure is not null)
            {
                flight.Completion.TrySetException(failure);
            }
            else
            {
                flight.Completion.TrySetResult();
            }
        }
    }

    private void ResetCloseAfterFailure(TaskCompletionSource completion)
    {
        lock (_lifecycleSync)
        {
            if (_lifecycleState == SessionLifecycleState.Closing && ReferenceEquals(_closeCompletion, completion))
            {
                _lifecycleState = SessionLifecycleState.Open;
                _closeCompletion = null;
            }
        }
    }

    private static bool IsQueueUnauthorized(ScaleSetApiException exception) =>
        exception.StatusCode == 401 &&
        exception.DomainError == ScaleSetDomainError.MessageQueueTokenExpired;

    private void BeginOperation()
    {
        lock (_lifecycleSync)
        {
            if (_lifecycleState != SessionLifecycleState.Open)
            {
                throw new ObjectDisposedException(nameof(MessageSessionClient), "The message session is closing or closed.");
            }

            _activeOperations++;
        }
    }

    private void EndOperation()
    {
        lock (_lifecycleSync)
        {
            if (--_activeOperations == 0)
            {
                _operationsDrained?.TrySetResult();
                _operationsDrained = null;
            }
        }
    }

    private static RunnerScaleSetSession ValidateSession(
        RunnerScaleSetSession session, string fallbackOwnerName, ScaleSetClient client)
    {
        if (session.SessionId == Guid.Empty)
        {
            throw new InvalidDataException("The message session response does not contain a valid session ID.");
        }

        if (!client.TryValidateDiscoveredEndpoint(session.MessageQueueUrl, out _))
        {
            throw new InvalidDataException("The message session response does not contain a valid HTTPS queue URL.");
        }

        if (session.MessageQueueAccessToken is not { } token || !ScaleSetCredentials.IsSafeAuthenticationToken(token))
        {
            throw new InvalidDataException("The message session response does not contain a valid queue access token.");
        }

        if (string.IsNullOrWhiteSpace(session.OwnerName) && string.IsNullOrWhiteSpace(fallbackOwnerName))
        {
            throw new InvalidDataException("The message session response does not contain an owner name.");
        }

        ValidateStatistics(session.Statistics);
        if (session.RunnerScaleSet is { } scaleSet)
        {
            ValidateStatistics(scaleSet.Statistics);
            session = session with
            {
                RunnerScaleSet = scaleSet with
                {
                    Labels = scaleSet.Labels is null
                        ? null
                        : Array.AsReadOnly(scaleSet.Labels.ToArray()),
                },
            };
        }

        return session with
        {
            OwnerName = string.IsNullOrWhiteSpace(session.OwnerName) ? fallbackOwnerName : session.OwnerName,
        };
    }

    private static void ValidateStatistics(RunnerScaleSetStatistic? statistics)
    {
        if (statistics is null)
        {
            return;
        }

        if (statistics.TotalAvailableJobs < 0 ||
            statistics.TotalAcquiredJobs < 0 ||
            statistics.TotalAssignedJobs < 0 ||
            statistics.TotalRunningJobs < 0 ||
            statistics.TotalRegisteredRunners < 0 ||
            statistics.TotalBusyRunners < 0 ||
            statistics.TotalIdleRunners < 0)
        {
            throw new InvalidDataException("The message session response contains invalid negative statistics.");
        }
    }

    private static T DeserializeResponse<T>(byte[] response)
        where T : class
    {
        var json = Encoding.UTF8.GetString(TrimUtf8Bom(response)).TrimStart('\uFEFF');
        return ScaleSetJson.Deserialize<T>(json)
            ?? throw new JsonException("The Actions service response was empty.");
    }

    private static ReadOnlySpan<byte> TrimUtf8Bom(ReadOnlySpan<byte> response) =>
        response.Length >= 3 && response[0] == 0xEF && response[1] == 0xBB && response[2] == 0xBF
            ? response[3..]
            : response;

    /// <summary>Publishes the address and token together, including when a refresh moves the queue.</summary>
    private sealed class QueueSession
    {
        private readonly Uri _queueUri;
        private readonly string _cursorPrefix;
        private readonly string _messagePrefix;

        internal QueueSession(RunnerScaleSetSession snapshot)
        {
            Snapshot = snapshot;
            _queueUri = new Uri(snapshot.MessageQueueUrl!, UriKind.Absolute);
            string path = _queueUri.GetLeftPart(UriPartial.Path);
            _messagePrefix = path.TrimEnd('/') + "/";

            var retained = _queueUri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(static parameter => !string.Equals(
                    WebUtility.UrlDecode(parameter.Split('=', 2)[0]), "lastMessageId", StringComparison.Ordinal));
            string query = string.Join('&', retained);
            _cursorPrefix = query.Length == 0 ? $"{path}?lastMessageId=" : $"{path}?{query}&lastMessageId=";
        }

        internal RunnerScaleSetSession Snapshot { get; }

        internal Uri PollUri(long lastMessageId) => lastMessageId > 0
            ? new Uri(_cursorPrefix + lastMessageId.ToString(CultureInfo.InvariantCulture), UriKind.Absolute)
            : _queueUri;

        internal Uri MessageUri(long messageId) =>
            new(_messagePrefix + messageId.ToString(CultureInfo.InvariantCulture) + _queueUri.Query, UriKind.Absolute);
    }

    private enum SessionLifecycleState
    {
        Open = 0,
        Closing = 1,
        Closed = 2,
    }

    private sealed class RefreshFlight(RunnerScaleSetSession snapshot)
    {
        public bool OwnerCanceled { get; set; }
        internal RunnerScaleSetSession Snapshot { get; } = snapshot;

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
