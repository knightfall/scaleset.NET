using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;

internal static class PollChecks
{
    public static void Run(string basePath, string branchPath, string probe, int process)
    {
        Console.WriteLine("case,size,bytes,pair,iterations,main_us,optimized_us,main_B,optimized_B");
        foreach ((int count, int iterations) in new[] { (1, 2500), (1000, 16) })
        {
            var jobs = Enumerable.Range(0, count).Select(i => new { messageType = "JobAvailable", runnerRequestId = i + 1, jobDisplayName = "Linux", requestLabels = new[] { "linux" } });
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { messageType = "RunnerScaleSetJobMessages", messageId = 124, body = JsonSerializer.Serialize(jobs) });
            bool reverse = process % 2 == 0;
            using var a = Create(reverse ? branchPath : basePath, probe, bytes, count, out Action first);
            using var b = Create(reverse ? basePath : branchPath, probe, bytes, count, out Action second);
            Action main = reverse ? second : first;
            Action branch = reverse ? first : second;
            for (int pair = -2; pair < 12; pair++)
            {
                bool mainFirst = (pair + process) % 2 == 0;
                var x = Measure(mainFirst ? main : branch, iterations);
                var y = Measure(mainFirst ? branch : main, iterations);
                if (pair < 0) continue;
                var before = mainFirst ? x : y;
                var after = mainFirst ? y : x;
                Console.WriteLine($"GET,{count},{bytes.Length},{pair},{iterations},{before.us:F4},{after.us:F4},{before.alloc:F1},{after.alloc:F1}");
            }
        }
    }

    private static IDisposable Create(string root, string probe, byte[] data, int count, out Action action)
    {
        var context = new AssemblyLoadContext(root, isCollectible: false);
        string path = Path.GetFullPath(Path.Combine(root, "artifacts/bin/ScaleSet.Client/release/ScaleSet.Client.dll"));
        context.LoadFromAssemblyPath(path);
        Type type = context.LoadFromAssemblyPath(Path.GetFullPath(probe)).GetType("PollFixture", throwOnError: true)!;
        var fixture = (IDisposable)Activator.CreateInstance(type, data, count, path)!;
        action = type.GetMethod("Get")!.CreateDelegate<Action>(fixture);
        return fixture;
    }

    private static (double us, double alloc) Measure(Action action, int count)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < count; index++) action();
        return (Stopwatch.GetElapsedTime(start).TotalMicroseconds / count, (GC.GetAllocatedBytesForCurrentThread() - before) / (double)count);
    }
}
