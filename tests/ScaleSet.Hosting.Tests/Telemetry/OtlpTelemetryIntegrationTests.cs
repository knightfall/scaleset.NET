using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ScaleSet.Autoscaler;
using ScaleSet.Autoscaler.Configuration;
using ScaleSet.Autoscaler.Telemetry;
using ScaleSet.Hosting.Capacity;
using ScaleSet.Hosting.Configuration;
using ScaleSet.Hosting.Runtime;
using ScaleSet.Hosting.Telemetry;

namespace ScaleSet.Hosting.Tests.Telemetry;

public sealed partial class OtlpTelemetryIntegrationTests
{
    [Fact]
    public async Task ActiveHostKeepsExportingLogsAfterAnotherHostStops()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var receiver = new OtlpHttpTestReceiver();
        using var active = BuildHost("active");
        await active.StartAsync(token);
        try
        {
            using (var other = BuildHost("other"))
            {
                await other.StartAsync(token);
                await other.StopAsync(token);
            }

            var logger = active.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TelemetryIsolation");
            LogHostIsolationProbe(logger);
            _ = await receiver.WaitForMatchingRequestAsync(
                "/otlp/active/v1/logs",
                static request => OtlpProtobufReader.ReadLogRecords(request.Body)
                    .Any(static record => record.Body == "telemetry host isolation probe"),
                TimeSpan.FromSeconds(15));
        }
        finally
        {
            await active.StopAsync(token);
        }

