# Tiny local HTTP server for the fetch tests (127.0.0.1 only). Raw TCP, so it can also send broken or lying responses.
param([string]$PortFile, [string]$ZipFile)
$ErrorActionPreference = 'Stop'
$zip = [IO.File]::ReadAllBytes($ZipFile)
$l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$l.Start()
[IO.File]::WriteAllText($PortFile, $l.LocalEndpoint.Port.ToString())
$ascii = [Text.Encoding]::ASCII
function Send($s, [string]$head, [byte[]]$body) {
    $h = $ascii.GetBytes($head + "`r`n")
    $s.Write($h, 0, $h.Length)
    if ($body) { $s.Write($body, 0, $body.Length) }
}
$deadline = (Get-Date).AddMinutes(3)
while ((Get-Date) -lt $deadline) {
    if (-not $l.Pending()) { Start-Sleep -Milliseconds 20; continue }
    $c = $l.AcceptTcpClient()
    try {
        $s = $c.GetStream(); $s.ReadTimeout = 5000
        $r = [IO.StreamReader]::new($s, $ascii)
        $first = $r.ReadLine()
        while ($r.ReadLine()) { }
        $path = ($first -split ' ')[1]
        switch ($path) {
            '/good.zip' { Send $s "HTTP/1.1 200 OK`r`nContent-Length: $($zip.Length)`r`nConnection: close`r`n" $zip }
            '/chunked.zip' {
                Send $s "HTTP/1.1 200 OK`r`nTransfer-Encoding: chunked`r`nConnection: close`r`n" $null
                for ($i = 0; $i -lt $zip.Length; $i += 700) {
                    $n = [Math]::Min(700, $zip.Length - $i)
                    $hdr = $ascii.GetBytes(('{0:x}' -f $n) + "`r`n"); $s.Write($hdr, 0, $hdr.Length)
                    $s.Write($zip, $i, $n); $s.Write($ascii.GetBytes("`r`n"), 0, 2)
                }
                $end = $ascii.GetBytes("0`r`n`r`n"); $s.Write($end, 0, $end.Length)
            }
            '/redir' { Send $s "HTTP/1.1 302 Found`r`nLocation: /good.zip`r`nContent-Length: 0`r`n" $null }
            '/redir-internal' { Send $s "HTTP/1.1 302 Found`r`nLocation: http://10.1.2.3/x.zip`r`nContent-Length: 0`r`n" $null }
            '/redir-https-internal' { Send $s "HTTP/1.1 301 Moved`r`nLocation: https://192.168.0.5/x.zip`r`nContent-Length: 0`r`n" $null }
            '/loop' { Send $s "HTTP/1.1 302 Found`r`nLocation: /loop`r`nContent-Length: 0`r`n" $null }
            '/huge' { Send $s "HTTP/1.1 200 OK`r`nContent-Length: 999999999999`r`n" $null }
            '/endless' {
                Send $s "HTTP/1.1 200 OK`r`nConnection: close`r`n" $null
                $chunk = New-Object byte[] 65536
                try { for ($i = 0; $i -lt 64; $i++) { $s.Write($chunk, 0, $chunk.Length) } } catch { }
            }
            '/quit' { Send $s "HTTP/1.1 200 OK`r`nContent-Length: 0`r`n" $null; $c.Close(); $l.Stop(); return }
            default { Send $s "HTTP/1.1 404 Not Found`r`nContent-Length: 0`r`n" $null }
        }
        $s.Flush()
    } catch { } finally { $c.Close() }
}
$l.Stop()
