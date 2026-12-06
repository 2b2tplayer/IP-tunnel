using System.Net;
using System.Net.Sockets;
using System.Text;

// 1) TCP with server closing after response
using (var c = new TcpClient())
{
    c.NoDelay = true;
    await c.ConnectAsync("127.0.0.1", 9102);
    var s = c.GetStream();
    await s.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n\r\n"));
    var ms = new MemoryStream();
    var buf = new byte[65536];
    while (true)
    {
        int n = await s.ReadAsync(buf);
        if (n <= 0) break;
        ms.Write(buf, 0, n);
    }
    Console.WriteLine($"tcp-close: received {ms.Length} bytes, expected {200 * 1024}");
    if (ms.Length != 200 * 1024) throw new Exception("short read");
}

// 2) UDP echo through relay
using (var u = new UdpClient())
{
    u.Client.ReceiveTimeout = 5000;
    var ep = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9101);
    for (int i = 0; i < 5; i++)
    {
        var payload = Encoding.ASCII.GetBytes("udp-" + i + "-" + new string('x', 200));
        await u.SendAsync(payload, ep);
        var r = await u.ReceiveAsync();
        var got = Encoding.ASCII.GetString(r.Buffer);
        if (got != Encoding.ASCII.GetString(payload)) throw new Exception("udp mismatch " + i);
    }
    Console.WriteLine("udp-echo: 5/5 ok");
}
Console.WriteLine("OK");
