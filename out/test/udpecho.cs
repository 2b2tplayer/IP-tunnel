using System.Net;
using System.Net.Sockets;

var u = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9101));
Console.WriteLine("udp echo 127.0.0.2:9101");
while (true)
{
    var r = await u.ReceiveAsync();
    await u.SendAsync(r.Buffer, r.RemoteEndPoint);
}
