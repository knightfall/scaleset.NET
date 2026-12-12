using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ScaleSet.Client;
using ScaleSet.Hosting.Capacity;
using ScaleSet.Hosting.Configuration;
using ScaleSet.Hosting.Controller;
using ScaleSet.Hosting.Providers;
using ScaleSet.Hosting.State;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.RuntimeIdentifier}");
Console.WriteLine("case,size,iterations,median_us_per_op,median_allocated_bytes_per_op");

static async Task Measure(string name, int size, int iterations, Func<Task> action)
{
    for (int j = 0; j < 3; j++) await action();
    var times = new double[7];
    var bytes = new double[7];
    for (var i = 0; i < times.Length; i++)
    {
        var before = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        for (int j = 0; j < iterations; j++) await action();
        times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
        bytes[i] = (GC.GetTotalAllocatedBytes(true) - before) / (double)iterations;
    }
    Console.WriteLine($"{name},{size},{iterations},{times.Order().ElementAt(3):F2},{bytes.Order().ElementAt(3):F0}");
}

foreach (int setCount in new[] { 1, 10, 50 })
{
    const int count = 500;
    var sets = Enumerable.Range(1, setCount).Select(i => new ScaleSetOptions
    {
        Key = $"set-{i}",
        Scaling = new() { MaxRunners = count / setCount + 10 },
        RunnerProfile = new() { Cpu = 1, Memory = 1024, Architecture = RunnerArchitecture.X64 }
    }).ToArray();
    var limits = new HostCapacityLimits(count + 10, count + 10, (count + 10) * 1024, 2);
    var capacity = new HostCapacityCoordinator(limits, sets.Select(ScaleSetCapacityDefinition.FromOptions));
    var resources = new CapacityResourceQuantities(1, 1024);
    var jobs = sets.ToDictionary(set => set.Key!, set => count / setCount + 5);
    CapacityReservationHandle? first = null;
    long revision = 0;
    for (int i = 0; i < count; i++)
    {
        var scope = new RunnerOwnershipScope("local", sets[i % setCount].Key!, i % setCount + 1);
        var identity = new RunnerIdentity(scope, Guid.NewGuid(), $"test-{i}", i + 1);
        var adoption = capacity.AdoptInventory(new(identity, resources, CapacityOccupancyState.Busy));
        if (i == 0) { first = adoption.Handle!; revision = adoption.Revision; }
    }
    Task Plan()
    {
        var plan = capacity.CreatePlan(jobs);
        if (plan.Snapshot.Usage.RunnerCount != count || plan.ScaleSets.Count != setCount) throw new Exception("Planner");
        return Task.CompletedTask;
    }
    await Measure("plan_500_occupants", setCount, 200, Plan);
    await Measure("snapshot_500_occupants", setCount, 200, () =>
    {
        if (capacity.CaptureSnapshot().Usage.RunnerCount != count) throw new Exception("Snapshot");
        return Task.CompletedTask;
    });
    var next = CapacityOccupancyState.Idle;
    await Measure("change_then_plan_500_occupants", setCount, 200, () =>
    {
        var changed = capacity.TryUpdateState(first!, revision, next);
        if (changed.Status != CapacityStateUpdateStatus.Updated) throw new Exception("State");
        revision = changed.CurrentRevision;
        next = next == CapacityOccupancyState.Idle ? CapacityOccupancyState.Busy : CapacityOccupancyState.Idle;
        return Plan();
    });
}

