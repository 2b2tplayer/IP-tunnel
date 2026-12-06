using System.Net;
using System.Net.Sockets;
using System.Text;

var l = new TcpListener(IPAddress.Parse("127.0.0.2"), 9103);
l.Start(32);
Console.WriteLine("proxy echo 127.0.0.2:9103");
while (true)
{
    var c = await l.AcceptTcpClientAsync();
    _ = Task.Run(async () =>
    {
        try
        {
            var s = c.GetStream();
            var sb = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                int n = await s.ReadAsync(one);
                if (n == 0) break;
                sb.Append((char)one[0]);
                if (one[0] == (byte)'\n') break;
                if (sb.Length > 1024) break;
            }
            Console.WriteLine("first line: " + sb.ToString().TrimEnd());
            var reply = Encoding.ASCII.GetBytes("GOT " + sb.ToString().TrimEnd() + "\n");
            await s.WriteAsync(reply);
            c.Client.Shutdown(SocketShutdown.Send);
            await Task.Delay(100);
        }
        catch (Exception ex) { Console.WriteLine("err " + ex.Message); }
        finally { try { c.Dispose(); } catch { } }
    });
}
