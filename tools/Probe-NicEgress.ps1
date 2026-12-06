#Requires -Version 5.1
<#
.SYNOPSIS
    PetrelRoute 探针 v1 —— 验证「把流量指定到某块网卡」在本机是否真的可行。

.DESCRIPTION
    本脚本不修改任何系统配置（不写路由、不装驱动、不注入进程），只做只读探测
    和出站连接实验，用于在动手开发前判定技术路线的物理可行性。

    回答 5 个问题：
      1. 本机有几块「有独立出口」的网卡？各自出口公网 IP 是什么？
      2. 绑定源地址 (bind) 能否强制走指定网卡？
      3. IP_UNICAST_IF 能否强制走指定网卡？
      4. 目标主机在各网卡上是否可达？对端是否校验源 IP？
      5. 不同网卡解析同一域名是否得到不同 IP？(CDN 就近解析)

.PARAMETER Target
    要验证的目标，域名或 IP，例如 example.com / 1.2.3.4

.PARAMETER Port
    目标端口，默认 443

.PARAMETER InterfaceIndex
    只测试指定网卡 ifIndex，可传多个。默认测试全部选中网卡。

.PARAMETER TimeoutMs
    单次连接超时毫秒数，默认 3000

.PARAMETER SkipEcho
    跳过公网 IP 回显测试（离线 / 无外网时使用）

.PARAMETER OutFile
    另存报告，后缀 .json 存结构化结果，.md 存可读报告

.EXAMPLE
    .\Probe-NicEgress.ps1

.EXAMPLE
    .\Probe-NicEgress.ps1 -Target gitlab.company.com -Port 443

.EXAMPLE
    .\Probe-NicEgress.ps1 -Target 10.0.0.8 -Port 3306 -InterfaceIndex 12,15
