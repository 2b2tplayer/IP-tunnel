$ErrorActionPreference = 'Stop'

function ReadExact($s, [int]$n) {
  $buf = New-Object byte[] $n
  $off = 0
  while ($off -lt $n) {
    $r = $s.Read($buf, $off, $n - $off)
    if ($r -le 0) { throw "unexpected EOF ($off/$n)" }
    $off += $r
  }
  return ,$buf
}

function Hash([byte[]]$b) {
  return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($b))
}

function New-Conn([int]$timeout = 15000) {
  $c = [System.Net.Sockets.TcpClient]::new()
  $c.NoDelay = $true
  $c.ReceiveTimeout = $timeout
  $c.SendTimeout = $timeout
  $c.Connect('127.0.0.1', 9100)
  return $c
}

# 1) 小报文
$c = New-Conn
$s = $c.GetStream()
$msg = [Text.Encoding]::ASCII.GetBytes('hello relay')
$s.Write($msg, 0, $msg.Length); $s.Flush()
$back = ReadExact $s $msg.Length
$c.Close()
if ([Text.Encoding]::ASCII.GetString($back) -ne 'hello relay') { throw 'small echo failed' }
Write-Host 'PASS small echo'

# 2) 4MB 双向整体回显
$rnd = [System.Random]::new(1234)
$big = New-Object byte[] (4 * 1024 * 1024)
$rnd.NextBytes($big)
$c = New-Conn 60000
$s = $c.GetStream()
$sw = [Diagnostics.Stopwatch]::StartNew()
$s.Write($big, 0, $big.Length); $s.Flush()
$back = ReadExact $s $big.Length
$sw.Stop()
$c.Close()
if ((Hash $big) -ne (Hash $back)) { throw '4MB echo mismatch' }
Write-Host ("PASS 4MB echo  {0:N2}s  {1:N1} MB/s" -f $sw.Elapsed.TotalSeconds, (8 / $sw.Elapsed.TotalSeconds))

# 3) 持续双向小包（模拟远程桌面/交互式会话）
$c = New-Conn
$s = $c.GetStream()
$chunk = New-Object byte[] 1024
$rnd.NextBytes($chunk)
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 300; $i++) {
  $s.Write($chunk, 0, $chunk.Length); $s.Flush()
  $got = ReadExact $s $chunk.Length
  if ((Hash $got) -ne (Hash $chunk)) { throw "duplex mismatch at $i" }
  [System.Threading.Thread]::Sleep(10)
}
$sw.Stop()
$c.Close()
Write-Host ("PASS duplex 300 rounds  {0:N2}s" -f $sw.Elapsed.TotalSeconds)

# 4) 并发 8 条长连接
$jobs = @()
for ($k = 0; $k -lt 8; $k++) {
  $jobs += Start-Job -ScriptBlock {
    param($id)
    $rnd = [System.Random]::new($id)
    $data = New-Object byte[] (512 * 1024)
    $rnd.NextBytes($data)
    $c = [System.Net.Sockets.TcpClient]::new()
    $c.NoDelay = $true
    $c.ReceiveTimeout = 30000
    $c.Connect('127.0.0.1', 9100)
    $s = $c.GetStream()
    $s.Write($data, 0, $data.Length); $s.Flush()
    $buf = New-Object byte[] $data.Length
    $off = 0
    while ($off -lt $data.Length) {
      $r = $s.Read($buf, $off, $data.Length - $off)
      if ($r -le 0) { throw "eof" }
      $off += $r
    }
    $c.Close()
    $h1 = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($data))
    $h2 = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($buf))
    if ($h1 -ne $h2) { throw "mismatch" }
    return "ok-$id"
  } -ArgumentList $k
}
$res = $jobs | Wait-Job -Timeout 60 | Receive-Job
$jobs | Remove-Job -Force
if (($res | Where-Object { $_ -like 'ok-*' }).Count -ne 8) { throw "concurrency failed: $res" }
Write-Host 'PASS concurrency 8x512KB'

# 5) 50 次短连接
for ($i = 0; $i -lt 50; $i++) {
  $c = New-Conn 10000
  $s = $c.GetStream()
  $b = [Text.Encoding]::ASCII.GetBytes("short-$i")
  $s.Write($b, 0, $b.Length); $s.Flush()
  $r = ReadExact $s $b.Length
  $c.Close()
  if ([Text.Encoding]::ASCII.GetString($r) -ne "short-$i") { throw "short conn $i failed" }
}
Write-Host 'PASS 50 short connections'
Write-Host 'ALL PASS'
