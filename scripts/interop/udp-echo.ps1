[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Listen
)

$ErrorActionPreference = 'Stop'
if ($Listen -notmatch '^(?<host>[^:]+):(?<port>\d+)$') { throw "expected HOST:PORT, got '$Listen'" }
$address = [System.Net.IPAddress]::Parse($Matches.host)
$port = [int]$Matches.port
$udp = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new($address, $port))
[Console]::Out.WriteLine("echo-ready $Listen pid=$PID")
[Console]::Out.Flush()
$remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any, 0)
try {
    while ($true) {
        $data = $udp.Receive([ref]$remote)
        [void]$udp.Send($data, $data.Length, $remote)
        [Console]::Out.WriteLine("echo $($data.Length) bytes to $remote")
        [Console]::Out.Flush()
    }
} finally {
    $udp.Dispose()
}
