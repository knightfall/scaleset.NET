using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using ScaleSet.Client;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--check"])
{
    await ResponseChecks.RunAsync();
    return;
}

var handler = new Stub();
using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
using var client = new ScaleSetClient(GitHubTarget.Parse("https://github.com/example/repo"), ScaleSetCredentials.FromPersonalAccessToken("fake-pat"), httpClient: http);
var queue = new MessageSessionClient(client, 7, "demo", new RunnerScaleSetSession
{
    SessionId = Guid.NewGuid(),
    MessageQueueAccessToken = "demo-token",
    MessageQueueUrl = "https://queue.example.com/queue?sig=demo"
});
Measure("GET 202 before first message", 3000, () => queue.GetMessageAsync(0, 4, default).GetAwaiter().GetResult());
Measure("GET 202 after first message", 3000, () => queue.GetMessageAsync(123, 4, default).GetAwaiter().GetResult());
Measure("DELETE 204", 3000, () => queue.DeleteMessageAsync(123, default).GetAwaiter().GetResult());
Measure("read empty content only", 3000, () => Read([]));
foreach (int n in new[] { 1, 1000 })
{
    var jobs = Enumerable.Range(0, n).Select(i => new { messageType = "JobAvailable", runnerRequestId = i + 1, jobDisplayName = "Linux", requestLabels = new[] { "linux" } });
    var data = JsonSerializer.SerializeToUtf8Bytes(new { messageType = "RunnerScaleSetJobMessages", messageId = 124, body = JsonSerializer.Serialize(jobs) });
    handler.Message = data;
    int repeats = n == 1 ? 3000 : 24;
    Measure($"GET 200 {n} jobs {data.Length} bytes", repeats, () => { if (queue.GetMessageAsync(123, 4, default).GetAwaiter().GetResult()?.JobAvailableMessages.Count != n) throw new Exception(); });
    Measure($"read {data.Length} bytes only", repeats, () => Read(data));
    Measure($"read {data.Length} bytes without a length hint", n == 1 ? 10000 : 80, () => Read(data, false));
    Measure($"parse {data.Length} bytes only", repeats, () => RunnerScaleSetMessageParser.Parse(data));
}
var bad = JsonSerializer.SerializeToUtf8Bytes(new { messageType = "RunnerScaleSetJobMessages", messageId = 124, body = new string('x', 131072) });
handler.Message = bad;
Measure($"GET 200 invalid body {bad.Length} bytes", 24, () => { try { queue.GetMessageAsync(123, 4, default).GetAwaiter().GetResult(); throw new Exception(); } catch (ScaleSetApiException) { } });

static void Read(byte[] data, bool hint = true)
{
    using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    if (!hint)
    {
        response.Content.Headers.ContentLength = null;
        if (response.Content.Headers.ContentLength.HasValue) throw new Exception("Unexpected length hint");
    }
    var read = ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, 32 * 1024 * 1024, default, default, default, default).GetAwaiter().GetResult();
    if (read.RawBytes.Length != data.Length) throw new Exception();
}
static void Measure(string label, int n, Action action)
{
    for (int i = 0; i < 20; i++) action();
    double[] times = new double[7];
    double[] counts = new double[7];
    for (int j = 0; j < 7; j++)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < n; i++) action();
        times[j] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / n;
        counts[j] = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)n;
    }
    Console.WriteLine($"{label} | {counts.Order().ElementAt(3):N0} B/op | {times.Order().ElementAt(3):F4} us/op");
}
sealed class Stub : HttpMessageHandler
{
    public byte[]? Message;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent) :
        Message == null ? new HttpResponseMessage(HttpStatusCode.Accepted) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Message) });
}
