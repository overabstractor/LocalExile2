# Simula lo que manda OverInteractive cuando un viewer activa algo. Ejemplos:
#   .\viewer.ps1 spawn 'Death Knight' 3 -Viewer 'MartaGamer'
#   .\viewer.ps1 speed 60 -Segundos 20
#   .\viewer.ps1 status
param([Parameter(Mandatory)][string]$Codigo, [string]$P1, [string]$P2, [string]$Viewer = 'ViewerDePrueba', [double]$Segundos = 0)
$c = New-Object Net.Sockets.TcpClient('127.0.0.1', 58407)
$s = $c.GetStream(); $s.ReadTimeout = 6000
if ($Codigo -in 'status', 'ping') { $m = @{ id = 1; type = $Codigo } }
else {
    $p = @(@($P1, $P2) | Where-Object { $_ }) + $Viewer
    $m = @{ id = 1; type = 'invoke'; code = "poe2_$Codigo"; parameters = $p; duration = $(if ($Segundos) { [long]($Segundos * 1000) } else { $null }); viewer = $Viewer }
}
$b = [Text.Encoding]::UTF8.GetBytes(($m | ConvertTo-Json -Compress -Depth 4)) + [byte]0
$s.Write($b, 0, $b.Length)
$buf = New-Object byte[] 4096; $n = $s.Read($buf, 0, 4096)
[Text.Encoding]::UTF8.GetString($buf, 0, $n).TrimEnd([char]0)
$c.Close()
