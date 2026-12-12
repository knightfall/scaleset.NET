using System.Net;
using ScaleSet.Client;

internal static class ResponseChecks
{
    private const int Limit = 32 * 1024 * 1024;

    internal static async Task RunAsync()
    {
        // Both sides use the actual success-body limit from ScaleSetClient.Transport.
        foreach (int length in new[] { Limit - 1, Limit, Limit + 1 })
        {
            await CheckAsync(length, Limit, length, fragmented: false);
        }

        Console.WriteLine("Response bytes and truncation matched at 32 MiB minus one, exactly 32 MiB and 32 MiB plus one");
        var random = new Random(173413);
        for (int group = 0; group < 16; group++)
        {
            var work = new List<Task>();
            for (int item = 0; item < 16; item++)
            {
                int length = random.Next(1, 260000);
                int max = (item % 4) switch
                {
                    0 => length,
                    1 => length - 1,
                    2 => int.MaxValue,
                    _ => random.Next(0, length + 1)
                };
                work.Add(CheckAsync(length, max, random.Next(), fragmented: true));
            }

            await Task.WhenAll(work);
        }

        Console.WriteLine("256 fragmented reads in groups of 16 matched the original bytes, bounds and truncation");
    }

    private static async Task CheckAsync(int length, int max, int seed, bool fragmented)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = fragmented
            ? new StreamContent(new FragmentedStream(bytes, seed))
            : new ByteArrayContent(bytes);
        response.Content.Headers.ContentLength = (seed % 3) switch { 0 => null, 1 => 3, _ => long.MaxValue };
        var result = await ScaleSetClientDiagnostics.ReadResponseBytesAsync(response, max, default, default, default, default);
        if (fragmented)
        {
            // Let other readers reuse any returned arrays before checking the snapshot.
            await Task.Yield();
        }

        if (result.Failure != ScaleSetClientDiagnostics.ResponseBodyReadFailure.None ||
            result.Truncated != (length > max) || result.IsIncomplete ||
            !bytes.AsSpan(0, Math.Min(max, length)).SequenceEqual(result.RawBytes))
        {
            throw new InvalidOperationException($"Incorrect body for length {length}, limit {max}, seed {seed}");
        }
    }

    private sealed class FragmentedStream(byte[] bytes, int seed) : MemoryStream(bytes, writable: false)
    {
        private readonly Random _random = new(seed);
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return Read(buffer.Span[..Math.Min(buffer.Length, _random.Next(1, 8000))]);
        }
    }
}
