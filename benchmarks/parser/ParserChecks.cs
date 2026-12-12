using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

internal static class ParserChecks
{
    public static void Run(Parser main, Parser optimized)
    {
        static Func<string, object> Text(Parser p) =>
            p.Method.DeclaringType!.GetMethod("Parse", [typeof(string)])!.CreateDelegate<Func<string, object>>();
        var baselineText = Text(main);
        var optimizedText = Text(optimized);
        var regular = new JsonSerializerOptions();
        var relaxed = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string[] known = ["JobAvailable", "JobAssigned", "JobStarted", "JobCompleted"];
        string[] names = ["test", "caf\u00e9", "工程 🔭", "trailing ", "quote \" + backslash \\", "\u0000\t\n", "ß", "١", "e\u0301"];
        var random = new Random(1379);
        int comparisons = 0, valid = 0;
        const string prefix = "{\"messageType\":\"RunnerScaleSetJobMessages\",\"messageId\":8000000001,\"body\":";
        foreach (var malformed in new[] {
            "", "null", "[]", "{}", "{", "{\"messageType\":4}", "{\"messageType\":\"Future\"}",
            "{\"messageType\":\"RunnerScaleSetJobMessages\",\"messageId\":1.5}",
            "{\"messageType\":\"RunnerScaleSetJobMessages\"}", prefix+"null}", prefix+"{}]", prefix+"[]}", prefix+"false}",
            prefix+"\"\\uD800\"}", prefix+"\"\\uDC00\"}", prefix+"\"[]\",\"body\":\"null\"}",
            prefix+"\"[1]\",\"statistics\":false}", prefix+"\"\", \"statistics\": {\"totalBusyRunners\":3}}"
        }) Compare(malformed);
        foreach (var inner in new[] {
            "null", "", " ", "[]", "{}", "0", "[", "[true]", "[null,{},null]", "\ufeff[]", "[{\"messageType\":2}]",
            "[{\"messageType\":\"Unknown\",\"runnerId\":{}}]", "[{\"messageType\":null}]",
            "[{\"messageType\":\"Job\\u0053tarted\",\"runnerName\":\"\\uD83C\\uDF0F\"}]",
            "[{\"messageType\":\"Job\\uD800\"}]", "[{\"messageType\":\"JobStarted\",\"runnerName\":\"\\uDC00\"}]",
            "[{\"messageType\":\"JobAssigned\",\"messageType\":\"JobCompleted\"}]",
            "[{\"messageType\":\"JobStarted\",\"runnerId\":9223372036854775808}]",
            "[{\"messageType\":\"JobAvailable\",\"requestLabels\":[\"linux\",null]}]",
            "[{\"messageType\":\"JobStarted\",\"queueTime\":\"not a timestamp\"}]"
        }) Compare(prefix+JsonSerializer.Serialize(inner)+"}");
        foreach (byte invalid in new byte[] { 0x80, 0xFF, 0xC0, 0xF0 })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(prefix+"\"X\"}");
            bytes[^3] = invalid;
            AssertEqual(() => main(bytes), () => optimized(bytes));
        }
        for (int pass = 0; pass < 1000; pass++)
        {
            var settings = pass % 2 == 0 ? regular : relaxed;
            var inner = new List<string>();
            for (int job = 0, n = random.Next(1, 11); job < n; job++)
            {
                var title = names[random.Next(names.Length)];
                string type = random.Next(6) < 5 ? known[random.Next(4)] : "Unrecognized";
                string item = JsonSerializer.Serialize(new
                {
                    messageType = type, runnerRequestId = (long)pass * int.MaxValue + job,
                    runnerName = title, runnerId = pass + 1, jobDisplayName = title, requestLabels = new[] { title, "test" },
                    result = "Succeeded"
                }, settings);
                if (pass % 3 == 1) item = item.Replace("Job", @"J\u006fb").Replace("messageType", @"message\u0054ype");
                if (pass % 19 == 2) item = item.Replace("\"messageType\":", "\"messageType\":null,\"messageType\":");
                inner.Add(item);
            }

            if (pass % 23 == 0) inner.Add("null");
            if (pass % 17 == 0) inner.Add("{\"messageType\":\"JobStarted\",\"runnerId\":\"wrong\"}");
            string text = prefix + JsonSerializer.Serialize("[" + string.Join(',', inner) + "]", settings) +
                ",\"statistics\":{\"totalAssignedJobs\":5}}";
            if (pass % 7 == 2) text = "\ufeff" + text;
            if (pass % 11 == 0) text = text.Replace("RunnerScaleSetJobMessages", @"Runner\u0053caleSetJobMessages");
            if (pass % 13 == 4) text = text.Replace("\"body\"", @"""bo\u0064y""");
            Compare(text);
        }

        Console.WriteLine($"Public parser matched {comparisons} comparisons including {valid} valid results and {comparisons - valid} exceptions");

        void Compare(string payload)
        {
            byte[] data = Encoding.UTF8.GetBytes(payload);
            AssertEqual(() => main(data), () => optimized(data));
            AssertEqual(() => baselineText(payload), () => optimizedText(payload));
        }

        void AssertEqual(Func<object> a, Func<object> b)
        {
            string left = Describe(a);
            string right = Describe(b);
            if (left != right) throw new InvalidOperationException($"Mismatch at {comparisons}: {left} vs. {right}");
            comparisons++;
            if (left.StartsWith("ok ", StringComparison.Ordinal)) valid++;
        }

        static string Describe(Func<object> decode)
        {
            object value;
            try { value = decode(); }
            catch (Exception error) { return $"{error.GetType().FullName} {error.Message}"; }
            return $"ok {JsonSerializer.Serialize(value)}";
        }
    }
}