foreach (var count in new[] { 10, 100, 500 })
{
    var temp = Directory.CreateTempSubdirectory("scaleset-probe-");
    try
    {
        var scope = new RunnerOwnershipScope("local", "linux", 1);
        var set = new ScaleSetOptions
        {
            Key = scope.ScaleSetKey,
            Scaling = new() { MaxRunners = count + 10 },
            RunnerProfile = new() { Cpu = 1, Memory = 1024, Architecture = RunnerArchitecture.X64 }
        };
        var capacity = new HostCapacityCoordinator(new HostCapacityOptions(), [set]);
        var registry = capacity.DemandRegistry;
        var context = new ScaleSetCapacityContext(set, capacity, registry, _ => { });
        await using var journal = await FileRunnerStateJournal.OpenAsync(temp.FullName, scope);
        var events = new List<JobStartedMessage>();
        for (var i = 1; i <= count; i++)
        {
            var id = Guid.NewGuid();
            var identity = new RunnerIdentity(scope, id, $"ss-{id:N}", i, context.Resources);
            await journal.WriteAsync(new(identity, RunnerLifecycleStage.Busy, 0, DateTimeOffset.UtcNow,
                $"container-{i}", RunnerResourceStatus.Running), -1);
            var adoption = capacity.AdoptInventory(new(identity, context.Resources, CapacityOccupancyState.Busy));
            registry.StoreCapacityLease(new(adoption.Handle!, adoption.Revision));
            events.Add(new JobStartedMessage { RunnerId = i, RunnerName = identity.RunnerName, RunnerRequestId = i });
        }
        var stubs = new Offline();
        using var lifecycle = new RunnerLifecycleManager(journal, TimeProvider.System, NullLogger<RunnerLifecycleManager>.Instance);
        using var provisioner = new ScaleSetRunnerProvisioner(1, "_work", stubs, stubs, journal);
        var handler = new ScaleSetMessageHandler(scope, stubs, provisioner, lifecycle, journal, context);
        int iterations = count switch { 10 => 30, 100 => 6, _ => 2 };
        await Measure("capacity_plan", count, 500, () => { capacity.CreatePlan(registry.Snapshot()); return Task.CompletedTask; });
        await Measure("read_active", count, iterations * 3, () => journal.ReadActiveAsync());
        await Measure("empty_callback", count, iterations * 3, () => handler.HandleAsync(null, default));
        foreach (var length in new[] { 1, 10, 20 }.Where(n => n <= count))
        {
            var msg = new RunnerScaleSetMessage { MessageId = 42, JobStartedMessages = events.Take(length).ToArray() };
            await Measure($"replay_{length}", count, iterations, () => handler.HandleAsync(msg, default));
        }
        if ((await journal.ReadActiveAsync()).Any(r => r.Stage != RunnerLifecycleStage.Busy || r.Revision != 0))
            throw new Exception("Replay changed durable state");
    }
    finally { temp.Delete(recursive: true); }
}
// First delivery, with actual transitions and commits. Each trial starts from fresh SQLite state.
foreach (int count in new[] { 100, 500 })
{
    var times = new List<double>();
    var bytes = new List<long>();
    for (int trial = -1; trial < 7; trial++)
    {
        var temp = Directory.CreateTempSubdirectory("scaleset-activity-");
        try
        {
            var scope = new RunnerOwnershipScope("local", "linux", 1);
            var set = new ScaleSetOptions
            {
                Key = scope.ScaleSetKey,
                Scaling = new() { MaxRunners = count + 10 },
                RunnerProfile = new() { Cpu = 1, Memory = 1024, Architecture = RunnerArchitecture.X64 }
            };
            var capacity = new HostCapacityCoordinator(new HostCapacityOptions(), [set]);
            var registry = capacity.DemandRegistry;
            var context = new ScaleSetCapacityContext(set, capacity, registry, _ => { });
            await using var journal = await FileRunnerStateJournal.OpenAsync(temp.FullName, scope);
            var starts = new List<JobStartedMessage>();
            var completions = new List<JobCompletedMessage>();
            for (var i = 1; i <= count; i++)
            {
                var id = Guid.NewGuid();
                var identity = new RunnerIdentity(scope, id, $"ss-{id:N}", i, context.Resources);
                var stage = i <= 10 ? RunnerLifecycleStage.Starting : RunnerLifecycleStage.Busy;
                await journal.WriteAsync(new(identity, stage, 0, DateTimeOffset.UtcNow,
                    $"live-{i}", RunnerResourceStatus.Running), -1);
                var adoption = capacity.AdoptInventory(new(identity, context.Resources,
                    i <= 10 ? CapacityOccupancyState.Starting : CapacityOccupancyState.Busy));
                registry.StoreCapacityLease(new(adoption.Handle!, adoption.Revision));
                if (i <= 10) starts.Add(new() { RunnerId = i, RunnerName = identity.RunnerName, RunnerRequestId = i });
                else if (i <= 20) completions.Add(new() { RunnerId = i, RunnerName = identity.RunnerName, RunnerRequestId = i });
            }
            var stubs = new Offline();
            using var lifecycle = new RunnerLifecycleManager(journal, TimeProvider.System, NullLogger<RunnerLifecycleManager>.Instance);
            using var provisioner = new ScaleSetRunnerProvisioner(1, "_work", stubs, stubs, journal);
            var handler = new ScaleSetMessageHandler(scope, stubs, provisioner, lifecycle, journal, context);
            var msg = new RunnerScaleSetMessage { MessageId = 43, JobStartedMessages = starts, JobCompletedMessages = completions };
            await handler.HandleAsync(null, default);
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await handler.HandleAsync(msg, default);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            var allocated = GC.GetTotalAllocatedBytes(true) - before;
            if (trial >= 0) { times.Add(elapsed); bytes.Add(allocated); }
            var actual = await journal.ReadAllAsync();
            if (actual.Count(r => r.Revision == 1) != 20 || actual.Count(r => r.Stage == RunnerLifecycleStage.Completed) != 10 ||
                actual.Count(r => r.Stage == RunnerLifecycleStage.Busy) != count - 10 || stubs.Inspections != 10 ||
                !(await journal.ReadActiveAsync()).SequenceEqual(actual)) throw new Exception("Activity mismatch");
        }
        finally { temp.Delete(recursive: true); }
    }
    Console.WriteLine($"first_10_starts_10_completions,{count},1,{times.Order().ElementAt(3):F2},{bytes.Order().ElementAt(3)}");
}

