<#
.SYNOPSIS
    obctl - OpenBorders agent-mode control CLI (the "agentic calls" interface).

.DESCRIPTION
    Talks the JSON-lines agent protocol (docs/AGENT_MODE.md) to any machine
    with Agent mode enabled in Setup. One orchestrator can drive many boxes.

    Token may also come from the OB_AGENT_TOKEN environment variable.
    The method name may be given positionally (first bare argument).

.EXAMPLE
    .\obctl.ps1 -Server 192.168.7.50 -Token $t ping
    .\obctl.ps1 -Server 192.168.7.50 -Token $t list_monitors
    .\obctl.ps1 -Server 192.168.7.50 -Token $t capture -ArgsJson '{"monitor":0,"max_width":1280}' -OutPng shot.png
    .\obctl.ps1 -Server 192.168.7.50 -Token $t click -ArgsJson '{"x":100,"y":200,"monitor":0}'
    .\obctl.ps1 -Server 192.168.7.50 -Token $t type -ArgsJson '{"text":"hello world"}'
    .\obctl.ps1 -Server 192.168.7.50 -Token $t key -ArgsJson '{"combo":"ctrl+shift+s"}'
    .\obctl.ps1 -Server 192.168.7.50 -Token $t shell -ArgsJson '{"command":"echo hi","shell_type":"cmd"}'
    .\obctl.ps1 -Server 192.168.7.50 -Token $t open -ArgsJson '{"target":"https://example.com"}'
    .\obctl.ps1 -Server 192.168.7.50 -Token $t release_input

.NOTES
    Exit codes: 0 ok, 2 connect/auth setup failed, 3 auth failed, 4 method error.
    Every call is audit-logged on the target (agent-audit.log).
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$Method,
    [Parameter(Mandatory = $true)][string]$Server,
    [string]$Token = $env:OB_AGENT_TOKEN,
    [int]$Port = 15411,
    [int]$TimeoutSec = 30,
    [string]$ArgsJson = '',
    [string]$OutPng = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Token)) {
    $Token = ""
    [Console]::Error.WriteLine("warning: no token given - sending empty auth (fine when the target has auth disabled)")
}

try {
    $client = New-Object System.Net.Sockets.TcpClient($Server, $Port)
} catch {
    [Console]::Error.WriteLine("connect to ${Server}:${Port} failed: $($_.Exception.Message)")
    exit 2
}
$client.ReceiveTimeout = $TimeoutSec * 1000
$stream = $client.GetStream()
$reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
$writer = New-Object System.IO.StreamWriter($stream, (New-Object System.Text.UTF8Encoding($false)))
$writer.AutoFlush = $true

function Send-ObCall {
    param([hashtable]$Obj)
    $writer.WriteLine(($Obj | ConvertTo-Json -Depth 12 -Compress))
    $line = $reader.ReadLine()
    if ($null -eq $line) { throw "connection closed by peer" }
    return ($line | ConvertFrom-Json)
}

try {
    $auth = Send-ObCall @{ method = 'auth'; token = $Token }
    if (-not $auth.ok) {
        [Console]::Error.WriteLine("auth failed: $($auth.error)")
        $client.Close(); exit 3
    }

    $argsObj = $null
    if ($ArgsJson) { $argsObj = $ArgsJson | ConvertFrom-Json }
    $resp = Send-ObCall @{ id = (Get-Random -Maximum 100000); method = $Method; args = $argsObj }
    if (-not $resp.ok) {
        [Console]::Error.WriteLine("$($resp.error)")
        $client.Close(); exit 4
    }

    $result = $resp.result
    if ($OutPng -and $result.png_b64) {
        [System.IO.File]::WriteAllBytes($OutPng, [Convert]::FromBase64String($result.png_b64))
        Write-Host "saved $OutPng ($($result.width)x$($result.height), $($result.bytes) bytes)"
    } else {
        $result | ConvertTo-Json -Depth 12
    }
    $client.Close()
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    try { $client.Close() } catch { }
    exit 4
}