#>
[CmdletBinding()]
param(
    [string]$Target = '',
    [int]$Port = 443,
    [int[]]$InterfaceIndex = @(),
    [int]$TimeoutMs = 3000,
    [switch]$SkipEcho,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Continue'
$script:Findings = New-Object System.Collections.ArrayList
$script:Sw = [System.Diagnostics.Stopwatch]::StartNew()

# =====================================================================
#  输出辅助
# =====================================================================
function Write-Section {
    param([string]$Title)
    Write-Host ''
    Write-Host ('-' * 78) -ForegroundColor DarkGray
    Write-Host "  $Title" -ForegroundColor Cyan
    Write-Host ('-' * 78) -ForegroundColor DarkGray
}

function Write-Ok    { param([string]$m) Write-Host "  [ OK ] $m" -ForegroundColor Green }
function Write-Fail  { param([string]$m) Write-Host "  [FAIL] $m" -ForegroundColor Red }
function Write-Warn  { param([string]$m) Write-Host "  [WARN] $m" -ForegroundColor Yellow }
function Write-Info  { param([string]$m) Write-Host "         $m" -ForegroundColor Gray }

function Add-Finding {
    param([string]$Key, [string]$Verdict, [string]$Detail)
    [void]$script:Findings.Add([pscustomobject]@{
        Key     = $Key
        Verdict = $Verdict
        Detail  = $Detail
    })
}

# =====================================================================
#  1. 网卡快照
# =====================================================================
function Test-IsVirtualNic {
    param([string]$Description, [string]$Name)
    $pattern = 'Hyper-V|Virtual|VMware|VirtualBox|TAP-|Wintun|WireGuard|Tailscale|ZeroTier|Docker|Loopback|Bluetooth|Npcap|WAN Miniport|VPN|Pseudo'
    return ($Description -match $pattern) -or ($Name -match $pattern)
}

function Get-NicSnapshot {
    $list = New-Object System.Collections.ArrayList

    $adapters = @(Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Up' })
    if ($adapters.Count -eq 0) {
        Write-Fail '未枚举到任何 Up 状态的网卡'
        return $list
    }

    foreach ($a in $adapters) {
        $v4 = @(Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.IPAddress -ne '127.0.0.1' -and $_.IPAddress -notlike '169.254.*' })
        $v6 = @(Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue |
                Where-Object { $_.IPAddress -notlike 'fe80*' -and $_.SuffixOrigin -ne 'Random' -and $_.IPAddress -ne '::1' })

        $defRoute = @(Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
                      Sort-Object RouteMetric | Select-Object -First 1)
        $defRoute6 = @(Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix '::/0' -ErrorAction SilentlyContinue |
                       Sort-Object RouteMetric | Select-Object -First 1)
        $ifMetric = @(Get-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                      Select-Object -First 1)

        $gw = ''
        $routeMetric = 0
        if ($defRoute.Count -gt 0 -and $defRoute[0].NextHop -and $defRoute[0].NextHop -ne '0.0.0.0') {
            $gw = $defRoute[0].NextHop
            $routeMetric = [int]$defRoute[0].RouteMetric
        }

        $ifm = 0
        if ($ifMetric.Count -gt 0) { $ifm = [int]$ifMetric[0].InterfaceMetric }

        $obj = [pscustomobject]@{
            IfIndex      = [int]$a.ifIndex
            Name         = $a.Name
            Description  = $a.InterfaceDescription
            Mac          = $a.MacAddress
            LinkSpeed    = $a.LinkSpeed
            IPv4         = ($v4 | ForEach-Object { $_.IPAddress }) -join ', '
            IPv6         = ($v6 | ForEach-Object { $_.IPAddress }) -join ', '
            Gateway      = $gw
            GatewayV6    = $(if ($defRoute6.Count -gt 0) { $defRoute6[0].NextHop } else { '' })
            InterfaceMetric = $ifm
            RouteMetric  = $routeMetric
            Effective    = $ifm + $routeMetric
            IsVirtual    = (Test-IsVirtualNic -Description $a.InterfaceDescription -Name $a.Name)
        }
        [void]$list.Add($obj)
    }

    return ($list | Sort-Object Effective)
}

function Get-DisplayWidth {
    param([string]$s)
    $w = 0
    foreach ($ch in $s.ToCharArray()) {
        $code = [int]$ch
        if (($code -ge 0x1100 -and $code -le 0x115F) -or
            ($code -ge 0x2E80 -and $code -le 0xA4CF) -or
            ($code -ge 0xAC00 -and $code -le 0xD7A3) -or
            ($code -ge 0xF900 -and $code -le 0xFAFF) -or
            ($code -ge 0xFE30 -and $code -le 0xFE6F) -or
            ($code -ge 0xFF00 -and $code -le 0xFF60) -or
            ($code -ge 0xFFE0 -and $code -le 0xFFE6)) { $w += 2 } else { $w += 1 }
    }
    return $w
}

function Pad-Display {
    param([string]$s, [int]$Width)
    $cur = Get-DisplayWidth -s $s
    if ($cur -ge $Width) { return $s }
    return $s + (' ' * ($Width - $cur))
}

function Format-NicTable {
    param($Nics)
    foreach ($n in $Nics) {
        $kind = $(if ($n.IsVirtual) { '虚拟' } else { '物理' })
        $gw = $(if ($n.Gateway) { $n.Gateway } else { '-' })
        $line = '  [' + (Pad-Display ("$($n.IfIndex)") 4) + '] ' +
                (Pad-Display $n.Name 16) + $kind + '  ' +
                (Pad-Display $n.IPv4 15) + 'gw ' + (Pad-Display $gw 15) +
                'm=' + $n.Effective
        Write-Host $line -ForegroundColor $(if ($n.IsVirtual) { 'DarkGray' } else { 'Gray' })
    }
}

# =====================================================================
#  2. Socket 底层：绑定源地址 / IP_UNICAST_IF
# =====================================================================
function Set-UnicastInterface {
    param(
        [System.Net.Sockets.Socket]$Sock,
        [System.Net.Sockets.AddressFamily]$Family,
        [int]$IfIndex
    )
    $host21 = [BitConverter]::GetBytes([uint32]$IfIndex)
    [Array]::Reverse($host21)          # -> network byte order (big endian)
    if ($Family -eq [System.Net.Sockets.AddressFamily]::InterNetwork) {
        $Sock.SetSocketOption([System.Net.Sockets.SocketOptionLevel]::IP, 31, $host21)
    } else {
        try {
            $Sock.SetSocketOption([System.Net.Sockets.SocketOptionLevel]::IPv6, 31, $host21)
        } catch {
            # 部分系统 IPv6 该选项需要 host byte order
            $Sock.SetSocketOption([System.Net.Sockets.SocketOptionLevel]::IPv6, 31,
                [BitConverter]::GetBytes([int]$IfIndex))
        }
    }
}

function New-ProbeTcpSocket {
    param(
        [System.Net.IPAddress]$RemoteAddress,
        [int]$Port,
        [System.Net.IPAddress]$BindAddress,
        [int]$IfIndex = 0,
        [int]$TimeoutMs = 3000
    )

    $sock = New-Object System.Net.Sockets.Socket(
        $RemoteAddress.AddressFamily,
        [System.Net.Sockets.SocketType]::Stream,
        [System.Net.Sockets.ProtocolType]::Tcp)
    $sock.NoDelay = $true

    if ($BindAddress -and $BindAddress.AddressFamily -eq $RemoteAddress.AddressFamily) {
        $sock.Bind((New-Object System.Net.IPEndPoint($BindAddress, 0)))
    }
    if ($IfIndex -gt 0) {
        Set-UnicastInterface -Sock $sock -Family $RemoteAddress.AddressFamily -IfIndex $IfIndex
    }

    $iar = $null
    try {
        $iar = $sock.BeginConnect($RemoteAddress, $Port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne($TimeoutMs)) {
            throw 'TIMEOUT'
        }
        $sock.EndConnect($iar)
    } catch {
        $sock.Close()
        $msg = $_.Exception.Message
        if ($_.Exception.InnerException) { $msg = $_.Exception.InnerException.Message }
        throw "CONNECT_FAILED: $msg"
    }
    return $sock
}

# =====================================================================
#  3. TCP 连通性测试
# =====================================================================
function Test-TcpOnce {
    param(
        [System.Net.IPAddress]$RemoteAddress,
        [int]$Port,
        [System.Net.IPAddress]$BindAddress,
        [int]$IfIndex = 0,
        [int]$TimeoutMs = 3000
    )

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $result = [pscustomobject]@{
        Ok       = $false
        LocalIP  = ''
        ElapsedMs = 0
        Error    = ''
    }
    $sock = $null
    try {
        $sock = New-ProbeTcpSocket -RemoteAddress $RemoteAddress -Port $Port `
                                   -BindAddress $BindAddress -IfIndex $IfIndex -TimeoutMs $TimeoutMs
        $sw.Stop()
        $result.Ok = $true
        $result.LocalIP = $sock.LocalEndPoint.Address.ToString()
        $result.ElapsedMs = [int]$sw.ElapsedMilliseconds
    } catch {
        $sw.Stop()
        $result.ElapsedMs = [int]$sw.ElapsedMilliseconds
        $result.Error = $_.Exception.Message
    } finally {
        if ($sock) { try { $sock.Close() } catch { } }
    }
    return $result
}

# =====================================================================
#  4. HTTP 明文请求（用于读取出口公网 IP，绕开 HttpClient 自己的 socket）
# =====================================================================
$script:PreferredEcho = $null
$script:EchoEndpoints = @(
    'http://api.ipify.org',
    'http://ifconfig.me/ip',
    'http://icanhazip.com',
    'http://ip-api.com/line/?fields=query'
)

function Invoke-HttpTextVia {
    param(
        [string]$Url,
        [System.Net.IPAddress]$BindAddress,
        [int]$IfIndex = 0,
        [int]$TimeoutMs = 3000
    )

    $uri = [Uri]$Url
    $remote = $null
    try {
        $remote = @([System.Net.Dns]::GetHostAddresses($uri.Host) |
                    Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork }) |
                  Select-Object -First 1
    } catch { }
    if (-not $remote) { throw "无法解析 $($uri.Host)" }

    $path = $uri.PathAndQuery
    if ([string]::IsNullOrEmpty($path)) { $path = '/' }

    $sock = $null
    try {
        $sock = New-ProbeTcpSocket -RemoteAddress $remote -Port $uri.Port `
                                   -BindAddress $BindAddress -IfIndex $IfIndex -TimeoutMs $TimeoutMs

        $req = "GET $path HTTP/1.0`r`nHost: $($uri.Host)`r`nUser-Agent: PetrelRoute-Probe/1.0`r`nAccept: */*`r`nConnection: close`r`n`r`n"
        $bytes = [System.Text.Encoding]::ASCII.GetBytes($req)
        [void]$sock.Send($bytes)

        $sock.ReceiveTimeout = $TimeoutMs
        $buf = New-Object byte[] 8192
        $sb = New-Object System.Text.StringBuilder
        while ($true) {
            try { $n = $sock.Receive($buf) } catch { break }
            if ($n -le 0) { break }
            [void]$sb.Append([System.Text.Encoding]::ASCII.GetString($buf, 0, $n))
            if ($sb.Length -gt 16384) { break }
        }

        $localIp = $sock.LocalEndPoint.Address.ToString()
        $raw = $sb.ToString()
        $idx = $raw.IndexOf("`r`n`r`n")
        if ($idx -ge 0) { $body = $raw.Substring($idx + 4) } else { $body = $raw }

        $match = [regex]::Match($body.Trim(), '([0-9]{1,3}(\.[0-9]{1,3}){3})')
        if (-not $match.Success) { throw "响应中未找到公网 IP：$($body.Trim())" }

        return [pscustomobject]@{
            Ok      = $true
            PublicIp = $match.Value
            LocalIp = $localIp
            Body    = $body.Trim()
        }
    } finally {
        if ($sock) { try { $sock.Close() } catch { } }
    }
}

function Get-EgressPublicIp {
    param(
        [System.Net.IPAddress]$BindAddress,
        [int]$IfIndex = 0,
        [int]$TimeoutMs = 3000
    )
    $lastErr = ''
    $order = $script:EchoEndpoints
    if ($script:PreferredEcho) {
        $order = @($script:PreferredEcho) + @($script:EchoEndpoints | Where-Object { $_ -ne $script:PreferredEcho })
    }
    foreach ($ep in $order) {
        try {
            $r = Invoke-HttpTextVia -Url $ep -BindAddress $BindAddress -IfIndex $IfIndex -TimeoutMs $TimeoutMs
            Add-Member -InputObject $r -NotePropertyName Endpoint -NotePropertyValue $ep
            if (-not $script:PreferredEcho) { $script:PreferredEcho = $ep }
            return $r
        } catch {
            $lastErr = $_.Exception.Message
        }
    }
    return [pscustomobject]@{ Ok = $false; PublicIp = ''; LocalIp = ''; Endpoint = ''; Error = $lastErr }
}

# =====================================================================
#  5. DNS 查询（可指定网卡）
# =====================================================================
function New-DnsQueryBytes {
    param([string]$Name, [int]$Id)
    # DNS 报文是大端，不能依赖 BinaryWriter（小端）
    $b = New-Object 'System.Collections.Generic.List[byte]'
    $b.Add([byte](($Id -shr 8) -band 0xFF))
    $b.Add([byte]($Id -band 0xFF))
    foreach ($v in @(0x0100, 1, 0, 0, 0)) {
        $b.Add([byte](($v -shr 8) -band 0xFF))
        $b.Add([byte]($v -band 0xFF))
    }
    foreach ($label in ($Name.TrimEnd('.').Split('.'))) {
        $lb = [System.Text.Encoding]::ASCII.GetBytes($label)
        $b.Add([byte]$lb.Length)
        $b.AddRange($lb)
    }
    $b.Add([byte]0)
    foreach ($v in @(1, 1)) {
        $b.Add([byte](($v -shr 8) -band 0xFF))
        $b.Add([byte]($v -band 0xFF))
    }
    return ,$b.ToArray()
}

function Skip-DnsName {
    param([byte[]]$Data, [int]$Offset)
    while ($Offset -lt $Data.Length) {
        $len = [int]$Data[$Offset]
        if ($len -eq 0) { return $Offset + 1 }
        if (($len -band 0xC0) -eq 0xC0) { return $Offset + 2 }
        $Offset += $len + 1
    }
    return $Offset
}

function Get-DnsAnswerA {
    param([byte[]]$Data)
    $ips = @()
    if ($Data.Length -lt 12) { return $ips }
    $qd = ([int]$Data[4] -shl 8) -bor [int]$Data[5]
    $an = ([int]$Data[6] -shl 8) -bor [int]$Data[7]
    $offset = 12
    for ($i = 0; $i -lt $qd; $i++) {
        $offset = Skip-DnsName -Data $Data -Offset $offset
        $offset += 4
    }
    for ($i = 0; $i -lt $an; $i++) {
        $offset = Skip-DnsName -Data $Data -Offset $offset
        if ($offset + 10 -gt $Data.Length) { break }
        $type = ([int]$Data[$offset] -shl 8) -bor [int]$Data[$offset + 1]
        $rdlen = ([int]$Data[$offset + 8] -shl 8) -bor [int]$Data[$offset + 9]
        $offset += 10
        if ($type -eq 1 -and $rdlen -eq 4) {
            $ips += ('{0}.{1}.{2}.{3}' -f $Data[$offset], $Data[$offset + 1], $Data[$offset + 2], $Data[$offset + 3])
        }
        $offset += $rdlen
    }
    return $ips
}

function Resolve-DnsViaNic {
    param(
        [string]$Name,
        [System.Net.IPAddress]$DnsServer,
        [System.Net.IPAddress]$BindAddress,
        [int]$IfIndex = 0,
        [int]$TimeoutMs = 3000
    )

    $qid = Get-Random -Minimum 1 -Maximum 65000
    $query = New-DnsQueryBytes -Name $Name -Id $qid
    $sock = $null
    try {
        $sock = New-Object System.Net.Sockets.Socket(
            [System.Net.Sockets.AddressFamily]::InterNetwork,
            [System.Net.Sockets.SocketType]::Dgram,
            [System.Net.Sockets.ProtocolType]::Udp)
        if ($BindAddress) { $sock.Bind((New-Object System.Net.IPEndPoint($BindAddress, 0))) }
        if ($IfIndex -gt 0) {
            Set-UnicastInterface -Sock $sock -Family ([System.Net.Sockets.AddressFamily]::InterNetwork) -IfIndex $IfIndex
        }
        $sock.ReceiveTimeout = $TimeoutMs

        $ep = New-Object System.Net.IPEndPoint($DnsServer, 53)
        [void]$sock.SendTo($query, $ep)

        $buf = New-Object byte[] 2048
        $from = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $n = $sock.ReceiveFrom($buf, [ref]$from)
        $resp = New-Object byte[] $n
        [Array]::Copy($buf, $resp, $n)

        return [pscustomobject]@{
            Ok    = $true
            Rcode = ([int]$resp[3] -band 0x0F)
            Ips   = @(Get-DnsAnswerA -Data $resp)
            Server = $DnsServer.ToString()
        }
    } catch {
        return [pscustomobject]@{
            Ok    = $false
            Rcode = -1
            Ips   = @()
            Server = $DnsServer.ToString()
            Error = $_.Exception.Message
        }
    } finally {
        if ($sock) { try { $sock.Close() } catch { } }
    }
}

# =====================================================================
#  MAIN
# =====================================================================
Write-Host ''
Write-Host '  PetrelRoute 探针 v1' -ForegroundColor White
Write-Host '  只读探测，不修改任何系统配置' -ForegroundColor DarkGray

# ---------- 1. 网卡 ----------
Write-Section '1. 网卡快照'
$nics = @(Get-NicSnapshot)
Format-NicTable -Nics $nics

$usable = @($nics | Where-Object { $_.IPv4 -ne '' -and $_.Gateway -ne '' })
$physical = @($usable | Where-Object { -not $_.IsVirtual })

Write-Host ''
Write-Info ("Up 状态网卡 {0} 块；有 IPv4 + 默认网关 {1} 块；其中非虚拟 {2} 块" -f $nics.Count, $usable.Count, $physical.Count)

if ($InterfaceIndex.Count -gt 0) {
    $selected = @($nics | Where-Object { $InterfaceIndex -contains $_.IfIndex })
    Write-Info ("按 -InterfaceIndex 过滤后剩 {0} 块" -f $selected.Count)
} else {
    $selected = $usable
}

if ($selected.Count -eq 0) {
    Write-Fail '没有可用于出站测试的网卡（需要 IPv4 地址 + 默认网关）'
    return
}

if ($selected.Count -lt 2) {
    Write-Warn '只有 1 块可用网卡，无法对比"换网卡"效果，测试结论参考价值有限'
    Add-Finding -Key 'NIC-COUNT' -Verdict 'WARN' -Detail "仅 $($selected.Count) 块可用网卡"
} else {
    Add-Finding -Key 'NIC-COUNT' -Verdict 'OK' -Detail "$($selected.Count) 块可用网卡"
}

# ---------- 2. 默认选路 ----------
Write-Section '2. 系统默认选路（不指定网卡时会走哪块）'
$primary = $selected | Sort-Object Effective | Select-Object -First 1
Write-Info ("默认主用网卡：{0} (ifIndex={1}) metric={2}" -f $primary.Name, $primary.IfIndex, $primary.Effective)

if ($Target -ne '') {
    try {
        $probeHost = ($Target -split ':/')[0]
        $probeIpObj = [System.Net.IPAddress]::Any
        if ([System.Net.IPAddress]::TryParse($probeHost, [ref]$probeIpObj)) {
            $targetIps = @($probeIpObj)
        } else {
            $targetIps = @([System.Net.Dns]::GetHostAddresses($probeHost) |
                           Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork })
        }
        foreach ($ip in $targetIps) {
            $fnr = @(Find-NetRoute -RemoteIPAddress $ip.ToString() -ErrorAction SilentlyContinue)
            $src = $fnr | Where-Object { $_.PSObject.Properties.Name -contains 'IPAddress' } | Select-Object -First 1
            $rt  = $fnr | Where-Object { $_.PSObject.Properties.Name -contains 'NextHop' }  | Select-Object -First 1
            if ($rt) {
                $bearer = @($nics | Where-Object { $_.IfIndex -eq $rt.InterfaceIndex })
                $bearerName = $(if ($bearer.Count -gt 0) { $bearer[0].Name } else { '未知网卡(未列在 Up 列表中)' })
                Write-Info ("目标 {0} 实际走 ifIndex={1} [{2}] 源地址={3} 网关={4}" -f `
                    $ip, $rt.InterfaceIndex, $bearerName, $(if ($src) { $src.IPAddress } else { '?' }), $rt.NextHop)
                if ($bearer.Count -eq 0) {
                    Write-Warn '  该路由指向的网卡不在 Up 列表里（可能是断开的网卡残留路由或隐藏适配器）'
                }
            } else {
                Write-Warn "目标 $ip 无匹配路由"
            }

            # 列出所有可能命中该目标的候选路由，看清"谁在抢"
            Write-Info '  候选路由（按前缀长度优先、metric 次之，最上面的才是真正生效的）：'
            $cands = @(Get-NetRoute -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {
                $dest = $_.DestinationPrefix
                if ($dest -eq '0.0.0.0/0') { return $true }
                $parts = $dest.Split('/')
                if ($parts.Count -ne 2) { return $false }
                $net = [System.Net.IPAddress]::Parse($parts[0]).GetAddressBytes()
                $tgt = $ip.GetAddressBytes()
                $len = [int]$parts[1]
                $fullBytes = [Math]::Floor($len / 8)
                $rem = $len % 8
                for ($i = 0; $i -lt $fullBytes; $i++) { if ($net[$i] -ne $tgt[$i]) { return $false } }
                if ($rem -gt 0) {
                    $mask = 0xFF -shl (8 - $rem)
                    $mask = $mask -band 0xFF
                    if (([int]$net[$fullBytes] -band $mask) -ne ([int]$tgt[$fullBytes] -band $mask)) { return $false }
                }
                return $true
            } | Sort-Object @{ Expression = { [int]($_.DestinationPrefix.Split('/')[1]) }; Descending = $true },
                             @{ Expression = { [int]$_.InterfaceMetric + [int]$_.RouteMetric }; Descending = $false })

            $idx = 0
            foreach ($c in ($cands | Select-Object -First 6)) {
                $bearer = @($nics | Where-Object { $_.IfIndex -eq $c.InterfaceIndex })
                $bn = $(if ($bearer.Count -gt 0) { $bearer[0].Name } else { '(非 Up 网卡)' })
                $total = [int]$c.InterfaceMetric + [int]$c.RouteMetric
                $tag = $(if ($idx -eq 0) { '<= 生效' } else { '' })
                Write-Host ("       {0,-18} ifIndex={1,-4} {2,-14} 总metric={3,-5} {4}" -f `
                    $c.DestinationPrefix, $c.InterfaceIndex, $bn, $total, $tag) -ForegroundColor $(if ($idx -eq 0) { 'Cyan' } else { 'DarkGray' })
                $idx++
            }
        }
    } catch {
        Write-Warn "目标解析失败：$($_.Exception.Message)"
    }
}

