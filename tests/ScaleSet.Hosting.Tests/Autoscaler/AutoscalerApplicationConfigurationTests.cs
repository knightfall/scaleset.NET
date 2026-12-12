using Microsoft.Extensions.Configuration;
using ScaleSet.Autoscaler.Configuration;
using ScaleSet.Autoscaler.Telemetry;

namespace ScaleSet.Hosting.Tests.Autoscaler;

public sealed class AutoscalerApplicationConfigurationTests
{
    [Fact]
    public void Build_EnumeratesTheSameChildrenAsTheFrameworkAcrossLayersEditsAndReloads()
    {
        Dictionary<string, string?> values = new()
        {
            ["ScaleSets:10:Key"] = "ten",
            ["ScaleSets:2:Key"] = "two",
            ["scalesets:2:RunnerProfile:Image"] = "sample",
            ["ScaleSets:2:RunnerProfile:Cpu"] = "1",
            ["ScaleSets:02:Key"] = "leading-zero",
            ["ScaleSets:1:Key"] = "one",
            ["ScaleSetsExtra:2:Name"] = "unrelated",
            ["Nested::Value"] = "empty segment",
            ["Nested:End:"] = "empty leaf",
            ["Telemetry:OTLP:Endpoint"] = "http://example.invalid",
            ["Telemetry:OTLP:Protocol"] = "grpc",
            ["Extension:Nested:Api_Key"] = "nested-sensitive-value",
        };
        var variables = values.Select(pair => new KeyValuePair<string, string?>(
            "sCaLeSeT__" + pair.Key.Replace(":", "__", StringComparison.Ordinal), pair.Value));
        var actual = AutoscalerApplicationConfiguration.Build(variables.Prepend(
            new KeyValuePair<string, string?>("OTEL_EXPORTER_OTLP_ENDPOINT", "http://fallback.invalid")));
        using var actualLifetime = actual as IDisposable;
        var expected = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var expectedLifetime = expected as IDisposable;

        var product = actual.Providers.Last();
        var stock = expected.Providers.Single();
        string[] earlier = ["z", "Endpoint", "3", "1", "a"];
        string?[] parents = [null, "", "SCALESETS", "ScaleSets:2", "ScaleSets:2:runnerprofile", "ScaleSets:2:Key",
            "Nested", "Nested:", "Nested:End", "Telemetry:Otlp", "New", "New:Section", "missing"];
        void AssertChildKeys()
        {
            foreach (string? parent in parents)
            {
                Assert.Equal(stock.GetChildKeys(earlier, parent), product.GetChildKeys(earlier, parent));
            }
        }

        AssertChildKeys();
        Assert.Equal("http://example.invalid", actual["Telemetry:Otlp:Endpoint"]);
        Assert.Equal("grpc", actual["Telemetry:Otlp:Protocol"]);
        var redactor = AutoscalerTelemetryConfiguration.Bind(actual).SecretRedactor;
        Assert.Equal("[REDACTED]", redactor.Redact("nested-sensitive-value"));

        actual["New:Section:Key"] = expected["New:Section:Key"] = "new value";
        actual["ScaleSets:2:Key"] = expected["ScaleSets:2:Key"] = "updated";
        AssertChildKeys();
        actual.Reload();
        expected.Reload();
        AssertChildKeys();
        Assert.Equal("new value", actual["New:Section:Key"]);
        Assert.Equal("updated", actual["ScaleSets:2:Key"]);
    }

    [Fact]
    public void BuildFromEnvironment_ReloadDiscardsProviderEditsAndRebuildsChildren()
    {
        var root = AutoscalerApplicationConfiguration.BuildFromEnvironment();
        using var lifetime = root as IDisposable;
        string name = Guid.NewGuid().ToString("N");
        var product = root.Providers.Last();
        product.Set($"{name}:Child", "value");
        Assert.Equal("Child", Assert.Single(root.GetSection(name).GetChildren()).Key);

        root.Reload();
        Assert.Null(root[$"{name}:Child"]);
        Assert.Empty(root.GetSection(name).GetChildren());
    }

    [Fact]
    public void Build_ProvidesContainerHealthAddressAndAllowsEnvironmentOverride()
    {
        IConfigurationRoot defaults = AutoscalerApplicationConfiguration.Build(
            Array.Empty<KeyValuePair<string, string?>>());
        IConfigurationRoot configured = AutoscalerApplicationConfiguration.Build(
        [
            new KeyValuePair<string, string?>("SCALESET__Health__ListenUrl", "http://127.0.0.1:9080"),
        ]);

        Assert.Equal("http://0.0.0.0:8080", defaults["Health:ListenUrl"]);
        Assert.Equal("http://127.0.0.1:9080", configured["Health:ListenUrl"]);
    }
}
