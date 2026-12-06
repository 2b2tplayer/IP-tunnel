
$ErrorActionPreference='Stop'
$c=[System.Net.Sockets.TcpClient]::new(); $c.NoDelay=$true; $c.ReceiveTimeout=10000
$c.Connect('127.0.0.1',9103); $s=$c.GetStream()
$buf=New-Object byte[] 512; $n=$s.Read($buf,0,$buf.Length); $line=[Text.Encoding]::ASCII.GetString($buf,0,$n).Trim()
"proxy-line: " + $line
if ($line -notmatch 'GOT PROXY TCP4 127\.0\.0\.1 127\.0\.0\.1 \d+ 9103') { throw 'bad proxy header' }
$c.Close()
"PASS proxy header"

$u=[System.Net.Sockets.UdpClient]::new(); $u.Client.ReceiveTimeout=5000
$payload=[Text.Encoding]::ASCII.GetBytes('udp-hello')
$u.Send($payload,$payload.Length,'127.0.0.1',9101) | Out-Null
$ep=[System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any,0)
$got=$u.Receive([ref]$ep)
if([Text.Encoding]::ASCII.GetString($got) -ne 'udp-hello'){ throw 'udp mismatch' }
$u.Dispose()
"PASS udp"
