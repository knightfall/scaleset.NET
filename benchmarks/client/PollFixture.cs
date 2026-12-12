using ScaleSet.Client;

// This adapter runs in the same isolated load context as its ScaleSet.Client build.
public sealed class PollFixture : IDisposable
{
    private readonly HttpClient _http;
    private readonly ScaleSetClient _client;
    private readonly MessageSessionClient _queue;
    private readonly int _expected;

    public PollFixture(byte[] body, int expected, string path)
    {
        if (typeof(ScaleSetClient).Assembly.Location != path) throw new Exception("Client path mismatch");
        _expected = expected;
        _http = new HttpClient(new Stub { Message = body }) { Timeout = Timeout.InfiniteTimeSpan };
        _client = new ScaleSetClient(GitHubTarget.Parse("https://github.com/example/repo"),
            ScaleSetCredentials.FromPersonalAccessToken("fake-pat"), httpClient: _http);
        _queue = new MessageSessionClient(_client, 7, "demo", new RunnerScaleSetSession
        {
            SessionId = Guid.NewGuid(),
            MessageQueueAccessToken = "demo-token",
            MessageQueueUrl = "https://queue.example.com/queue?sig=demo"
        });
    }

    public void Get()
    {
        var message = _queue.GetMessageAsync(123, 4, default).GetAwaiter().GetResult();
        if (message?.JobAvailableMessages.Count != _expected) throw new Exception("Job count mismatch");
    }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
    }
}
