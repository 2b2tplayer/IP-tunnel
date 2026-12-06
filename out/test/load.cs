using System.Diagnostics;
using System.Net.Sockets;

int conns = args.Length > 0 ? int.Parse(args[0]) : 16;
int rounds = args.Length > 1 ? int.Parse(args[1]) : 50;
int gap = args.Length > 2 ? int.Parse(args[2]) : 100;

Console.WriteLine($"load: {conns} conns x {rounds} rounds x {gap}ms");

var sw = Stopwatch.StartNew();
var done = 0;
var failures = 0;

var tasks = Enumerable.Range(0, conns).Select(i => Task.Run(async () =>
{
    try
    {
        using var c = new TcpClient();
        c.NoDelay = true;
        await c.ConnectAsync("127.0.0.1", 9100);
        var s = c.GetStream();
        var recv = new byte[1024];
        var send = new byte[1024];

        for (int r = 0; r < rounds; r++)
        {
            Random.Shared.NextBytes(send);
            await s.WriteAsync(send);
            int off = 0;
            while (off < send.Length)
            {
                int n = await s.ReadAsync(recv.AsMemory(off));
                if (n <= 0) throw new IOException("eof");
                off += n;
            }
            if (!recv.AsSpan(0, send.Length).SequenceEqual(send)) throw new IOException("mismatch");
            await Task.Delay(gap);
        }
        Interlocked.Increment(ref done);
    }
    catch (Exception ex)
    {
        Interlocked.Increment(ref failures);
        Console.WriteLine($"conn {i} FAILED: {ex.Message}");
    }
})).ToArray();

await Task.WhenAll(tasks);
sw.Stop();
Console.WriteLine($"done={done} fail={failures} elapsed={sw.Elapsed.TotalSeconds:F1}s");