# ---------- 3. 出口验证 ----------
Write-Section '3. 出口公网 IP 验证（bind 源地址 vs IP_UNICAST_IF）'

$egress = @{}
if ($SkipEcho) {
    Write-Warn '已跳过（-SkipEcho）'
    Add-Finding -Key 'EGRESS' -Verdict 'SKIP' -Detail '未执行'
} else {
    foreach ($n in $selected) {
        $bindIp = $null
        $firstV4 = ($n.IPv4 -split ',')[0].Trim()
        if ($firstV4) { $bindIp = [System.Net.IPAddress]::Parse($firstV4) }

        # 方式 1：默认（不绑定）
        $r0 = Get-EgressPublicIp -TimeoutMs $TimeoutMs
        # 方式 2：bind 源地址
        $r1 = Get-EgressPublicIp -BindAddress $bindIp -TimeoutMs $TimeoutMs
        # 方式 3：IP_UNICAST_IF
        $r2 = Get-EgressPublicIp -IfIndex $n.IfIndex -TimeoutMs $TimeoutMs

        Write-Host ''
        Write-Host ("  {0}  ifIndex={1}  src={2}  gw={3}" -f $n.Name, $n.IfIndex, $firstV4, $n.Gateway) -ForegroundColor White

        $rows = @(
            @{ K = 'default'; R = $r0 },
            @{ K = 'bind'; R = $r1 },
            @{ K = 'unicast_if'; R = $r2 }
        )
        foreach ($row in $rows) {
            $r = $row.R
            if ($r.Ok) {
                Write-Host ("     {0,-12} OK   出口={1,-16} 本地={2}" -f $row.K, $r.PublicIp, $r.LocalIp) -ForegroundColor Green
            } else {
                Write-Host ("     {0,-12} FAIL {1}" -f $row.K, $r.Error) -ForegroundColor Red
            }
        }

        $egress[$n.IfIndex.ToString()] = [pscustomobject]@{
            Nic      = $n.Name
            BindIp   = $firstV4
            Default  = $r0
            OnBind   = $r1
            OnUnicast = $r2
        }
    }

    # 判定
    $pubIps = @($egress.Values | ForEach-Object { if ($_.OnBind.Ok) { $_.OnBind.PublicIp } } | Where-Object { $_ } | Sort-Object -Unique)
    Write-Host ''
    if ($pubIps.Count -ge 2) {
        Write-Ok ("检测到 {0} 个不同出口公网 IP：{1}" -f $pubIps.Count, ($pubIps -join ', '))
        Add-Finding -Key 'EGRESS' -Verdict 'OK' -Detail "多出口公网 IP: $($pubIps -join ', ')"
    } elseif ($pubIps.Count -eq 1) {
        Write-Warn ("所有网卡出口公网 IP 相同 ({0})。" -f $pubIps[0])
        Write-Info '说明本机位于同一 NAT 之后，换网卡对外部目标没有可观测差异；'
        Write-Info '但仍可能影响内网访问、带宽占用和链路质量。'
        Add-Finding -Key 'EGRESS' -Verdict 'WARN' -Detail "出口公网 IP 相同: $($pubIps[0])"
    } else {
        Write-Fail '未能获取任何出口公网 IP，检查外网连通性或换 -EchoUrl'
        Add-Finding -Key 'EGRESS' -Verdict 'FAIL' -Detail '无法获取公网 IP'
    }

    $bindWorks = @($egress.Values | Where-Object { $_.OnBind.Ok -and $_.OnBind.PublicIp -ne '' }).Count
    $unicastWorks = @($egress.Values | Where-Object { $_.OnUnicast.Ok -and $_.OnUnicast.PublicIp -ne '' }).Count
    Add-Finding -Key 'METHOD-BIND' -Verdict $(if ($bindWorks -gt 0) { 'OK' } else { 'FAIL' }) -Detail "$bindWorks/$($selected.Count) 块网卡 bind 方式成功"
    Add-Finding -Key 'METHOD-UNICASTIF' -Verdict $(if ($unicastWorks -gt 0) { 'OK' } else { 'FAIL' }) -Detail "$unicastWorks/$($selected.Count) 块网卡 IP_UNICAST_IF 方式成功"
}

