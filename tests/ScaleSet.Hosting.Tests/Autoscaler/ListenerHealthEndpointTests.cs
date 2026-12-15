using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ScaleSet.Autoscaler;
using ScaleSet.Autoscaler.Configuration;
using ScaleSet.Client;
using ScaleSet.Hosting.Capacity;
using ScaleSet.Hosting.Configuration;
using ScaleSet.Hosting.Runtime;

namespace ScaleSet.Hosting.Tests.Autoscaler;

public sealed partial class ScaleSetRuntimeFactoryTests
{
    [Fact]
    public async Task ListenerEndpointReportsStartingAndLegacyRuntimesWithoutChangingReadiness()
    {
        using var directory = new TemporaryStateDirectory();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken token = guard.Token;
        var legacy = new LegacyHealthRuntime("legacy");
        using IHost host = CreateHealthHost(directory.Path, new HealthTestFactory((_, _, _) =>
            Task.FromResult<IScaleSetRuntime>(legacy)), legacy.ScaleSetKey);
        await host.StartAsync(token);
        try
        {
            await legacy.Initializing.Task.WaitAsync(token);
            using HttpClient http = CreateHealthClient(host);
            Assert.Equal(HttpStatusCode.OK, await GetHealthStatusAsync(http, "live", token));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetHealthStatusAsync(http, "ready", token));
            await AssertListenerHealthAsync(http, token, ("legacy", null));

            legacy.Start.TrySetResult();
            await legacy.Running.Task.WaitAsync(token);
            Assert.Equal(HttpStatusCode.OK, await GetHealthStatusAsync(http, "ready", token));
            await AssertListenerHealthAsync(http, token, ("legacy", null));
        }
        finally
        {
            legacy.Start.TrySetResult();
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ListenerEndpointReturnsConnectedOnlyAfterEveryScaleSetPolls()
    {
        using var directory = new TemporaryStateDirectory();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken token = guard.Token;
        var timestamp = new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var first = new HealthPolls();
        var second = new HealthPolls();
        (AutoscalerOptions options, _) = CreateOptions(directory.Path);
        var clock = new HealthFixedClock(timestamp);
        ScaleSetRuntimeFactory firstFactory = CreateFactory(options, first.Client, new FakeRunnerProvider(), timeProvider: clock);
        ScaleSetRuntimeFactory secondFactory = CreateFactory(options, second.Client, new FakeRunnerProvider(), timeProvider: clock);
        var factory = new HealthTestFactory((set, capacity, cancellation) =>
            (set.Key == "z-first" ? firstFactory : secondFactory).CreateAsync(set, capacity, cancellation));
        using IHost host = CreateHealthHost(directory.Path, factory, "z-first", "a-second");
        await host.StartAsync(token);
        try
        {
            using HttpClient http = CreateHealthClient(host);
            TaskCompletionSource<RunnerScaleSetMessage?> firstPoll = await first.NextAsync(token);
            TaskCompletionSource<RunnerScaleSetMessage?> secondPoll = await second.NextAsync(token);
            await AssertListenerHealthAsync(http, token, ("z-first", null), ("a-second", null));

            secondPoll.SetResult(null);
            _ = await second.NextAsync(token);
            await AssertListenerHealthAsync(http, token, ("z-first", null), ("a-second", timestamp));

            firstPoll.SetResult(null);
            _ = await first.NextAsync(token);
            await AssertListenerHealthAsync(http, token, ("z-first", timestamp), ("a-second", timestamp));
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static IHost CreateHealthHost(string directory, IScaleSetRuntimeFactory factory, params string[] keys)
    {
        var environment = new Dictionary<string, string?>
        {
            ["SCALESET__Health__ListenUrl"] = "http://127.0.0.1:0",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["SCALESET__Controller__StateDirectory"] = directory,
            ["SCALESET__Credentials__github__Pat"] = CredentialSentinel,
        };
        for (int index = 0; index < keys.Length; index++)
        {
            string scope = FormattableString.Invariant($"SCALESET__ScaleSets__{index}__");
            string key = keys[index];
            environment[scope + "Key"] = key;
            environment[scope + "GithubUrl"] = "https://github.com/example/" + key;
            environment[scope + "Name"] = "ci-linux";
            environment[scope + "CredentialsRef"] = "github";
            environment[scope + "RunnerProfile__Image"] = "example/runner:1";
            environment[scope + "RunnerProfile__Architecture"] = "X64";
            environment[scope + "RunnerProfile__Cpu"] = "1";
            environment[scope + "RunnerProfile__Memory"] = "1024";
        }

        IConfigurationRoot configuration = AutoscalerApplicationConfiguration.Build(environment);
        return AutoscalerCommandRunner.BuildRunHost(configuration, factory);
    }

    private static HttpClient CreateHealthClient(IHost host)
    {
        var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        return new HttpClient { BaseAddress = new Uri(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses)) };
    }

    private static async Task<HttpStatusCode> GetHealthStatusAsync(HttpClient http, string endpoint, CancellationToken token)
    {
        using HttpResponseMessage response = await http.GetAsync("health/" + endpoint, token);
        return response.StatusCode;
    }

    private static async Task AssertListenerHealthAsync(HttpClient http, CancellationToken token,
        params (string Key, DateTimeOffset? LastPoll)[] expected)
    {
        bool connected = expected.All(static listener => listener.LastPoll.HasValue);
        using HttpResponseMessage response = await http.GetAsync("health/listeners", token);
        Assert.Equal(connected ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(["scaleSets", "status"], body.EnumerateObject().Select(static member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal(connected ? "connected" : "unavailable", body.GetProperty("status").GetString());
        JsonElement scaleSets = body.GetProperty("scaleSets");
        Assert.Equal(expected.Length, scaleSets.GetArrayLength());
        for (int index = 0; index < expected.Length; index++)
        {
            JsonElement listener = scaleSets[index];
            Assert.Equal(["isConnected", "lastSuccessfulPollAt", "scaleSetKey"],
                listener.EnumerateObject().Select(static member => member.Name).Order(StringComparer.Ordinal));
            Assert.Equal(expected[index].Key, listener.GetProperty("scaleSetKey").GetString());
            Assert.Equal(expected[index].LastPoll.HasValue, listener.GetProperty("isConnected").GetBoolean());
            JsonElement lastPoll = listener.GetProperty("lastSuccessfulPollAt");
            Assert.Equal(expected[index].LastPoll, lastPoll.ValueKind == JsonValueKind.Null ? null : lastPoll.GetDateTimeOffset());
        }
    }

    private sealed class HealthTestFactory(Func<ScaleSetOptions, HostCapacityCoordinator, CancellationToken, Task<IScaleSetRuntime>> create)
        : IScaleSetRuntimeFactory
    {
        public Task<IScaleSetRuntime> CreateAsync(ScaleSetOptions scaleSet, HostCapacityCoordinator capacityCoordinator,
            CancellationToken cancellationToken) => create(scaleSet, capacityCoordinator, cancellationToken);
    }

    private sealed class LegacyHealthRuntime(string scaleSetKey) : IScaleSetRuntime
    {
        public string ScaleSetKey => scaleSetKey;
        public TaskCompletionSource Initializing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            Initializing.TrySetResult();
            return Start.Task.WaitAsync(cancellationToken);
        }

        public Task RunAsync(CancellationToken cancellationToken)
        {
            Running.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task DrainAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class HealthFixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class HealthPolls
    {
        private readonly Channel<TaskCompletionSource<RunnerScaleSetMessage?>> _polls =
            Channel.CreateUnbounded<TaskCompletionSource<RunnerScaleSetMessage?>>();

        public FakeScaleSetRuntimeClient Client => new()
        {
            RuntimeSession = new FakeRuntimeSession
            {
                Poll = token =>
                {
                    var next = new TaskCompletionSource<RunnerScaleSetMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Assert.True(_polls.Writer.TryWrite(next));
                    return next.Task.WaitAsync(token);
                },
                Close = _ => Task.CompletedTask,
            },
        };

        public ValueTask<TaskCompletionSource<RunnerScaleSetMessage?>> NextAsync(CancellationToken token) =>
            _polls.Reader.ReadAsync(token);
    }
}
