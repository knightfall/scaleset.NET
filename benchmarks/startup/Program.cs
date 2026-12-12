using System;
using System.Diagnostics;
using System.Linq;
using ScaleSet.Hosting.Configuration;
using ScaleSet.Autoscaler.Telemetry;
using ScaleSet.Autoscaler.Configuration;
using System.Collections.Generic;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
foreach (int n in new[] { 8, 64, 250, 500 })
{
    Dictionary<string, string?> config = new()
    {
        ["Controller:StateDirectory"] = "/tmp",
        ["Credentials:sample:Pat"] = "localplaceholder",
        ["Telemetry:Otlp:Endpoint"] = "http://example.invalid",
        ["Telemetry:Otlp:Protocol"] = "http/protobuf",
    };
    for (int i = 0; i < n; i++)
    {
        string prefix = $"ScaleSets:{i}:";
        config[prefix + "Key"] = "key" + i;
        config[prefix + "Name"] = "name" + i;
        config[prefix + "GithubUrl"] = "https://github.com/example/sample";
        config[prefix + "CredentialsRef"] = "sample";
        config[prefix + "RunnerProfile:Image"] = "example:1";
        config[prefix + "RunnerProfile:Architecture"] = "X64";
        config[prefix + "RunnerProfile:Cpu"] = "1";
        config[prefix + "RunnerProfile:Memory"] = "1000";
    }

    var environment = config.ToDictionary(p => "SCALESET__" + p.Key.Replace(":", "__"), p => p.Value);
    environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://fallback.invalid";
    void Run()
    {
        var configRoot = AutoscalerApplicationConfiguration.Build(environment);
        using var lease = configRoot as IDisposable;
        var sets = AutoscalerConfiguration.Bind(configRoot).ScaleSets;
        if (sets.Count != n || sets[n - 1].Key != "key" + (n - 1)) throw new Exception("Invalid settings");
        if (configRoot["Telemetry:Otlp:Endpoint"] != "http://example.invalid") throw new Exception("Layer precedence");
        if (AutoscalerTelemetryConfiguration.Bind(configRoot).SecretRedactor.Redact("localplaceholder") != "[REDACTED]") throw new Exception("Unredacted");
    }
    Measure(n, "build_bind", Run);
}
static void Measure(int n, string label, Action body)
{
    var runs = new List<double>();
    var allocations = new List<double>();
    for (int trial = -1; trial < 7; trial++)
    {
        int k = Math.Max(1, 64 / n);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < k; i++) body();
        var duration = Stopwatch.GetElapsedTime(start).TotalMicroseconds / k;
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)k;
        if (trial >= 0) { runs.Add(duration); allocations.Add(allocated); }
    }
    Console.WriteLine($"{label},{n},{runs.Order().ElementAt(3):F2}us,{allocations.Order().ElementAt(3):F0}B");
}
