using System.Net.Sockets;
using Ip.Tunnel;

string host = args[0];
int port = int.Parse(args[1]);
byte[] psk = Convert.FromHexString(args[2]);
byte mode = byte.Parse(args[3]);

using var c = new TcpClient();
c.Connect(host, port);
c.ReceiveTimeout = 5000;
var s = c.GetStream();
if (!Relay.ClientHandshake(s, psk, out var keys, out var sid))
{
    Console.WriteLine("handshake failed");
    return 1;
}
Console.WriteLine("handshake ok");

ulong seq = 0;
Relay.WriteRecord(s, keys.SendKey, sid, ref seq, RelayType.Mode, new[] { mode });
Console.WriteLine("mode sent: " + mode);

ulong recv = 0;
try
{
    while (true)
    {
        if (!Relay.ReadRecord(s, keys.RecvKey, sid, ref recv, out var type, out var pl))
        {
            Console.WriteLine("eof");
            break;
        }
        Console.WriteLine("record type=" + type + " len=" + pl.Length +
                          (type == RelayType.Reject ? " reason=" + System.Text.Encoding.UTF8.GetString(pl) : ""));
        if (type == RelayType.Reject) break;
    }
}
catch (Exception ex)
{
    Console.WriteLine("timeout/no-reply: " + ex.Message);
}
return 0;
