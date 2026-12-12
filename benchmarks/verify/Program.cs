using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using ScaleSet.Autoscaler.Configuration;
using ScaleSet.Hosting.Capacity;
using ScaleSet.Hosting.Providers;
using ScaleSet.Hosting.Scaling;
using ScaleSet.Hosting.State;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.WriteLine($"Runtime {Environment.Version}, Microsoft.Data.Sqlite {typeof(SqliteConnection).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]}");
await CheckJournal();
CheckConfiguration();
CheckPlans();

static async Task CheckJournal()
{
    var temp = Directory.CreateTempSubdirectory("journal-contract-");
    try
    {
        var scope = new RunnerOwnershipScope("offline", "set", 9);
        var identities = Enumerable.Range(0, 90).Select(i => new RunnerIdentity(scope, Guid.NewGuid(), $"runner-{i}", i + 1)).ToArray();
        var operations = identities.Select((identity, i) => new { identity, stage = i == 0 ? "Gone" : "Starting", revision = 0, updatedAt = DateTimeOffset.UnixEpoch }).ToArray();
        await File.WriteAllTextAsync(Path.Combine(temp.FullName, "runner-state.json"),
            JsonSerializer.Serialize(new { schemaVersion = 1, scope, operations }, JsonSerializerOptions.Web));
        await using var journal = await FileRunnerStateJournal.OpenAsync(temp.FullName, scope);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(temp.FullName, "runner-state.sqlite3"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "PRAGMA user_version";
        if ((long)query.ExecuteScalar()! != 2) throw new Exception("Migration failed");
        string? sql = typeof(FileRunnerStateJournal).GetField("SelectActiveByName", BindingFlags.Static | BindingFlags.NonPublic)?.GetRawConstantValue() as string;
        Console.WriteLine($"SQLite {db.ServerVersion}, migrated schema 2");
        if (sql is not null)
        {
            query.CommandText = "EXPLAIN QUERY PLAN " + sql;
            var parameter = query.Parameters.AddWithValue("$key", "runner-1");
            using (var reader = query.ExecuteReader())
            {
                if (!reader.Read()) throw new Exception("No query plan");
                var explanation = reader.GetString(3);
                Console.WriteLine(explanation);
                if (!explanation.Contains("SEARCH operations", StringComparison.Ordinal) || !explanation.Contains("runner_name=", StringComparison.Ordinal)) throw new Exception("No name index");
            }
            query.CommandText = sql;
            if (query.ExecuteScalar() is not string) throw new Exception("Active missing");
            foreach (var name in new[] { "Runner-1", "runner-0", "missing" })
            {
                parameter.Value = name;
                if (query.ExecuteScalar() != null) throw new Exception("Lookup mismatch");
            }
        }
        var initial = await journal.ReadActiveAsync();
        if (initial.Length != 89) throw new Exception("Migration count");
        int writes = 0;
        var random = new Random(74102);
        for (int round = 0; round < 80; round++)
        {
            for (int k = 0; k <= round % 11; k++)
            {
                var identity = identities[random.Next(1, identities.Length)];
                var before = (await journal.FindAsync(identity.OperationId))!;
                if (before.Stage == RunnerLifecycleStage.Gone) continue;
                var stage = round % 13 == 12 && k == 0 ? RunnerLifecycleStage.Gone
                    : (RunnerLifecycleStage)random.Next((int)RunnerLifecycleStage.Starting, (int)RunnerLifecycleStage.Removing + 1);
                await journal.WriteAsync(new RunnerOperationState(identity, stage, before.Revision + 1, DateTimeOffset.UnixEpoch.AddMinutes(writes)), before.Revision);
                writes++;
            }
            var active = await journal.ReadActiveAsync();
            var fresh = await journal.ReadAllAsync();
            if (!active.SequenceEqual(fresh.Where(row => row.Stage != RunnerLifecycleStage.Gone))) throw new Exception("Snapshot mismatch");
            if (initial.Any(row => row.Stage != RunnerLifecycleStage.Starting || row.Revision != 0)) throw new Exception("Changed prior snapshot");
        }
        Console.WriteLine($"Journal matched 80 full reads across {writes} committed revisions");
    }
    finally { temp.Delete(recursive: true); }
}

static void CheckConfiguration()
{
    var random = new Random(1792);
    int checks = 0;
    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    var parents = new HashSet<string?> { null, "", "missing" };
    for (int i = 0; i < 1200; i++)
    {
        var key = (i % 2 == 0 ? "SETS" : "sets") + ":" + random.Next(150) + ":" + (i % 5 == 0 ? "nested:" : "") + random.Next(80);
        values[key] = i.ToString();
        string? current = key;
        while (current != null) { parents.Add(current); current = ConfigurationPath.GetParentPath(current); }
    }

    var env = values.Select(pair => new KeyValuePair<string, string?>("SCALESET__" + pair.Key.Replace(":", "__"), pair.Value));
    var stock = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    using var s = stock as IDisposable;
    var indexed = AutoscalerApplicationConfiguration.Build(env);
    using var p = indexed as IDisposable;
    string[] earlier = ["a", "A", "2", "1", "10", "Z"];
    foreach (var parent in parents)
    {
        if (!stock.Providers.Single().GetChildKeys(earlier, parent).SequenceEqual(indexed.Providers.Last().GetChildKeys(earlier, parent))) throw new Exception("Key mismatch");
        checks++;
    }
    string keyName = "SCALESET__PROBE" + Guid.NewGuid().ToString("N") + "__Config__";
    string section = keyName["SCALESET__".Length..].Split("__")[0] + ":Config";
    Environment.SetEnvironmentVariable(keyName + "1", "one");
    var live = AutoscalerApplicationConfiguration.BuildFromEnvironment();
    using var l = live as IDisposable;
    if (live[section + ":1"] != "one" || live.GetSection(section).GetChildren().Count() != 1) throw new Exception("Live read");
    Environment.SetEnvironmentVariable(keyName + "1", null);
    Environment.SetEnvironmentVariable(keyName + "10", "ten");
    Environment.SetEnvironmentVariable(keyName + "2", "two");
    live.Reload();
    if (live[section + ":1"] != null || !live.GetSection(section).GetChildren().Select(c => c.Key).SequenceEqual(["2", "10"])) throw new Exception("Live reload");
    Console.WriteLine($"Configuration matched {checks} framework child-key queries and a live environment reload");
}

static void CheckPlans()
{
    var random = new Random(4171);
    var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    void Add(object value) => hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(value));
    int plans = 0;
    int id = 0;
    foreach (var limits in new[]{
        new HostCapacityLimits(64,null,null,2),
        new HostCapacityLimits(50,48.5m,38_000,3),
        new HostCapacityLimits(null,27m,25_000,1),
        new HostCapacityLimits(null,null,null,2)})
    {
        var sets = Enumerable.Range(1, 12).Select(i => new ScaleSetCapacityDefinition($"set-{i}",
            i % 2 == 0 ? ScalingPolicy.TotalFloor : ScalingPolicy.SpareCapacity,
            i % 3, 3 + i, new CapacityResourceQuantities(i % 5 * 0.5m, i % 4 * 512))).ToArray();
        var host = new HostCapacityCoordinator(limits, sets);
        var live = new List<CapacityReservationLease>();
        var states = Enum.GetValues<CapacityOccupancyState>();
        RunnerIdentity Next(ScaleSetCapacityDefinition set) =>
            new(new RunnerOwnershipScope("offline", set.Key, 14), new Guid(++id, 0, 0, new byte[8]), $"op-{id}");
        for (int i = 0; i < 450; i++)
        {
            var jobs = sets.ToDictionary(s => s.Key, s => random.Next(0, 22));
            var plan = host.CreatePlan(jobs);
            Add(plan.Snapshot);
            Add(plan.ScaleSets);
            plans++;
            var picked = sets[random.Next(sets.Length)];
            int index = live.Count == 0 ? -1 : random.Next(live.Count);
            switch (random.Next(7))
            {
                case 0 when index >= 0:
                    var released = live[index];
                    Add(host.TryRelease(released.Handle, released.Revision));
                    live.RemoveAt(index);
                    break;
                case 1 when index >= 0:
                    var item = live[index];
                    var update = host.TryUpdateState(item.Handle, item.Revision, states[random.Next(states.Length)]);
                    live[index] = new(item.Handle, update.CurrentRevision);
                    Add(update);
                    break;
                case 2:
                    var adopted = host.AdoptInventory(new(Next(picked), i % 23 == 0 ? new CapacityResourceQuantities(null, null) : picked.RunnerResources, states[random.Next(states.Length)]));
                    Add(adopted.Status);
                    live.Add(new(adopted.Handle!, adopted.Revision));
                    break;
                default:
                    var batch = Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
                    {
                        var set = sets[random.Next(sets.Length)];
                        return new CapacityReservationRequest(Next(set), set.RunnerResources);
                    }).ToArray();
                    var attempt = host.TryReserveBatch(plan, batch);
                    Add(attempt.Status);
                    live.AddRange(attempt.Leases);
                    break;
            }
            Add(host.CaptureSnapshot());
            if (plan.Snapshot.Version > host.CaptureSnapshot().Version) throw new Exception("Version regression");
        }
    }
    Console.WriteLine($"Capacity transcript {plans} plans SHA256 {Convert.ToHexString(hash.GetHashAndReset())}");
    hash.Dispose();
}
