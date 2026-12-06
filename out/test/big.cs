using System.Diagnostics;
using System.Net.Sockets;

int mb = args.Length > 0 ? int.Parse(args[0]) : 100;

using var c = new TcpClient();
c.NoDelay = true;
c.ReceiveTimeout = 120000;
await c.ConnectAsync("127.0.0.1", 9100);
var s = c.GetStream();

var chunk = new byte[256 * 1024];
Random.Shared.NextBytes(chunk);
long total = (long)mb * 1024 * 1024;
var recv = new byte[chunk.Length];

var sw = Stopwatch.StartNew();
long sent = 0, got = 0;
while (sent < total)
{
    int n = (int)Math.Min(chunk.Length, total - sent);
    await s.WriteAsync(chunk.AsMemory(0, n));
    sent += n;

    int off = 0;
    while (off < n)
    {
        int r = await s.ReadAsync(recv.AsMemory(off, n - off));
        if (r <= 0) throw new IOException("eof");
        off += r;
    }
    got += n;
}
sw.Stop();
Console.WriteLine($"{mb} MB bidirectional echo: {sw.Elapsed.TotalSeconds:F2}s  {mb / sw.Elapsed.TotalSeconds:F1} MB/s");
