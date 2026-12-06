using System.Net;
using System.Net.Sockets;

var listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 9100);
listener.Start(256);
Console.WriteLine("echo listening 127.0.0.2:9100");

while (true)
{
    var client = await listener.AcceptTcpClientAsync();
    _ = Task.Run(async () =>
    {
        try
        {
            client.NoDelay = true;
            var s = client.GetStream();
            var buf = new byte[65536];
            while (true)
            {
                int n = await s.ReadAsync(buf);
                if (n <= 0) break;
                await s.WriteAsync(buf.AsMemory(0, n));
                await s.FlushAsync();
            }
        }
        catch { }
        finally { try { client.Dispose(); } catch { } }
    });
}