        IHost BuildHost(string path)
        {
            HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telemetry:Otlp:Endpoint"] = new Uri(receiver.BaseEndpoint, path).AbsoluteUri,
                ["Telemetry:Otlp:Protocol"] = "http/protobuf",
            });
            var telemetry = AutoscalerTelemetryConfiguration.Bind(builder.Configuration).ForDiagnosticSmoke();
            builder.Logging.ClearProviders();
            builder.Services.AddScaleSetTelemetry(telemetry);
            return builder.Build();
        }
    }

    [Fact]
    public async Task BuildRunHost_CombinesDockerProviderValidationWithProductionTelemetry()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await Task.Run(() =>
        {
            IConfigurationRoot configuration = AutoscalerApplicationConfiguration.Build(new Dictionary<string, string?>
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4318",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["SCALESET__Controller__StateDirectory"] = Path.GetTempPath(),
                ["SCALESET__Credentials__github__Pat"] = "test-credential",
                ["SCALESET__ScaleSets__0__Key"] = "builds",
                ["SCALESET__ScaleSets__0__GithubUrl"] = "https://github.com/example/repo",
                ["SCALESET__ScaleSets__0__Name"] = "example-runners",
                ["SCALESET__ScaleSets__0__CredentialsRef"] = "github",
                ["SCALESET__ScaleSets__0__RunnerProfile__Image"] = "example/runner:1",
                ["SCALESET__ScaleSets__0__RunnerProfile__Architecture"] = "X64",
                ["SCALESET__ScaleSets__0__RunnerProfile__Cpu"] = "1",
                ["SCALESET__ScaleSets__0__RunnerProfile__Memory"] = "1024",
            });
            using var configurationLifetime = configuration as IDisposable;
            using IHost host = AutoscalerCommandRunner.BuildRunHost(configuration);

            Assert.Single(host.Services.GetServices<IHostedService>().OfType<ScaleSetAutoscalerService>());
            Assert.Equal(0, host.Services.GetRequiredService<HostCapacityCoordinator>().CaptureSnapshot().Usage.RunnerCount);
        }, token).WaitAsync(TimeSpan.FromSeconds(15), token);
    }

    [Fact]
    public async Task SerilogAndSdkExportCorrelatedLogsCompletedSpansAndMetricsOnce()
    {
        await using var receiver = new OtlpHttpTestReceiver();
        var endpoint = new Uri(receiver.BaseEndpoint, "foundation").AbsoluteUri.TrimEnd('/');
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
            [
                new KeyValuePair<string, string?>("Telemetry:Otlp:Endpoint", endpoint),
                new KeyValuePair<string, string?>("Telemetry:Otlp:Protocol", "http/protobuf"),
                new KeyValuePair<string, string?>("Telemetry:Otlp:Headers", "Authorization=export-header-secret"),
                new KeyValuePair<string, string?>("Telemetry:Otlp:TimeoutMilliseconds", "5000"),
                new KeyValuePair<string, string?>("Telemetry:Tracing:SamplingRatio", "1"),
                new KeyValuePair<string, string?>("Telemetry:Tracing:BatchDelayMilliseconds", "100"),
                new KeyValuePair<string, string?>("Telemetry:Metrics:ExportIntervalMilliseconds", "100"),
                new KeyValuePair<string, string?>("Telemetry:FlushTimeoutMilliseconds", "10000"),
                new KeyValuePair<string, string?>("Telemetry:Logs:QueueLimit", "64"),
                new KeyValuePair<string, string?>("Telemetry:Logs:BatchSizeLimit", "16"),
                new KeyValuePair<string, string?>("Telemetry:Logs:BatchPeriodMilliseconds", "50"),
                new KeyValuePair<string, string?>("Telemetry:Resource:ServiceName", "scaleset-telemetry-test"),
                new KeyValuePair<string, string?>("Telemetry:Resource:ServiceNamespace", "scaleset-tests"),
                new KeyValuePair<string, string?>("Telemetry:Resource:ServiceVersion", "1.0.0-test"),
                new KeyValuePair<string, string?>("Telemetry:Resource:ServiceInstanceId", "receiver-test-instance"),
                new KeyValuePair<string, string?>("Telemetry:Resource:DeploymentEnvironment", "test"),
            ])
            .Build();
        AutoscalerTelemetryConfiguration telemetry = AutoscalerTelemetryConfiguration.Bind(configuration).ForDiagnosticSmoke();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = Array.Empty<string>(),
        });
        builder.Configuration.AddConfiguration(configuration);
        builder.Logging.ClearProviders();
        builder.Services.AddScaleSetTelemetry(telemetry, ["integration"]);
        string expectedTraceId;
        string expectedSpanId;
        OtlpHttpRequest logsRequest;
        OtlpHttpRequest tracesRequest;
        OtlpHttpRequest metricsRequest;
        TimeSpan deliveryTimeout = TimeSpan.FromSeconds(15);

        using (var host = builder.Build())
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                var logger = host.Services.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("ScaleSet.Hosting.TelemetryAcceptance");
                using (Activity activity = ScaleSetTelemetrySources.StartOperation("telemetry.acceptance")
                    ?? throw new InvalidOperationException("The acceptance ActivitySource was not subscribed."))
                {
                    expectedTraceId = activity.TraceId.ToHexString();
                    expectedSpanId = activity.SpanId.ToHexString();
                    activity.SetTag("scaleset.test", "otlp-receiver");

                    LogAcceptanceMessage(logger, "private-token-sentinel");
                    LogAcceptanceException(logger, new InvalidOperationException("token=exception-secret-sentinel"));

                    ScaleSetTelemetryMetrics metrics = host.Services.GetRequiredService<ScaleSetTelemetryMetrics>();
                    metrics.RecordOperation(
                        ScaleSetTelemetryOperation.DiagnosticSmoke,
                        ScaleSetTelemetryOutcome.Success,
                        TimeSpan.FromMilliseconds(17),
                        "integration",
                        ScaleSetTelemetryProvider.Docker);
                    metrics.SetRunnerCount("integration", ScaleSetTelemetryProvider.Docker, RunnerTelemetryState.Idle, 3);
                    HostCapacityCoordinator coordinator = new(new HostCapacityOptions(), []);
                    _ = coordinator.CreatePlan();
                }

                logsRequest = await receiver.WaitForMatchingRequestAsync(
                    "/otlp/foundation/v1/logs",
                    request => OtlpProtobufReader.ReadLogRecords(request.Body).Any(static record =>
                        record.Body?.StartsWith("telemetry-acceptance log", StringComparison.Ordinal) == true),
                    deliveryTimeout);
                tracesRequest = await receiver.WaitForMatchingRequestAsync(
                    "/otlp/foundation/v1/traces",
                    request => OtlpProtobufReader.ReadTraceSpans(request.Body).Any(span =>
                        span.Name == "telemetry.acceptance" && span.TraceId == expectedTraceId),
                    deliveryTimeout);
                metricsRequest = await receiver.WaitForMatchingRequestAsync(
                    "/otlp/foundation/v1/metrics",
                    request => OtlpProtobufReader.ReadMetricNames(request.Body).Contains("scaleset.operations", StringComparer.Ordinal),
                    deliveryTimeout);
                _ = await receiver.WaitForMatchingRequestAsync(
                    "/otlp/foundation/v1/metrics",
                    request => OtlpProtobufReader.ReadMetricNames(request.Body).Contains("scaleset.runners", StringComparer.Ordinal),
                    deliveryTimeout);
                _ = await receiver.WaitForMatchingRequestAsync(
                    "/otlp/foundation/v1/metrics",
                    request => OtlpProtobufReader.ReadMetricNames(request.Body).Contains("scaleset.capacity.operations", StringComparer.Ordinal),
                    deliveryTimeout);
            }
            finally
            {
                await host.StopAsync(TestContext.Current.CancellationToken);
            }
        }

        Assert.Equal("export-header-secret", logsRequest.AuthorizationHeader);
        Assert.NotNull(logsRequest.ContentType);
        Assert.StartsWith("application/x-protobuf", logsRequest.ContentType, StringComparison.OrdinalIgnoreCase);

        var logRequests = receiver.Requests.Where(static request => request.Path == "/otlp/foundation/v1/logs").ToArray();
        var logs = logRequests.SelectMany(static request => OtlpProtobufReader.ReadLogRecords(request.Body)).ToArray();
        var applicationLog = Assert.Single(logs, static record => record.Body?.StartsWith("telemetry-acceptance log", StringComparison.Ordinal) == true);
        var spans = OtlpProtobufReader.ReadTraceSpans(tracesRequest.Body);
        var applicationSpan = Assert.Single(spans, static span => span.Name == "telemetry.acceptance");
        var metricNames = receiver.Requests
            .Where(static request => request.Path == "/otlp/foundation/v1/metrics")
            .SelectMany(static request => OtlpProtobufReader.ReadMetricNames(request.Body))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expectedTraceId, applicationSpan.TraceId);
        Assert.Equal(expectedSpanId, applicationSpan.SpanId);
        Assert.Equal(expectedTraceId, applicationLog.TraceId);
        Assert.Equal(expectedSpanId, applicationLog.SpanId);
        Assert.Contains("scaleset.operations", metricNames);
        Assert.Contains("scaleset.runners", metricNames);
        Assert.Contains("scaleset.capacity.operations", metricNames);
        Assert.Contains(receiver.Requests.Where(static request => request.Path == "/otlp/foundation/v1/traces")
            .SelectMany(static request => OtlpProtobufReader.ReadTraceSpans(request.Body)),
            span => span.Name == "scaleset.capacity.plan" && span.TraceId == expectedTraceId);
        IReadOnlyDictionary<string, string> expectedResource = new Dictionary<string, string>
        {
            ["service.name"] = "scaleset-telemetry-test",
            ["service.namespace"] = "scaleset-tests",
            ["service.version"] = "1.0.0-test",
            ["service.instance.id"] = "receiver-test-instance",
            ["deployment.environment.name"] = "test",
        };
        AssertResourceMatches(expectedResource, OtlpProtobufReader.ReadLogResource(logsRequest.Body));
        AssertResourceMatches(expectedResource, OtlpProtobufReader.ReadTraceResource(tracesRequest.Body));
        AssertResourceMatches(expectedResource, OtlpProtobufReader.ReadMetricResource(metricsRequest.Body));

        var serializedLogs = string.Concat(logRequests.Select(static request => Encoding.UTF8.GetString(request.Body)));
        Assert.DoesNotContain("private-token-sentinel", serializedLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("exception-secret-sentinel", serializedLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("export-header-secret", serializedLogs, StringComparison.Ordinal);
        Assert.Equal(1, logs.Count(static record => record.Body?.StartsWith("telemetry-acceptance log", StringComparison.Ordinal) == true));
        Assert.Equal(1, spans.Count(static span => span.Name == "telemetry.acceptance"));
    }

    private static void AssertResourceMatches(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual)
    {
        Assert.True(actual.Count >= expected.Count);
        foreach (var pair in expected)
        {
            Assert.True(actual.TryGetValue(pair.Key, out var value), $"OTLP resource omitted '{pair.Key}'.");
            Assert.Equal(pair.Value, value);
        }
    }

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "telemetry-acceptance log {PrivateToken}")]
    private static partial void LogAcceptanceMessage(ILogger logger, string privateToken);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Error,
        Message = "telemetry-acceptance exception probe")]
    private static partial void LogAcceptanceException(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "telemetry host isolation probe")]
    private static partial void LogHostIsolationProbe(ILogger logger);
}
