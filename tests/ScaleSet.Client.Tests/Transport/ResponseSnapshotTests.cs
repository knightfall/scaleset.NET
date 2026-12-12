using System.Net;
using System.Text;
using ScaleSet.Client;
using Xunit;

namespace ScaleSet.Client.Tests.Transport;

public sealed class ResponseSnapshotTests
{
    private static readonly GitHubTarget Target = GitHubTarget.Parse("https://github.com/example-org/example-repo");

    [Theory]
    [InlineData(8191, false)]
    [InlineData(8192, false)]
    [InlineData(8193, true)]
    public async Task ResponseReaderProbesPastTheLimitAndKeepsAnOwnedPrefix(int length, bool truncated)
    {
        const int limit = 8192;
        var token = TestContext.Current.CancellationToken;
        byte[] payload = Enumerable.Repeat((byte)42, length).ToArray();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        // The declared length is only a hint, including when it understates the bytes on the wire.
        response.Content.Headers.ContentLength = 3;
        var read = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, limit, token, default, default, token);
        Assert.Equal(truncated, read.Truncated);
        Assert.False(read.IsIncomplete);
        Assert.Equal(ScaleSetClientDiagnostics.ResponseBodyReadFailure.None, read.Failure);
        Assert.Equal(payload[..Math.Min(limit, length)], read.RawBytes);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(122_880, 122_880)]
    [InlineData(130_000, 122_880)]
    [InlineData(173_963, 173_960)]
    [InlineData(173_963, int.MaxValue)]
    public async Task FragmentedBodyPreservesBlockOrderAndStopsAfterOneProbeByte(int length, int limit)
    {
        var token = TestContext.Current.CancellationToken;
        byte[] payload = new byte[length];
        new Random(741).NextBytes(payload);
        await using var stream = new FragmentedStream(payload);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        var read = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, limit, token, default, default, token);

        Assert.Equal(length > limit, read.Truncated);
        Assert.False(read.IsIncomplete);
        Assert.Equal(length > limit ? limit + 1 : length, stream.BytesRead);
        Assert.Equal(payload[..Math.Min(limit, length)], read.RawBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedBodyRetainsOnlyConfirmedBytesAcrossBlocks(bool timedOut)
    {
        var token = TestContext.Current.CancellationToken;
        byte[] payload = new byte[143_021];
        new Random(173).NextBytes(payload);
        Exception failure = timedOut ? new OperationCanceledException() : new IOException();
        await using var stream = new FragmentedStream(payload, failure);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        var read = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, int.MaxValue, token, default, default, token);

        Assert.True(read.IsIncomplete);
        Assert.False(read.Truncated);
        Assert.Equal(timedOut
            ? ScaleSetClientDiagnostics.ResponseBodyReadFailure.AttemptTimedOut
            : ScaleSetClientDiagnostics.ResponseBodyReadFailure.ReadError, read.Failure);
        Assert.Equal(payload, read.RawBytes);
    }

    [Fact]
    public async Task ResponseReaderDoesNotAliasTheSourceOrReusePublishedBytes()
    {
        const int length = 173_963;
        var token = TestContext.Current.CancellationToken;
        byte[] payload = Enumerable.Repeat((byte)42, length).ToArray();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        var first = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, length, token, default, default, token);
        Array.Fill(payload, (byte)25);
        using var next = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        next.Content.Headers.ContentLength = long.MaxValue;
        var second = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(next, length + 1, token, default, default, token);

        Assert.False(first.Truncated);
        Assert.False(second.Truncated);
        Assert.Equal(length, first.RawBytes.Length);
        Assert.False(first.RawBytes.AsSpan().ContainsAnyExcept((byte)42));
        Assert.Equal(payload, second.RawBytes);
    }

    [Fact]
    public async Task NoContentSuccessDoesNotReadAResponseBody()
    {
        using HttpClient http = new(CreateConnectedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)
        {
            Content = new StreamContent(new PartialReadStream([1])),
        })));
        using ScaleSetClient client = CreateClient(http);
        await client.DeleteScaleSetAsync(1, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    public async Task DecodeFailureBoundsPreviewWorkAndPreservesDomainAndOwnedSnapshot(int length, bool expectPreview)
    {
        const string prefix = "{\"typeName\":\"AgentNotFoundException\",\"id\":\"invalid\",\"token\":\"sensitive-";
        const string suffix = "\"}";
        string body = prefix + new string('a', length - prefix.Length - suffix.Length) + suffix;
        using HttpClient http = new(CreateConnectedHandler((_, _) =>
            Task.FromResult(TestResponses.Json(HttpStatusCode.OK, body))));
        using ScaleSetClient client = CreateClient(http);
        var error = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => client.GetScaleSetAsync(1, TestContext.Current.CancellationToken));
        if (expectPreview)
        {
            Assert.Contains("AgentNotFoundException", error.BodyPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive-", error.BodyPreview, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error.BodyPreview);
        }

        Assert.Equal(ScaleSetDomainError.AgentNotFound, error.DomainError);
        Assert.NotNull(error.Response);
        Assert.False(error.Response.IsBodyTruncated);
        Assert.Equal(body, Encoding.UTF8.GetString(error.Response.Body.Span));
    }

    [Fact]
    public async Task HttpErrorResponsePopulatesSnapshotWithStatusHeadersAndBoundedBody()
    {
        using HttpClient httpClient = new(CreateConnectedHandler((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Bad Request",
                Content = new StringContent("{\"message\":\"invalid scale set\"}", Encoding.UTF8, "application/json"),
            };
            response.Headers.TryAddWithoutValidation("X-GitHub-Request-Id", "req-999");
            response.Headers.TryAddWithoutValidation("ActivityId", "act-111");
            return Task.FromResult(response);
        }));
        using ScaleSetClient client = CreateClient(httpClient);

        ScaleSetApiException exception = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => client.GetScaleSetAsync(1, TestContext.Current.CancellationToken));

        Assert.NotNull(exception.Response);
        Assert.Equal(400, exception.Response.StatusCode);
        Assert.Equal("Bad Request", exception.Response.ReasonPhrase);
        Assert.Equal("req-999", exception.Response.GetHeaderValue("x-github-request-id"));
        Assert.Equal("act-111", exception.Response.GetHeaderValue("ACTIVITYID"));
        Assert.Contains("application/json", exception.Response.GetHeaderValue("Content-Type"), StringComparison.Ordinal);
        Assert.False(exception.Response.IsBodyIncomplete);
        Assert.False(exception.Response.IsBodyTruncated);
        Assert.Equal("{\"message\":\"invalid scale set\"}", Encoding.UTF8.GetString(exception.Response.Body.Span));

        string oversized = new('a', 70_000);
        using HttpClient truncatedHttp = new(CreateConnectedHandler((_, _) =>
            Task.FromResult(TestResponses.Json(HttpStatusCode.BadRequest, oversized))));
        using ScaleSetClient truncatedClient = CreateClient(truncatedHttp);

        ScaleSetApiException truncatedEx = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => truncatedClient.GetScaleSetAsync(1, TestContext.Current.CancellationToken));
        Assert.NotNull(truncatedEx.Response);
        Assert.True(truncatedEx.Response.IsBodyTruncated);
        Assert.Equal(65536, truncatedEx.Response.Body.Length);
    }

    [Fact]
    public async Task DecodeFailureOnSuccessResponsePreservesUtf8BomInSnapshotWithSecretFreeToString()
    {
        const string secretValue = "sensitive-jit-or-token-sentinel";
        byte[] rawPayload = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes($"{{\"token\":\"{secretValue}\"}} {{trailing}}")];
        using HttpClient httpClient = new(CreateConnectedHandler((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(rawPayload),
            };
            response.Headers.TryAddWithoutValidation("X-Custom-Header", "header-secret-value");
            return Task.FromResult(response);
        }));
        using ScaleSetClient client = CreateClient(httpClient);

        ScaleSetApiException exception = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => client.GetScaleSetAsync(15, TestContext.Current.CancellationToken));

        Assert.Equal(200, exception.StatusCode);
        Assert.Null(exception.InnerException);
        Assert.NotNull(exception.Response);
        Assert.Equal(rawPayload, exception.Response.Body.ToArray());
        Assert.False(exception.Response.IsBodyIncomplete);
        Assert.DoesNotContain(secretValue, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretValue, exception.Response.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("header-secret-value", exception.Response.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransportFailureBeforeResponseLeavesSnapshotNull()
    {
        using HttpClient httpClient = new(CreateConnectedHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("dns failure"))));
        using ScaleSetClient client = CreateClient(httpClient);

        ScaleSetApiException exception = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => client.GetScaleSetAsync(1, TestContext.Current.CancellationToken));

        Assert.Null(exception.StatusCode);
        Assert.Null(exception.Response);
    }

    [Fact]
    public async Task PartialBodyReadFailurePopulatesSnapshotWithIncompleteFlagAndReceivedBytes()
    {
        byte[] prefix = Encoding.UTF8.GetBytes("{\"partial\":\"secret-token-value");
        using HttpClient httpClient = new(CreateConnectedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StreamContent(new PartialReadStream(prefix)),
        })));
        using ScaleSetClient client = CreateClient(httpClient);

        ScaleSetApiException exception = await Assert.ThrowsAsync<ScaleSetApiException>(
            () => client.GetScaleSetAsync(1, TestContext.Current.CancellationToken));

        Assert.Equal(502, exception.StatusCode);
        Assert.NotNull(exception.Response);
        Assert.True(exception.Response.IsBodyIncomplete);
        Assert.Equal(prefix, exception.Response.Body.ToArray());
        Assert.DoesNotContain("secret-token-value", exception.BodyPreview ?? string.Empty, StringComparison.Ordinal);
    }

    private static ScaleSetClient CreateClient(HttpClient httpClient) =>
        new(
            Target,
            ScaleSetCredentials.FromPersonalAccessToken("synthetic-pat"),
            new ScaleSetClientOptions { MaxReadOnlyRetries = 0 },
            httpClient);

    private static RecordingHttpMessageHandler CreateConnectedHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> actionsHandler) =>
        TestResponses.CreateConnectedHandler(DateTimeOffset.UtcNow.AddMinutes(10), actionsHandler);

    private sealed class FragmentedStream(byte[] payload, Exception? failure = null) : MemoryStream(payload, writable: false)
    {
        public override bool CanSeek => false;

        internal int BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesRead == Length && failure is not null)
            {
                // A failed read can dirty the destination without confirming any bytes.
                buffer.Span.Fill(0xFF);
                throw failure;
            }

            int read = Read(buffer.Span[..Math.Min(997, buffer.Length)]);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }
}