foreach (int length in new[] { 1, 20, 500 })
{
    var body = JsonSerializer.Serialize(Enumerable.Range(1, length).Select(i => new
    {
        messageType = "JobStarted",
        runnerId = i,
        runnerName = $"ss-{i:D32}",
        runnerRequestId = i
    }));
    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { messageId = 42, messageType = "RunnerScaleSetJobMessages", body });
    if (RunnerScaleSetMessageParser.Parse(bytes).JobStartedMessages.Count != length) throw new Exception("Bad input");
    await Measure($"parse_{bytes.Length}_bytes", length, length > 20 ? 10 : 100, () => { RunnerScaleSetMessageParser.Parse(bytes); return Task.CompletedTask; });
}

sealed class Offline : IRunnerProvider, IRunnerJitConfigClient, IMessageSessionClient
{
    public RunnerProviderCapabilities Capabilities { get; } = new("offline", [RunnerArchitecture.X64], true, true);
    public Task<ImmutableArray<RunnerResource>> DiscoverAsync(RunnerOwnershipScope scope, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerResource> CreateAsync(RunnerCreateRequest request, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerResource> StartAsync(RunnerResource resource, string? jit, CancellationToken ct) => throw new NotSupportedException();
    public int Inspections { get; private set; }
    public Task<RunnerResource?> InspectAsync(RunnerResource resource, CancellationToken ct)
    {
        if (!resource.ProviderResourceId.StartsWith("live-", StringComparison.Ordinal)) throw new Exception("Unexpected inspection");
        Inspections++;
        return Task.FromResult<RunnerResource?>(resource);
    }
    public Task RemoveAsync(RunnerResource resource, bool force, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerScaleSetJitRunnerConfig?> GenerateJitConfigAsync(long id, RunnerScaleSetJitRunnerSetting settings, CancellationToken ct) => throw new NotSupportedException();
    public RunnerScaleSetSession Session => throw new NotSupportedException();
    public Task<RunnerScaleSetMessage?> GetMessageAsync(long last, int max, CancellationToken ct) => throw new NotSupportedException();
    public Task DeleteMessageAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<long>> AcquireJobsAsync(IReadOnlyList<long> ids, CancellationToken ct) => throw new NotSupportedException();
}
