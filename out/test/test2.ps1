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

function HashBytes([byte[]]$b) {
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try { return [System.BitConverter]::ToString($sha.ComputeHash($b)).Replace('-', '') } finally { $sha.Dispose() }
}

function NewConn([int]$timeout = 15000) {
  $c = [System.Net.Sockets.TcpClient]::new()
  $c.NoDelay = $true
  $c.ReceiveTimeout = $timeout
  $c.SendTimeout = $timeout
  $c.Connect('127.0.0.1', 9100)
  return $c
}

$c = NewConn
$s = $c.GetStream()
$msg = [Text.Encoding]::ASCII.GetBytes('hello relay')
$s.Write($msg, 0, $msg.Length); $s.Flush()
$back = ReadExact $s $msg.Length
$c.Close()
if ([Text.Encoding]::ASCII.GetString($back) -ne 'hello relay') { throw 'small echo failed' }
Write-Host 'PASS small echo'

$rnd = [System.Random]::new(1234)
$big = New-Object byte[] (4 * 1024 * 1024)
$rnd.NextBytes($big)
$c = NewConn 60000
$s = $c.GetStream()
$sw = [Diagnostics.Stopwatch]::StartNew()
$s.Write($big, 0, $big.Length); $s.Flush()
$back = ReadExact $s $big.Length
$sw.Stop()
$c.Close()
if ((HashBytes $big) -ne (HashBytes $back)) { throw '4MB echo mismatch' }
Write-Host ("PASS 4MB echo  {0:N2}s  {1:N1} MB/s" -f $sw.Elapsed.TotalSeconds, (8 / $sw.Elapsed.TotalSeconds))

$c = NewConn
$s = $c.GetStream()
$chunk = New-Object byte[] 1024
$rnd.NextBytes($chunk)
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 300; $i++) {
  $s.Write($chunk, 0, $chunk.Length); $s.Flush()
  $got = ReadExact $s $chunk.Length
  if ((HashBytes $got) -ne (HashBytes $chunk)) { throw "duplex mismatch at $i" }
  [System.Threading.Thread]::Sleep(10)
}
$sw.Stop()
$c.Close()
Write-Host ("PASS duplex 300 rounds  {0:N2}s" -f $sw.Elapsed.TotalSeconds)

$jobs = @()
for ($k = 0; $k -lt 8; $k++) {
  $jobs += Start-Job -ScriptBlock {
    param($id)
    $rnd = [System.Random]::new($id)
    $data = New-Object byte[] (512 * 1024)
    $rnd.NextBytes($data)
    $c = [System.Net.Sockets.TcpClient]::new()
    $c.NoDelay = $true
    $c.ReceiveTimeout = 60000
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
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $h1 = [System.BitConverter]::ToString($sha.ComputeHash($data)).Replace('-', '')
    $h2 = [System.BitConverter]::ToString($sha.ComputeHash($buf)).Replace('-', '')
    $sha.Dispose()
    if ($h1 -ne $h2) { throw "mismatch" }
    return "ok-$id"
  } -ArgumentList $k
}
$res = $jobs | Wait-Job -Timeout 90 | Receive-Job
$jobs | Remove-Job -Force
$ok = @($res | Where-Object { $_ -like 'ok-*' }).Count
if ($ok -ne 8) { throw "concurrency failed: $ok / $res" }
Write-Host 'PASS concurrency 8x512KB'

for ($i = 0; $i -lt 50; $i++) {
  $c = NewConn 10000
  $s = $c.GetStream()
  $b = [Text.Encoding]::ASCII.GetBytes("short-$i")
  $s.Write($b, 0, $b.Length); $s.Flush()
  $r = ReadExact $s $b.Length
  $c.Close()
  if ([Text.Encoding]::ASCII.GetString($r) -ne "short-$i") { throw "short conn $i failed" }
}
Write-Host 'PASS 50 short connections'
Write-Host 'ALL PASS'