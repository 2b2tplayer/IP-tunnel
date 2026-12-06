using System.Net.Sockets;
using System.Text;

using var c = new TcpClient();
await c.ConnectAsync("127.0.0.1", 9103);
var s = c.GetStream();
var buf = new byte[2048];
int n = await s.ReadAsync(buf);
string got = Encoding.ASCII.GetString(buf, 0, n);
Console.WriteLine("reply: " + got.Replace("\r", "").Replace("\n", " | "));
if (!got.Contains("PROXY TCP4 127.0.0.1 127.0.0.1")) throw new Exception("no proxy line");
Console.WriteLine("PROXY OK");