# ---------- 4. 目标可达性 ----------
if ($Target -ne '') {
    Write-Section ("4. 目标 {0}:{1} 在各网卡上的可达性" -f $Target, $Port)

    $probeHost = ($Target -split ':')[0]
    $ipObj = [System.Net.IPAddress]::Any
    if ([System.Net.IPAddress]::TryParse($probeHost, [ref]$ipObj)) {
        $targetIps = @($ipObj)
    } else {
        try {
            $targetIps = @([System.Net.Dns]::GetHostAddresses($probeHost) |
                           Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork })
        } catch {
            $targetIps = @()
            Write-Fail "域名解析失败：$($_.Exception.Message)"
        }
    }

    if ($targetIps.Count -gt 0) {
        Write-Info ('解析结果：' + (($targetIps | ForEach-Object { $_.ToString() }) -join ', '))
    }

    $reach = @{}
    foreach ($ip in $targetIps) {
        Write-Host ''
        Write-Host "  目标 IP: $ip" -ForegroundColor White
        foreach ($n in $selected) {
            $bindIp = $null
            $firstV4 = ($n.IPv4 -split ',')[0].Trim()
            if ($firstV4) { $bindIp = [System.Net.IPAddress]::Parse($firstV4) }

            $viaBind = Test-TcpOnce -RemoteAddress $ip -Port $Port -BindAddress $bindIp -TimeoutMs $TimeoutMs
            $viaUni  = Test-TcpOnce -RemoteAddress $ip -Port $Port -IfIndex $n.IfIndex -TimeoutMs $TimeoutMs

            $tag1 = $(if ($viaBind.Ok) { "OK   $($viaBind.ElapsedMs)ms src=$($viaBind.LocalIP)" } else { "FAIL $($viaBind.Error)" })
            $tag2 = $(if ($viaUni.Ok)  { "OK   $($viaUni.ElapsedMs)ms src=$($viaUni.LocalIP)" } else { "FAIL $($viaUni.Error)" })

            Write-Host ("     [{0,-4}] ifIndex={1,-4} bind       -> {2}" -f $n.Name, $n.IfIndex, $tag1) -ForegroundColor $(if ($viaBind.Ok) { 'Green' } else { 'Red' })
            Write-Host ("     [{0,-4}] ifIndex={1,-4} unicast_if -> {2}" -f $n.Name, $n.IfIndex, $tag2) -ForegroundColor $(if ($viaUni.Ok) { 'Green' } else { 'Red' })

            if (-not $reach.ContainsKey($n.IfIndex)) { $reach[$n.IfIndex] = @() }
            if ($viaBind.Ok) { $reach[$n.IfIndex] += $ip.ToString() }
        }
    }

    # 源 IP 敏感性判定
    $okNics = @($reach.Keys | Where-Object { $reach[$_].Count -gt 0 })
    $badNics = @($selected | Where-Object { $reach[$_.IfIndex].Count -eq 0 } | ForEach-Object { $_.Name })

    Write-Host ''
    if ($okNics.Count -eq 0) {
        Write-Fail '所有网卡均无法连上目标 —— 目标不可达或端口不通，本次结论无效'
        Add-Finding -Key 'TARGET-REACH' -Verdict 'FAIL' -Detail '全部不可达'
    } elseif ($badNics.Count -eq 0) {
        Write-Ok '所有网卡均可连上目标 —— 无源 IP 限制，可以自由指定网卡'
        if ($selected.Count -lt 2) {
            Write-Info '（仅测了 1 块网卡，无法对比，换到多网卡环境重跑才能定论）'
        }
        Add-Finding -Key 'TARGET-REACH' -Verdict 'OK' -Detail '全网卡可达，无源IP限制'
    } else {
        Write-Warn ("{0} 可达，{1} 不可达" -f (($selected | Where-Object { $okNics -contains $_.IfIndex } | ForEach-Object { $_.Name }) -join '/'), ($badNics -join '/'))
        Write-Info '说明目标侧（或链路上）存在基于源 IP 的 ACL / 策略路由，'
        Write-Info '指定网卡后必须同时确保源地址是对端认可的那一个。'
        Add-Finding -Key 'TARGET-REACH' -Verdict 'WARN' -Detail "部分网卡不可达: $($badNics -join ', ')"
    }

    # ---------- 4b. 透明代理 / 本地拦截检测 ----------
    Write-Section '4b. 透明代理 / 本地拦截检测'
    $realIp = @($targetIps | Select-Object -First 1)
    if ($realIp.Count -eq 0) {
        Write-Info '跳过'
    } else {
        $bytes = $realIp[0].GetAddressBytes()
        # 同 /24 内换一个几乎不可能有服务的主机
        $lastOctet = [int]$bytes[3]
        $bogusOctet = $(if ($lastOctet -ge 250) { $lastOctet - 130 } else { $lastOctet + 130 })
        $bytes[3] = [byte]$bogusOctet
        $bogus = [System.Net.IPAddress]::new([byte[]]$bytes)

        Write-Info ("对照探针：{0}:{1}（同网段、几乎不可能存在的主机）" -f $bogus, $Port)
        $b1 = Test-TcpOnce -RemoteAddress $bogus -Port $Port -TimeoutMs $TimeoutMs

        if ($b1.Ok) {
            Write-Warn ("不存在的主机也连通了（{0}ms）→ 存在本地透明代理 / VPN 客户端拦截" -f $b1.ElapsedMs)
            Write-Info '这意味着本机所有 TCP 连接在返回给应用前已被中间层接管，'
            Write-Info 'connect 立即返回只是因为本地代理先应答，握手是它在后台做的。'
            Add-Finding -Key 'INTERCEPT' -Verdict 'WARN' -Detail ('透明代理拦截：' + $bogus.ToString() + ' 也返回成功')
        } else {
            Write-Ok ("不存在的主机正常失败 → 无本地拦截，探针结果可信")
            Add-Finding -Key 'INTERCEPT' -Verdict 'OK' -Detail '无本机 TCP 拦截'
        }
    }
}

