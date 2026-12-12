using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScaleSet.Client;

/// <summary>Names consumers can use to subscribe to this library's traces and metrics.</summary>
public static class ScaleSetClientTelemetry
{
    /// <summary>Activity source name for client HTTP requests.</summary>
    public const string ActivitySourceName = "ScaleSet.Client";

    /// <summary>Meter name for client HTTP requests.</summary>
    public const string MeterName = "ScaleSet.Client";
}

internal static partial class ScaleSetClientDiagnostics
{
    internal const int MaximumErrorBodyBytes = 65536;
    private const int MaximumPreviewCharacters = 1024;
    private const int MaximumCorrelationCharacters = 128;
    private static readonly long MaxRetryAfterSeconds = TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond;
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    internal static readonly ActivitySource ActivitySource = new(ScaleSetClientTelemetry.ActivitySourceName);
    internal static readonly Meter Meter = new(ScaleSetClientTelemetry.MeterName);
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>(
        "scaleset.client.requests",
        unit: "{request}",
        description: "HTTP requests sent by ScaleSet.Client.");
    private static readonly Counter<long> Retries = Meter.CreateCounter<long>(
        "scaleset.client.retries",
        unit: "{retry}",
        description: "Bounded HTTP retries performed by ScaleSet.Client.");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "scaleset.client.request.duration",
        unit: "s",
        description: "Duration of ScaleSet.Client HTTP attempts.");

    internal static Activity? StartActivity(HttpMethod method, Uri uri, string dependency)
    {
        var activity = ActivitySource.StartActivity("scaleset.client.request", ActivityKind.Internal);
        activity?.SetTag("http.request.method", NormalizeMethod(method.Method));
        activity?.SetTag("server.address", uri.Host);
        activity?.SetTag("url.scheme", uri.Scheme);
        activity?.SetTag("scaleset.dependency", NormalizeDependency(dependency));
        return activity;
    }

    internal static void RecordAttempt(
        string dependency,
        string method,
        int? statusCode,
        double durationSeconds)
    {
        var statusClass = statusCode switch
        {
            null => "none",
            < 300 => "2xx",
            < 400 => "3xx",
            < 500 => "4xx",
            _ => "5xx",
        };
        var tags = new TagList
        {
            { "dependency", NormalizeDependency(dependency) },
            { "method", NormalizeMethod(method) },
            { "status_class", statusClass },
        };
        Requests.Add(1, tags);
        Duration.Record(durationSeconds, tags);
    }

    internal static void RecordRetry(string dependency, string method, string retryKind)
    {
        string normalizedKind = retryKind switch
        {
            "discovery-auth" => "discovery-auth",
            "installation-auth" => "installation-auth",
            "rate-limit" => "rate-limit",
            _ => "transient",
        };
        TagList tags = new()
        {
            { "dependency", NormalizeDependency(dependency) },
            { "method", NormalizeMethod(method) },
            { "retry_kind", normalizedKind },
        };
        Retries.Add(1, tags);
    }

    private static string NormalizeDependency(string dependency) => dependency switch
    {
        "github" => "github",
        "actions" => "actions",
        "queue" => "queue",
        _ => "other",
    };

    private static string NormalizeMethod(string method) => method.ToUpperInvariant() switch
    {
        "GET" => "GET",
        "HEAD" => "HEAD",
        "POST" => "POST",
        "PUT" => "PUT",
        "PATCH" => "PATCH",
        "DELETE" => "DELETE",
        _ => "OTHER",
    };

    internal static async ValueTask<ResponseBodyReadResult> ReadResponseBytesAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken callerToken,
        CancellationToken maxElapsedToken,
        CancellationToken deadlineToken,
        CancellationToken attemptLinkedToken)
    {
        if (response.Content is null)
        {
            return ResponseBodyReadResult.Empty;
        }

        // Accumulate full blocks without copying earlier data as the body grows.
        // Only the final, exact-length snapshot leaves this method.
        const int readSize = 8192;
        const int maximumBlockSize = 64 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(readSize);
        List<byte[]>? fullBlocks = null;
        int offset = 0;
        int totalRead = 0;
        bool truncated = false;

        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(attemptLinkedToken).ConfigureAwait(false);
            while (true)
            {
                // Probe one extra byte even for a missing or inaccurate Content-Length.
                long remainingWithProbe = (long)maxBytes - totalRead + 1;
                if (offset == buffer.Length)
                {
                    int nextSize = (int)Math.Min(remainingWithProbe, Math.Min(2L * buffer.Length, maximumBlockSize));
                    var next = ArrayPool<byte>.Shared.Rent(nextSize);
                    (fullBlocks ??= []).Add(buffer);
                    buffer = next;
                    offset = 0;
                }

                int requested = (int)Math.Min(remainingWithProbe, Math.Min(buffer.Length - offset, readSize));
                int read = await stream.ReadAsync(buffer.AsMemory(offset, requested), attemptLinkedToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > maxBytes - totalRead)
                {
                    totalRead = maxBytes;
                    truncated = true;
                    break;
                }

                offset += read;
                totalRead += read;
            }

            return new ResponseBodyReadResult(CopyBody(), truncated, IsIncomplete: false, ResponseBodyReadFailure.None);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The ScaleSet response read was canceled by the caller.", callerToken);
        }
        catch (OperationCanceledException) when (deadlineToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The ScaleSet response read exceeded the configured deadline.", deadlineToken);
        }
        catch (OperationCanceledException) when (maxElapsedToken.IsCancellationRequested)
        {
            return new ResponseBodyReadResult(CopyBody(), Truncated: false, IsIncomplete: true, ResponseBodyReadFailure.MaxElapsed);
        }
        catch (OperationCanceledException)
        {
            return new ResponseBodyReadResult(CopyBody(), Truncated: false, IsIncomplete: true, ResponseBodyReadFailure.AttemptTimedOut);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new ResponseBodyReadResult(CopyBody(), Truncated: false, IsIncomplete: true, ResponseBodyReadFailure.ReadError);
        }
        finally
        {
            if (fullBlocks is not null)
            {
                foreach (var block in fullBlocks)
                {
                    ArrayPool<byte>.Shared.Return(block, clearArray: true);
                }
            }

            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        byte[] CopyBody()
        {
            if (fullBlocks is null)
            {
                return buffer.AsSpan(0, totalRead).ToArray();
            }

            byte[] body = new byte[totalRead];
            int written = 0;
            foreach (var block in fullBlocks)
            {
                block.CopyTo(body, written);
                written += block.Length;
            }

            buffer.AsSpan(0, totalRead - written).CopyTo(body.AsSpan(written));
            return body;
        }
    }

    internal static ReadOnlySpan<byte> TrimUtf8Bom(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes[3..]
            : bytes;

    internal static RateLimitClassification? TryClassifyRateLimit(
        HttpResponseMessage response,
        ReadOnlySpan<byte> rawBody,
        bool isBodyIncomplete,
        DateTimeOffset now)
    {
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden))
        {
            return null;
        }

        bool primary = TryGetFirstNonEmptyHeader(response, "X-RateLimit-Remaining", out string? remaining) &&
            string.Equals(remaining, "0", StringComparison.Ordinal);
        bool hasRetryAfterHeader = TryGetFirstNonEmptyHeader(response, "Retry-After", out _);
        string? message = isBodyIncomplete ? null : ExtractRateLimitMessage(response, rawBody);
        bool secondary = !string.IsNullOrEmpty(message) && SecondaryRateLimitRegex().IsMatch(message);

        if (response.StatusCode == HttpStatusCode.Forbidden && !primary && !secondary && !hasRetryAfterHeader)
        {
            return null;
        }

        ScaleSetRateLimitKind kind = primary && !secondary
            ? ScaleSetRateLimitKind.Primary
            : ScaleSetRateLimitKind.Secondary;

        TimeSpan? retryAfterHeaderDelay = ParseRetryAfter(response, now);
        DateTimeOffset? reset = ParseRateLimitReset(response);
        TimeSpan effectiveRetryAfter = retryAfterHeaderDelay ??
            (kind == ScaleSetRateLimitKind.Primary && reset is { } resetAt && resetAt >= now
                ? resetAt - now
                : TimeSpan.Zero);

        return new RateLimitClassification(
            kind,
            (int)response.StatusCode,
            effectiveRetryAfter,
            retryAfterHeaderDelay,
            reset);
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (!TryGetFirstNonEmptyHeader(response, "Retry-After", out string? trimmed))
        {
            return null;
        }

        if (IsAsciiSignedInteger(trimmed))
        {
            if (!long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long seconds) ||
                seconds < 0 ||
                seconds > MaxRetryAfterSeconds)
            {
                return null;
            }

            return TimeSpan.FromSeconds(seconds);
        }

        if (!RetryConditionHeaderValue.TryParse(trimmed, out RetryConditionHeaderValue? retryAfter) ||
            retryAfter?.Date is not DateTimeOffset date)
        {
            return null;
        }

        TimeSpan wait = date - now;
        return wait < TimeSpan.Zero ? null : wait;
    }

    internal static DateTimeOffset? ParseRateLimitReset(HttpResponseMessage response)
    {
        if (!TryGetFirstNonEmptyHeader(response, "X-RateLimit-Reset", out string? trimmed))
        {
            return null;
        }

        if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) ||
            seconds <= 0 ||
            seconds < MinUnixSeconds ||
            seconds > MaxUnixSeconds)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static bool TryGetFirstNonEmptyHeader(
        HttpResponseMessage response,
        string name,
        out string value)
    {
        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            foreach (string candidate in values)
            {
                string trimmed = candidate.Trim();
                if (trimmed.Length > 0)
                {
                    value = trimmed;
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool IsAsciiSignedInteger(string value)
    {
        int start = value.Length > 0 && value[0] is '+' or '-' ? 1 : 0;
        if (start == value.Length)
        {
            return false;
        }

        for (int index = start; index < value.Length; index++)
        {
            if (!char.IsAsciiDigit(value[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ExtractRateLimitMessage(HttpResponseMessage response, ReadOnlySpan<byte> rawBody)
    {
        if (rawBody.IsEmpty)
        {
            return null;
        }

        ReadOnlySpan<byte> trimmed = TrimUtf8Bom(rawBody);
        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed.ToArray());
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("message", out JsonElement messageElement) &&
                messageElement.ValueKind == JsonValueKind.String)
            {
                return messageElement.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON text/plain bodies are checked below.
        }

        if (response.Content?.Headers.ContentType?.MediaType?.Contains("text/plain", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Encoding.UTF8.GetString(trimmed);
        }

        return null;
    }

    internal static string? CreateBodyPreview(
        ReadOnlySpan<byte> body,
        bool truncated,
        IReadOnlyCollection<string>? knownSecrets = null)
    {
        // A malformed 2xx response can be much larger than a captured HTTP error.
        // Omit its preview rather than redacting an incomplete JSON fragment.
        if ((body.IsEmpty && !truncated) || body.Length > MaximumErrorBodyBytes)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(body);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        string sanitized;
        try
        {
            using var document = JsonDocument.Parse(text);
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                WriteRedactedJson(document.RootElement, writer);
            }

            sanitized = Encoding.UTF8.GetString(output.ToArray());
        }
        catch (JsonException)
        {
            sanitized = text;
        }

        sanitized = RedactFreeText(sanitized, knownSecrets);
        if (truncated)
        {
            sanitized += " …[truncated]";
        }

        if (sanitized.Length > MaximumPreviewCharacters)
        {
            sanitized = sanitized[..(MaximumPreviewCharacters - 1)] + "…";
        }

        return sanitized;
    }

    internal static ScaleSetDomainError? ParseDomainError(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("typeName", out var typeName) ||
                typeName.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var exceptionName = typeName.GetString();
            if (exceptionName?.Contains("AgentExistsException", StringComparison.Ordinal) == true)
            {
                return ScaleSetDomainError.AgentExists;
            }

            if (exceptionName?.Contains("AgentNotFoundException", StringComparison.Ordinal) == true)
            {
                return ScaleSetDomainError.AgentNotFound;
            }

            if (exceptionName?.Contains("JobStillRunningException", StringComparison.Ordinal) == true)
            {
                return ScaleSetDomainError.JobStillRunning;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    internal static string CorrelationHeader(
        HttpResponseMessage response,
        string name,
        IReadOnlyCollection<string>? knownSecrets = null)
    {
        if (!response.Headers.TryGetValues(name, out var values))
        {
            return string.Empty;
        }

        var value = values.FirstOrDefault() ?? string.Empty;
        var sanitized = RedactFreeText(
            string.Concat(value.Where(character => !char.IsControl(character))),
            knownSecrets);
        return sanitized[..Math.Min(MaximumCorrelationCharacters, sanitized.Length)];
    }

    internal static Uri CreateSafeUri(
        Uri uri,
        IReadOnlyCollection<string>? knownSecrets = null,
        bool redactPath = false)
    {
        var safe = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        if (redactPath)
        {
            safe.Path = "/";
        }

        if (redactPath || knownSecrets is null || knownSecrets.Count == 0)
        {
            return safe.Uri;
        }

        string path = safe.Uri.AbsolutePath;
        foreach (string secret in knownSecrets.Where(static secret => secret.Length > 0))
        {
            if (path.Contains(secret, StringComparison.Ordinal) ||
                path.Contains(Uri.EscapeDataString(secret), StringComparison.OrdinalIgnoreCase) ||
                Uri.UnescapeDataString(path).Contains(secret, StringComparison.Ordinal))
            {
                safe.Path = "/";
                break;
            }
        }

        return safe.Uri;
    }

    private static void WriteRedactedJson(JsonElement value, Utf8JsonWriter writer)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSensitiveProperty(property.Name))
                    {
                        writer.WriteStringValue("[REDACTED]");
                    }
                    else
                    {
                        WriteRedactedJson(property.Value, writer);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    WriteRedactedJson(item, writer);
                }

                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static bool IsSensitiveProperty(string propertyName)
    {
        var normalized = string.Concat(propertyName.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return normalized.Contains("token", StringComparison.Ordinal) ||
            normalized.Contains("secret", StringComparison.Ordinal) ||
            normalized.Contains("password", StringComparison.Ordinal) ||
            normalized.Contains("authorization", StringComparison.Ordinal) ||
            normalized.Contains("privatekey", StringComparison.Ordinal) ||
            normalized.Contains("encodedjitconfig", StringComparison.Ordinal) ||
            normalized.Contains("url", StringComparison.Ordinal) ||
            normalized.Contains("uri", StringComparison.Ordinal);
    }

    private static string RedactFreeText(string text, IReadOnlyCollection<string>? knownSecrets = null)
    {
        if (knownSecrets is not null)
        {
            foreach (var secret in knownSecrets)
            {
                if (secret.Length == 0)
                {
                    continue;
                }

                text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                var escaped = Uri.EscapeDataString(secret);
                if (!string.Equals(escaped, secret, StringComparison.Ordinal))
                {
                    text = text.Replace(escaped, "[REDACTED]", StringComparison.Ordinal);
                }
            }
        }

        text = PemPrivateKey.Replace(text, "[REDACTED-PRIVATE-KEY]");
        text = HttpUrl.Replace(text, "[REDACTED-URL]");
        text = BearerCredential.Replace(text, "$1 [REDACTED]");
        text = CompactJwt.Replace(text, "[REDACTED-JWT]");
        text = GitHubToken.Replace(text, "[REDACTED]");
        text = NamedSecret.Replace(text, "$1[REDACTED]");
        return text;
    }

    private const RegexOptions RedactionOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private static readonly Regex BearerCredential = new(@"(?i)\b(Bearer|Basic|RemoteAuth)\s+[A-Za-z0-9._~+/-]+=*", RedactionOptions);
    private static readonly Regex CompactJwt = new(@"\beyJ[A-Za-z0-9_-]*\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*", RedactionOptions);
    private static readonly Regex GitHubToken = new(@"(?i)\b(?:gh[porsu]_|github_pat_)[A-Za-z0-9_]+", RedactionOptions);
    private static readonly Regex PemPrivateKey = new(
        """(?is)-----BEGIN [A-Z0-9 -]*PRIVATE KEY-----.*?(?:-----END [A-Z0-9 -]*PRIVATE KEY-----|\z)""", RedactionOptions);
    private static readonly Regex HttpUrl = new("""(?i)\bhttps?://[^\s"'<>]+""", RedactionOptions);
    private static readonly Regex NamedSecret = new(
        """(?i)(["']?\b(?:access[_-]?token|messagequeueaccesstoken|admin[_-]?token|token|secret|password|authorization|private[_-]?key|encodedjitconfig)\b["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*(?:"|\z)|'(?:\\.|[^'\\])*(?:'|\z)|[^,;\s}]+)""",
        RedactionOptions);

    [GeneratedRegex(@"(?i)\bsecondary rate\b")]
    private static partial Regex SecondaryRateLimitRegex();

    internal enum ResponseBodyReadFailure
    {
        None = 0,
        MaxElapsed = 1,
        AttemptTimedOut = 2,
        ReadError = 3,
    }

    internal readonly record struct ResponseBodyReadResult(
        byte[] RawBytes,
        bool Truncated,
        bool IsIncomplete,
        ResponseBodyReadFailure Failure)
    {
        internal static ResponseBodyReadResult Empty => new([], false, false, ResponseBodyReadFailure.None);
    }

    internal sealed record RateLimitClassification(
        ScaleSetRateLimitKind Kind,
        int StatusCode,
        TimeSpan RetryAfter,
        TimeSpan? RetryAfterHeaderDelay,
        DateTimeOffset? Reset);
}
