using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length == 4)
{
    PollChecks.Run(args[0], args[1], args[3], int.Parse(args[2], CultureInfo.InvariantCulture));
    return;
}

if (args.Length != 3) throw new ArgumentException("Expected two build paths and a process number.");
if (args[2] == "--verify")
{
    ParserChecks.Run(Load(args[0], "main"), Load(args[1], "optimized"));
    return;
}

int process = int.Parse(args[2], CultureInfo.InvariantCulture);
bool reverse = process % 2 == 0;
Parser first = Load(reverse ? args[1] : args[0], "first");
Parser second = Load(reverse ? args[0] : args[1], "second");
Parser main = reverse ? second : first;
Parser branch = reverse ? first : second;

Console.WriteLine("case,size,bytes,pair,iterations,main_us,optimized_us,main_B,optimized_B");
foreach (var (kind,count,iterations) in new[] { ("available", 1, 3000), ("started", 1, 3000), ("started", 20, 300), ("started", 500, 12), ("available", 1000, 6) })
{
    string body = kind == "available"
        ? JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new { messageType = "JobAvailable", runnerRequestId = i + 1, jobDisplayName = "Linux", requestLabels = new[] { "linux" } }))
        : JsonSerializer.Serialize(Enumerable.Range(1, count).Select(i => new { messageType = "JobStarted", runnerId = i, runnerName = $"ss-{i:D32}", runnerRequestId = i }));
    byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { messageType = "RunnerScaleSetJobMessages", messageId = kind == "available" ? 124 : 42, body });
    if (JsonSerializer.Serialize(first(data)) != JsonSerializer.Serialize(second(data))) throw new Exception("Output mismatch");
    for (int pair = -2; pair < 12; pair++)
    {
        bool mainFirst = (pair + process) % 2 == 0;
        var a = Measure(mainFirst ? main : branch, data, iterations);
        var b = Measure(mainFirst ? branch : main, data, iterations);
        if (pair < 0) continue;
        var before = mainFirst ? a : b;
        var after = mainFirst ? b : a;
        Console.WriteLine($"{kind},{count},{data.Length},{pair},{iterations},{before.us:F4},{after.us:F4},{before.alloc:F1},{after.alloc:F1}");
    }
}

static (double us, double alloc) Measure(Parser parse, byte[] bytes, int count)
{
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int index = 0; index < count; index++) GC.KeepAlive(parse(bytes));
    return (Stopwatch.GetElapsedTime(start).TotalMicroseconds / count, (GC.GetAllocatedBytesForCurrentThread() - before) / (double)count);
}

static Parser Load(string root, string name)
{
    var context = new AssemblyLoadContext(name, isCollectible: false);
    string path = Path.GetFullPath(Path.Combine(root, "artifacts/bin/ScaleSet.Client/release/ScaleSet.Client.dll"));
    Assembly library = context.LoadFromAssemblyPath(path);
    var type = library.GetType("ScaleSet.Client.RunnerScaleSetMessageParser", throwOnError: true)!;
    return type.GetMethod("Parse", [typeof(ReadOnlySpan<byte>)])!.CreateDelegate<Parser>();
}

delegate object Parser(ReadOnlySpan<byte> data);