# ---------- 5. DNS 差异 ----------
Write-Section '5. DNS 解析是否随网卡变化'
$dnsTestName = ''
$dnsProbeIp = [System.Net.IPAddress]::Any
if ($Target -ne '') {
    $dnsTestName = ($Target -split ':')[0]
    if ([System.Net.IPAddress]::TryParse($dnsTestName, [ref]$dnsProbeIp)) { $dnsTestName = '' }
}
if ($dnsTestName -eq '') {
    Write-Info '跳过（未指定域名目标，或目标本身就是 IP）'
} else {
    $dnsServers = @()
    foreach ($n in $selected) {
        $ds = @(Get-DnsClientServerAddress -InterfaceIndex $n.IfIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Select-Object -ExpandProperty ServerAddresses)
        if ($ds.Count -gt 0) { $dnsServers += [pscustomobject]@{ Nic = $n; Server = $ds[0] } }
    }

    if ($dnsServers.Count -lt 2) {
        Write-Info '各网卡 DNS 配置不足 2 组，缺省网卡回落公共 DNS 223.5.5.5'
    }

    $dnsResult = @{}
    foreach ($n in $selected) {
        $bindIp = $null
        $firstV4 = ($n.IPv4 -split ',')[0].Trim()
        if ($firstV4) { $bindIp = [System.Net.IPAddress]::Parse($firstV4) }

        $srv = '223.5.5.5'
        $found = @($dnsServers | Where-Object { $_.Nic.IfIndex -eq $n.IfIndex })
        if ($found.Count -gt 0) { $srv = $found[0].Server }

        $candidates = @($srv, '223.5.5.5') | Select-Object -Unique
        $got = $false
        foreach ($s in $candidates) {
            $r = Resolve-DnsViaNic -Name $dnsTestName -DnsServer ([System.Net.IPAddress]::Parse($s)) `
                                   -BindAddress $bindIp -IfIndex $n.IfIndex -TimeoutMs $TimeoutMs
            $ips = @($r.Ips)
            if ($r.Ok -and $r.Rcode -eq 0 -and $ips.Count -gt 0) {
                Write-Info ("[{0,-6}] via {1,-15} -> {2}" -f $n.Name, $s, ($ips -join ', '))
                $dnsResult[$n.IfIndex] = $ips
                $got = $true
                break
            }
            $why = $r.Error
            if (-not $why) {
                if ($r.Ok) { $why = "rcode=$($r.Rcode)，无 A 记录" } else { $why = '无响应' }
            }
            Write-Warn ("[{0,-6}] via {1,-15} -> 失败：{2}" -f $n.Name, $s, $why)
        }
    }

    $sets = @($dnsResult.Values | ForEach-Object { ($_ | Sort-Object) -join ',' } | Sort-Object -Unique)
    Write-Host ''
    if ($sets.Count -gt 1) {
        Write-Warn '不同网卡解析到不同 IP —— CDN 就近解析生效'
        Write-Info '这意味着「先查域名再按 IP 加路由」的做法会漏，域名规则必须接管 DNS'
        Add-Finding -Key 'DNS-VARY' -Verdict 'WARN' -Detail 'DNS 结果随网卡不同'
    } elseif ($sets.Count -eq 1) {
        Write-Ok '不同网卡解析结果一致'
        Add-Finding -Key 'DNS-VARY' -Verdict 'OK' -Detail 'DNS 结果一致'
    } else {
        Add-Finding -Key 'DNS-VARY' -Verdict 'UNKNOWN' -Detail '无有效 DNS 响应'
    }
}

# ---------- 6. 结论 ----------
Write-Section '6. 结论'
foreach ($f in $script:Findings) {
    $color = switch ($f.Verdict) {
        'OK'      { 'Green' }
        'WARN'    { 'Yellow' }
        'FAIL'    { 'Red' }
        default   { 'DarkGray' }
    }
    Write-Host ("  {0,-22} {1,-8} {2}" -f $f.Key, $f.Verdict, $f.Detail) -ForegroundColor $color
}

Write-Host ''
Write-Host '  路线判定建议：' -ForegroundColor Cyan
$bindOk    = [bool]($script:Findings | Where-Object { $_.Key -eq 'METHOD-BIND' -and $_.Verdict -eq 'OK' })
$unicastOk = [bool]($script:Findings | Where-Object { $_.Key -eq 'METHOD-UNICASTIF' -and $_.Verdict -eq 'OK' })

$echoSkipped = [bool]($script:Findings | Where-Object { $_.Key -eq 'EGRESS' -and $_.Verdict -eq 'SKIP' })

if ($echoSkipped) {
    Write-Warn '出口验证被跳过，无法判定绑定原语是否可行 —— 去掉 -SkipEcho 重跑一次'
} elseif ($bindOk -or $unicastOk) {
    Write-Info '网卡绑定在原语层面可行。'
    if ($bindOk)    { Write-Info '  -> bind 源地址方式可用（DLL 注入路线、TUN 重放路线的核心原语成立）' }
    if ($unicastOk) { Write-Info '  -> IP_UNICAST_IF 可用（TUN 路线首选，不需要改源地址）' }
} else {
    Write-Warn '两种绑定方式均未验证成功，需排查安全软件拦截或网卡限制。'
}

$reachV = ($script:Findings | Where-Object { $_.Key -eq 'TARGET-REACH' } | Select-Object -First 1)
if ($reachV -and $reachV.Verdict -eq 'OK') {
    Write-Info '目标侧无源 IP 限制，指定网卡后业务可直接跑通。'
} elseif ($reachV -and $reachV.Verdict -eq 'WARN') {
    Write-Warn '目标侧存在源 IP 限制 —— 不能只切出接口，必须保证源地址来自被认可的那块网卡。'
    Write-Info '  -> 对 TUN 方案：必须用 IP_UNICAST_IF 或 bind 到该网卡的真实源 IP，不能用 NAT 伪装'
} elseif ($reachV -and $reachV.Verdict -eq 'FAIL') {
    Write-Fail '目标完全不可达，先确认目标地址/端口/防火墙，再谈网卡绑定。'
}

$dnsV = ($script:Findings | Where-Object { $_.Key -eq 'DNS-VARY' } | Select-Object -First 1)
if ($dnsV -and $dnsV.Verdict -eq 'WARN') {
    Write-Info '域名粒度规则必须自带 DNS 接管，否则规则会命中错 IP。'
}

Write-Host ''
Write-Host ("  耗时 {0:N1}s" -f $script:Sw.Elapsed.TotalSeconds) -ForegroundColor DarkGray
Write-Host ''

# ---------- 7. 导出 ----------
if ($OutFile -ne '') {
    try {
        if ($OutFile -like '*.json') {
            $payload = [pscustomobject]@{
                GeneratedAt = (Get-Date).ToString('s')
                Target      = $Target
                Port        = $Port
                Nics        = $nics
                Findings    = $script:Findings
                Egress      = $egress
            }
            $payload | ConvertTo-Json -Depth 6 | Out-File -FilePath $OutFile -Encoding UTF8
        } else {
            $lines = @()
            $lines += '# PetrelRoute 探针报告'
            $lines += ''
            $lines += "- 时间: $((Get-Date).ToString('s'))"
            $lines += "- 目标: $Target : $Port"
            $lines += ''
            $lines += '## 网卡'
            $lines += ''
            $lines += '| ifIndex | 网卡 | IPv4 | 网关 | Metric | 虚拟 |'
            $lines += '|---|---|---|---|---|---|'
            foreach ($n in $nics) {
                $lines += "| $($n.IfIndex) | $($n.Name) | $($n.IPv4) | $($n.Gateway) | $($n.Effective) | $(if ($n.IsVirtual) { 'Y' } else { '' }) |"
            }
            $lines += ''
            $lines += '## 结论'
            $lines += ''
            $lines += '| 项 | 结果 | 说明 |'
            $lines += '|---|---|---|'
            foreach ($f in $script:Findings) {
                $lines += "| $($f.Key) | $($f.Verdict) | $($f.Detail) |"
            }
            $lines -join "`r`n" | Out-File -FilePath $OutFile -Encoding UTF8
        }
        Write-Host "  报告已保存: $OutFile" -ForegroundColor DarkGray
    } catch {
        Write-Warn "报告保存失败: $($_.Exception.Message)"
    }
}
