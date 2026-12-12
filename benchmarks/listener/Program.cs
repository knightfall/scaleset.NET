using System.Diagnostics;
using System.Globalization;
using ScaleSet.Client;
using ScaleSet.Listener;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var key = new ScaleSetListenerSessionKey("offline", 1, Guid.NewGuid());
Console.WriteLine("case,size,iterations,median_us_per_op,median_allocated_bytes_per_op");
foreach (var count in new[] { 0, 1, 20, 500 })
{
    foreach (bool labels in new[] { false, true })
    {
        var payload = new RunnerScaleSetMessage
        {
            MessageId = 1,
            JobStartedMessages = Enumerable.Range(1, count).Select(i => new JobStartedMessage
            {
                RunnerName = $"runner-{i}",
                RunnerRequestId = i,
                RunnerId = i,
                JobDisplayName = "test",
                RequestLabels = labels ? new[] { "linux", "x64" } : null
            }).ToArray()
        };
        int iterations = Math.Max(500, 250_000 / Math.Max(1, count));
        var times = new List<double>();
        var bytes = new List<double>();
        for (int trial = -1; trial < 7; trial++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
            {
                var delivery = new ScaleSetListenerDelivery(key, ScaleSetListenerDeliveryKind.Message, DateTimeOffset.UnixEpoch, payload);
                if (delivery.Message!.JobStartedMessages.Count != count) throw new Exception("Wrong count");
            }
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
            double allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)iterations;
            if (trial >= 0) { times.Add(elapsed); bytes.Add(allocated); }
        }
        Console.WriteLine($"checkpoint_{(labels ? "labels" : "unlabelled")},{count},{iterations},{times.Order().ElementAt(3):F2},{bytes.Order().ElementAt(3):F0}");
    }
}
