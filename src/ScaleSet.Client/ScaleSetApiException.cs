namespace ScaleSet.Client;

/// <summary>An error category returned by the GitHub Actions scale set service.</summary>
public enum ScaleSetDomainError
{
    /// <summary>Runner already exists.</summary>
    AgentExists = 0,

    /// <summary>Runner was not found.</summary>
    AgentNotFound = 1,

    /// <summary>Runner has a job that is still running.</summary>
    JobStillRunning = 2,

    /// <summary>Message queue access token has expired.</summary>
    MessageQueueTokenExpired = 3,
}

/// <summary>An HTTP or domain error returned while using the ScaleSet client.</summary>
public class ScaleSetApiException : Exception
{
    /// <summary>Creates an exception with a default message.</summary>
    public ScaleSetApiException()
        : this("ScaleSet API request failed")
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    /// <param name="message">Human-readable error message.</param>
    public ScaleSetApiException(string message)
        : this(message, statusCode: null, domainError: null, innerException: null)
    {
    }

    /// <summary>Creates an exception with a message and underlying exception.</summary>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="innerException">Underlying exception.</param>
    public ScaleSetApiException(string message, Exception innerException)
        : this(message, statusCode: null, domainError: null, innerException: innerException)
    {
    }

    /// <summary>Creates an exception with independent HTTP status and domain classifications.</summary>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="statusCode">HTTP status code, when a response was received.</param>
    /// <param name="domainError">Scale set service error classification, when known.</param>
    /// <param name="innerException">Underlying exception, when available.</param>
    /// <param name="method">HTTP method associated with the failure.</param>
    /// <param name="safeUri">Redacted URI associated with the failure.</param>
    /// <param name="activityId">Actions activity correlation identifier.</param>
    /// <param name="githubRequestId">GitHub request correlation identifier.</param>
    /// <param name="bodyPreview">Bounded, redacted preview of the response body.</param>
    /// <param name="response">Optional in-memory snapshot of the HTTP response.</param>
    public ScaleSetApiException(
        string message,
        int? statusCode,
        ScaleSetDomainError? domainError = null,
        Exception? innerException = null,
        string? method = null,
        string? safeUri = null,
        string? activityId = null,
        string? githubRequestId = null,
        string? bodyPreview = null,
        ScaleSetResponseSnapshot? response = null)
        : base(message, innerException)
    {
        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "HTTP status codes must be between 100 and 599.");
        }

        StatusCode = statusCode;
        DomainError = domainError;
        Method = method;
        SafeUri = safeUri;
        ActivityId = activityId;
        GitHubRequestId = githubRequestId;
        BodyPreview = bodyPreview;
        Response = response;
    }

    /// <summary>HTTP status code, or <see langword="null"/> when no response was received.</summary>
    public int? StatusCode { get; }

    /// <summary>Whether the request failed because of a temporary transport or response-read failure.</summary>
    /// <remarks>Caller cancellation and certificate failures are excluded. Request replay safety depends on the operation.</remarks>
    public bool IsTransientTransportFailure { get; internal init; }

    /// <summary>Recognized domain classification, or <see langword="null"/> when none was identified.</summary>
    public ScaleSetDomainError? DomainError { get; }

    /// <summary>HTTP method associated with the request failure.</summary>
    public string? Method { get; }

    /// <summary>Request URI with userinfo, query, and fragment removed; queue request paths and known secret values are redacted.</summary>
    public string? SafeUri { get; }

    /// <summary>Actions activity correlation identifier, when supplied.</summary>
    public string? ActivityId { get; }

    /// <summary>GitHub request correlation identifier, when supplied.</summary>
    public string? GitHubRequestId { get; }

    /// <summary>Bounded, redacted preview of the response body, when available.</summary>
    /// <remarks>
    /// When decoding a successful response fails, the client omits the preview for bodies over 64 KiB.
    /// Treat any raw bytes retained in <see cref="Response"/> as sensitive.
    /// </remarks>
    public string? BodyPreview { get; }

    /// <summary>Inspectable snapshot of the final HTTP response, or <see langword="null"/> if no response was received.</summary>
    public ScaleSetResponseSnapshot? Response { get; }
}
