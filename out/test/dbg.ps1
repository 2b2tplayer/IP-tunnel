$ErrorActionPreference = 'Stop'
function New-Conn([int]$timeout = 15000) {
  $c = [System.Net.Sockets.TcpClient]::new()
  $c.NoDelay = $true
  $c.ReceiveTimeout = $timeout
  $c.Connect('127.0.0.1', 9100)
  return $c
}
$c = New-Conn
Write-Host ("null? " + ($null -eq $c))
Write-Host ("type " + $c.GetType().FullName)
