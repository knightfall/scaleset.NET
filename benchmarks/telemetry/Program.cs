using System;
using System.Diagnostics;
using System.Linq;
using ScaleSet.Autoscaler.Telemetry;
using System.Collections.Generic;
const string msg = "Initialized scale set {ScaleSetKey} with GitHub ID {ScaleSetId}.";
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
foreach (int n in new[] { 1, 8, 64 })
{
    var secrets = Enumerable.Range(0, n).Select(i => "value_" + i.ToString("D6")).ToArray();
    var current = new SecretRedactor(secrets);
    if (current.Redact(secrets[^1]) != "[REDACTED]") throw new Exception();
    Measure(n, "redact", current.Redact);
}
static void Measure(int n, string label, Func<string, string> redact)
{
    var runs = new List<double>();
    var allocations = new List<double>();
    for (int trial = -1; trial < 7; trial++)
    {
        const int k = 10000;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < k; i++) if (redact(msg) != msg) throw new Exception();
        var duration = Stopwatch.GetElapsedTime(start).TotalMicroseconds / k;
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)k;
        if (trial >= 0) { runs.Add(duration); allocations.Add(allocated); }
    }
    Console.WriteLine($"{label},{n},{runs.Order().ElementAt(3):F2}us,{allocations.Order().ElementAt(3):F0}B");
}
