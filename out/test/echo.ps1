param()
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Parse('127.0.0.2'), 9100)
$listener.Start(64)
Write-Host "echo listening 127.0.0.2:9100"
while ($true) {
  $c = $listener.AcceptTcpClient()
  $c.NoDelay = $true
  [System.Threading.ThreadPool]::QueueUserWorkItem({
    param($conn)
    try {
      $s = $conn.GetStream()
      $buf = New-Object byte[] 65536
      while (($n = $s.Read($buf,0,$buf.Length)) -gt 0) { $s.Write($buf,0,$n); $s.Flush() }
    } catch { }
    try { $conn.Close() } catch { }
  }, $c) | Out-Null
}
