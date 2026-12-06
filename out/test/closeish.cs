using System.Net;
using System.Net.Sockets;

var l = new TcpListener(IPAddress.Parse("127.0.0.2"), 9102);
l.Start(64);
Console.WriteLine("closing tcp server 127.0.0.2:9102");

while (true)
{
    var c = await l.AcceptTcpClientAsync();
    _ = Task.Run(async () =>
    {
        try
        {
            c.NoDelay = true;
            var s = c.GetStream();
            var buf = new byte[4096];
            // read one request chunk, then answer with 200KB and close
            int n = await s.ReadAsync(buf);
            Console.WriteLine($"req {n} bytes");
            var body = new byte[200 * 1024];
            Random.Shared.NextBytes(body);
            await s.WriteAsync(body);
            await s.FlushAsync();
            c.Client.Shutdown(SocketShutdown.Send);
            await Task.Delay(150);
        }
        catch (Exception ex) { Console.WriteLine("err " + ex.Message); }
        finally { try { c.Dispose(); } catch { } }
    });
}
