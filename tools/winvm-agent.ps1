# WVM-AGENT -- host-side helper of tools/winvm.py.
# ASCII only on purpose: PowerShell 5.1 reads BOM-less files with the ANSI code page.
#
# Modes
#   relay   Runs over SSH in session 0. Host commands (files, processes, logs, install) run
#           locally; desktop commands are forwarded over loopback HTTP to the agent.
#   serve   Resident agent inside the interactive desktop session. "agent-start" launches it
#           through Task Scheduler with the interactive logon type, so it shares the visible
#           desktop (window station WinSta0) of the signed-in user.
#
# Request  (stdin, base64 of UTF-8 JSON): {"cmd": "<name>", "args": {...}}
# Response (stdout, UTF-8 JSON):          {"ok": true, "data": {...}}
#                                        {"ok": false, "error": "<CODE>", "detail": "..."}
#
# Desktop commands: ping info eval launch shot key text click move drag scroll windows zorder activate
#                   setrect placement setplacement maximize close wait clipboard fg menu children uia stop
# Host commands:     ping info shell ps kill events logs ls cat read settings install
#                   reset-config agent-start agent-status agent-stop runtime-check
#                   runtime-install

param(
    [ValidateSet('relay', 'serve')]
    [string]$Mode = 'relay',
    [string]$Root = (Join-Path $env:ProgramData 'CalDesk\wvm'),
    [int]$Port = 0,
    [int]$IdleMinutes = 240,
    [string]$TaskName = 'CalDesk-wvm-agent'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$script:SelfPath = $PSCommandPath
$AgentJson = Join-Path $Root 'agent.json'
$CurrentJson = Join-Path $Root 'current.json'
$LogFile = Join-Path $Root 'agent.log'
$GateProofJson = Join-Path $Root 'gate.proof'
$script:StopRequested = $false
$script:StopGateStream = $null

# ----------------------------------------------------------------------------- helpers

function New-Ok($data) { [ordered]@{ ok = $true; data = $data } }
function New-Err($code, $detail) { [ordered]@{ ok = $false; error = [string]$code; detail = [string]$detail } }
function To-Json($obj, $depth = 12) { ConvertTo-Json -InputObject $obj -Depth $depth -Compress }

function Arg($req, [string]$name, $default = $null) {
    $v = $req.args.$name
    if ($null -eq $v -or ($v -is [string] -and $v -eq '')) { return $default }
    return $v
}

function HasArg($req, [string]$name) {
    return ($null -ne $req.args -and $null -ne $req.args.PSObject.Properties[$name])
}

function Quote-Arg([string]$a) {
    if ($a -ne '' -and $a -notmatch '[\s"]') { return $a }
    return '"' + (($a -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

function Test-Elevated {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Add-AgentLog([string]$message) {
    try {
        New-Item -ItemType Directory -Force -Path $Root | Out-Null
        Add-Content -LiteralPath $LogFile -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' [' + $Mode + '] ' + $message) -Encoding UTF8
    } catch { }
}

function Get-AccountSid([string]$name) {
    if (-not $name) { return $null }
    try { return (New-Object Security.Principal.NTAccount($name)).Translate([Security.Principal.SecurityIdentifier]).Value } catch { return $null }
}

# Same account may be reported as DESKTOP-X\mar (process owner) or WORKGROUP\mar (SSH env): compare SIDs.
function Test-SameAccount([string]$a, [string]$b) {
    if (-not $a -or -not $b) { return $true }
    if ($a -eq $b) { return $true }
    $sa = Get-AccountSid $a
    $sb = Get-AccountSid $b
    if ($sa -and $sb) { return ($sa -eq $sb) }
    return ((($a -split '\\')[-1]) -eq (($b -split '\\')[-1]))
}

function Get-InteractiveSession {
    $p = $null
    try { $p = Get-Process -IncludeUserName -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -gt 0 } | Select-Object -First 1 }
    catch { $p = Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -gt 0 } | Select-Object -First 1 }
    if (-not $p) { return $null }
    $user = $null
    try { $user = $p.UserName } catch { }
    [ordered]@{
        session = $p.SessionId
        user = $user
        sid = Get-AccountSid $user
        locked = [bool](Get-Process -Name LogonUI -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $p.SessionId })
    }
}

function Ensure-ProcHelper {
    if (-not ('WvmProc' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class WvmProc {
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder exeName, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr h, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);

    public const uint WAIT_TIMEOUT = 0x00000102u;

    public static IntPtr OpenValidated(int pid, string expectedLeavesCsv, string expectedStartUtc, out string actualStartUtc) {
        string unusedPath;
        return OpenValidatedWithPath(pid, expectedLeavesCsv, "", expectedStartUtc, out actualStartUtc, out unusedPath);
    }

    public static IntPtr OpenValidatedWithPath(int pid, string expectedLeavesCsv, string expectedFullPath, string expectedStartUtc, out string actualStartUtc, out string actualFullPath) {
        actualStartUtc = "";
        actualFullPath = "";
        if (pid <= 0) return IntPtr.Zero;
        // SYNCHRONIZE (0x00100000) | PROCESS_QUERY_LIMITED_INFORMATION (0x1000) | PROCESS_TERMINATE (0x0001)
        IntPtr h = OpenProcess(0x00101001u, false, (uint)pid);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        try {
            if (WaitForSingleObject(h, 0) != WAIT_TIMEOUT) { CloseHandle(h); return IntPtr.Zero; }
            if (!string.IsNullOrEmpty(expectedLeavesCsv) || !string.IsNullOrEmpty(expectedFullPath)) {
                StringBuilder sb = new StringBuilder(1024);
                int sz = sb.Capacity;
                if (!QueryFullProcessImageName(h, 0, sb, ref sz)) { CloseHandle(h); return IntPtr.Zero; }
                actualFullPath = sb.ToString();
                if (!string.IsNullOrEmpty(expectedFullPath) && !string.Equals(actualFullPath, expectedFullPath, StringComparison.OrdinalIgnoreCase)) {
                    CloseHandle(h);
                    return IntPtr.Zero;
                }
                if (!string.IsNullOrEmpty(expectedLeavesCsv)) {
                    string leaf = Path.GetFileName(actualFullPath);
                    bool match = false;
                    foreach (string want in expectedLeavesCsv.Split(',')) {
                        if (string.Equals(leaf, want.Trim(), StringComparison.OrdinalIgnoreCase)) { match = true; break; }
                    }
                    if (!match) { CloseHandle(h); return IntPtr.Zero; }
                }
            }
            long c, ex, k, u;
            if (!GetProcessTimes(h, out c, out ex, out k, out u)) { CloseHandle(h); return IntPtr.Zero; }
            actualStartUtc = DateTime.FromFileTimeUtc(c).ToString("o");
            if (!string.IsNullOrEmpty(expectedStartUtc) && !string.Equals(actualStartUtc, expectedStartUtc, StringComparison.Ordinal)) {
                CloseHandle(h);
                return IntPtr.Zero;
            }
            return h;
        } catch {
            CloseHandle(h);
            throw;
        }
    }

    public static bool IsStillValid(IntPtr h, string expectedStartUtc) {
        if (h == IntPtr.Zero) return false;
        if (WaitForSingleObject(h, 0) != WAIT_TIMEOUT) return false;
        long c, ex, k, u;
        if (!GetProcessTimes(h, out c, out ex, out k, out u)) return false;
        return string.Equals(DateTime.FromFileTimeUtc(c).ToString("o"), expectedStartUtc, StringComparison.Ordinal);
    }

    public static bool TerminateHandle(IntPtr h) {
        if (h == IntPtr.Zero) return false;
        if (TerminateProcess(h, 1)) return true;
        return WaitForSingleObject(h, 0) != WAIT_TIMEOUT;
    }

    public static bool IsProcessInstanceAlive(int pid, long expectedStartFt) {
        if (pid <= 0 || expectedStartFt <= 0) return false;
        // SYNCHRONIZE (0x00100000) | PROCESS_QUERY_LIMITED_INFORMATION (0x1000)
        IntPtr h = OpenProcess(0x00101000u, false, (uint)pid);
        if (h == IntPtr.Zero) return false;
        try {
            if (WaitForSingleObject(h, 0) != WAIT_TIMEOUT) return false;
            long c, ex, k, u;
            if (!GetProcessTimes(h, out c, out ex, out k, out u)) return false;
            return c == expectedStartFt;
        } finally {
            CloseHandle(h);
        }
    }

    public static void Close(IntPtr h) {
        if (h != IntPtr.Zero) CloseHandle(h);
    }
}
'@
    }
}

function Get-ValidatedAgentHandle($state, [switch]$ThrowOnCimError) {
    if (-not $state -or -not $state.pid) { return $null }
    $targetPid = [int]$state.pid
    if ($targetPid -le 0) { return $null }
    Ensure-ProcHelper
    $hasStart = [bool]($state.PSObject.Properties['processStartUtc'] -and $state.processStartUtc)
    $expectedStart = $(if ($hasStart) { [string]$state.processStartUtc } else { '' })
    $actualStart = ''
    # Open a persistent SYNCHRONIZE|QUERY|TERMINATE handle BEFORE validating CIM/port so PID reuse cannot swap the target.
    $h = [WvmProc]::OpenValidated($targetPid, 'powershell.exe,pwsh.exe', $expectedStart, [ref]$actualStart)
    if ($h -eq [IntPtr]::Zero) { return $null }
    $keep = $false
    try {
        $normRoot = [string]$Root.TrimEnd('\', '/')
        $cim = $null
        $cimErr = $null
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            try {
                $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$targetPid" -ErrorAction Stop
                $cimErr = $null
                break
            } catch {
                $cimErr = $_
                Start-Sleep -Milliseconds 100
            }
        }
        if ($null -ne $cimErr) {
            throw ("WVM_CIM_ERROR: CIM validation failed for agent PID " + $targetPid + ": " + $cimErr.Exception.Message)
        }
        if ($null -eq $cim) {
            if ([WvmProc]::IsStillValid($h, $actualStart)) {
                throw ("WVM_CIM_ERROR: CIM returned no Win32_Process row for live agent PID " + $targetPid)
            }
            return $null
        }
        $cl = [string]$cim.CommandLine
        $selfLeaf = [IO.Path]::GetFileName($script:SelfPath)
        $canonPath = Join-Path $Root 'winvm-agent.ps1'
        $canonLeaf = 'winvm-agent.ps1'
        if (-not $cl -or
            ($cl.IndexOf($script:SelfPath, [StringComparison]::OrdinalIgnoreCase) -lt 0 -and
             $cl.IndexOf($selfLeaf, [StringComparison]::OrdinalIgnoreCase) -lt 0 -and
             $cl.IndexOf($canonPath, [StringComparison]::OrdinalIgnoreCase) -lt 0 -and
             $cl.IndexOf($canonLeaf, [StringComparison]::OrdinalIgnoreCase) -lt 0) -or
            $cl -notmatch '(?i)(?:^|\s)-Mode\s+serve(?:\s|$)' -or
            $cl -notmatch ('(?i)(?:^|\s)-Root\s+["'']?' + [regex]::Escape($normRoot) + '[\\\/]?["'']?(?:\s|$)')) {
            return $null
        }
        if (-not [WvmProc]::IsStillValid($h, $actualStart)) { return $null }
        if (-not $hasStart -and -not (Test-AgentPort $state)) {
            # Legacy state file without processStartUtc whose port is already closed: never force-kill by PID alone.
            return $null
        }
        $keep = $true
        return @{ handle = $h; startUtc = $actualStart }
    } finally {
        if (-not $keep) { [WvmProc]::Close($h) }
    }
}

function Test-ValidatedAgentProcess($state, [switch]$ThrowOnCimError) {
    $vh = Get-ValidatedAgentHandle $state -ThrowOnCimError:$ThrowOnCimError
    if ($null -eq $vh) { return $false }
    [WvmProc]::Close($vh.handle)
    return $true
}

function Stop-ValidatedAgentProcess($state, [switch]$ThrowOnCimError) {
    $vh = Get-ValidatedAgentHandle $state -ThrowOnCimError:$ThrowOnCimError
    if ($null -eq $vh) { return $false }
    try {
        if (-not [WvmProc]::IsStillValid($vh.handle, $vh.startUtc)) { return $false }
        return [WvmProc]::TerminateHandle($vh.handle)
    } finally {
        [WvmProc]::Close($vh.handle)
    }
}

function Stop-ResidentByPid([int]$targetPid) {
    if ($targetPid -le 0) { return $false }
    Ensure-ProcHelper
    $normRoot = [string]$Root.TrimEnd('\', '/')
    $modeRx = '(?i)(?:^|\s)-Mode\s+serve(?:\s|$)'
    $rootRx = '(?i)(?:^|\s)-Root\s+["'']?' + [regex]::Escape($normRoot) + '[\\\/]?["'']?(?:\s|$)'
    $actualStart = ''
    $h = [WvmProc]::OpenValidated($targetPid, 'powershell.exe,pwsh.exe', '', [ref]$actualStart)
    if ($h -eq [IntPtr]::Zero) {
        try {
            $stillCim = Get-CimInstance Win32_Process -Filter "ProcessId=$targetPid" -ErrorAction Stop
            if ($stillCim) {
                $stillCl = [string]$stillCim.CommandLine
                if ($stillCl -and $stillCl -match '(?i)winvm-agent(?:\.staging\.\d+)?\.ps1' -and $stillCl -match $modeRx -and $stillCl -match $rootRx) {
                    throw ("Resident agent PID " + $targetPid + " is still live in CIM but could not be opened for termination")
                }
            }
        } catch {
            throw ("Failed verifying termination handle failure for resident PID " + $targetPid + ": " + $_.Exception.Message)
        }
        return $false
    }
    try {
        $cim = $null
        $cimErr = $null
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            try {
                $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$targetPid" -ErrorAction Stop
                $cimErr = $null
                break
            } catch {
                $cimErr = $_
                Start-Sleep -Milliseconds 100
            }
        }
        if ($null -ne $cimErr) {
            throw ("CIM validation failed while stopping agent PID " + $targetPid + ": " + $cimErr.Exception.Message)
        }
        if ($null -eq $cim) {
            if ([WvmProc]::IsStillValid($h, $actualStart)) {
                throw ("CIM returned no Win32_Process row for live agent PID " + $targetPid)
            }
            return $false
        }
        $cl = [string]$cim.CommandLine
        if (-not $cl -or $cl -notmatch '(?i)winvm-agent(?:\.staging\.\d+)?\.ps1' -or $cl -notmatch $modeRx -or $cl -notmatch $rootRx) {
            return $false
        }
        if (-not [WvmProc]::IsStillValid($h, $actualStart)) { return $false }
        $killed = [WvmProc]::TerminateHandle($h)
        if (-not $killed -and [WvmProc]::IsStillValid($h, $actualStart)) {
            throw ("Failed terminating live agent PID " + $targetPid)
        }
        $waitDead = (Get-Date).AddSeconds(3)
        while ([WvmProc]::IsStillValid($h, $actualStart) -and (Get-Date) -lt $waitDead) {
            Start-Sleep -Milliseconds 100
        }
        if ([WvmProc]::IsStillValid($h, $actualStart)) {
            throw ("Agent PID " + $targetPid + " remained alive after termination")
        }
        return $true
    } finally {
        [WvmProc]::Close($h)
    }
}

function Remove-AgentStateIfUnchanged($expectedState) {
    if (-not $expectedState -or -not (Test-Path -LiteralPath $AgentJson)) { return }
    try {
        $raw = [IO.File]::ReadAllText($AgentJson, [System.Text.UTF8Encoding]::new($false))
        $cur = $raw | ConvertFrom-Json -ErrorAction Stop
        if ($cur -and ([int]$cur.pid -eq [int]$expectedState.pid) -and ([string]$cur.token -eq [string]$expectedState.token)) {
            Remove-Item -LiteralPath $AgentJson -ErrorAction SilentlyContinue
        }
    } catch { }
}

function Get-AgentState([switch]$ThrowOnError, [switch]$AllowCorruptFallback) {
    if (-not (Test-Path -LiteralPath $AgentJson)) { return $null }
    $state = $null
    try {
        $raw = [IO.File]::ReadAllText($AgentJson, [System.Text.UTF8Encoding]::new($false))
        $state = $raw | ConvertFrom-Json -ErrorAction Stop
    } catch {
        if ($AllowCorruptFallback) {
            Add-AgentLog ("warning: removing malformed agent.json during recovery: " + $_.Exception.Message)
            Remove-Item -LiteralPath $AgentJson -Force -ErrorAction SilentlyContinue
            return $null
        }
        if ($ThrowOnError) { throw }
        return $null
    }
    try {
        if (-not (Test-ValidatedAgentProcess $state -ThrowOnCimError)) {
            Remove-AgentStateIfUnchanged $state
            return $null
        }
        return $state
    } catch {
        # Never delete agent.json on CIM validation failure: the resident may still be live.
        if ($ThrowOnError) { throw }
        return $null
    }
}

function Test-AgentPort($state) {
    if (-not $state -or -not $state.port) { return $false }
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $result = $client.BeginConnect('127.0.0.1', [int]$state.port, $null, $null)
        if (-not $result.AsyncWaitHandle.WaitOne(800)) { return $false }
        $client.EndConnect($result)
        return $true
    } catch { return $false } finally { $client.Close() }
}

function Read-HttpRequest($stream) {
    $buffer = New-Object byte[] 65536
    $memory = New-Object System.IO.MemoryStream
    $headerEnd = -1
    while ($headerEnd -lt 0) {
        $n = $stream.Read($buffer, 0, $buffer.Length)
        if ($n -le 0) { throw 'client closed the connection before sending headers' }
        $memory.Write($buffer, 0, $n)
        $text = [Text.Encoding]::ASCII.GetString($memory.ToArray())
        $headerEnd = $text.IndexOf("`r`n`r`n")
    }
    $head = $text.Substring(0, $headerEnd)
    $m = [regex]::Match($head, '(?im)^Content-Length:\s*(\d+)')
    $length = 0
    if ($m.Success) { $length = [int]$m.Groups[1].Value }
    $total = $headerEnd + 4 + $length
    $all = $memory.ToArray()
    while ($all.Length -lt $total) {
        $n = $stream.Read($buffer, 0, $buffer.Length)
        if ($n -le 0) { throw 'client closed the connection before sending the body' }
        $memory.Write($buffer, 0, $n)
        $all = $memory.ToArray()
    }
    $body = New-Object byte[] $length
    if ($length -gt 0) { [Array]::Copy($all, $headerEnd + 4, $body, 0, $length) }
    $script:RequestHead = $head
    return [Text.Encoding]::UTF8.GetString($body)
}

function Write-HttpResponse($stream, [string]$text, [int]$status = 200) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    $head = "HTTP/1.1 $status X`r`nContent-Type: application/json; charset=utf-8`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n"
    $headBytes = [Text.Encoding]::ASCII.GetBytes($head)
    $stream.Write($headBytes, 0, $headBytes.Length)
    $stream.Write($bytes, 0, $bytes.Length)
    $stream.Flush()
}

function Invoke-LoopbackHttp([int]$TargetPort, [string]$Token, [string]$Body, [int]$TimeoutSec = 300) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $client.ReceiveTimeout = $TimeoutSec * 1000
        $client.SendTimeout = 60000
        $client.Connect('127.0.0.1', $TargetPort)
        $stream = $client.GetStream()
        $bodyBytes = [Text.Encoding]::UTF8.GetBytes($Body)
        $head = "POST /wvm HTTP/1.1`r`nHost: 127.0.0.1:$TargetPort`r`nAuthorization: Bearer $Token`r`nContent-Type: application/json; charset=utf-8`r`nContent-Length: $($bodyBytes.Length)`r`nConnection: close`r`n`r`n"
        $headBytes = [Text.Encoding]::ASCII.GetBytes($head)
        $stream.Write($headBytes, 0, $headBytes.Length)
        $stream.Write($bodyBytes, 0, $bodyBytes.Length)
        $stream.Flush()
        $memory = New-Object System.IO.MemoryStream
        $buffer = New-Object byte[] 65536
        while (($n = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) { $memory.Write($buffer, 0, $n) }
        $text = [Text.Encoding]::UTF8.GetString($memory.ToArray())
        $separator = $text.IndexOf("`r`n`r`n")
        if ($separator -lt 0) { throw 'malformed http response from agent' }
        $statusLine = $text.Substring(0, $text.IndexOf("`r`n"))
        if ($statusLine -notmatch ' 200 ') { throw "agent http error: $statusLine" }
        return $text.Substring($separator + 4)
    } finally { $client.Close() }
}

function Get-DotnetRuntimes {
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machinePath;$userPath"
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        $shared = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.NETCore.App'
        if (Test-Path $shared) { return @(Get-ChildItem $shared -Directory | ForEach-Object { 'Microsoft.NETCore.App ' + $_.Name }) }
        return @()
    }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { return @(& dotnet --list-runtimes 2>$null | ForEach-Object { $_.Trim() }) } finally { $ErrorActionPreference = $old }
}

function Get-CurrentApp {
    if (-not (Test-Path -LiteralPath $CurrentJson)) { return $null }
    try { return (Get-Content -LiteralPath $CurrentJson -Raw | ConvertFrom-Json) } catch { return $null }
}

function Get-ScriptHash {
    try { return (Get-FileHash -LiteralPath $script:SelfPath -Algorithm SHA256).Hash.ToLowerInvariant() } catch { return '' }
}

function Enter-ScenarioGate([int]$TimeoutSeconds = 90) {
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    $bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
    New-Item -ItemType Directory -Force -Path $bakBase | Out-Null
    $gatePath = Join-Path $bakBase 'scenario-gate.lock'
    $waitMarker = Join-Path $Root ('gate-waiter.' + $PID)
    try { [IO.File]::WriteAllText($waitMarker, ([string]$PID), [System.Text.UTF8Encoding]::new($false)) } catch { }
    try {
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        while ($true) {
            try {
                $stream = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                Remove-GateProof
                return $stream
            } catch [System.IO.IOException] {
                if ((Get-Date) -ge $deadline) { throw 'Timed out waiting for CalDesk scenario-gate.lock' }
                Start-Sleep -Milliseconds 30
            }
        }
    } finally {
        Remove-Item -LiteralPath $waitMarker -Force -ErrorAction SilentlyContinue
    }
}

function Exit-ScenarioGate($stream) {
    if ($null -ne $stream) {
        try { $stream.Dispose() } catch { }
    }
}

function Test-GateProof([string]$proof) {
    if (-not $proof -or $proof.Length -lt 32) { return $false }
    if (-not (Test-Path -LiteralPath $GateProofJson)) { return $false }
    $bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
    $gatePath = Join-Path $bakBase 'scenario-gate.lock'
    $probeStream = $null
    try {
        $probeStream = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        # Lock succeeded immediately -> nobody currently holds the gate; proof on disk is stale.
        Remove-GateProof
        return $false
    } catch [System.IO.IOException] {
        # Gate lock is held right now -> verify live holder identity and proof secret.
    } finally {
        if ($null -ne $probeStream) { try { $probeStream.Dispose() } catch { } }
    }
    try {
        $raw = [IO.File]::ReadAllText($GateProofJson, [System.Text.UTF8Encoding]::new($false))
        $meta = $raw | ConvertFrom-Json -ErrorAction Stop
        if (-not $meta -or -not $meta.proof -or -not $meta.pid -or -not $meta.startFt) { return $false }
        if (-not [string]::Equals([string]$meta.proof, $proof, [System.StringComparison]::Ordinal)) { return $false }
        Ensure-ProcHelper
        return [WvmProc]::IsProcessInstanceAlive([int]$meta.pid, [int64]$meta.startFt)
    } catch {
        return $false
    }
}

function New-GateProof {
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    $p = ([Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N'))
    $ft = (Get-Process -Id $PID -ErrorAction Stop).StartTime.ToFileTimeUtc()
    $payload = ([ordered]@{ proof = $p; pid = [int]$PID; startFt = [int64]$ft } | ConvertTo-Json -Compress)
    [IO.File]::WriteAllText($GateProofJson, $payload, [System.Text.UTF8Encoding]::new($false))
    return $p
}

function Remove-GateProof {
    if (Test-Path -LiteralPath $GateProofJson) {
        Remove-Item -LiteralPath $GateProofJson -Force -ErrorAction SilentlyContinue
    }
}

function Send-ToAgent($req) {
    $state = $null
    try {
        $state = Get-AgentState -ThrowOnError
    } catch {
        return (New-Err 'AGENT_VALIDATION_ERROR' ('failed validating resident agent state: ' + $_.Exception.Message))
    }
    if (-not $state) {
        return (New-Err 'AGENT_NOT_RUNNING' ('no agent in the desktop session; interactive session: ' + (To-Json (Get-InteractiveSession)) + '; run: python3 tools/winvm.py agent start'))
    }
    if (-not (Test-AgentPort $state)) {
        try {
            if (-not (Test-ValidatedAgentProcess $state -ThrowOnCimError)) {
                Remove-AgentStateIfUnchanged $state
                return (New-Err 'AGENT_NOT_RUNNING' ('no agent in the desktop session; interactive session: ' + (To-Json (Get-InteractiveSession)) + '; run: python3 tools/winvm.py agent start'))
            }
        } catch {
            return (New-Err 'AGENT_VALIDATION_ERROR' ('failed validating resident agent state: ' + $_.Exception.Message))
        }
        return (New-Err 'AGENT_UNREACHABLE' 'resident desktop agent port did not respond')
    }
    $expectedHash = Get-ScriptHash
    if ($expectedHash -and (-not $state.PSObject.Properties['scriptHash'] -or [string]$state.scriptHash -ne $expectedHash)) {
        $actTok = [string](Arg $req 'activeLockToken' '')
        $gateStream = $null
        try {
            $gateStream = Enter-ScenarioGate 90
        } catch {
            return (New-Err 'AGENT_MUTEX_TIMEOUT' $_.Exception.Message)
        }
        try {
            $lockChk = Test-ScenarioLockAllowsAgent $actTok
            if (-not $lockChk.allowed) {
                return (New-Err 'AGENT_LOCKED' ('refusing to stop mismatched resident agent while guest lock is held: ' + $lockChk.lockPath))
            }
            $state2 = $null
            try {
                $state2 = Get-AgentState -ThrowOnError
            } catch {
                return (New-Err 'AGENT_VALIDATION_ERROR' ('failed re-validating resident agent state: ' + $_.Exception.Message))
            }
            if (-not $state2) {
                return (New-Err 'AGENT_NOT_RUNNING' ('no agent in the desktop session; interactive session: ' + (To-Json (Get-InteractiveSession)) + '; run: python3 tools/winvm.py agent start'))
            }
            if (-not (Test-AgentPort $state2)) {
                try {
                    if (-not (Test-ValidatedAgentProcess $state2 -ThrowOnCimError)) {
                        Remove-AgentStateIfUnchanged $state2
                        return (New-Err 'AGENT_NOT_RUNNING' ('no agent in the desktop session; interactive session: ' + (To-Json (Get-InteractiveSession)) + '; run: python3 tools/winvm.py agent start'))
                    }
                } catch {
                    return (New-Err 'AGENT_VALIDATION_ERROR' ('failed validating resident agent state: ' + $_.Exception.Message))
                }
                return (New-Err 'AGENT_UNREACHABLE' 'resident desktop agent port did not respond')
            }
            if (-not $state2.PSObject.Properties['scriptHash'] -or [string]$state2.scriptHash -ne $expectedHash) {
                $proof = New-GateProof
                try {
                    $stopPayload = To-Json ([ordered]@{ cmd = 'stop'; args = ([ordered]@{ activeLockToken = $actTok; gateProof = $proof }) })
                    try { $null = Invoke-LoopbackHttp ([int]$state2.port) ([string]$state2.token) $stopPayload 5 } catch { }
                    $deadline = (Get-Date).AddSeconds(3)
                    while ((Get-Date) -lt $deadline) {
                        if (-not (Test-ValidatedAgentProcess $state2 -ThrowOnCimError)) { break }
                        Start-Sleep -Milliseconds 150
                    }
                    $null = Stop-ValidatedAgentProcess $state2 -ThrowOnCimError
                    if (Test-ValidatedAgentProcess $state2 -ThrowOnCimError) {
                        return (New-Err 'AGENT_STOP_FAILED' ('mismatched resident agent PID ' + $state2.pid + ' remained alive after forced stop'))
                    }
                } finally {
                    Remove-GateProof
                }
                Remove-AgentStateIfUnchanged $state2
                return (New-Err 'AGENT_NOT_RUNNING' 'resident desktop agent is from an older script version; restarting')
            }
            $state = $state2
        } finally {
            Exit-ScenarioGate $gateStream
        }
    }
    try {
        $raw = Invoke-LoopbackHttp ([int]$state.port) ([string]$state.token) (To-Json $req 20) 600
    } catch {
        try {
            if (-not (Test-ValidatedAgentProcess $state -ThrowOnCimError)) {
                Remove-AgentStateIfUnchanged $state
            }
        } catch { }
        return (New-Err 'AGENT_UNREACHABLE' ($_ | Out-String))
    }
    return $raw   # a string is passed through to the client untouched
}

# ----------------------------------------------------------------------------- native code (serve only)

$NativeCode = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public class WvmWin {
    public long Hwnd { get; set; }
    public int Pid { get; set; }
    public string Process { get; set; }
    public string Title { get; set; }
    public string Class { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int FrameLeft { get; set; }
    public int FrameTop { get; set; }
    public int FrameWidth { get; set; }
    public int FrameHeight { get; set; }
    public bool Minimized { get; set; }
    public bool Foreground { get; set; }
    public uint Dpi { get; set; }
    // Win32 style words as unsigned 32-bit patterns widened to long: bit 31 (WS_POPUP) reads as 2147483648, never negative.
    public long Style { get; set; }
    public long ExStyle { get; set; }
    public bool Topmost { get; set; }        // WS_EX_TOPMOST
    public bool NoActivate { get; set; }     // WS_EX_NOACTIVATE
    public bool ToolWindow { get; set; }     // WS_EX_TOOLWINDOW
}

// A top-level window with its rank in the z-order (0 = top-most of the listed windows). Only ZOrder() makes these.
public class WvmZWin : WvmWin {
    public int ZIndex { get; set; }
}

public class WvmMenuItem {
    public int Index { get; set; }
    public string Text { get; set; }
    public bool Separator { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Cx { get; set; }
    public int Cy { get; set; }
}

public class WvmEditState {
    public bool Ok { get; set; }
    public string Text { get; set; }
    public bool Truncated { get; set; }
    public bool SelectionKnown { get; set; }
    public bool HasSelection { get; set; }
    public bool CaretAtEnd { get; set; }
    public int Length { get; set; }
    public int SelStart { get; set; }
    public int SelEnd { get; set; }
}

public static class WvmNative {
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
        MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x01000,
        MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    // WINDOWPLACEMENT is the OS record of a window's show state (normal / minimized / maximized) and normal rect.
    // GetWindowPlacement/SetWindowPlacement change that state WITHOUT activating the window (unlike ShowWindow),
    // which is what restoring a window the batch borrowed requires.
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }
    public class WvmPlacement {
        public int Flags { get; set; }
        public int ShowCmd { get; set; }
        public int MinX { get; set; }
        public int MinY { get; set; }
        public int MaxX { get; set; }
        public int MaxY { get; set; }
        public int Left { get; set; }
        public int Top { get; set; }
        public int Right { get; set; }
        public int Bottom { get; set; }
    }
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion u; }
    public delegate bool EnumProc(IntPtr h, IntPtr lp);

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lp);
    // GWL_STYLE / GWL_EXSTYLE are 32-bit values on every architecture, for which GetWindowLong is the documented call
    // (GetWindowLongPtr is only required for pointer-sized indices such as GWL_WNDPROC or GWL_USERDATA).
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    [DllImport("user32.dll")] static extern uint GetWindowLong(IntPtr h, int index);

    public static WvmWin[] ChildControls(long hwnd) {
        List<WvmWin> list = new List<WvmWin>();
        IntPtr fg = GetForegroundWindow();
        EnumChildWindows(new IntPtr(hwnd), delegate(IntPtr c, IntPtr lp) {
            uint wp; GetWindowThreadProcessId(c, out wp);
            list.Add(DescribeHandle(c, wp, ProcessNameOf(wp), WindowText(c), fg));
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll", SetLastError = true)] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
    // CharSet.Unicode binds PostMessageW: PostMessageA would cut WM_CHAR to the ANSI code page.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT p);

    // Message-based key: WM_KEYDOWN/WM_KEYUP with a physical lParam (repeat 1, scan code, extended bit).
    static void PostKeyRaw(IntPtr h, ushort vk, ushort scan, bool extended, bool up) {
        int lParam = 1 | ((int)(scan & 0xFFFF) << 16) | (extended ? 1 << 24 : 0) | (up ? 1 << 30 : 0) | (up ? 1 << 31 : 0);
        PostMessage(h, up ? 0x0101u : 0x0100u, (IntPtr)vk, (IntPtr)lParam);
    }
    public static void PostKey(long hwnd, ushort vk, bool extended, bool up) { PostKeyRaw(new IntPtr(hwnd), vk, (ushort)MapVirtualKey(vk, 0), extended, up); }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetKeyboardState(byte[] state);
    [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, out int wParam, out int lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)] static extern bool DestroyWindow(IntPtr hWnd);
    delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] struct WvmMsg { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }
    [DllImport("user32.dll")] static extern bool PeekMessage(out WvmMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref WvmMsg lpMsg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref WvmMsg lpMsg);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);
    [StructLayout(LayoutKind.Sequential)] struct WvmGuiThreadInfo { public int cbSize; public int flags; public IntPtr hwndActive; public IntPtr hwndFocus; public IntPtr hwndCapture; public IntPtr hwndMenuOwner; public IntPtr hwndMoveSize; public IntPtr hwndCaret; public int left, top, right, bottom; }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint idThread, ref WvmGuiThreadInfo pgui);
    [DllImport("gdi32.dll", SetLastError = true)] static extern uint GetEnhMetaFileBits(IntPtr hemf, uint cbBuffer, byte[] lpbBuffer);
    [DllImport("gdi32.dll", SetLastError = true)] static extern IntPtr SetEnhMetaFileBits(uint cbBuffer, byte[] lpbBuffer);
    [DllImport("gdi32.dll")] static extern bool DeleteEnhMetaFile(IntPtr hemf);
    [DllImport("kernel32.dll")] static extern void SetLastError(uint dwErrCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr hMem);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr hMenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuString(IntPtr hMenu, uint item, StringBuilder sb, int max, uint flags);
    [DllImport("user32.dll")] static extern bool GetMenuItemRect(IntPtr hWnd, IntPtr hMenu, uint item, out RECT rc);

    public static WvmMenuItem[] MenuItems(string processName) {
        return MenuItems(processName, 0);
    }

    public static WvmWin[] PopupMenuWindows(string processName, int pidFilter) {
        List<WvmWin> list = new List<WvmWin>();
        IntPtr fg = GetForegroundWindow();
        EnumWindows(delegate(IntPtr h, IntPtr lp) {
            if (!IsWindowVisible(h) || ClassName(h) != "#32768") return true;
            uint wp; GetWindowThreadProcessId(h, out wp);
            if (pidFilter > 0 && (int)wp != pidFilter) return true;
            string pn = ProcessNameOf(wp);
            if (pidFilter == 0 && !string.IsNullOrEmpty(processName) && !string.Equals(pn, processName, StringComparison.OrdinalIgnoreCase)) return true;
            list.Add(DescribeHandle(h, wp, pn, WindowText(h), fg));
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }

    public static WvmMenuItem[] MenuItems(string processName, int pidFilter) {
        List<WvmMenuItem> items = new List<WvmMenuItem>();
        WvmWin[] menus = PopupMenuWindows(processName, pidFilter);
        if (menus.Length == 0) return items.ToArray();
        IntPtr menuHwnd = new IntPtr(menus[0].Hwnd);
        IntPtr hMenu = SendMessage(menuHwnd, 0x01E1u, IntPtr.Zero, IntPtr.Zero);
        if (hMenu == IntPtr.Zero) return items.ToArray();
        int count = GetMenuItemCount(hMenu);
        for (int i = 0; i < count; i++) {
            StringBuilder sb = new StringBuilder(256);
            int len = GetMenuString(hMenu, (uint)i, sb, 256, 0x0400u);
            RECT rc; GetMenuItemRect(menuHwnd, hMenu, (uint)i, out rc);
            WvmMenuItem m = new WvmMenuItem();
            m.Index = i;
            m.Text = sb.ToString(0, Math.Max(0, len));
            m.Separator = (len == 0);
            m.X = rc.Left; m.Y = rc.Top;
            m.Width = rc.Right - rc.Left; m.Height = rc.Bottom - rc.Top;
            m.Cx = (rc.Left + rc.Right) / 2; m.Cy = (rc.Top + rc.Bottom) / 2;
            items.Add(m);
        }
        return items.ToArray();
    }

    // Input mode of this desktop. "sendinput": a display is attached and synthetic input is accepted.
    // "post": the session has no attached display (Hyper-V enhanced session whose window is minimized or
    // hidden) and every real-input API is denied, so window messages are posted instead.
    public static string InputMode() {
        POINT p;
        if (GetCursorPos(out p) && SetCursorPos(p.X, p.Y)) return "sendinput";
        return "post";
    }
    static bool Elevated(uint pid) {
        if (pid == 0) return false;
        IntPtr h = OpenProcess(0x1000, false, pid);
        if (h != IntPtr.Zero) { CloseHandle(h); return false; }
        return Marshal.GetLastWin32Error() == 5;
    }
    // Top-most visible window of the z-order that accepts posted messages (skips minimized, cloaked and elevated ones).
    public static long TopTarget(int pidFilter) {
        IntPtr hw = GetTopWindow(IntPtr.Zero);
        while (hw != IntPtr.Zero) {
            if (IsWindowVisible(hw) && !IsIconic(hw)) {
                RECT cloak; DwmGetWindowAttribute(hw, 14, out cloak, 4);
                uint pid; GetWindowThreadProcessId(hw, out pid);
                if (cloak.Left == 0 && (pidFilter == 0 || (int)pid == pidFilter) && !Elevated(pid)) return (long)hw;
            }
            hw = GetWindow(hw, 2);
        }
        return 0;
    }
    static IntPtr ClientLParam(IntPtr h, int x, int y, ref int cx, ref int cy) {
        POINT p = new POINT(); p.X = x; p.Y = y;
        ScreenToClient(h, ref p);
        cx = p.X; cy = p.Y;
        return (IntPtr)(((p.Y & 0xFFFF) << 16) | (p.X & 0xFFFF));
    }
    public static string PostClick(long hwnd, int x, int y, int button, int count) {
        IntPtr h = new IntPtr(hwnd);
        int cx = 0, cy = 0;
        IntPtr lp = ClientLParam(h, x, y, ref cx, ref cy);
        int down = button == 1 ? 0x0204 : button == 2 ? 0x0207 : 0x0201;
        int up = button == 1 ? 0x0205 : button == 2 ? 0x0208 : 0x0202;
        for (int i = 0; i < count; i++) {
            PostMessage(h, 0x0200, IntPtr.Zero, lp); Thread.Sleep(25);
            PostMessage(h, (uint)down, (IntPtr)1, lp); Thread.Sleep(40);
            PostMessage(h, (uint)up, IntPtr.Zero, lp); Thread.Sleep(60);
        }
        return string.Format("posted to client ({0},{1})", cx, cy);
    }
    public static string PostDrag(long hwnd, int[] pts, int steps, int intervalMs) {
        IntPtr h = new IntPtr(hwnd);
        int cx = 0, cy = 0;
        IntPtr lp = ClientLParam(h, pts[0], pts[1], ref cx, ref cy);
        PostMessage(h, 0x0200, IntPtr.Zero, lp); Thread.Sleep(80);
        PostMessage(h, 0x0201, (IntPtr)1, lp); Thread.Sleep(80);
        for (int s = 2; s + 1 < pts.Length; s += 2) {
            int x0 = pts[s - 2], y0 = pts[s - 1], x1 = pts[s], y1 = pts[s + 1];
            for (int i = 1; i <= steps; i++) {
                double t = (double)i / steps;
                lp = ClientLParam(h, (int)Math.Round(x0 + (x1 - x0) * t), (int)Math.Round(y0 + (y1 - y0) * t), ref cx, ref cy);
                PostMessage(h, 0x0200, (IntPtr)1, lp);
                if (intervalMs > 0) Thread.Sleep(intervalMs);
            }
        }
        Thread.Sleep(80);
        PostMessage(h, 0x0202, IntPtr.Zero, lp);
        return string.Format("posted drag to client ({0},{1})", cx, cy);
    }
    public static void PostMove(long hwnd, int x, int y) {
        int cx = 0, cy = 0;
        PostMessage(new IntPtr(hwnd), 0x0200, IntPtr.Zero, ClientLParam(new IntPtr(hwnd), x, y, ref cx, ref cy));
    }
    public static void PostScroll(long hwnd, int x, int y, int amount, bool horizontal) {
        int delta = 120 * Math.Sign(amount);
        for (int i = 0; i < Math.Abs(amount); i++) {
            IntPtr wp = (IntPtr)((delta & 0xFFFF) << 16);
            IntPtr lp = (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));   // WM_MOUSEWHEEL carries screen coordinates
            PostMessage(new IntPtr(hwnd), horizontal ? 0x020Eu : 0x020Au, wp, lp);
            Thread.Sleep(30);
        }
    }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    // Diagnostics: what SetKeyboardState does to the key state while attached to the target thread.
    public static string ProbeKeyState(long hwnd, int vk) {
        IntPtr h = new IntPtr(hwnd); uint pid; uint target = GetWindowThreadProcessId(h, out pid); uint me = GetCurrentThreadId();
        StringBuilder r = new StringBuilder();
        r.Append("pre=" + GetKeyState(vk));
        bool attached = false;
        if (target != 0 && target != me) attached = AttachThreadInput(me, target, true);
        r.Append(" attached=" + attached + " err=" + Marshal.GetLastWin32Error());
        byte[] state = new byte[256]; GetKeyboardState(state);
        state[vk] = 0x80; bool set = SetKeyboardState(state);
        r.Append(" set=" + set + " sync=" + GetKeyState(vk));
        MSG m; PeekMessage(out m, IntPtr.Zero, 0, 0, 0);
        r.Append(" after-peek=" + GetKeyState(vk));
        byte[] back = new byte[256]; GetKeyboardState(back);
        r.Append(" kbs=" + back[vk] + " async=" + GetAsyncKeyState(vk));
        state[vk] = 0; SetKeyboardState(state);
        if (attached) AttachThreadInput(me, target, false);
        return r.ToString();
    }
    static ushort GenericModifier(ushort vk) {
        if (vk == 0xA2 || vk == 0xA3) return 0x11;
        if (vk == 0xA0 || vk == 0xA1) return 0x10;
        if (vk == 0xA4 || vk == 0xA5) return 0x12;
        return vk;
    }
    // spec = flat [vk, scan, isModifier, ...], modifiers first.
    public static string PostCombo(long hwnd, int[] spec, bool postModifiers) {
        IntPtr h = new IntPtr(hwnd);
        uint pid; uint target = GetWindowThreadProcessId(h, out pid);
        uint me = GetCurrentThreadId();
        bool attached = false; int attachError = 0;
        if (target != 0 && target != me) { attached = AttachThreadInput(me, target, true); attachError = Marshal.GetLastWin32Error(); }
        try {
            // Avalonia (and most frameworks) read modifiers with GetKeyState, which posted messages do not
            // update: set the target thread's key state while its input queue is attached to ours.
            byte[] state = new byte[256];
            GetKeyboardState(state);
            bool hasModifiers = false;
            for (int i = 0; i + 2 < spec.Length; i += 3) if (spec[i + 2] != 0) { hasModifiers = true; state[spec[i]] = 0x80; state[GenericModifier((ushort)spec[i])] = 0x80; }
            if (hasModifiers) SetKeyboardState(state);
            for (int i = 0; i + 2 < spec.Length; i += 3) {
                if (spec[i + 2] != 0 && !postModifiers) continue;
                PostKeyRaw(h, (ushort)spec[i], (ushort)spec[i + 1], (ExtFlag((ushort)spec[i]) != 0), false); Thread.Sleep(40);
            }
            for (int i = spec.Length - 3; i >= 0; i -= 3) {
                if (spec[i + 2] != 0 && !postModifiers) continue;
                PostKeyRaw(h, (ushort)spec[i], (ushort)spec[i + 1], (ExtFlag((ushort)spec[i]) != 0), true); Thread.Sleep(40);
            }
            if (hasModifiers) {
                Thread.Sleep(40);
                for (int i = 0; i + 2 < spec.Length; i += 3) if (spec[i + 2] != 0) { state[spec[i]] = 0; state[GenericModifier((ushort)spec[i])] = 0; }
                SetKeyboardState(state);
            }
        } finally {
            if (attached) AttachThreadInput(me, target, false);
        }
        return string.Format("attached={0} err={1}", attached, attachError);
    }
    // Posted VK_PACKET key messages were ignored by Avalonia 12 (no TranslateMessage on that path);
    // WM_CHAR is what its window procedure turns into text input.
    public static void PostChar(long hwnd, char c) {
        uint scan = MapVirtualKey((uint)c, 0);
        IntPtr lp = new IntPtr((long)(1 | (scan << 16)));
        PostMessage(new IntPtr(hwnd), 0x102, new IntPtr(c), lp);
    }
    public static void PostText(long hwnd, string text) {
        IntPtr h = new IntPtr(hwnd);
        foreach (char ch in text) {
            if (ch == '\r') continue;
            if (ch == '\n') { PostKeyRaw(h, 0x0D, 0x1C, false, false); PostKeyRaw(h, 0x0D, 0x1C, false, true); Thread.Sleep(20); continue; }
            if (ch == '\t') { PostKeyRaw(h, 0x09, 0x0F, false, false); PostKeyRaw(h, 0x09, 0x0F, false, true); Thread.Sleep(20); continue; }
            PostChar(hwnd, ch); Thread.Sleep(15);
        }
    }
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool alt);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [StructLayout(LayoutKind.Sequential)] struct GUIRECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO {
        public int cbSize; public uint flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public GUIRECT rcCaret;
    }
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);

    public static WvmWin HitWindow(int x, int y, bool root) {
        POINT p = new POINT { X = x, Y = y };
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return null;
        if (root) {
            IntPtr r = GetAncestor(h, 2); // GA_ROOT
            if (r != IntPtr.Zero) h = r;
        }
        return Describe((long)h);
    }

    // Diagnostics for "why can't I inject input": foreground/active/focus as the system sees them.
    public static string GuiInfo() {
        GUITHREADINFO g = new GUITHREADINFO(); g.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
        bool ok = GetGUIThreadInfo(0, ref g); int err = Marshal.GetLastWin32Error();
        return string.Format("ok={0} err={1} flags={2} active=0x{3:X} focus=0x{4:X} capture=0x{5:X} fg=0x{6:X}",
            ok, err, g.flags, (long)g.hwndActive, (long)g.hwndFocus, (long)g.hwndCapture, (long)GetForegroundWindow());
    }
    public static string Describe(IntPtr h) {
        if (h == IntPtr.Zero) return "null";
        uint pid; GetWindowThreadProcessId(h, out pid);
        return string.Format("0x{0:X} pid={1} {2} visible={3} iconic={4} title={5}", (long)h, pid, ProcessNameOf(pid), IsWindowVisible(h), IsIconic(h), WindowText(h));
    }
    public static string ZOrder() {
        StringBuilder sb = new StringBuilder(); IntPtr h = GetTopWindow(IntPtr.Zero);
        while (h != IntPtr.Zero && sb.Length < 4000) { sb.AppendLine(Describe(h)); h = GetWindow(h, 2 /*GW_HWNDNEXT*/); }
        return sb.ToString();
    }
    [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint tid);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder pv, int length, out int needed);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

    static string ObjName(IntPtr h) {
        StringBuilder sb = new StringBuilder(256); int needed;
        if (!GetUserObjectInformation(h, 2, sb, sb.Capacity * 2, out needed)) return "err:" + Marshal.GetLastWin32Error();
        return sb.ToString();
    }
    // Diagnostics for "The handle is invalid" on CopyFromScreen: window station, thread desktop, input desktop, screen DC.
    public static string[] Station() {
        string ws = "?", dt = "?", input = "no";
        try { ws = ObjName(GetProcessWindowStation()); } catch (Exception e) { ws = e.Message; }
        try { dt = ObjName(GetThreadDesktop(GetCurrentThreadId())); } catch (Exception e) { dt = e.Message; }
        try { IntPtr h = OpenInputDesktop(0, false, 0x0001); if (h != IntPtr.Zero) { input = ObjName(h); CloseDesktop(h); } } catch (Exception e) { input = e.Message; }
        string dcs;
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) dcs = "null err=" + Marshal.GetLastWin32Error(); else { dcs = "ok"; ReleaseDC(IntPtr.Zero, dc); }
        return new string[] { ws, dt, input, dcs };
    }
    // Console display mode: enumerate and switch (Hyper-V synthetic video changes dynamically).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public class DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, [In, Out] DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettings([In] DEVMODE dm, int flags);
    public static string[] DisplayModes() {
        List<string> seen = new List<string>();
        DEVMODE dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(dm);
        for (int i = 0; EnumDisplaySettings(null, i, dm); i++) {
            if (dm.dmBitsPerPel < 32) continue;
            string s = dm.dmPelsWidth + "x" + dm.dmPelsHeight;
            if (!seen.Contains(s)) seen.Add(s);
        }
        return seen.ToArray();
    }
    public static string SetDisplayMode(int w, int h) {
        DEVMODE dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(dm);
        dm.dmFields = 0x00080000 | 0x00100000 | 0x00040000;  // DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL
        dm.dmPelsWidth = w; dm.dmPelsHeight = h; dm.dmBitsPerPel = 32;
        int rc = ChangeDisplaySettings(dm, 0);
        DEVMODE cur = new DEVMODE(); cur.dmSize = (short)Marshal.SizeOf(cur);
        EnumDisplaySettings(null, -1, cur);  // ENUM_CURRENT_SETTINGS
        return "rc=" + rc + " now=" + cur.dmPelsWidth + "x" + cur.dmPelsHeight;
    }
    // GDI capture of the screen: works where Graphics.CopyFromScreen reports an invalid handle.
    public static byte[] CaptureScreen(int x, int y, int w, int h) {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Exception("GetDC(screen) failed: " + Marshal.GetLastWin32Error());
        IntPtr memory = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
        try {
            memory = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, w, h);
            old = SelectObject(memory, bmp);
            if (!BitBlt(memory, 0, 0, w, h, screen, x, y, 0x00CC0020)) throw new Exception("BitBlt failed: " + Marshal.GetLastWin32Error());
            SelectObject(memory, old);
            using (Bitmap b = Bitmap.FromHbitmap(bmp)) {
                MemoryStream ms = new MemoryStream(); b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); return ms.ToArray();
            }
        } finally {
            if (old != IntPtr.Zero && memory != IntPtr.Zero) SelectObject(memory, old);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
    class WindowJob { public IntPtr H; public int Left, Top, Width, Height; public byte[] Png; }
    static byte[] PrintWindowPng(IntPtr h, int w, int ht) {
        using (Bitmap bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                IntPtr dc = g.GetHdc();
                bool ok = PrintWindow(h, dc, 2);
                int err = Marshal.GetLastWin32Error();
                g.ReleaseHdc(dc);
                if (!ok) throw new Exception("PrintWindow failed, win32 error " + err);
            }
            using (MemoryStream ms = new MemoryStream()) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
        }
    }
    // Composed capture for sessions where BitBlt from the screen fails (seen in Hyper-V enhanced sessions):
    // every visible top-level window is rendered bottom-up with PrintWindow(PW_RENDERFULLCONTENT) onto one canvas.
    // Each PrintWindow runs on a worker thread with a timeout so a hung window cannot stall the agent.
    public static byte[] CaptureDesktop(int x, int y, int w, int h, int pidFilter, string processFilter, out int rendered, out int skipped) {
        List<WindowJob> jobs = new List<WindowJob>();
        EnumWindows(delegate(IntPtr hw, IntPtr lp) {
            if (!IsWindowVisible(hw) || IsIconic(hw)) return true;
            RECT r; if (!GetWindowRect(hw, out r)) return true;
            if (r.Right <= r.Left || r.Bottom <= r.Top) return true;
            if (r.Right <= x || r.Bottom <= y || r.Left >= x + w || r.Top >= y + h) return true;
            uint wp; GetWindowThreadProcessId(hw, out wp);
            if (pidFilter > 0 && wp != (uint)pidFilter) return true;
            if (!string.IsNullOrEmpty(processFilter) && ProcessNameOf(wp).IndexOf(processFilter, StringComparison.OrdinalIgnoreCase) < 0) return true;
            RECT cloak; DwmGetWindowAttribute(hw, 14, out cloak, 4);   // DWMWA_CLOAKED: a 4-byte int, read into the first RECT field
            if (cloak.Left != 0) return true;
            WindowJob j = new WindowJob(); j.H = hw; j.Left = r.Left; j.Top = r.Top; j.Width = r.Right - r.Left; j.Height = r.Bottom - r.Top;
            jobs.Add(j);
            return true;
        }, IntPtr.Zero);
        rendered = 0; skipped = 0;
        // EnumWindows yields top-most first: paint from the bottom of the z-order so foreground windows land on top
        for (int i = jobs.Count - 1; i >= 0; i--) {
            WindowJob job = jobs[i];
            Exception error = null;
            Thread t = new Thread(delegate() { try { job.Png = PrintWindowPng(job.H, job.Width, job.Height); } catch (Exception e) { error = e; } });
            t.IsBackground = true;
            t.Start();
            if (!t.Join(3000) || job.Png == null) { skipped++; continue; }
            rendered++;
        }
        using (Bitmap canvas = new Bitmap(w, h, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(canvas)) {
                g.Clear(Color.FromArgb(0x20, 0x20, 0x20));
                for (int i = jobs.Count - 1; i >= 0; i--) {
                    WindowJob job = jobs[i];
                    if (job.Png == null) continue;
                    using (MemoryStream ms = new MemoryStream(job.Png)) {
                        using (Image img = Image.FromStream(ms)) { g.DrawImage(img, job.Left - x, job.Top - y, job.Width, job.Height); }
                    }
                }
            }
            using (MemoryStream ms = new MemoryStream()) { canvas.Save(ms, ImageFormat.Png); return ms.ToArray(); }
        }
    }

    static Dictionary<string, ushort> Vk = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
    static WvmNative() {
        ushort[,] pairs = {
            {0x11, 0}, {0x10, 0}, {0x12, 0}, {0x5B, 0}, {0x5C, 0}, {0x0D, 0}, {0x1B, 0}, {0x09, 0}, {0x20, 0}, {0x08, 0},
            {0x2E, 0}, {0x2D, 0}, {0x24, 0}, {0x23, 0}, {0x21, 0}, {0x22, 0}, {0x25, 0}, {0x26, 0}, {0x27, 0}, {0x28, 0},
            {0x2C, 0}, {0x13, 0}, {0x14, 0}, {0x90, 0}, {0x6B, 0}, {0x6D, 0}, {0x6A, 0}, {0x6F, 0}, {0x6E, 0},
            {0xBD, 0}, {0xBB, 0}, {0xDB, 0}, {0xDD, 0}, {0xBA, 0}, {0xDE, 0}, {0xC0, 0}, {0xBC, 0}, {0xBE, 0}, {0xBF, 0}, {0xDC, 0},
            {0xA2, 0}, {0xA3, 0}, {0xA0, 0}, {0xA1, 0}, {0xA4, 0}, {0xA5, 0} };
        string[] names = {
            "ctrl", "shift", "alt", "win", "rwin", "enter", "esc", "tab", "space", "backspace",
            "delete", "insert", "home", "end", "pageup", "pagedown", "left", "up", "right", "down",
            "printscreen", "pause", "capslock", "numlock", "add", "subtract", "multiply", "divide", "decimal",
            "minus", "equal", "lbracket", "rbracket", "semicolon", "quote", "backquote", "comma", "period", "slash", "backslash",
            "lctrl", "rctrl", "lshift", "rshift", "lalt", "ralt" };
        for (int i = 0; i < names.Length; i++) Vk[names[i]] = pairs[i, 0];
        string[] aliases = { "control", "menu", "cmd", "lwin", "return", "escape", "bs", "del", "ins", "pgup", "prior", "pgdn", "next", "snapshot", "equals", "dash", "plus" };
        ushort[] aliasVk = { 0x11, 0x12, 0x5B, 0x5B, 0x0D, 0x1B, 0x08, 0x2E, 0x2D, 0x21, 0x21, 0x22, 0x22, 0x2C, 0xBB, 0xBD, 0xBB };
        for (int i = 0; i < aliases.Length; i++) Vk[aliases[i]] = aliasVk[i];
    }

    public static void MakeDpiAware() {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
    }
    public static int DpiAwareness() {
        try { return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()); } catch { return -1; }
    }
    public static int[] ScreenSize() {
        return new int[] { GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79) };
    }
    public static int[] Cursor() { POINT p; GetCursorPos(out p); return new int[] { p.X, p.Y }; }

    static INPUT Mouse(int dx, int dy, uint data, uint flags) {
        INPUT i = new INPUT(); i.type = 0; i.u.mi.dx = dx; i.u.mi.dy = dy; i.u.mi.mouseData = data; i.u.mi.dwFlags = flags; return i;
    }
    static INPUT KeyInput(ushort vk, uint ext, bool up) {
        INPUT i = new INPUT(); i.type = 1; i.u.ki.wVk = vk; i.u.ki.wScan = (ushort)MapVirtualKey(vk, 0); i.u.ki.dwFlags = ext | (up ? KEYEVENTF_KEYUP : 0); return i;
    }
    static uint Send(List<INPUT> list) {
        uint total = 0;
        for (int i = 0; i < list.Count; i += 256) {
            int n = Math.Min(256, list.Count - i);
            INPUT[] arr = list.GetRange(i, n).ToArray();
            uint r = SendInput((uint)n, arr, Marshal.SizeOf(typeof(INPUT)));
            total += r;
            if (r != n) break;
        }
        if (total != list.Count) throw new Exception("SendInput injected " + total + " of " + list.Count + " events, win32 error " + Marshal.GetLastWin32Error());
        return total;
    }
    static uint SendAtomic(List<INPUT> list) {
        if (list.Count == 0) return 0;
        INPUT[] arr = list.ToArray();
        uint r = SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(INPUT)));
        if (r != arr.Length) throw new Exception("SendInput atomic injected " + r + " of " + arr.Length + " events, win32 error " + Marshal.GetLastWin32Error());
        return r;
    }
    static uint ExtFlag(ushort vk) {
        // Navigation/editing cluster keys share scan codes with the numpad; Windows treats them as
        // extended keys, and without KEYEVENTF_EXTENDEDKEY Windows injects a synthetic Shift release
        // around arrow keys whenever NumLock is on.
        if ((vk >= 0x21 && vk <= 0x28) || vk == 0x2C || vk == 0x2D || vk == 0x2E
            || vk == 0x5B || vk == 0x5C || vk == 0x5D || vk == 0x6F
            || vk == 0x90 || vk == 0xA3 || vk == 0xA5)
            return KEYEVENTF_EXTENDEDKEY;
        uint ex = MapVirtualKey(vk, 4);
        return (ex & 0xFF00) == 0xE000 ? KEYEVENTF_EXTENDEDKEY : 0;
    }
    static ushort ResolveVk(string k) {
        ushort vk;
        if (Vk.TryGetValue(k, out vk)) return vk;
        if (k.Length == 3 && k[0] == 'f' && char.IsDigit(k[1]) && char.IsDigit(k[2])) return (ushort)(0x70 + int.Parse(k.Substring(1)) - 1);
        if (k.Length == 2 && k[0] == 'f' && char.IsDigit(k[1])) return (ushort)(0x70 + int.Parse(k.Substring(1)) - 1);
        if (k.Length == 1) {
            char c = char.ToUpperInvariant(k[0]);
            if (c >= 'A' && c <= 'Z') return (ushort)c;
            if (c >= '0' && c <= '9') return (ushort)c;
        }
        if (k.Length == 4 && k.StartsWith("num")) {
            string d = k.Substring(3);
            if (d.Length == 1 && char.IsDigit(d[0])) return (ushort)(0x60 + int.Parse(d));
        }
        return 0;
    }
    static void AddText(List<INPUT> list, string text) {
        foreach (char ch in text) {
            if (ch == '\r') continue;
            if (ch == '\n') { list.Add(KeyInput(0x0D, 0, false)); list.Add(KeyInput(0x0D, 0, true)); continue; }
            if (ch == '\t') { list.Add(KeyInput(0x09, 0, false)); list.Add(KeyInput(0x09, 0, true)); continue; }
            INPUT d = new INPUT(); d.type = 1; d.u.ki.wScan = (ushort)ch; d.u.ki.dwFlags = KEYEVENTF_UNICODE;
            INPUT u = d; u.u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            list.Add(d); list.Add(u);
        }
    }
    public static void Text(string text) {
        List<INPUT> list = new List<INPUT>();
        AddText(list, text);
        if (list.Count > 0) Send(list);
    }
    static void AddModifier(List<INPUT> down, List<INPUT> up, string k) {
        ushort vk = ResolveVk(k);
        if (vk == 0) throw new Exception("unknown modifier: " + k);
        down.Add(KeyInput(vk, ExtFlag(vk), false));
        up.Add(KeyInput(vk, ExtFlag(vk), true));
    }
    static List<string> ParseCombo(string combo) {
        string[] parts = combo.Split('+');
        List<string> names = new List<string>();
        for (int i = 0; i < parts.Length; i++) {
            string name = parts[i].Trim().ToLowerInvariant();
            if (name.Length == 0) {
                // "ctrl++" means ctrl plus the plus key; a leading/trailing empty token is noise
                if (i > 0 && i < parts.Length - 1) names.Add("plus");
                continue;
            }
            names.Add(name);
        }
        return names;
    }
    static bool IsModifierName(string k) {
        return k == "ctrl" || k == "control" || k == "shift" || k == "alt" || k == "menu" || k == "win" || k == "cmd" || k == "lwin" || k == "rwin"
            || k == "lctrl" || k == "rctrl" || k == "lshift" || k == "rshift" || k == "lalt" || k == "ralt";
    }
    // Flat [vk, scan, isModifier, ...] for PostCombo; characters without a virtual key use VK_PACKET.
    public static int[] ResolveCombo(string combo) {
        List<int> spec = new List<int>();
        foreach (string k in ParseCombo(combo)) {
            ushort vk = ResolveVk(k);
            if (vk == 0 && k.Length == 1) spec.AddRange(new int[] { 0xE7, (int)k[0], 0 });
            else if (vk != 0) spec.AddRange(new int[] { (int)vk, (int)MapVirtualKey(vk, 0), IsModifierName(k) ? 1 : 0 });
            else throw new Exception("unknown key name: " + k);
        }
        return spec.ToArray();
    }
    static void AppendCombo(List<INPUT> list, string combo) {
        List<string> names = ParseCombo(combo);
        List<INPUT> ups = new List<INPUT>();
        foreach (string name in names) {
            string k = name;
            ushort vk = ResolveVk(k);
            if (vk == 0) {
                if (k.Length == 1) { AddText(list, k); continue; }
                throw new Exception("unknown key name: " + k);
            }
            list.Add(KeyInput(vk, ExtFlag(vk), false));
            ups.Add(KeyInput(vk, ExtFlag(vk), true));
        }
        ups.Reverse();
        list.AddRange(ups);
    }
    public static void Key(string combo) {
        List<INPUT> list = new List<INPUT>();
        AppendCombo(list, combo);
        Send(list);
    }
    public static void KeyBatch(string[] combos) {
        List<INPUT> list = new List<INPUT>();
        if (combos != null) {
            foreach (string c in combos) { AppendCombo(list, c); }
        }
        if (list.Count > 0) SendAtomic(list);
    }
    public sealed class KeyCaptureResult {
        public bool Refused;
        public string RefusedReason = "";
        public bool ClipOk;
        public string Text = "";
        public uint Seq;
        public uint OwnerPid;
        public string OwnerProcess = "";
        public long FgHwnd;
        public int FgPid;
        public string FgTitle = "";
        public bool TabOrFocusLeftVictim;
    }
    public static KeyCaptureResult KeyBatchAndCaptureClipboard(string[] combos, long watchHwnd, string watchTitleToken, uint baselineSeq, int maxWaitMs) {
        KeyCaptureResult res = new KeyCaptureResult();
        List<INPUT> list = new List<INPUT>();
        if (combos != null) {
            foreach (string c in combos) { AppendCombo(list, c); }
        }
        if (list.Count == 0) return res;
        IntPtr watchPtr = new IntPtr(watchHwnd);
        IntPtr fgPre = GetForegroundWindow();
        if (watchHwnd != 0 && (fgPre != watchPtr || (!string.IsNullOrEmpty(watchTitleToken) && (WindowText(fgPre) ?? "").IndexOf(watchTitleToken, StringComparison.OrdinalIgnoreCase) < 0))) {
            res.Refused = true;
            res.RefusedReason = "foreground-mismatch";
            return res;
        }
        uint watchPid = 0;
        uint watchTid = watchHwnd != 0 ? GetWindowThreadProcessId(watchPtr, out watchPid) : 0u;
        IntPtr focusPre = IntPtr.Zero;
        if (watchTid != 0) {
            WvmGuiThreadInfo gti = new WvmGuiThreadInfo();
            gti.cbSize = Marshal.SizeOf(typeof(WvmGuiThreadInfo));
            if (GetGUIThreadInfo(watchTid, ref gti)) focusPre = gti.hwndFocus;
        }
        IntPtr mon = CreateTempClipboardOwner();
        bool addedListener = false;
        IntPtr hFgHook = IntPtr.Zero;
        IntPtr hNameHook = IntPtr.Zero;
        IntPtr hFocusSelHook = IntPtr.Zero;
        bool leftVictim = false;
        WinEventDelegate cb = delegate(IntPtr hHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint th, uint tm) {
            if (eventType == 0x0003u) { // EVENT_SYSTEM_FOREGROUND
                if (watchHwnd != 0 && hwnd != watchPtr) leftVictim = true;
            } else if (eventType == 0x800Cu) { // EVENT_OBJECT_NAMECHANGE on target top-level window title
                if (watchHwnd != 0 && hwnd == watchPtr && idObject == 0 && idChild == 0) leftVictim = true;
            } else if (eventType == 0x8006u) { // EVENT_OBJECT_SELECTION within Notepad process (tab switch)
                if (watchPid != 0) leftVictim = true;
            } else if (eventType == 0x8005u) { // EVENT_OBJECT_FOCUS moving to another child editor/tab HWND
                if (watchPid != 0 && focusPre != IntPtr.Zero && hwnd != focusPre) leftVictim = true;
            }
        };
        try {
            if (mon != IntPtr.Zero) addedListener = AddClipboardFormatListener(mon);
            hFgHook = SetWinEventHook(0x0003u, 0x0003u, IntPtr.Zero, cb, 0, 0, 0);
            if (watchPid != 0) {
                hNameHook = SetWinEventHook(0x800Cu, 0x800Cu, IntPtr.Zero, cb, watchPid, 0, 0);
                hFocusSelHook = SetWinEventHook(0x8005u, 0x8006u, IntPtr.Zero, cb, watchPid, 0, 0);
            }
            // Re-check foreground immediately after hooks are armed and before injecting any keys.
            IntPtr fgArmed = GetForegroundWindow();
            if (watchHwnd != 0 && (fgArmed != watchPtr || (!string.IsNullOrEmpty(watchTitleToken) && (WindowText(fgArmed) ?? "").IndexOf(watchTitleToken, StringComparison.OrdinalIgnoreCase) < 0))) {
                res.Refused = true;
                res.RefusedReason = "foreground-mismatch";
                return res;
            }
            if (baselineSeq != 0 && GetClipboardSequenceNumber() != baselineSeq) {
                res.Refused = true;
                res.RefusedReason = "clipboard-concurrent-modification";
                return res;
            }
            SendAtomic(list);
            int deadline = Environment.TickCount + (maxWaitMs > 0 ? maxWaitMs : 350);
            bool clipUpdated = false;
            while (!leftVictim && !clipUpdated) {
                int rem = deadline - Environment.TickCount;
                if (rem <= 0) break;
                MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)Math.Min(rem, 40), 0x04FFu);
                WvmMsg msg;
                while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1)) {
                    if (mon != IntPtr.Zero && msg.hwnd == mon && msg.message == 0x031Du) clipUpdated = true;
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                if (baselineSeq != 0 && GetClipboardSequenceNumber() != baselineSeq) clipUpdated = true;
                if (watchHwnd != 0) {
                    IntPtr fgLoop = GetForegroundWindow();
                    if (fgLoop != watchPtr || (!string.IsNullOrEmpty(watchTitleToken) && (WindowText(fgLoop) ?? "").IndexOf(watchTitleToken, StringComparison.OrdinalIgnoreCase) < 0)) {
                        leftVictim = true;
                    }
                }
            }
            WvmMsg drain;
            while (PeekMessage(out drain, IntPtr.Zero, 0, 0, 1)) {
                TranslateMessage(ref drain);
                DispatchMessage(ref drain);
            }
            res.ClipOk = GetClipboardTextAndSeq(out res.Text, out res.Seq, out res.OwnerPid, out res.OwnerProcess);
            while (PeekMessage(out drain, IntPtr.Zero, 0, 0, 1)) {
                TranslateMessage(ref drain);
                DispatchMessage(ref drain);
            }
            IntPtr fgPost = GetForegroundWindow();
            uint fgPid = 0;
            if (fgPost != IntPtr.Zero) GetWindowThreadProcessId(fgPost, out fgPid);
            string fgTitle = fgPost != IntPtr.Zero ? (WindowText(fgPost) ?? "") : "";
            if (watchHwnd != 0 && (fgPost != watchPtr || (!string.IsNullOrEmpty(watchTitleToken) && fgTitle.IndexOf(watchTitleToken, StringComparison.OrdinalIgnoreCase) < 0))) {
                leftVictim = true;
            }
            res.FgHwnd = (long)fgPost;
            res.FgPid = (int)fgPid;
            res.FgTitle = fgTitle;
            res.TabOrFocusLeftVictim = leftVictim;
            return res;
        } finally {
            if (hFgHook != IntPtr.Zero) UnhookWinEvent(hFgHook);
            if (hNameHook != IntPtr.Zero) UnhookWinEvent(hNameHook);
            if (hFocusSelHook != IntPtr.Zero) UnhookWinEvent(hFocusSelHook);
            if (addedListener) RemoveClipboardFormatListener(mon);
            if (mon != IntPtr.Zero) DestroyWindow(mon);
            GC.KeepAlive(cb);
        }
    }
    public static void KeyAndTextBatch(string[] preCombos, string text) {
        List<INPUT> list = new List<INPUT>();
        if (preCombos != null) {
            foreach (string c in preCombos) { AppendCombo(list, c); }
        }
        if (!string.IsNullOrEmpty(text)) AddText(list, text);
        if (list.Count > 0) SendAtomic(list);
    }
    static IntPtr CreateTempClipboardOwner() {
        return CreateWindowExW(0, "STATIC", "WvmClipOwner", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }
    // Batch-owned z-order marker: a visible, never-activatable (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW) STATIC top-level
    // window in the NORMAL (non-topmost) band, owned by this agent's thread. Nothing ever raises it, so "window X
    // sank below the marker" can only mean X really went to the bottom of the z-order.
    public static IntPtr CreateZOrderMarker(string title, int x, int y, int width, int height) {
        const uint WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;
        const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
        return CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, "STATIC", title, WS_POPUP | WS_VISIBLE,
            x, y, width, height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }
    // Must run on the thread that created the marker (DestroyWindow refuses windows of other threads).
    public static bool DestroyZOrderMarker(IntPtr h) { return DestroyWindow(h); }
    static bool ClipboardMatchesLocked(bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasOwnerPid, uint expectedOwnerPid, string expectedOwnerTitleContains) {
        bool seqOk = !hasSeq || GetClipboardSequenceNumber() == expectedSeq;
        bool textOk = true;
        if (hasText) {
            string cur = "";
            IntPtr hTxt = GetClipboardData(13); // CF_UNICODETEXT
            if (hTxt != IntPtr.Zero) {
                IntPtr ptr = GlobalLock(hTxt);
                if (ptr == IntPtr.Zero) {
                    textOk = false;
                } else {
                    try { cur = Marshal.PtrToStringUni(ptr) ?? ""; }
                    finally { GlobalUnlock(hTxt); }
                }
            }
            if (textOk && !string.Equals(cur, expectedText ?? "", StringComparison.Ordinal)) textOk = false;
        }
        if (seqOk && textOk) return true;
        if (hasOwnerPid && expectedOwnerPid != 0) {
            IntPtr oh = GetClipboardOwner();
            uint opid = 0;
            if (oh != IntPtr.Zero) GetWindowThreadProcessId(oh, out opid);
            if (opid == expectedOwnerPid) {
                string proc = ProcessNameOf(opid) ?? "";
                if (proc.IndexOf("notepad", StringComparison.OrdinalIgnoreCase) >= 0) {
                    if (string.IsNullOrEmpty(expectedOwnerTitleContains)) return true;
                    IntPtr fg = GetForegroundWindow();
                    uint fgPid = 0;
                    if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
                    if (fgPid == expectedOwnerPid && (WindowText(fg) ?? "").IndexOf(expectedOwnerTitleContains, StringComparison.OrdinalIgnoreCase) >= 0) {
                        return true;
                    }
                }
            }
        }
        return false;
    }
    public static bool GetClipboardTextAndSeq(out string text, out uint seq) {
        uint opid; string oproc;
        return GetClipboardTextAndSeq(out text, out seq, out opid, out oproc);
    }
    public static bool GetClipboardTextAndSeq(out string text, out uint seq, out uint ownerPid, out string ownerProcess) {
        text = "";
        seq = 0;
        ownerPid = 0;
        ownerProcess = "";
        for (int attempt = 0; attempt < 10; attempt++) {
            if (OpenClipboard(IntPtr.Zero)) {
                try {
                    IntPtr oh = GetClipboardOwner();
                    if (oh != IntPtr.Zero) {
                        GetWindowThreadProcessId(oh, out ownerPid);
                        if (ownerPid != 0) ownerProcess = ProcessNameOf(ownerPid);
                    }
                    IntPtr hTxt = GetClipboardData(13);
                    if (hTxt != IntPtr.Zero) {
                        IntPtr ptr = GlobalLock(hTxt);
                        if (ptr != IntPtr.Zero) {
                            try { text = Marshal.PtrToStringUni(ptr) ?? ""; }
                            finally { GlobalUnlock(hTxt); }
                        }
                    }
                    // Capture sequence number AFTER GetClipboardData finishes any delayed rendering (WM_RENDERFORMAT).
                    seq = GetClipboardSequenceNumber();
                    return true;
                } finally { CloseClipboard(); }
            }
            Thread.Sleep(25);
        }
        seq = GetClipboardSequenceNumber();
        return false;
    }
    static bool ClipboardMatchesExactlyLocked(bool clearOnly, string text) {
        int count = 0;
        uint fmt = 0;
        while (true) {
            SetLastError(0);
            fmt = EnumClipboardFormats(fmt);
            if (fmt == 0) {
                if (Marshal.GetLastWin32Error() != 0) return false;
                break;
            }
            count++;
            if (clearOnly) return false;
            if (fmt != 1 && fmt != 7 && fmt != 13 && fmt != 16) return false;
        }
        if (clearOnly) return count == 0;
        return ClipboardMatchesLocked(false, 0, true, text, false, 0, "");
    }
    public static string SetClipboardTextChecked(string text, bool clearOnly, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, out uint seqAfter) {
        return SetClipboardTextChecked(text, clearOnly, hasSeq, expectedSeq, hasText, expectedText, false, 0, false, false, 0, "", false, out seqAfter);
    }
    public static string SetClipboardTextChecked(string text, bool clearOnly, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasPreserveSeq, uint preserveIfSeq, bool requirePreserveOnly, bool hasOwnerPid, uint expectedOwnerPid, bool requireVerifiedSeq, out uint seqAfter) {
        return SetClipboardTextChecked(text, clearOnly, hasSeq, expectedSeq, hasText, expectedText, hasPreserveSeq, preserveIfSeq, requirePreserveOnly, hasOwnerPid, expectedOwnerPid, "", requireVerifiedSeq, out seqAfter);
    }
    public static string SetClipboardTextChecked(string text, bool clearOnly, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasPreserveSeq, uint preserveIfSeq, bool requirePreserveOnly, bool hasOwnerPid, uint expectedOwnerPid, string expectedOwnerTitleContains, bool requireVerifiedSeq, out uint seqAfter) {
        seqAfter = 0;
        if (requirePreserveOnly && !hasPreserveSeq) return "concurrent-modification";
        IntPtr hMem = IntPtr.Zero;
        if (!clearOnly) {
            byte[] raw = Encoding.Unicode.GetBytes((text ?? "") + "\0");
            hMem = GlobalAlloc(0x0002u, (UIntPtr)raw.Length);
            if (hMem == IntPtr.Zero) return "alloc-failed";
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) { GlobalFree(hMem); return "alloc-lock-failed"; }
            Marshal.Copy(raw, 0, ptr, raw.Length);
            GlobalUnlock(hMem);
        }
        IntPtr owner = CreateTempClipboardOwner();
        if (owner == IntPtr.Zero) {
            if (hMem != IntPtr.Zero) GlobalFree(hMem);
            return "owner-create-failed";
        }
        try {
            for (int attempt = 0; attempt < 10; attempt++) {
                if (OpenClipboard(owner)) {
                    bool committed = false;
                    try {
                        if (hasPreserveSeq && GetClipboardSequenceNumber() == preserveIfSeq) {
                            seqAfter = preserveIfSeq;
                            return "already-intact";
                        }
                        if (requirePreserveOnly) {
                            return "concurrent-modification";
                        }
                        if (!ClipboardMatchesLocked(hasSeq, expectedSeq, hasText, expectedText, hasOwnerPid, expectedOwnerPid, expectedOwnerTitleContains)) {
                            return "concurrent-modification";
                        }
                        if (!EmptyClipboard()) return "empty-failed";
                        if (!clearOnly) {
                            if (SetClipboardData(13, hMem) == IntPtr.Zero) return "set-failed";
                            hMem = IntPtr.Zero; // Owned by Windows once SetClipboardData succeeds.
                        }
                        committed = true;
                    } finally { CloseClipboard(); }
                    if (committed) {
                        if (requireVerifiedSeq) {
                            // Re-open with our unique temp owner HWND (retrying while a read-only listener
                            // holds the clipboard with GetClipboardOwner() still ours). If a read-only listener
                            // holds OpenClipboard past retries while owner remains exclusively ours, sample
                            // seq guarded by owner checks on both sides so we don't discard the user's snapshot.
                            bool opVerified = false;
                            for (int vAttempt = 0; vAttempt < 40; vAttempt++) {
                                if (GetClipboardOwner() != owner) break;
                                if (OpenClipboard(owner)) {
                                    bool readOk = false;
                                    uint lockedSeq = 0;
                                    try {
                                        if (GetClipboardOwner() == owner && ClipboardMatchesExactlyLocked(clearOnly, text)) {
                                            lockedSeq = GetClipboardSequenceNumber();
                                            readOk = true;
                                        }
                                    } finally { CloseClipboard(); }
                                    if (readOk && GetClipboardOwner() == owner && GetClipboardSequenceNumber() == lockedSeq) {
                                        seqAfter = lockedSeq;
                                        opVerified = true;
                                        break;
                                    }
                                    if (GetClipboardOwner() != owner) break;
                                }
                                Thread.Sleep(25);
                            }
                            if (!opVerified && GetClipboardOwner() == owner) {
                                uint s1 = GetClipboardSequenceNumber();
                                IntPtr o1 = GetClipboardOwner();
                                uint s2 = GetClipboardSequenceNumber();
                                IntPtr o2 = GetClipboardOwner();
                                if (o1 == owner && o2 == owner && s1 == s2) {
                                    seqAfter = s1;
                                    opVerified = true;
                                }
                            }
                            if (!opVerified) return "concurrent-modification-after-write";
                            return "";
                        }
                        // CloseClipboard() commits synthesized ANSI/Locale formats and advances GetClipboardSequenceNumber().
                        seqAfter = GetClipboardSequenceNumber();
                        return "";
                    }
                }
                Thread.Sleep(25);
            }
            return "open-failed";
        } finally {
            if (hMem != IntPtr.Zero) GlobalFree(hMem);
            DestroyWindow(owner);
        }
    }
    public static bool ClearClipboard() {
        uint seq;
        return SetClipboardTextChecked("", true, false, 0, false, "", out seq) == "";
    }
    public sealed class ClipEntry {
        public uint Format;
        public byte[] Bytes;
        public bool IsEnhMetaFile;
    }
    public sealed class ClipSnapshot {
        public List<ClipEntry> Entries = new List<ClipEntry>();
        public Bitmap FallbackBitmap;
        public uint SequenceNumber;
    }
    static bool IsUnsupportedNonHGlobalClipboardFormat(uint fmt) {
        // CF_METAFILEPICT (3) is synthesized alongside CF_ENHMETAFILE (14) and validated after enumeration.
        if (fmt == 0x80 || fmt == 0x82 || fmt == 0x83 || fmt == 0x8E) return true;
        return fmt >= 0x0200 && fmt <= 0x03FF;
    }
    public static ClipSnapshot SaveClipboardSnapshot() {
        const ulong maxBytes = 256UL * 1024UL * 1024UL;
        for (int attempt = 0; attempt < 10; attempt++) {
            if (OpenClipboard(IntPtr.Zero)) {
                try {
                    ClipSnapshot snap = new ClipSnapshot();
                    bool sawBitmap = false;
                    bool sawPalette = false;
                    bool sawDib = false;
                    bool sawMetaFilePict = false;
                    bool sawEnhMetaFile = false;
                    uint fmt = 0;
                    while (true) {
                        SetLastError(0);
                        fmt = EnumClipboardFormats(fmt);
                        if (fmt == 0) {
                            if (Marshal.GetLastWin32Error() != 0) return null;
                            break;
                        }
                        if (fmt == 2) { sawBitmap = true; continue; }
                        if (fmt == 9) { sawPalette = true; continue; }
                        if (fmt == 3) { sawMetaFilePict = true; continue; }
                        if (IsUnsupportedNonHGlobalClipboardFormat(fmt)) return null;
                        if (fmt == 14) {
                            IntPtr hemf = GetClipboardData(14);
                            if (hemf == IntPtr.Zero) return null;
                            uint esz = GetEnhMetaFileBits(hemf, 0, null);
                            if (esz == 0 || esz > maxBytes) return null;
                            byte[] ebuf = new byte[esz];
                            if (GetEnhMetaFileBits(hemf, esz, ebuf) != esz) return null;
                            snap.Entries.Add(new ClipEntry { Format = 14, Bytes = ebuf, IsEnhMetaFile = true });
                            sawEnhMetaFile = true;
                            continue;
                        }
                        IntPtr h = GetClipboardData(fmt);
                        if (h == IntPtr.Zero) return null;
                        ulong len = (ulong)GlobalSize(h);
                        if (len == 0 || len > maxBytes) return null;
                        IntPtr ptr = GlobalLock(h);
                        if (ptr == IntPtr.Zero) return null;
                        try {
                            byte[] buf = new byte[(int)len];
                            Marshal.Copy(ptr, buf, 0, (int)len);
                            snap.Entries.Add(new ClipEntry { Format = fmt, Bytes = buf });
                            if (fmt == 8 || fmt == 17) sawDib = true;
                        } finally { GlobalUnlock(h); }
                    }
                    if (sawPalette && !sawDib && !sawBitmap) return null;
                    if (sawMetaFilePict && !sawEnhMetaFile) return null;
                    if (sawBitmap && !sawDib) {
                        IntPtr hb = GetClipboardData(2);
                        if (hb == IntPtr.Zero) return null;
                        try { snap.FallbackBitmap = Image.FromHbitmap(hb); } catch { return null; }
                        if (snap.FallbackBitmap == null) return null;
                    }
                    // Capture sequence number AFTER GetClipboardData finishes any delayed rendering (WM_RENDERFORMAT).
                    snap.SequenceNumber = GetClipboardSequenceNumber();
                    return snap;
                } finally { CloseClipboard(); }
            }
            Thread.Sleep(25);
        }
        return null;
    }
    sealed class PreparedClipHandle {
        public uint Format;
        public IntPtr Handle;
        public int Kind; // 0 = HGLOBAL, 1 = HENHMETAFILE, 2 = HBITMAP
    }
    static void FreePreparedClipHandles(List<PreparedClipHandle> prepared) {
        foreach (PreparedClipHandle p in prepared) {
            if (p.Handle == IntPtr.Zero) continue;
            if (p.Kind == 1) DeleteEnhMetaFile(p.Handle);
            else if (p.Kind == 2) DeleteObject(p.Handle);
            else GlobalFree(p.Handle);
            p.Handle = IntPtr.Zero;
        }
    }
    public static string RestoreClipboardSnapshot(ClipSnapshot snap, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, out uint seqAfter) {
        return RestoreClipboardSnapshot(snap, hasSeq, expectedSeq, hasText, expectedText, false, 0, false, false, 0, "", out seqAfter);
    }
    public static string RestoreClipboardSnapshot(ClipSnapshot snap, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasPreserveSeq, uint preserveIfSeq, out uint seqAfter) {
        return RestoreClipboardSnapshot(snap, hasSeq, expectedSeq, hasText, expectedText, hasPreserveSeq, preserveIfSeq, false, false, 0, "", out seqAfter);
    }
    public static string RestoreClipboardSnapshot(ClipSnapshot snap, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasPreserveSeq, uint preserveIfSeq, bool requirePreserveOnly, bool hasOwnerPid, uint expectedOwnerPid, out uint seqAfter) {
        return RestoreClipboardSnapshot(snap, hasSeq, expectedSeq, hasText, expectedText, hasPreserveSeq, preserveIfSeq, requirePreserveOnly, hasOwnerPid, expectedOwnerPid, "", out seqAfter);
    }
    public static string RestoreClipboardSnapshot(ClipSnapshot snap, bool hasSeq, uint expectedSeq, bool hasText, string expectedText, bool hasPreserveSeq, uint preserveIfSeq, bool requirePreserveOnly, bool hasOwnerPid, uint expectedOwnerPid, string expectedOwnerTitleContains, out uint seqAfter) {
        seqAfter = 0;
        if (snap == null) return "null-snapshot";
        if (requirePreserveOnly && !hasPreserveSeq) return "concurrent-modification";
        List<PreparedClipHandle> prepared = new List<PreparedClipHandle>();
        try {
            // Allocate and populate ALL native clipboard handles BEFORE opening or emptying the clipboard.
            if (snap.Entries.Count == 0 && snap.FallbackBitmap != null) {
                IntPtr hBmp = IntPtr.Zero;
                try { hBmp = snap.FallbackBitmap.GetHbitmap(); } catch { hBmp = IntPtr.Zero; }
                if (hBmp == IntPtr.Zero) return "alloc-bitmap-failed";
                prepared.Add(new PreparedClipHandle { Format = 2, Handle = hBmp, Kind = 2 });
            } else {
                foreach (ClipEntry e in snap.Entries) {
                    if (e.IsEnhMetaFile) {
                        IntPtr hemf = SetEnhMetaFileBits((uint)e.Bytes.Length, e.Bytes);
                        if (hemf == IntPtr.Zero) return "alloc-emf-failed";
                        prepared.Add(new PreparedClipHandle { Format = 14, Handle = hemf, Kind = 1 });
                        continue;
                    }
                    IntPtr hMem = GlobalAlloc(0x0002u, (UIntPtr)e.Bytes.Length);
                    if (hMem == IntPtr.Zero) return "alloc-hglobal-failed";
                    IntPtr ptr = GlobalLock(hMem);
                    if (ptr == IntPtr.Zero) { GlobalFree(hMem); return "alloc-lock-failed"; }
                    Marshal.Copy(e.Bytes, 0, ptr, e.Bytes.Length);
                    GlobalUnlock(hMem);
                    prepared.Add(new PreparedClipHandle { Format = e.Format, Handle = hMem, Kind = 0 });
                }
            }
            IntPtr owner = CreateTempClipboardOwner();
            if (owner == IntPtr.Zero) return "owner-create-failed";
            try {
                for (int attempt = 0; attempt < 10; attempt++) {
                    if (OpenClipboard(owner)) {
                        bool committed = false;
                        try {
                            if (hasPreserveSeq && GetClipboardSequenceNumber() == preserveIfSeq) {
                                seqAfter = preserveIfSeq;
                                if (snap.FallbackBitmap != null) {
                                    snap.FallbackBitmap.Dispose();
                                    snap.FallbackBitmap = null;
                                }
                                return "already-intact";
                            }
                            if (requirePreserveOnly) {
                                return "concurrent-modification";
                            }
                            if (!ClipboardMatchesLocked(hasSeq, expectedSeq, hasText, expectedText, hasOwnerPid, expectedOwnerPid, expectedOwnerTitleContains)) {
                                return "concurrent-modification";
                            }
                            if (!EmptyClipboard()) return "empty-failed";
                            foreach (PreparedClipHandle p in prepared) {
                                if (SetClipboardData(p.Format, p.Handle) == IntPtr.Zero) {
                                    return "set-failed";
                                }
                                p.Handle = IntPtr.Zero; // Ownership transferred to Windows.
                            }
                            committed = true;
                        } finally { CloseClipboard(); }
                        if (committed) {
                            // CloseClipboard() commits synthesized formats and advances GetClipboardSequenceNumber().
                            seqAfter = GetClipboardSequenceNumber();
                            if (snap.FallbackBitmap != null) {
                                snap.FallbackBitmap.Dispose();
                                snap.FallbackBitmap = null;
                            }
                            return "";
                        }
                    }
                    Thread.Sleep(25);
                }
                return "open-failed";
            } finally {
                DestroyWindow(owner);
            }
        } finally {
            FreePreparedClipHandles(prepared);
        }
    }
    public static bool HasHeldModifier() {
        int[] vks = { 0x10, 0xA0, 0xA1, 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0xA5, 0x5B, 0x5C };
        foreach (int vk in vks) {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        }
        return false;
    }
    public static IntPtr FindEditHwnd(IntPtr root) {
        if (root == IntPtr.Zero || !IsWindow(root)) return IntPtr.Zero;
        if (string.Equals(ClassName(root), "Edit", StringComparison.OrdinalIgnoreCase)) return root;
        IntPtr best = IntPtr.Zero;
        long bestArea = -1;
        EnumChildWindows(root, delegate(IntPtr c, IntPtr lp) {
            if (!string.Equals(ClassName(c), "Edit", StringComparison.OrdinalIgnoreCase)) return true;
            RECT r;
            long area = 0;
            if (GetWindowRect(c, out r)) {
                long w = Math.Max(0, r.Right - r.Left);
                long h = Math.Max(0, r.Bottom - r.Top);
                area = w * h;
            }
            if (IsWindowVisible(c) && best == IntPtr.Zero) area += 1;
            if (area > bestArea || best == IntPtr.Zero) { best = c; bestArea = area; }
            return true;
        }, IntPtr.Zero);
        return best;
    }
    static string NormalizeNewlines(string s) {
        if (s == null) return null;
        return s.Replace("\r\n", "\n").Replace("\r", "\n");
    }
    public static WvmEditState ReadEditText(long windowHwnd, int maxChars) {
        IntPtr edit = FindEditHwnd(new IntPtr(windowHwnd));
        if (edit == IntPtr.Zero) return new WvmEditState();
        for (int attempt = 0; attempt < 2; attempt++) {
            WvmEditState state = new WvmEditState();
            IntPtr res1, res2, readRes, selRes;
            if (SendMessageTimeout(edit, 0x000Eu, IntPtr.Zero, IntPtr.Zero, 0x0002u, 1000u, out res1) == IntPtr.Zero) return new WvmEditState();
            int len = res1.ToInt32();
            if (len < 0) return new WvmEditState();
            state.Length = len;
            int selStart = -1, selEnd = -1;
            if (SendMessageTimeout(edit, 0x00B0u, out selStart, out selEnd, 0x0002u, 1000u, out selRes) != IntPtr.Zero) {
                state.SelectionKnown = true;
                state.SelStart = selStart;
                state.SelEnd = selEnd;
                state.HasSelection = (selStart != selEnd);
                state.CaretAtEnd = (!state.HasSelection && selEnd == len);
            }
            if (len > maxChars) {
                state.Ok = true;
                state.Truncated = true;
                state.Text = null;
                return state;
            }
            StringBuilder sb = new StringBuilder(len + 3);
            if (SendMessageTimeout(edit, 0x000Du, (IntPtr)(len + 2), sb, 0x0002u, 1000u, out readRes) == IntPtr.Zero) return new WvmEditState();
            int copied = readRes.ToInt32();
            if (SendMessageTimeout(edit, 0x000Eu, IntPtr.Zero, IntPtr.Zero, 0x0002u, 1000u, out res2) == IntPtr.Zero) return new WvmEditState();
            int len2 = res2.ToInt32();
            if (copied != len || len2 != len || sb.Length != len) continue;
            state.Ok = true;
            state.Truncated = false;
            state.Text = NormalizeNewlines(sb.ToString());
            return state;
        }
        return new WvmEditState();
    }
    public static bool CollapseEditToEnd(long windowHwnd) {
        IntPtr edit = FindEditHwnd(new IntPtr(windowHwnd));
        if (edit == IntPtr.Zero) return false;
        IntPtr res;
        if (SendMessageTimeout(edit, 0x000Eu, IntPtr.Zero, IntPtr.Zero, 0x0002u, 1000u, out res) == IntPtr.Zero) return false;
        int len = res.ToInt32();
        if (len < 0) return false;
        IntPtr setRes;
        if (SendMessageTimeout(edit, 0x00B1u, (IntPtr)len, (IntPtr)len, 0x0002u, 1000u, out setRes) == IntPtr.Zero) return false;
        int selStart = -1, selEnd = -1;
        IntPtr selRes;
        if (SendMessageTimeout(edit, 0x00B0u, out selStart, out selEnd, 0x0002u, 1000u, out selRes) == IntPtr.Zero) return false;
        return selStart == len && selEnd == len;
    }
    public static void Move(int x, int y) {
        int sx = GetSystemMetrics(76), sy = GetSystemMetrics(77), sw = GetSystemMetrics(78), sh = GetSystemMetrics(79);
        int nx = (int)Math.Floor((x - sx) * 65536.0 / sw); if (nx < 0) nx = 0; if (nx > 65535) nx = 65535;
        int ny = (int)Math.Floor((y - sy) * 65536.0 / sh); if (ny < 0) ny = 0; if (ny > 65535) ny = 65535;
        List<INPUT> list = new List<INPUT>();
        list.Add(Mouse(nx, ny, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK));
        Send(list);
    }
    static uint DownFlag(string button) { return button == "right" ? MOUSEEVENTF_RIGHTDOWN : (button == "middle" ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_LEFTDOWN); }
    static uint UpFlag(string button) { return button == "right" ? MOUSEEVENTF_RIGHTUP : (button == "middle" ? MOUSEEVENTF_MIDDLEUP : MOUSEEVENTF_LEFTUP); }
    public static void Click(int x, int y, string button, int count, string hold) {
        Move(x, y); Thread.Sleep(50);
        List<INPUT> pre = new List<INPUT>(), post = new List<INPUT>();
        if (!string.IsNullOrEmpty(hold)) foreach (string k in hold.Split(',')) if (k.Trim().Length > 0) AddModifier(pre, post, k.Trim());
        if (pre.Count > 0) { Send(pre); Thread.Sleep(30); }
        for (int i = 0; i < count; i++) {
            List<INPUT> d = new List<INPUT>(); d.Add(Mouse(0, 0, 0, DownFlag(button))); Send(d);
            Thread.Sleep(40);
            List<INPUT> u = new List<INPUT>(); u.Add(Mouse(0, 0, 0, UpFlag(button))); Send(u);
            if (i + 1 < count) Thread.Sleep(70);
        }
        if (post.Count > 0) Send(post);
    }
    public static void Drag(int[] pts, int steps, int intervalMs, string button) {
        Move(pts[0], pts[1]); Thread.Sleep(80);
        List<INPUT> d = new List<INPUT>(); d.Add(Mouse(0, 0, 0, DownFlag(button))); Send(d);
        Thread.Sleep(80);
        for (int s = 2; s + 1 < pts.Length; s += 2) {
            int x0 = pts[s - 2], y0 = pts[s - 1], x1 = pts[s], y1 = pts[s + 1];
            for (int i = 1; i <= steps; i++) {
                double t = (double)i / steps;
                Move((int)Math.Round(x0 + (x1 - x0) * t), (int)Math.Round(y0 + (y1 - y0) * t));
                if (intervalMs > 0) Thread.Sleep(intervalMs);
            }
        }
        Thread.Sleep(80);
        List<INPUT> u = new List<INPUT>(); u.Add(Mouse(0, 0, 0, UpFlag(button))); Send(u);
    }
    public static void Scroll(int x, int y, int amount, bool horizontal) {
        Move(x, y); Thread.Sleep(60);
        int notches = Math.Abs(amount);
        uint delta = unchecked((uint)(120 * Math.Sign(amount)));
        for (int i = 0; i < notches; i++) {
            List<INPUT> list = new List<INPUT>();
            list.Add(Mouse(0, 0, delta, horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL));
            Send(list);
            if (i + 1 < notches) Thread.Sleep(30);
        }
    }

    static string WindowText(IntPtr h) { StringBuilder sb = new StringBuilder(512); int n = GetWindowText(h, sb, sb.Capacity); return sb.ToString(0, n); }
    static string ClassName(IntPtr h) { StringBuilder sb = new StringBuilder(256); int n = GetClassName(h, sb, sb.Capacity); return sb.ToString(0, n); }
    static string ProcessNameOf(uint pid) {
        try { using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)pid)) { return p.ProcessName; } }
        catch { return "pid" + pid; }
    }
    public static uint PidOf(long hwnd) {
        if (hwnd == 0) return 0u;
        uint pid = 0u;
        if (GetWindowThreadProcessId(new IntPtr(hwnd), out pid) == 0u) return 0u;
        return pid;
    }
    public static WvmWin Describe(long hwnd) {
        uint pid; GetWindowThreadProcessId(new IntPtr(hwnd), out pid);
        return DescribeHandle(new IntPtr(hwnd), pid, ProcessNameOf(pid), WindowText(new IntPtr(hwnd)), GetForegroundWindow());
    }
    static WvmWin DescribeHandle(IntPtr h, uint pid, string pname, string title, IntPtr fg) {
        WvmWin w = new WvmWin();
        DescribeInto(w, h, pid, pname, title, fg);
        return w;
    }
    static void DescribeInto(WvmWin w, IntPtr h, uint pid, string pname, string title, IntPtr fg) {
        w.Hwnd = (long)h; w.Pid = (int)pid; w.Process = pname; w.Title = title; w.Class = ClassName(h);
        RECT r; GetWindowRect(h, out r);
        w.Left = r.Left; w.Top = r.Top; w.Width = r.Right - r.Left; w.Height = r.Bottom - r.Top;
        RECT f; int hr = DwmGetWindowAttribute(h, 9, out f, Marshal.SizeOf(typeof(RECT)));
        if (hr == 0) { w.FrameLeft = f.Left; w.FrameTop = f.Top; w.FrameWidth = f.Right - f.Left; w.FrameHeight = f.Bottom - f.Top; }
        else { w.FrameLeft = r.Left; w.FrameTop = r.Top; w.FrameWidth = w.Width; w.FrameHeight = w.Height; }
        w.Minimized = IsIconic(h); w.Foreground = (h == fg);
        try { w.Dpi = GetDpiForWindow(h); } catch { w.Dpi = 0; }
        uint style = GetWindowLong(h, GWL_STYLE), ex = GetWindowLong(h, GWL_EXSTYLE);
        w.Style = (long)style; w.ExStyle = (long)ex;
        w.Topmost = (ex & 0x00000008u) != 0;      // WS_EX_TOPMOST
        w.NoActivate = (ex & 0x08000000u) != 0;   // WS_EX_NOACTIVATE
        w.ToolWindow = (ex & 0x00000080u) != 0;   // WS_EX_TOOLWINDOW
    }
    public static WvmWin[] Windows(int pid, string title, string process, bool all) {
        List<WvmWin> list = new List<WvmWin>();
        IntPtr fg = GetForegroundWindow();
        EnumWindows(delegate(IntPtr h, IntPtr lp) {
            if (!all && !IsWindowVisible(h)) return true;
            string t = WindowText(h);
            if (!all && t.Length == 0) return true;
            uint wp; GetWindowThreadProcessId(h, out wp);
            if (pid > 0 && wp != (uint)pid) return true;
            string pn = ProcessNameOf(wp);
            if (pid == 0 && !string.IsNullOrEmpty(process) && pn.IndexOf(process, StringComparison.OrdinalIgnoreCase) < 0) return true;
            if (!string.IsNullOrEmpty(title) && t.IndexOf(title, StringComparison.OrdinalIgnoreCase) < 0) return true;
            list.Add(DescribeHandle(h, wp, pn, t, fg));
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }
    // Top-level windows in Win32 z-order. EnumWindows yields the top-most window first, so entry 0 sits above
    // everything else listed and ZIndex is the rank inside the returned array. "all" keeps invisible windows;
    // "process" is an optional case-insensitive substring of the process name, as in Windows().
    public static WvmZWin[] ZOrder(string process, bool all) {
        List<WvmZWin> list = new List<WvmZWin>();
        IntPtr fg = GetForegroundWindow();
        EnumWindows(delegate(IntPtr h, IntPtr lp) {
            if (!all && !IsWindowVisible(h)) return true;
            uint wp; GetWindowThreadProcessId(h, out wp);
            string pn = ProcessNameOf(wp);
            if (!string.IsNullOrEmpty(process) && pn.IndexOf(process, StringComparison.OrdinalIgnoreCase) < 0) return true;
            WvmZWin w = new WvmZWin();
            DescribeInto(w, h, wp, pn, WindowText(h), fg);
            w.ZIndex = list.Count;
            list.Add(w);
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }
    public static WvmWin Foreground() {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        uint pid; GetWindowThreadProcessId(h, out pid);
        return DescribeHandle(h, pid, ProcessNameOf(pid), WindowText(h), h);
    }
    public static string Activate(long hwnd) {
        IntPtr h = new IntPtr(hwnd);
        if (IsIconic(h)) ShowWindow(h, 9);
        if (GetForegroundWindow() == h) return "already";
        Thread.Sleep(60);
        if (GetForegroundWindow() == h) return "already";
        bool ok = SetForegroundWindow(h);
        if (ok && GetForegroundWindow() == h) return "set-foreground-window";
        uint dummy;
        uint me = GetCurrentThreadId();
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out dummy);
        uint targetThread = GetWindowThreadProcessId(h, out dummy);
        AttachThreadInput(me, fgThread, true);
        AttachThreadInput(me, targetThread, true);
        SetForegroundWindow(h); BringWindowToTop(h);
        AttachThreadInput(me, fgThread, false);
        AttachThreadInput(me, targetThread, false);
        Thread.Sleep(80);
        if (GetForegroundWindow() == h) return "attach-thread-input";
        SwitchToThisWindow(h, true);
        Thread.Sleep(80);
        if (GetForegroundWindow() == h) return "switch-to-this-window";
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(h);
        Thread.Sleep(80);
        if (GetForegroundWindow() == h) return "alt-tap";
        return "failed";
    }
    public static WvmWin SetRect(long hwnd, int x, int y, int w, int h) {
        IntPtr hw = new IntPtr(hwnd);
        if (IsIconic(hw)) ShowWindow(hw, 9);
        SetWindowPos(hw, IntPtr.Zero, x, y, w, h, 0x0004 | 0x0010);
        for (int i = 0; i < 10; i++) {
            Thread.Sleep(50);
            WvmWin win = Describe(hwnd);
            if (win.Left == x && win.Top == y && win.Width == w && win.Height == h) return win;
        }
        return Describe(hwnd);
    }
    public static WvmWin Maximize(long hwnd, bool maximize) {
        IntPtr h = new IntPtr(hwnd);
        ShowWindow(h, maximize ? 3 : 9);
        Thread.Sleep(200);
        return Describe(hwnd);
    }
    static WINDOWPLACEMENT ReadPlacement(IntPtr h) {
        WINDOWPLACEMENT p = new WINDOWPLACEMENT();
        p.length = Marshal.SizeOf(typeof(WINDOWPLACEMENT));
        if (!GetWindowPlacement(h, ref p)) throw new Exception("GetWindowPlacement failed: " + Marshal.GetLastWin32Error());
        return p;
    }
    static WvmPlacement ToPlacement(WINDOWPLACEMENT p) {
        return new WvmPlacement {
            Flags = p.flags, ShowCmd = p.showCmd,
            MinX = p.ptMinPosition.X, MinY = p.ptMinPosition.Y, MaxX = p.ptMaxPosition.X, MaxY = p.ptMaxPosition.Y,
            Left = p.rcNormalPosition.Left, Top = p.rcNormalPosition.Top, Right = p.rcNormalPosition.Right, Bottom = p.rcNormalPosition.Bottom,
        };
    }
    public static WvmPlacement GetPlacement(long hwnd) { return ToPlacement(ReadPlacement(new IntPtr(hwnd))); }
    // showCmd is restricted to SW_SHOWNORMAL(1) / SW_SHOWMINIMIZED(2) / SW_SHOWMAXIMIZED(3): a bare SetWindowPlacement
    // never activates the window, so restoring a borrowed window can never steal the foreground.
    public static WvmPlacement SetPlacement(long hwnd, int flags, int showCmd, int minX, int minY, int maxX, int maxY, int left, int top, int right, int bottom) {
        if (showCmd < 1 || showCmd > 3) throw new Exception("setplacement: showCmd must be 1 (normal), 2 (minimized) or 3 (maximized), got " + showCmd);
        WINDOWPLACEMENT p = new WINDOWPLACEMENT();
        p.length = Marshal.SizeOf(typeof(WINDOWPLACEMENT));
        p.flags = flags; p.showCmd = showCmd;
        p.ptMinPosition = new POINT { X = minX, Y = minY }; p.ptMaxPosition = new POINT { X = maxX, Y = maxY };
        p.rcNormalPosition = new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        if (!SetWindowPlacement(new IntPtr(hwnd), ref p)) throw new Exception("SetWindowPlacement failed: " + Marshal.GetLastWin32Error());
        Thread.Sleep(250);
        return GetPlacement(hwnd);
    }
    public static bool Close(long hwnd) { return PostMessage(new IntPtr(hwnd), 0x0010, IntPtr.Zero, IntPtr.Zero); }
    public static byte[] CaptureWindow(long hwnd) {
        IntPtr h = new IntPtr(hwnd);
        if (IsIconic(h)) ShowWindow(h, 9);
        Thread.Sleep(150);
        RECT r; GetWindowRect(h, out r);
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0) throw new Exception("window has an empty rectangle");
        using (Bitmap bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                IntPtr dc = g.GetHdc();
                bool ok = PrintWindow(h, dc, 2);
                int err = Marshal.GetLastWin32Error();
                g.ReleaseHdc(dc);
                if (!ok) throw new Exception("PrintWindow failed, win32 error " + err);
            }
            using (MemoryStream ms = new MemoryStream()) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
        }
    }
}
'@

# ----------------------------------------------------------------------------- desktop commands (serve)

$DesktopCommands = @{}

$DesktopCommands['ping'] = { param($req)
    New-Ok ([ordered]@{ role = 'desktop'; pid = $PID; session = (Get-Process -Id $PID).SessionId; user = "$env:USERDOMAIN\$env:USERNAME"; uptimeSec = [math]::Round(((Get-Date) - $script:StartedAt).TotalSeconds); cursor = [WvmNative]::Cursor(); dpiAwareness = [WvmNative]::DpiAwareness(); screen = [WvmNative]::ScreenSize() })
}

$DesktopCommands['info'] = { param($req)
    $screens = @([System.Windows.Forms.Screen]::AllScreens | ForEach-Object { [ordered]@{ device = $_.DeviceName; primary = $_.Primary; x = $_.Bounds.X; y = $_.Bounds.Y; width = $_.Bounds.Width; height = $_.Bounds.Height; workWidth = $_.WorkingArea.Width; workHeight = $_.WorkingArea.Height } })
    $fg = [WvmNative]::Foreground()
    New-Ok ([ordered]@{
        pid = $PID; session = (Get-Process -Id $PID).SessionId; user = "$env:USERDOMAIN\$env:USERNAME"
        dpiAwareness = [WvmNative]::DpiAwareness()
        cursor = [WvmNative]::Cursor()
        virtualScreen = [WvmNative]::ScreenSize()
        screens = $screens
        foreground = $fg
        station = [WvmNative]::Station()
        idleExitMinutes = $IdleMinutes
    })
}

# Diagnostics: run a PowerShell snippet inside the desktop agent and return its text output.
$DesktopCommands['eval'] = { param($req)
    $script:text = [string](Arg $req 'script' '')
    $result = $null
    $failed = $null
    $ErrorActionPreference = 'Continue'
    try { $result = Invoke-Expression $script:text 2>&1 | Out-String -Width 400 } catch { $failed = $_ | Out-String }
    New-Ok ([ordered]@{ text = [string]$result; error = $failed })
}

$LaunchOpsJson = Join-Path $Root 'launch-ops.json'
$script:LaunchOpsFallback = [ordered]@{}

function Read-LaunchOpsStore {
    $store = [ordered]@{}
    if (-not (Test-Path -LiteralPath $LaunchOpsJson)) { return $store }
    $raw = [IO.File]::ReadAllText($LaunchOpsJson, [System.Text.UTF8Encoding]::new($false))
    if ($raw) {
        $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
        if ($null -ne $parsed) {
            foreach ($prop in $parsed.PSObject.Properties) {
                $val = $prop.Value
                if ($null -ne $val) {
                    $store[[string]$prop.Name] = [ordered]@{
                        pid = [int]$val.pid
                        path = [string]$val.path
                        startUtc = [string]$val.startUtc
                    }
                }
            }
        }
    }
    return $store
}

function Save-LaunchOpRecord([string]$opId, [int]$pidVal, [string]$exePath, [string]$startUtc) {
    if (-not $opId) { return }
    $store = Read-LaunchOpsStore
    if ($store.Contains($opId)) { $store.Remove($opId) }
    $store[$opId] = [ordered]@{ pid = $pidVal; path = $exePath; startUtc = $startUtc }
    while ($store.Count -gt 64) {
        $firstKey = $null
        foreach ($k in $store.Keys) { $firstKey = $k; break }
        if ($null -eq $firstKey) { break }
        $store.Remove($firstKey)
    }
    $tmp = $LaunchOpsJson + '.tmp.' + $PID
    try {
        $json = $store | ConvertTo-Json -Depth 4 -Compress
        [IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
        if (Test-Path -LiteralPath $LaunchOpsJson) {
            [IO.File]::Replace($tmp, $LaunchOpsJson, [NullString]::Value, $true)
        } else {
            [IO.File]::Move($tmp, $LaunchOpsJson)
        }
    } finally {
        if (Test-Path -LiteralPath $tmp) {
            Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue
        }
    }
}

$DesktopCommands['launch'] = { param($req)
    $action = [string](Arg $req 'action' '')
    if ($action -eq 'queryOp') {
        $qOpId = [string](Arg $req 'opId' '')
        $store = $null
        $readErr = $null
        try { $store = Read-LaunchOpsStore } catch { $readErr = $_ }
        if ($qOpId -and $store -and $store.Contains($qOpId)) {
            $meta = $store[$qOpId]
            return (New-Ok ([ordered]@{ found = $true; pid = [int]$meta.pid; path = [string]$meta.path; processStartUtc = [string]$meta.startUtc }))
        }
        if ($qOpId -and $script:LaunchOpsFallback.ContainsKey($qOpId)) {
            $meta = $script:LaunchOpsFallback[$qOpId]
            return (New-Ok ([ordered]@{ found = $true; pid = [int]$meta.pid; path = [string]$meta.path; processStartUtc = [string]$meta.startUtc }))
        }
        if ($null -ne $readErr) { throw $readErr }
        return (New-Ok ([ordered]@{ found = $false }))
    }
    $exe = [string](Arg $req 'exe' $null)
    if (-not $exe) { throw 'exe is required' }
    if (-not (Test-Path -LiteralPath $exe)) { throw "exe not found: $exe" }
    $appArgs = @(Arg $req 'args' @() | ForEach-Object { [string]$_ })
    $cwd = Arg $req 'cwd' $null
    $quoted = ($appArgs | ForEach-Object { Quote-Arg $_ }) -join ' '
    if ([bool](Arg $req 'capture' $false)) {
        $log = Join-Path $Root ('app-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
        $cmdLine = '/c ""' + $exe + '" ' + $quoted + ' > "' + $log + '" 2>&1"'
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $env:ComSpec
        $psi.Arguments = $cmdLine
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        if ($cwd) { $psi.WorkingDirectory = [string]$cwd }
        $p = [System.Diagnostics.Process]::Start($psi)
        return (New-Ok ([ordered]@{ pid = $p.Id; wrapper = 'cmd'; captureLog = $log; exe = $exe }))
    }
    $waitVisible = [bool](Arg $req 'waitVisible' $false)
    # waitTitle: the stopwatch is read only once a visible window with THIS title exists (exact when waitTitleExact).
    # Without it any titled window of the process counts, and a helper/popup window would stop the clock early.
    $waitTitle = [string](Arg $req 'waitTitle' '')
    $waitTitleExact = [bool](Arg $req 'waitTitleExact' $false)
    $timeoutSec = [double](Arg $req 'timeoutSec' 40)
    $intervalMs = [math]::Max(1, [int](Arg $req 'intervalMs' 100))
    $launchOpId = [string](Arg $req 'opId' '')
    if ($launchOpId) { $null = Read-LaunchOpsStore }
    $startParams = @{ FilePath = $exe; PassThru = $true }
    if ($quoted) { $startParams.ArgumentList = $quoted }
    if ($cwd) { $startParams.WorkingDirectory = [string]$cwd }
    # With waitVisible the one guest-side stopwatch covers the whole launch: it starts before the
    # process exists and is read when its first window is visible, so no host round trip is measured.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process @startParams
    $procStartUtc = ''
    try { $procStartUtc = $proc.StartTime.ToUniversalTime().ToString('o') } catch { }
    if (-not $procStartUtc) {
        Ensure-ProcHelper
        try {
            $lh = [WvmProc]::OpenValidated($proc.Id, '', '', [ref]$procStartUtc)
            if ($lh -ne [IntPtr]::Zero) { [WvmProc]::Close($lh) }
        } catch { }
    }
    if ($launchOpId) {
        try {
            Save-LaunchOpRecord $launchOpId ([int]$proc.Id) $exe $procStartUtc
        } catch {
            $persistErr = $_.Exception.Message
            $killedOnErr = $false
            try {
                if ($proc.HasExited) {
                    $killedOnErr = $true
                } else {
                    try { $proc.Kill() } catch { }
                    if ($proc.WaitForExit(3000) -or $proc.HasExited) {
                        $killedOnErr = $true
                    }
                }
            } catch { }
            if (-not $killedOnErr) {
                $leaf = $(if ($exe) { [IO.Path]::GetFileName($exe) } else { '' })
                if ($procStartUtc -and -not [string]::IsNullOrWhiteSpace($leaf)) {
                    try {
                        Ensure-ProcHelper
                        $dummyStart = ''
                        $kh = [WvmProc]::OpenValidated([int]$proc.Id, $leaf, $procStartUtc, [ref]$dummyStart)
                        if ($kh -ne [IntPtr]::Zero) {
                            try {
                                $killedOnErr = [WvmProc]::TerminateHandle($kh)
                                if ($killedOnErr) {
                                    $waitDead = (Get-Date).AddSeconds(3)
                                    while ([WvmProc]::IsStillValid($kh, $dummyStart) -and (Get-Date) -lt $waitDead) {
                                        Start-Sleep -Milliseconds 100
                                    }
                                    if ([WvmProc]::IsStillValid($kh, $dummyStart)) { $killedOnErr = $false }
                                }
                            } finally { [WvmProc]::Close($kh) }
                        } else {
                            try { if ($proc.HasExited) { $killedOnErr = $true } } catch { }
                        }
                    } catch { }
                }
            }
            if (-not $killedOnErr) {
                while ($script:LaunchOpsFallback.Count -ge 64) {
                    $oldest = $null
                    foreach ($k in $script:LaunchOpsFallback.Keys) { $oldest = $k; break }
                    if ($null -eq $oldest) { break }
                    $script:LaunchOpsFallback.Remove($oldest)
                }
                $script:LaunchOpsFallback[$launchOpId] = @{ pid = [int]$proc.Id; path = $exe; startUtc = $procStartUtc }
            }
            throw ("Failed persisting launch op '" + $launchOpId + "' for PID " + $proc.Id + " (terminated=" + $killedOnErr + "): " + $persistErr)
        }
    }
    if (-not $waitVisible) { return (New-Ok ([ordered]@{ pid = $proc.Id; exe = $exe; processStartUtc = $procStartUtc; args = $appArgs })) }
    # Waits for the first visible top-level window of the new process. One that exits before it shows
    # a window has nothing of its own left to wait for: its window would belong to another process
    # of the same name (a single-instance app hands over and exits), so that name is checked once.
    $procName = [IO.Path]::GetFileNameWithoutExtension($exe)
    while ($true) {
        $exited = $proc.HasExited
        $wins = @(if ($exited) { [WvmNative]::Windows(0, '', $procName, $false) } else { [WvmNative]::Windows($proc.Id, '', '', $false) })
        if ($waitTitle) {
            $wins = @($wins | Where-Object { $wt = [string]$_.Title; if ($waitTitleExact) { $wt -ceq $waitTitle } else { $wt.IndexOf($waitTitle, [StringComparison]::OrdinalIgnoreCase) -ge 0 } })
        }
        $result = [ordered]@{ pid = $proc.Id; exe = $exe; processStartUtc = $procStartUtc; args = $appArgs; waitVisible = $true; waitTitle = $waitTitle; timedOut = $false; elapsedMs = $clock.ElapsedMilliseconds; window = $null; exited = $exited }
        if ($wins.Count -gt 0) { $result['window'] = $wins[0]; return (New-Ok $result) }
        if ($exited) { return (New-Ok $result) }
        if ($clock.Elapsed.TotalSeconds -ge $timeoutSec) { $result['timedOut'] = $true; return (New-Ok $result) }
        Start-Sleep -Milliseconds $intervalMs
    }
}

$DesktopCommands['shot'] = { param($req)
    $hwnd = Arg $req 'hwnd' $null
    if (-not $hwnd -and ((Arg $req 'pid' $null) -or (Arg $req 'title' $null))) { $hwnd = Resolve-DesktopWindow $req }
    $marks = @(Arg $req 'marks' @())
    $bitmap = $null
    $source = $null
    $composed = $false
    $originX = 0; $originY = 0
    try {
        if ($hwnd) {
            [byte[]]$bytes = [WvmNative]::CaptureWindow([long]$hwnd)
            $win = [WvmNative]::Describe([long]$hwnd)
            $originX = $win.Left; $originY = $win.Top
            if ($marks.Count -gt 0) {
                # GDI+ needs the stream to stay open for the lifetime of the bitmap
                $source = New-Object System.IO.MemoryStream -ArgumentList (,$bytes)
                try { $bitmap = New-Object System.Drawing.Bitmap -ArgumentList $source } catch { $source.Dispose(); throw }
            }
        } else {
            $vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
            $x = [int](Arg $req 'x' $vs.X); $y = [int](Arg $req 'y' $vs.Y)
            $w = [int](Arg $req 'width' $vs.Width); $h = [int](Arg $req 'height' $vs.Height)
            if ($w -le 0 -or $h -le 0) { throw 'empty capture region' }
            # GDI BitBlt first; in Hyper-V enhanced sessions it fails, so compose the screen from windows instead
            $composed = $false
            try {
                [byte[]]$bytes = [WvmNative]::CaptureScreen($x, $y, $w, $h)
            } catch {
                $rendered = 0; $skipped = 0
                $processFilter = [string](Arg $req 'process' '')
                try {
                    [byte[]]$bytes = [WvmNative]::CaptureDesktop($x, $y, $w, $h, 0, $processFilter, [ref]$rendered, [ref]$skipped)
                    $composed = $true
                } catch {
                    $bitmap = New-Object System.Drawing.Bitmap $w, $h
                    $g = [System.Drawing.Graphics]::FromImage($bitmap)
                    try { $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size $w, $h)) } finally { $g.Dispose() }
                }
            }
            $originX = $x; $originY = $y
        }
        if ($marks.Count -gt 0 -and -not $bitmap -and $bytes) {
            $source = New-Object System.IO.MemoryStream -ArgumentList (,$bytes)
            try { $bitmap = New-Object System.Drawing.Bitmap -ArgumentList $source } catch { $source.Dispose(); throw }
        }
        if ($marks.Count -gt 0 -and $bitmap) {
            $g = [System.Drawing.Graphics]::FromImage($bitmap)
            $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::Red), 2
            try {
                for ($i = 0; $i + 1 -lt $marks.Count; $i += 2) {
                    $mx = [int]$marks[$i] - $originX; $my = [int]$marks[$i + 1] - $originY
                    $g.DrawEllipse($pen, $mx - 12, $my - 12, 24, 24)
                }
            } finally { $pen.Dispose(); $g.Dispose() }
        }
        if ($bitmap) {
            $out = New-Object System.IO.MemoryStream
            $bitmap.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
            [byte[]]$bytes = $out.ToArray()
        }
        $width = ([int]$bytes[16] -shl 24) -bor ([int]$bytes[17] -shl 16) -bor ([int]$bytes[18] -shl 8) -bor [int]$bytes[19]
        $height = ([int]$bytes[20] -shl 24) -bor ([int]$bytes[21] -shl 16) -bor ([int]$bytes[22] -shl 8) -bor [int]$bytes[23]
        New-Ok ([ordered]@{ png = [Convert]::ToBase64String($bytes); width = $width; height = $height; x = $originX; y = $originY; composed = $composed })
    } finally {
        if ($bitmap) { $bitmap.Dispose() }
        if ($source) { $source.Dispose() }
    }
}

# Input mode. A desktop whose session has no attached display (Hyper-V enhanced session minimized or
# hidden) rejects SendInput/SetCursorPos with access denied; window messages are posted instead.
function Get-InputMode { return [WvmNative]::InputMode() }

function Get-ButtonIndex($button) {
    if ($button -eq 'right') { return 1 }
    if ($button -eq 'middle') { return 2 }
    return 0
}

function Get-KeyTarget($req) {
    if ((Arg $req 'hwnd' $null) -or (Arg $req 'pid' $null) -or (Arg $req 'title' $null)) { return (Resolve-DesktopWindow $req) }
    $fg = [WvmNative]::Foreground()
    if ($null -ne $fg -and [long]$fg.Hwnd -gt 0 -and [WvmNative]::IsWindow([IntPtr]([long]$fg.Hwnd))) { return [long]$fg.Hwnd }
    $top = [WvmNative]::TopTarget(0)
    if ($top -eq 0) { throw 'no window can receive keys (no visible, non-elevated window on this desktop)' }
    return [long]$top
}

function Get-PostWindow($req, $x, $y) {
    $hwnd = Arg $req 'hwnd' $null
    if ($hwnd) { return [long]$hwnd }
    $p = New-Object WvmNative+POINT
    $p.X = [int]$x; $p.Y = [int]$y
    $h = [WvmNative]::WindowFromPoint($p)
    if ($h -eq [IntPtr]::Zero) { throw "no window at ($x,$y)" }
    return [long]$h
}

function Normalize-EditorText([string]$s) {
    if ($null -eq $s) { return $null }
    return $s.Replace("`r`n", "`n").Replace("`r", "`n")
}

function Get-EditorUiaElement([long]$hwnd) {
    if ($hwnd -le 0) { return $null }
    Ensure-UiaLoaded
    try {
        $rootEl = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)
        if ($null -eq $rootEl) { return $null }
        $docCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Document)
        $editCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
        $orCond = New-Object System.Windows.Automation.OrCondition($docCond, $editCond)
        $found = $rootEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, $orCond)
        $best = $null; $bestArea = -1
        for ($i = 0; $i -lt $found.Count; $i++) {
            $el = $found.Item($i)
            try {
                $r = $el.Current.BoundingRectangle
                $area = 0
                if (-not [double]::IsNaN($r.Width) -and -not [double]::IsInfinity($r.Width) -and $r.Width -gt 0 -and $r.Height -gt 0) {
                    $area = $r.Width * $r.Height
                }
                if ($null -eq $best -or $area -gt $bestArea) { $best = $el; $bestArea = $area }
            } catch { }
        }
        return $best
    } catch { return $null }
}

function Get-EditorTextState([long]$hwnd, [int]$maxChars) {
    $el = Get-EditorUiaElement $hwnd
    if ($null -ne $el) {
        $txtp = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$txtp)) {
            try {
                $raw = [string]$txtp.DocumentRange.GetText($maxChars + 2)
                if ($raw.Length -gt $maxChars) {
                    return [ordered]@{ ok = $true; text = $null; truncated = $true; hasSelection = $null; caretAtEnd = $null; source = 'uia-textpattern' }
                }
                $hasSel = $null; $caretEnd = $null
                try {
                    $sel = @($txtp.GetSelection())
                    if ($sel.Length -eq 1) {
                        $sEnd = [System.Windows.Automation.Text.TextPatternRangeEndpoint]::End
                        $sStart = [System.Windows.Automation.Text.TextPatternRangeEndpoint]::Start
                        $isCollapsed = ($sel[0].CompareEndpoints($sStart, $sel[0], $sEnd) -eq 0)
                        $atEnd = ($sel[0].CompareEndpoints($sEnd, $txtp.DocumentRange, $sEnd) -eq 0)
                        $hasSel = (-not $isCollapsed)
                        $caretEnd = ($isCollapsed -and $atEnd)
                    } elseif ($sel.Length -gt 1) {
                        $hasSel = $true; $caretEnd = $false
                    }
                } catch { }
                return [ordered]@{ ok = $true; text = (Normalize-EditorText $raw); truncated = $false; hasSelection = $hasSel; caretAtEnd = $caretEnd; source = 'uia-textpattern' }
            } catch { }
        }
        $vp = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) {
            try {
                $rawVal = [string]$vp.Current.Value
                if ($rawVal.Length -gt $maxChars) {
                    return [ordered]@{ ok = $true; text = $null; truncated = $true; hasSelection = $null; caretAtEnd = $null; source = 'uia-valuepattern' }
                }
                $winState = [WvmNative]::ReadEditText($hwnd, $maxChars)
                return [ordered]@{
                    ok = $true
                    text = (Normalize-EditorText $rawVal)
                    truncated = $false
                    hasSelection = $(if ($winState.Ok -and $winState.SelectionKnown) { [bool]$winState.HasSelection } else { $null })
                    caretAtEnd = $(if ($winState.Ok -and $winState.SelectionKnown) { [bool]$winState.CaretAtEnd } else { $null })
                    source = 'uia-valuepattern'
                }
            } catch { }
        }
    }
    $w = [WvmNative]::ReadEditText($hwnd, $maxChars)
    if ($w.Ok) {
        return [ordered]@{
            ok = $true
            text = $w.Text
            truncated = [bool]$w.Truncated
            hasSelection = $(if ($w.SelectionKnown) { [bool]$w.HasSelection } else { $null })
            caretAtEnd = $(if ($w.SelectionKnown) { [bool]$w.CaretAtEnd } else { $null })
            source = 'win32-edit'
        }
    }
    return [ordered]@{ ok = $false; text = $null; truncated = $false; hasSelection = $null; caretAtEnd = $null; source = 'none' }
}

function Get-EditorIdentity([long]$hwnd) {
    $editHwnd = [long][WvmNative]::FindEditHwnd([IntPtr]$hwnd)
    $rtId = ''
    $el = Get-EditorUiaElement $hwnd
    if ($null -ne $el) {
        try {
            $elHwnd = [long]$el.Current.NativeWindowHandle
            if ($editHwnd -eq 0 -and $elHwnd -gt 0) { $editHwnd = $elHwnd }
            $rt = $el.GetRuntimeId()
            if ($null -ne $rt -and $rt.Length -gt 0) { $rtId = ($rt -join '.') }
        } catch { }
    }
    $key = if ($rtId -ne '' -or $editHwnd -gt 0) { "$editHwnd|$rtId" } else { '' }
    return [ordered]@{ editHwnd = $editHwnd; runtimeId = $rtId; key = $key }
}

function Test-PostStepGuard([long]$target, $reqFgHwnd, $reqTitleSub, [string]$expectedIdentityKey, [bool]$requireNoSelection = $false, [int]$cap = 4096) {
    if (-not [WvmNative]::IsWindow([IntPtr]$target)) {
        return [ordered]@{ ok = $false; reason = 'window-gone' }
    }
    if ($null -ne $reqFgHwnd -or ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '')) {
        if (-not (Test-FgTitle ([WvmNative]::Foreground()) $reqFgHwnd $reqTitleSub)) {
            return [ordered]@{ ok = $false; reason = 'foreground-mismatch' }
        }
    }
    if ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '') {
        $d = [WvmNative]::Describe($target)
        $t = [string]$d.Title
        if ($t.IndexOf([string]$reqTitleSub, [System.StringComparison]::Ordinal) -lt 0) {
            return [ordered]@{ ok = $false; reason = 'title-mismatch' }
        }
    }
    if ($expectedIdentityKey -ne '') {
        $curId = Get-EditorIdentity $target
        if ($curId.key -cne $expectedIdentityKey) {
            return [ordered]@{ ok = $false; reason = 'editor-instance-changed' }
        }
    }
    if ($requireNoSelection) {
        $stStep = Get-EditorTextState $target $cap
        if (-not $stStep.ok -or $stStep.truncated) {
            return [ordered]@{ ok = $false; reason = 'editor-text-unreadable' }
        }
        if ($stStep.hasSelection -ne $false) {
            return [ordered]@{ ok = $false; reason = 'selection-unverified-post' }
        }
    }
    return [ordered]@{ ok = $true }
}

function Collapse-EditorToEnd([long]$hwnd) {
    $el = Get-EditorUiaElement $hwnd
    if ($null -ne $el) {
        $txtp = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$txtp)) {
            try {
                $sStart = [System.Windows.Automation.Text.TextPatternRangeEndpoint]::Start
                $sEnd = [System.Windows.Automation.Text.TextPatternRangeEndpoint]::End
                $endRange = $txtp.DocumentRange.Clone()
                $endRange.MoveEndpointByRange($sStart, $txtp.DocumentRange, $sEnd)
                $endRange.Select()
                $st = Get-EditorTextState $hwnd 4096
                if ($st.ok -and $st.hasSelection -eq $false -and $st.caretAtEnd -eq $true) { return $true }
            } catch { }
        }
    }
    return [WvmNative]::CollapseEditToEnd($hwnd)
}

function Test-FgTitle($fgNow, $reqFgHwnd, $reqTitleSub) {
    $fgOk = ($null -ne $fgNow)
    if ($fgOk -and $null -ne $reqFgHwnd -and [long]$fgNow.Hwnd -ne [long]$reqFgHwnd) { $fgOk = $false }
    if ($fgOk -and $null -ne $reqTitleSub -and [string]$reqTitleSub -ne '') {
        $fgTitle = [string]$fgNow.Title
        if ($fgTitle.IndexOf([string]$reqTitleSub, [System.StringComparison]::Ordinal) -lt 0) { $fgOk = $false }
    }
    return $fgOk
}

function Get-StringListArg($req, [string]$name) {
    $raw = Arg $req $name $null
    if ($null -eq $raw) { return @() }
    if ($raw -is [string]) {
        if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
        return @($raw)
    }
    return @($raw | Where-Object { $null -ne $_ -and [string]$_ -ne '' } | ForEach-Object { [string]$_ })
}

function Get-LongListArg($req, [string]$name) {
    $raw = Arg $req $name $null
    if ($null -eq $raw) { return @() }
    if ($raw -is [System.Array]) {
        return @($raw | Where-Object { $null -ne $_ } | ForEach-Object { [long]$_ })
    }
    return @([long]$raw)
}

function Test-PointTargetGuard($req, [int]$x, [int]$y) {
    $reqHwnd = Arg $req 'requireHitHwnd' $null
    $reqHwnds = Get-LongListArg $req 'requireHitHwnds'
    $reqPid = Arg $req 'requireHitPid' $null
    $reqProc = Arg $req 'requireHitProcess' $null
    $reqClasses = Get-StringListArg $req 'requireHitClasses'
    $reqBounds = Arg $req 'requireHitBounds' $null
    $hasGuard = ($null -ne $reqHwnd) -or ($reqHwnds.Count -gt 0) -or ($null -ne $reqPid) -or
        ($null -ne $reqProc -and [string]$reqProc -ne '') -or ($reqClasses.Count -gt 0) -or ($null -ne $reqBounds)
    if (-not $hasGuard) {
        return [ordered]@{ refused = $false; checked = $false; expectedTarget = $null; actualHit = $null }
    }
    $expected = [ordered]@{}
    if ($null -ne $reqHwnd) { $expected['hwnd'] = [long]$reqHwnd }
    if ($reqHwnds.Count -gt 0) { $expected['hwnds'] = $reqHwnds }
    if ($null -ne $reqPid) { $expected['pid'] = [int]$reqPid }
    if ($null -ne $reqProc -and [string]$reqProc -ne '') { $expected['process'] = [string]$reqProc }
    if ($reqClasses.Count -gt 0) { $expected['classes'] = $reqClasses }
    if ($null -ne $reqBounds) { $expected['bounds'] = $reqBounds }

    $rootHit = [WvmNative]::HitWindow($x, $y, $true)
    $directHit = [WvmNative]::HitWindow($x, $y, $false)
    $actual = [ordered]@{ point = [ordered]@{ x = $x; y = $y }; root = $rootHit; direct = $directHit }

    if ($null -ne $reqBounds) {
        $bx = [int]$reqBounds.x; $by = [int]$reqBounds.y
        $bw = [int]$reqBounds.width; $bh = [int]$reqBounds.height
        if ($bw -le 0 -or $bh -le 0 -or $x -lt $bx -or $x -ge ($bx + $bw) -or $y -lt $by -or $y -ge ($by + $bh)) {
            return [ordered]@{
                refused = $true; checked = $true; reason = 'hit-bounds-mismatch'
                warning = "click point ($x,$y) lies outside required bounds ($bx,$by,${bw}x${bh})"
                expectedTarget = $expected; actualHit = $actual
            }
        }
    }
    if ($null -eq $rootHit) {
        return [ordered]@{
            refused = $true; checked = $true; reason = 'hit-window-missing'
            warning = "WindowFromPoint($x,$y) returned no window"
            expectedTarget = $expected; actualHit = $actual
        }
    }
    if ($null -ne $reqHwnd -and [long]$rootHit.Hwnd -ne [long]$reqHwnd) {
        return [ordered]@{
            refused = $true; checked = $true; reason = 'hit-hwnd-mismatch'
            warning = "point ($x,$y) hit hwnd $($rootHit.Hwnd) instead of expected $([long]$reqHwnd)"
            expectedTarget = $expected; actualHit = $actual
        }
    }
    if ($reqHwnds.Count -gt 0 -and -not ($reqHwnds -contains [long]$rootHit.Hwnd)) {
        return [ordered]@{
            refused = $true; checked = $true; reason = 'hit-hwnd-mismatch'
            warning = "point ($x,$y) hit hwnd $($rootHit.Hwnd), not in expected set"
            expectedTarget = $expected; actualHit = $actual
        }
    }
    if ($null -ne $reqPid -and [int]$rootHit.Pid -ne [int]$reqPid) {
        return [ordered]@{
            refused = $true; checked = $true; reason = 'hit-pid-mismatch'
            warning = "point ($x,$y) hit pid $($rootHit.Pid) ($($rootHit.Process)) instead of expected pid $([int]$reqPid)"
            expectedTarget = $expected; actualHit = $actual
        }
    }
    if ($null -ne $reqProc -and [string]$reqProc -ne '' -and -not [string]::Equals([string]$rootHit.Process, [string]$reqProc, [System.StringComparison]::OrdinalIgnoreCase)) {
        return [ordered]@{
            refused = $true; checked = $true; reason = 'hit-process-mismatch'
            warning = "point ($x,$y) hit process '$($rootHit.Process)' instead of expected '$([string]$reqProc)'"
            expectedTarget = $expected; actualHit = $actual
        }
    }
    if ($reqClasses.Count -gt 0) {
        $matchedClass = $false
        foreach ($cls in $reqClasses) {
            if ([string]::Equals([string]$rootHit.Class, $cls, [System.StringComparison]::OrdinalIgnoreCase)) {
                $matchedClass = $true; break
            }
        }
        if (-not $matchedClass) {
            return [ordered]@{
                refused = $true; checked = $true; reason = 'hit-class-mismatch'
                warning = "point ($x,$y) hit class '$($rootHit.Class)' instead of expected ($($reqClasses -join ', '))"
                expectedTarget = $expected; actualHit = $actual
            }
        }
    }
    return [ordered]@{ refused = $false; checked = $true; expectedTarget = $expected; actualHit = $actual }
}

function Test-InputGuard($req, $mode) {
    $requireSendInput = [bool](Arg $req 'requireSendInput' $false)
    if ($requireSendInput -and $mode -ne 'sendinput') {
        $fgCur = [WvmNative]::Foreground()
        return [ordered]@{
            refused = $true
            reason = 'not-sendinput'
            warning = "requireSendInput refused dispatch because input mode is '$mode'"
            expectedTarget = [ordered]@{ mode = 'sendinput' }
            actualHit = [ordered]@{ mode = $mode; foreground = $fgCur }
            foreground = $fgCur
            editorTextVerified = $false
        }
    }
    $reqFgHwnd = Arg $req 'requireForegroundHwnd' $null
    $reqFgPid = Arg $req 'requireForegroundPid' $null
    $reqFgProc = Arg $req 'requireForegroundProcess' $null
    $reqFgClasses = Get-StringListArg $req 'requireForegroundClasses'
    $reqTitleSub = Arg $req 'requireTitleContains' $null
    $reqMenuPid = Arg $req 'requireMenuPid' $null
    $reqMenuProc = Arg $req 'requireMenuProcess' $null
    $argHwnd = Arg $req 'hwnd' $null
    if ($null -ne $reqFgHwnd -and $null -ne $argHwnd -and [long]$argHwnd -ne [long]$reqFgHwnd) {
        $fgCur = [WvmNative]::Foreground()
        return [ordered]@{
            refused = $true
            reason = 'target-hwnd-mismatch'
            warning = 'hwnd argument disagrees with requireForegroundHwnd'
            expectedTarget = [ordered]@{ foregroundHwnd = [long]$reqFgHwnd }
            actualHit = [ordered]@{ argHwnd = [long]$argHwnd; foreground = $fgCur }
            foreground = $fgCur
            editorTextVerified = $false
        }
    }
    $hasFgCheck = ($null -ne $reqFgHwnd) -or ($null -ne $reqFgPid) -or
        ($null -ne $reqFgProc -and [string]$reqFgProc -ne '') -or ($reqFgClasses.Count -gt 0) -or
        ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '')
    if ($hasFgCheck) {
        $fgNow = [WvmNative]::Foreground()
        $expectedFg = [ordered]@{}
        if ($null -ne $reqFgHwnd) { $expectedFg['foregroundHwnd'] = [long]$reqFgHwnd }
        if ($null -ne $reqFgPid) { $expectedFg['foregroundPid'] = [int]$reqFgPid }
        if ($null -ne $reqFgProc -and [string]$reqFgProc -ne '') { $expectedFg['foregroundProcess'] = [string]$reqFgProc }
        if ($reqFgClasses.Count -gt 0) { $expectedFg['foregroundClasses'] = $reqFgClasses }
        if ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '') { $expectedFg['titleContains'] = [string]$reqTitleSub }
        $fgOk = Test-FgTitle $fgNow $reqFgHwnd $reqTitleSub
        if ($fgOk -and $null -ne $reqFgPid -and [int]$fgNow.Pid -ne [int]$reqFgPid) { $fgOk = $false }
        if ($fgOk -and $null -ne $reqFgProc -and [string]$reqFgProc -ne '' -and -not [string]::Equals([string]$fgNow.Process, [string]$reqFgProc, [System.StringComparison]::OrdinalIgnoreCase)) { $fgOk = $false }
        if ($fgOk -and $reqFgClasses.Count -gt 0) {
            $clsMatch = $false
            foreach ($cls in $reqFgClasses) {
                if ([string]::Equals([string]$fgNow.Class, $cls, [System.StringComparison]::OrdinalIgnoreCase)) { $clsMatch = $true; break }
            }
            if (-not $clsMatch) { $fgOk = $false }
        }
        if (-not $fgOk) {
            return [ordered]@{
                refused = $true
                reason = 'foreground-mismatch'
                warning = 'requireForeground guard refused input dispatch'
                expectedTarget = $expectedFg
                actualHit = [ordered]@{ foreground = $fgNow }
                foreground = $fgNow
                editorTextVerified = $false
            }
        }
    }
    if ($null -ne $reqMenuPid -or ($null -ne $reqMenuProc -and [string]$reqMenuProc -ne '')) {
        $menuProcStr = $(if ($null -ne $reqMenuProc) { [string]$reqMenuProc } else { '' })
        $menuPidInt = $(if ($null -ne $reqMenuPid) { [int]$reqMenuPid } else { 0 })
        $menus = @([WvmNative]::PopupMenuWindows($menuProcStr, $menuPidInt))
        if ($menus.Count -eq 0) {
            $fgNow = [WvmNative]::Foreground()
            $allMenus = @([WvmNative]::PopupMenuWindows('', 0))
            return [ordered]@{
                refused = $true
                reason = 'menu-mismatch'
                warning = "no visible #32768 popup menu matched expected owner (pid=$menuPidInt, process='$menuProcStr')"
                expectedTarget = [ordered]@{ menuPid = $reqMenuPid; menuProcess = $reqMenuProc }
                actualHit = [ordered]@{ menus = $allMenus; foreground = $fgNow }
                foreground = $fgNow
                editorTextVerified = $false
            }
        }
    }
    $editorVerified = $false
    if (HasArg $req 'requireEditorText') {
        $expectedRaw = $req.args.requireEditorText
        if ($null -eq $expectedRaw) {
            return [ordered]@{
                refused = $true
                reason = 'editor-text-unreadable'
                warning = 'requireEditorText was null'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        $expectedNorm = Normalize-EditorText ([string]$expectedRaw)
        $targetHwnd = 0
        if ($null -ne $reqFgHwnd) { $targetHwnd = [long]$reqFgHwnd }
        elseif ((Arg $req 'hwnd' $null)) { $targetHwnd = [long](Arg $req 'hwnd') }
        else {
            $fgCur = [WvmNative]::Foreground()
            if ($null -ne $fgCur) { $targetHwnd = [long]$fgCur.Hwnd }
        }
        $cap = [Math]::Max(4096, $expectedNorm.Length * 2 + 4)
        $ed = Get-EditorTextState $targetHwnd $cap
        if (-not $ed.ok -or $ed.truncated) {
            return [ordered]@{
                refused = $true
                reason = 'editor-text-unreadable'
                warning = 'requireEditorText could not verify untruncated editor buffer'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if (-not [string]::Equals([string]$ed.text, $expectedNorm, [System.StringComparison]::Ordinal)) {
            return [ordered]@{
                refused = $true
                reason = 'editor-text-mismatch'
                warning = 'requireEditorText detected concurrent buffer change'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if ($mode -eq 'sendinput' -and [WvmNative]::HasHeldModifier()) {
            return [ordered]@{
                refused = $true
                reason = 'modifier-key-held'
                warning = 'refusing SendInput while a modifier key is held down'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if ($null -ne $reqFgHwnd -or ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '')) {
            $fgAfter = [WvmNative]::Foreground()
            if (-not (Test-FgTitle $fgAfter $reqFgHwnd $reqTitleSub)) {
                return [ordered]@{
                    refused = $true
                    reason = 'foreground-mismatch'
                    warning = 'requireForeground guard refused input dispatch after editor check'
                    foreground = $fgAfter
                    editorTextVerified = $false
                }
            }
        }
        $editorVerified = $true
    }
    $reqFocusName = Arg $req 'requireFocusName' $null
    $reqFocusAutoId = Arg $req 'requireFocusAutomationId' $null
    $reqFocusType = Arg $req 'requireFocusControlType' $null
    if (($null -ne $reqFocusName -and [string]$reqFocusName -ne '') -or
        ($null -ne $reqFocusAutoId -and [string]$reqFocusAutoId -ne '') -or
        ($null -ne $reqFocusType -and [string]$reqFocusType -ne '')) {
        Ensure-UiaLoaded
        $focusedEl = $null
        try { $focusedEl = [System.Windows.Automation.AutomationElement]::FocusedElement } catch { $focusedEl = $null }
        if ($null -eq $focusedEl) {
            return [ordered]@{
                refused = $true
                reason = 'focus-element-missing'
                warning = 'requireFocus guard could not read UIA FocusedElement'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        $fName = ''; $fAutoId = ''; $fType = ''
        try {
            $fc = $focusedEl.Current
            $fName = [string]$fc.Name
            $fAutoId = [string]$fc.AutomationId
            $fType = ([string]$fc.ControlType.ProgrammaticName) -replace '^ControlType\.', ''
        } catch {
            return [ordered]@{
                refused = $true
                reason = 'focus-element-missing'
                warning = 'requireFocus guard failed reading FocusedElement properties'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if (($null -ne $reqFocusName -and [string]$reqFocusName -ne '' -and $fName -ne [string]$reqFocusName) -or
            ($null -ne $reqFocusAutoId -and [string]$reqFocusAutoId -ne '' -and $fAutoId -ne [string]$reqFocusAutoId) -or
            ($null -ne $reqFocusType -and [string]$reqFocusType -ne '' -and $fType -ne [string]$reqFocusType)) {
            return [ordered]@{
                refused = $true
                reason = 'focus-element-mismatch'
                warning = "requireFocus guard expected ($reqFocusType/$reqFocusName/$reqFocusAutoId), got ($fType/$fName/$fAutoId)"
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
    }
    $hasClipSeq = HasArg $req 'requireClipboardSeq'
    $hasClipText = HasArg $req 'requireClipboardText'
    if ($hasClipSeq -or $hasClipText) {
        $curClip = ''
        $curSeq = [uint32]0
        if (-not [WvmNative]::GetClipboardTextAndSeq([ref]$curClip, [ref]$curSeq)) {
            return [ordered]@{
                refused = $true
                reason = 'clipboard-unreadable'
                warning = 'clipboard guard could not read clipboard state'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if ($hasClipSeq -and $curSeq -ne [uint32]$req.args.requireClipboardSeq) {
            return [ordered]@{
                refused = $true
                reason = 'clipboard-mismatch'
                warning = 'requireClipboardSeq detected concurrent clipboard modification'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
        if ($hasClipText -and (-not [string]::Equals($curClip, [string]$req.args.requireClipboardText, [System.StringComparison]::Ordinal))) {
            return [ordered]@{
                refused = $true
                reason = 'clipboard-mismatch'
                warning = 'requireClipboardText detected concurrent clipboard modification'
                foreground = [WvmNative]::Foreground()
                editorTextVerified = $false
            }
        }
    }
    return [ordered]@{ refused = $false; editorTextVerified = $editorVerified }
}

$DesktopCommands['key'] = { param($req)
    $combos = @(Arg $req 'combos' @() | ForEach-Object { [string]$_ })
    $interval = [int](Arg $req 'intervalMs' 60)
    $atomic = [bool](Arg $req 'atomic' $false)
    if ($combos.Count -eq 0) { throw 'no key combos given' }
    $mode = Get-InputMode
    if ($atomic -and $mode -ne 'sendinput') {
        return (New-Ok ([ordered]@{
            sent = @()
            mode = $mode
            refused = $true
            atomic = $false
            editorTextVerified = $false
            reason = 'not-sendinput'
            target = $null
            how = $null
            warnings = @("atomic key batch refused in '$mode' mode")
            foreground = [WvmNative]::Foreground()
        }))
    }
    $guard0 = Test-InputGuard $req $mode
    if ($guard0.refused) {
        return (New-Ok ([ordered]@{
            sent = @()
            mode = $mode
            refused = $true
            atomic = $false
            editorTextVerified = $false
            reason = $guard0.reason
            target = $null
            how = $null
            expectedTarget = $guard0.expectedTarget
            actualHit = $guard0.actualHit
            warnings = @($guard0.warning)
            foreground = $guard0.foreground
        }))
    }
    if ($atomic) {
        if ([WvmNative]::HasHeldModifier()) {
            return (New-Ok ([ordered]@{
                sent = @()
                mode = $mode
                refused = $true
                atomic = $false
                editorTextVerified = $false
                reason = 'modifier-key-held'
                target = $null
                how = $null
                warnings = @('refusing atomic key batch while a modifier key is held down')
                foreground = [WvmNative]::Foreground()
            }))
        }
        if ([bool](Arg $req 'captureClipboardAfter' $false)) {
            $watchHwnd = [long](Arg $req 'requireForegroundHwnd' 0)
            if ($watchHwnd -le 0) { $watchHwnd = [long](Arg $req 'hwnd' 0) }
            $watchTitle = [string](Arg $req 'requireTitleContains' '')
            $baseSeq = $(if (HasArg $req 'requireClipboardSeq' -and $null -ne $req.args.requireClipboardSeq) { [uint32]$req.args.requireClipboardSeq } else { [uint32]0 })
            $capWaitMs = [int](Arg $req 'captureWaitMs' 350)
            $cap = [WvmNative]::KeyBatchAndCaptureClipboard([string[]]$combos, $watchHwnd, $watchTitle, $baseSeq, $capWaitMs)
            if ($cap.Refused) {
                $why = $(if ($cap.RefusedReason) { [string]$cap.RefusedReason } else { 'foreground-mismatch' })
                $warnMsg = $(if ($why -eq 'clipboard-concurrent-modification') { 'atomic key capture refused because clipboard changed before SendInput' } else { 'atomic key capture refused because foreground window/title changed' })
                return (New-Ok ([ordered]@{
                    sent = @()
                    mode = $mode
                    refused = $true
                    atomic = $false
                    editorTextVerified = $false
                    reason = $why
                    target = $null
                    how = $null
                    warnings = @($warnMsg)
                    foreground = [WvmNative]::Foreground()
                }))
            }
            $clipObj = $null
            if ($cap.ClipOk) {
                $clipObj = [ordered]@{ text = $cap.Text; seq = $cap.Seq; ownerPid = $cap.OwnerPid; ownerProcess = $cap.OwnerProcess; fgHwnd = $cap.FgHwnd; fgPid = $cap.FgPid; fgTitle = $cap.FgTitle }
            }
            New-Ok ([ordered]@{
                sent = $combos
                mode = $mode
                atomic = $true
                editorTextVerified = [bool]$guard0.editorTextVerified
                target = $null
                how = 'atomic-sendinput'
                warnings = @()
                foreground = [WvmNative]::Foreground()
                tabOrFocusLeftVictim = [bool]$cap.TabOrFocusLeftVictim
                clipboard = $clipObj
            })
            return
        }
        [WvmNative]::KeyBatch([string[]]$combos)
        New-Ok ([ordered]@{
            sent = $combos
            mode = $mode
            atomic = $true
            editorTextVerified = [bool]$guard0.editorTextVerified
            target = $null
            how = 'atomic-sendinput'
            warnings = @()
            foreground = [WvmNative]::Foreground()
        })
        return
    }
    $results = @()
    $warnings = @()
    $target = $null
    $targetPid = $null
    $how = $null
    if ($mode -eq 'post') {
        # The target thread refreshes its key state from the (idle) system state whenever it reads a key
        # message, so Ctrl/Shift/Alt never register: the main key arrives unmodified.
        foreach ($combo in $combos) {
            if ($combo -match '(^|\+)(ctrl|control|shift|alt|win|lwin|rwin|lctrl|rctrl|lshift|rshift|lalt|ralt)(\+|$)') { $warnings += "modifiers do not register in post mode: $combo" }
        }
    }
    for ($i = 0; $i -lt $combos.Count; $i++) {
        $guard = Test-InputGuard $req $mode
        if ($guard.refused) {
            return (New-Ok ([ordered]@{
                sent = $results
                mode = $mode
                refused = $true
                atomic = $false
                editorTextVerified = [bool]$guard.editorTextVerified
                reason = $guard.reason
                target = $target
                how = $how
                expectedTarget = $guard.expectedTarget
                actualHit = $guard.actualHit
                warnings = @($guard.warning)
                foreground = $guard.foreground
            }))
        }
        if ($mode -eq 'post') {
            if ($null -eq $target) {
                $target = Get-KeyTarget $req
                $reqFgHwndKey = Arg $req 'requireForegroundHwnd' $null
                if ($null -ne $reqFgHwndKey -and [long]$target -ne [long]$reqFgHwndKey) {
                    $fgNow = [WvmNative]::Foreground()
                    return (New-Ok ([ordered]@{
                        sent = $results
                        mode = $mode
                        refused = $true
                        atomic = $false
                        editorTextVerified = $false
                        reason = 'target-hwnd-mismatch'
                        target = $target
                        how = $how
                        expectedTarget = [ordered]@{ foregroundHwnd = [long]$reqFgHwndKey }
                        actualHit = [ordered]@{ targetHwnd = [long]$target; foreground = $fgNow }
                        warnings = @('resolved post key target disagrees with requireForegroundHwnd')
                        foreground = $fgNow
                    }))
                }
                $targetPid = [int][WvmNative]::PidOf([long]$target)
            } else {
                $targetExists = [bool][WvmNative]::IsWindow([IntPtr]([long]$target))
                $curTargetPid = 0
                if ($targetExists) {
                    $curTargetPid = [int][WvmNative]::PidOf([long]$target)
                    if ($curTargetPid -eq 0 -and -not [WvmNative]::IsWindow([IntPtr]([long]$target))) {
                        $targetExists = $false
                    }
                }
                if ((-not $targetExists) -or ($curTargetPid -ne $targetPid)) {
                    $fgNow = [WvmNative]::Foreground()
                    $reqFgHwndKey = Arg $req 'requireForegroundHwnd' $null
                    $expectedFgHwnd = $null
                    if ($null -ne $reqFgHwndKey) { $expectedFgHwnd = [long]$reqFgHwndKey }
                    if (-not $targetExists) {
                        $refuseReason = 'target-gone'
                        $refuseWarn = "pinned post key target hwnd $([long]$target) (pid $targetPid) no longer exists"
                        $actualHwnd = $null
                        $actualPid = $null
                    } else {
                        $refuseReason = 'target-pid-changed'
                        $refuseWarn = "pinned post key target hwnd $([long]$target) changed owner pid from $targetPid to $curTargetPid"
                        $actualHwnd = [long]$target
                        $actualPid = [int]$curTargetPid
                    }
                    return (New-Ok ([ordered]@{
                        sent = $results
                        mode = $mode
                        refused = $true
                        atomic = $false
                        editorTextVerified = $false
                        reason = $refuseReason
                        target = $target
                        how = $how
                        expectedTarget = [ordered]@{
                            targetHwnd = [long]$target
                            targetPid = [int]$targetPid
                            foregroundHwnd = $expectedFgHwnd
                        }
                        actualHit = [ordered]@{
                            targetHwnd = $actualHwnd
                            targetPid = $actualPid
                            foreground = $fgNow
                        }
                        warnings = @($refuseWarn)
                        foreground = $fgNow
                    }))
                }
            }
            $how = [WvmNative]::PostCombo($target, [WvmNative]::ResolveCombo($combos[$i]), (-not [bool](Arg $req 'quietModifiers' $false)))
        } else {
            [WvmNative]::Key($combos[$i])
        }
        $results += $combos[$i]
        if ($i + 1 -lt $combos.Count -and $interval -gt 0) { Start-Sleep -Milliseconds $interval }
    }
    New-Ok ([ordered]@{ sent = $results; mode = $mode; atomic = $false; editorTextVerified = [bool]$guard0.editorTextVerified; target = $target; how = $how; warnings = $warnings; foreground = [WvmNative]::Foreground() })
}

$DesktopCommands['text'] = { param($req)
    $text = [string](Arg $req 'text' '')
    if ($text.Length -eq 0) { throw 'text is empty' }
    $preCombos = @(Arg $req 'preCombos' @() | ForEach-Object { [string]$_ })
    $atomic = [bool](Arg $req 'atomic' $false)
    $collapseSel = [bool](Arg $req 'collapseSelection' $false)
    $mode = Get-InputMode
    if ($atomic -and $mode -ne 'sendinput') {
        return (New-Ok ([ordered]@{
            sent = $false
            length = 0
            mode = $mode
            refused = $true
            atomic = $false
            selectionCleared = $false
            editorTextVerified = $false
            reason = 'not-sendinput'
            target = $null
            warnings = @("atomic text refused in '$mode' mode")
            foreground = [WvmNative]::Foreground()
        }))
    }
    $guard = Test-InputGuard $req $mode
    if ($guard.refused) {
        return (New-Ok ([ordered]@{
            sent = $false
            length = 0
            mode = $mode
            refused = $true
            atomic = $false
            selectionCleared = $false
            editorTextVerified = $false
            reason = $guard.reason
            target = $null
            warnings = @($guard.warning)
            foreground = $guard.foreground
        }))
    }
    $target = $null
    if ($mode -eq 'post') {
        $reqFgHwnd = Arg $req 'requireForegroundHwnd' $null
        $reqTitleSub = Arg $req 'requireTitleContains' $null
        $target = Get-KeyTarget $req
        if ($null -ne $reqFgHwnd -and [long]$target -ne [long]$reqFgHwnd) {
            return (New-Ok ([ordered]@{
                sent = $false
                length = 0
                mode = $mode
                refused = $true
                atomic = $false
                selectionCleared = $false
                editorTextVerified = $false
                reason = 'target-hwnd-mismatch'
                target = $target
                warnings = @('resolved post target disagrees with requireForegroundHwnd')
                foreground = [WvmNative]::Foreground()
            }))
        }
        $selCleared = $false
        $needNoSel = ($collapseSel -or $preCombos.Count -gt 0)
        $hasGuard = ($needNoSel -or $null -ne $reqFgHwnd -or ($null -ne $reqTitleSub -and [string]$reqTitleSub -ne '') -or (HasArg $req 'requireEditorText'))
        $hasExpected = (HasArg $req 'requireEditorText') -and ($null -ne $req.args.requireEditorText)
        $expectedNorm = $(if ($hasExpected) { Normalize-EditorText ([string]$req.args.requireEditorText) } else { $null })
        $cap = $(if ($hasExpected) { [Math]::Max(4096, ($expectedNorm.Length + $text.Length) * 2 + 64) } else { [Math]::Max(4096, $text.Length * 2 + 64) })
        if ($collapseSel -or $preCombos.Count -gt 0) {
            $st = Get-EditorTextState $target $cap
            if ($st.ok -and -not $st.truncated -and ([string]$st.text).Length -eq 0) {
                $selCleared = $true
            } elseif ($st.ok -and -not $st.truncated -and $st.hasSelection -eq $false -and $st.caretAtEnd -eq $true) {
                $selCleared = $true
            } elseif (Collapse-EditorToEnd $target) {
                $st = Get-EditorTextState $target $cap
                if ($st.ok -and -not $st.truncated -and $st.hasSelection -eq $false -and $st.caretAtEnd -eq $true) {
                    $selCleared = $true
                }
            }
            if (-not $selCleared) {
                return (New-Ok ([ordered]@{
                    sent = $false
                    length = 0
                    mode = $mode
                    refused = $true
                    atomic = $false
                    selectionCleared = $false
                    editorTextVerified = [bool]$guard.editorTextVerified
                    reason = 'selection-unverified-post'
                    target = $target
                    warnings = @('cannot verify or collapse editor selection in post mode')
                    foreground = [WvmNative]::Foreground()
                }))
            }
            if ($hasExpected -and (-not $st.ok -or $st.truncated -or (-not [string]::Equals([string]$st.text, $expectedNorm, [System.StringComparison]::Ordinal)))) {
                return (New-Ok ([ordered]@{
                    sent = $false
                    length = 0
                    mode = $mode
                    refused = $true
                    atomic = $false
                    selectionCleared = $false
                    editorTextVerified = $false
                    reason = 'editor-text-mismatch'
                    target = $target
                    warnings = @('editor text changed after collapsing selection in post mode')
                    foreground = [WvmNative]::Foreground()
                }))
            }
        }
        if ($hasGuard) {
            $edIdentity = Get-EditorIdentity $target
            if ($edIdentity.key -eq '') {
                return (New-Ok ([ordered]@{
                    sent = $false
                    length = 0
                    mode = $mode
                    refused = $true
                    atomic = $false
                    selectionCleared = $false
                    editorTextVerified = $false
                    reason = 'editor-identity-unavailable'
                    target = $target
                    warnings = @('cannot bind post-mode write to an identifiable editor instance')
                    foreground = [WvmNative]::Foreground()
                }))
            }
            $postTarget = $(if ($edIdentity.editHwnd -gt 0 -and [WvmNative]::IsWindow([IntPtr]$edIdentity.editHwnd)) { $edIdentity.editHwnd } else { $target })
            $chars = $text.ToCharArray()
            for ($idx = 0; $idx -lt $chars.Length; $idx++) {
                $stepOk = Test-PostStepGuard $target $reqFgHwnd $reqTitleSub $edIdentity.key $needNoSel $cap
                if (-not $stepOk.ok) {
                    return (New-Ok ([ordered]@{
                        sent = $false
                        sentCount = $idx
                        length = $idx
                        mode = $mode
                        refused = $true
                        atomic = $false
                        selectionCleared = $false
                        editorTextVerified = $false
                        reason = $stepOk.reason
                        target = $postTarget
                        warnings = @("post-mode write aborted before char $idx ($($stepOk.reason))")
                        foreground = [WvmNative]::Foreground()
                    }))
                }
                [WvmNative]::PostText($postTarget, [string]$chars[$idx])
            }
            New-Ok ([ordered]@{ sent = $true; length = $text.Length; mode = $mode; atomic = $false; selectionCleared = $selCleared; editorTextVerified = [bool]$guard.editorTextVerified; target = $postTarget; codes = @($text.ToCharArray() | ForEach-Object { [int]$_ } | Select-Object -First 16); foreground = [WvmNative]::Foreground() })
            return
        }
        [WvmNative]::PostText($target, $text)
        New-Ok ([ordered]@{ sent = $true; length = $text.Length; mode = $mode; atomic = $false; selectionCleared = $selCleared; editorTextVerified = [bool]$guard.editorTextVerified; target = $target; codes = @($text.ToCharArray() | ForEach-Object { [int]$_ } | Select-Object -First 16); foreground = [WvmNative]::Foreground() })
        return
    }
    if ($preCombos.Count -gt 0 -or $atomic) {
        if ([WvmNative]::HasHeldModifier()) {
            return (New-Ok ([ordered]@{
                sent = $false
                length = 0
                mode = $mode
                refused = $true
                atomic = $false
                selectionCleared = $false
                editorTextVerified = $false
                reason = 'modifier-key-held'
                target = $null
                warnings = @('refusing KeyAndTextBatch while a modifier key is held down')
                foreground = [WvmNative]::Foreground()
            }))
        }
        [WvmNative]::KeyAndTextBatch([string[]]$preCombos, $text)
        $hasEnd = ($preCombos -contains 'ctrl+end')
        New-Ok ([ordered]@{ sent = $true; length = $text.Length; mode = $mode; atomic = $true; selectionCleared = [bool]$hasEnd; editorTextVerified = [bool]$guard.editorTextVerified; target = $null; codes = @($text.ToCharArray() | ForEach-Object { [int]$_ } | Select-Object -First 16); foreground = [WvmNative]::Foreground() })
        return
    }
    [WvmNative]::Text($text)
    New-Ok ([ordered]@{ sent = $true; length = $text.Length; mode = $mode; atomic = $false; selectionCleared = $false; editorTextVerified = [bool]$guard.editorTextVerified; target = $target; codes = @($text.ToCharArray() | ForEach-Object { [int]$_ } | Select-Object -First 16); foreground = [WvmNative]::Foreground() })
}

$DesktopCommands['click'] = { param($req)
    $x = [int](Arg $req 'x'); $y = [int](Arg $req 'y')
    $button = [string](Arg $req 'button' 'left'); $count = [int](Arg $req 'count' 1)
    $mode = Get-InputMode
    $inGuard = Test-InputGuard $req $mode
    if ($inGuard.refused) {
        return (New-Ok ([ordered]@{
            mode = $mode
            refused = $true
            reason = $inGuard.reason
            expectedTarget = $inGuard.expectedTarget
            actualHit = $inGuard.actualHit
            warnings = @($inGuard.warning)
            foreground = $inGuard.foreground
        }))
    }
    $hitGuard = Test-PointTargetGuard $req $x $y
    if ($hitGuard.refused) {
        return (New-Ok ([ordered]@{
            mode = $mode
            refused = $true
            reason = $hitGuard.reason
            expectedTarget = $hitGuard.expectedTarget
            actualHit = $hitGuard.actualHit
            warnings = @($hitGuard.warning)
            foreground = [WvmNative]::Foreground()
        }))
    }
    if ($mode -eq 'post') {
        $target = Get-PostWindow $req $x $y
        $how = [WvmNative]::PostClick($target, $x, $y, (Get-ButtonIndex $button), $count)
        New-Ok ([ordered]@{ mode = $mode; target = $target; how = $how; actualHit = $hitGuard.actualHit; foreground = [WvmNative]::Foreground() })
        return
    }
    [WvmNative]::Click($x, $y, $button, $count, [string](Arg $req 'modifiers' ''))
    New-Ok ([ordered]@{ mode = $mode; cursor = [WvmNative]::Cursor(); actualHit = $hitGuard.actualHit; foreground = [WvmNative]::Foreground() })
}

$DesktopCommands['move'] = { param($req)
    $x = [int](Arg $req 'x'); $y = [int](Arg $req 'y')
    $mode = Get-InputMode
    if ($mode -eq 'post') {
        $target = Get-PostWindow $req $x $y
        [WvmNative]::PostMove($target, $x, $y)
        New-Ok ([ordered]@{ mode = $mode; target = $target })
        return
    }
    [WvmNative]::Move($x, $y)
    Start-Sleep -Milliseconds 40
    New-Ok ([ordered]@{ mode = $mode; cursor = [WvmNative]::Cursor() })
}

$DesktopCommands['drag'] = { param($req)
    $points = @(Arg $req 'points' @() | ForEach-Object { [int]$_ })
    if ($points.Count -lt 4 -or $points.Count % 2 -ne 0) { throw 'drag needs an even number of coordinates (x,y pairs), at least 2 pairs' }
    $mode = Get-InputMode
    if ($mode -eq 'post') {
        if ([string](Arg $req 'button' 'left') -ne 'left') { throw 'post mode only supports left-button drags' }
        $target = Get-PostWindow $req $points[0] $points[1]
        $how = [WvmNative]::PostDrag($target, $points, [int](Arg $req 'steps' 20), [int](Arg $req 'intervalMs' 8))
        New-Ok ([ordered]@{ mode = $mode; target = $target; how = $how })
        return
    }
    [WvmNative]::Drag($points, [int](Arg $req 'steps' 20), [int](Arg $req 'intervalMs' 8), [string](Arg $req 'button' 'left'))
    New-Ok ([ordered]@{ mode = $mode; cursor = [WvmNative]::Cursor() })
}

$DesktopCommands['scroll'] = { param($req)
    $x = [int](Arg $req 'x'); $y = [int](Arg $req 'y')
    $mode = Get-InputMode
    if ($mode -eq 'post') {
        $target = Get-PostWindow $req $x $y
        [WvmNative]::PostScroll($target, $x, $y, [int](Arg $req 'amount' 1), [bool](Arg $req 'horizontal' $false))
        New-Ok ([ordered]@{ mode = $mode; target = $target; foreground = [WvmNative]::Foreground() })
        return
    }
    [WvmNative]::Scroll($x, $y, [int](Arg $req 'amount' 1), [bool](Arg $req 'horizontal' $false))
    New-Ok ([ordered]@{ mode = $mode; cursor = [WvmNative]::Cursor(); foreground = [WvmNative]::Foreground() })
}

$DesktopCommands['windows'] = { param($req)
    $processId = [int](Arg $req 'pid' 0)
    $title = Arg $req 'title' $null
    $process = Arg $req 'process' $null
    $all = [bool](Arg $req 'all' $false)
    $list = @([WvmNative]::Windows($processId, [string]$title, [string]$process, $all))
    New-Ok ([ordered]@{ count = $list.Count; windows = $list; foreground = [WvmNative]::Foreground() })
}

# Top-level windows in z-order: windows[0] is the top-most one (ZIndex = 0, 1, 2, ...).
$DesktopCommands['zorder'] = { param($req)
    $process = Arg $req 'process' $null
    $all = [bool](Arg $req 'all' $false)
    $list = @([WvmNative]::ZOrder([string]$process, $all))
    New-Ok ([ordered]@{ count = $list.Count; windows = $list })
}

function Resolve-DesktopWindow($req) {
    $hwnd = Arg $req 'hwnd' $null
    if ($hwnd) { return [long]$hwnd }
    $processId = [int](Arg $req 'pid' 0)
    $title = Arg $req 'title' $null
    $process = Arg $req 'process' 'CalDesk'
    $list = @([WvmNative]::Windows($processId, [string]$title, [string]$process, $false) | Where-Object { -not $_.Minimized -or $title })
    if ($list.Count -eq 0) { throw "no window found (pid=$processId, title='$title', process='$process')" }
    return [long]$list[0].Hwnd
}

$DesktopCommands['activate'] = { param($req)
    $hwnd = Resolve-DesktopWindow $req
    $how = [WvmNative]::Activate($hwnd)
    New-Ok ([ordered]@{ hwnd = $hwnd; how = $how; window = [WvmNative]::Describe($hwnd) })
}

$DesktopCommands['setrect'] = { param($req)
    $hwnd = Resolve-DesktopWindow $req
    $win = [WvmNative]::SetRect($hwnd, [int](Arg $req 'x' 0), [int](Arg $req 'y' 0), [int](Arg $req 'width'), [int](Arg $req 'height'))
    New-Ok ([ordered]@{ hwnd = $hwnd; window = $win })
}

$DesktopCommands['placement'] = { param($req)
    $hwnd = Resolve-DesktopWindow $req
    New-Ok ([ordered]@{ hwnd = $hwnd; placement = [WvmNative]::GetPlacement($hwnd); window = [WvmNative]::Describe($hwnd) })
}

$DesktopCommands['setplacement'] = { param($req)
    if (-not (HasArg $req 'hwnd')) { throw 'setplacement needs an explicit hwnd' }
    $hwnd = [long]$req.args.hwnd
    $p = Arg $req 'placement' $null
    if ($null -eq $p) { throw 'setplacement needs a placement object' }
    $win = [WvmNative]::SetPlacement($hwnd, [int]$p.flags, [int]$p.showCmd, [int]$p.minX, [int]$p.minY, [int]$p.maxX, [int]$p.maxY, [int]$p.left, [int]$p.top, [int]$p.right, [int]$p.bottom)
    New-Ok ([ordered]@{ hwnd = $hwnd; placement = $win; window = [WvmNative]::Describe($hwnd) })
}

$DesktopCommands['maximize'] = { param($req)
    $hwnd = Resolve-DesktopWindow $req
    $win = [WvmNative]::Maximize($hwnd, [bool](Arg $req 'maximize' $true))
    New-Ok ([ordered]@{ hwnd = $hwnd; window = $win })
}

# Batch-owned z-order marker (see WvmNative.CreateZOrderMarker). Every command of this agent runs on the same
# thread, so create and destroy below are always on the owning thread. The marker is parked in the work area's
# bottom-right corner, away from every window a step measures.
$script:ZRefHandles = New-Object System.Collections.ArrayList
$DesktopCommands['zref'] = { param($req)
    $action = [string](Arg $req 'action' 'create')
    if ($action -eq 'create') {
        $wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
        $w = 160; $h = 60
        $title = 'CalDesk batch z-order marker ' + $PID
        $hwnd = [WvmNative]::CreateZOrderMarker($title, $wa.Right - $w - 12, $wa.Bottom - $h - 12, $w, $h)
        if ($hwnd -eq [IntPtr]::Zero) { throw ('CreateWindowEx for the z-order marker failed: Win32 error ' + [Runtime.InteropServices.Marshal]::GetLastWin32Error()) }
        [void]$script:ZRefHandles.Add($hwnd)
        New-Ok ([ordered]@{ action = 'create'; hwnd = $hwnd.ToInt64(); window = [WvmNative]::Describe($hwnd.ToInt64()) })
    } elseif ($action -eq 'destroy') {
        if (-not (HasArg $req 'hwnd')) { throw 'zref destroy needs the marker hwnd' }
        $hwnd = [IntPtr]([long]$req.args.hwnd)
        $destroyed = [WvmNative]::DestroyZOrderMarker($hwnd)
        [void]$script:ZRefHandles.Remove($hwnd)
        New-Ok ([ordered]@{ action = 'destroy'; hwnd = $hwnd.ToInt64(); destroyed = $destroyed; stillExists = [WvmNative]::IsWindow($hwnd) })
    } else {
        New-Ok ([ordered]@{ action = 'list'; hwnds = @($script:ZRefHandles | ForEach-Object { [long]$_ }) })
    }
}

$DesktopCommands['close'] = { param($req)
    $hwnd = Resolve-DesktopWindow $req
    $tok = [string](Arg $req 'requireVictimToken' '')
    if ($tok) {
        $desc = [WvmNative]::Describe($hwnd)
        if ($null -eq $desc -or ([string]$desc.Title).IndexOf($tok, [System.StringComparison]::Ordinal) -lt 0) {
            return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'title-mismatch' }))
        }
        Ensure-UiaLoaded
        $tabCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)
        try {
            $el = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)
            if ($null -eq $el) { return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'uia-missing' })) }
            $tabs = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tabCond)
            if ($tabs.Count -gt 1) { return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'foreign-tabs-present' })) }
            if ($tabs.Count -eq 1) {
                $tName = [string]$tabs.Item(0).Current.Name
                if ([string]::IsNullOrWhiteSpace($tName) -or $tName.IndexOf($tok, [System.StringComparison]::Ordinal) -lt 0) {
                    return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'foreign-tab-name' }))
                }
            }
        } catch {
            return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'uia-scan-failed' }))
        }
        if (HasArg $req 'requireEditorText') {
            $expRaw = $req.args.requireEditorText
            if ($null -eq $expRaw) {
                return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'editor-text-unreadable' }))
            }
            $expNorm = Normalize-EditorText ([string]$expRaw)
            $cap = [Math]::Max(4096, $expNorm.Length * 2 + 4)
            $ed = Get-EditorTextState $hwnd $cap
            if (-not $ed.ok -or $ed.truncated -or (-not [string]::Equals([string]$ed.text, $expNorm, [System.StringComparison]::Ordinal))) {
                return (New-Ok ([ordered]@{ hwnd = $hwnd; posted = $false; refused = $true; reason = 'editor-text-mismatch' }))
            }
        }
    }
    $posted = [WvmNative]::Close($hwnd)
    New-Ok ([ordered]@{ hwnd = $hwnd; posted = $posted; refused = $false })
}

$DesktopCommands['wait'] = { param($req)
    $title = Arg $req 'title' $null
    $process = Arg $req 'process' 'CalDesk'
    $processId = [int](Arg $req 'pid' 0)
    $gone = [bool](Arg $req 'gone' $false)
    $exit = [bool](Arg $req 'exit' $false)
    $timeout = [double](Arg $req 'timeoutSec' 30)
    $interval = [int](Arg $req 'intervalMs' 200)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $wins = @([WvmNative]::Windows($processId, [string]$title, [string]$process, $false))
        if ($exit) {
            if ($null -eq (Get-Process -Id $processId -ErrorAction SilentlyContinue)) { return (New-Ok ([ordered]@{ timedOut = $false; exited = $true; elapsedMs = $clock.ElapsedMilliseconds })) }
        } elseif ($gone) {
            if ($wins.Count -eq 0) { return (New-Ok ([ordered]@{ timedOut = $false; gone = $true; elapsedMs = $clock.ElapsedMilliseconds })) }
        } elseif ($wins.Count -gt 0) {
            return (New-Ok ([ordered]@{ timedOut = $false; elapsedMs = $clock.ElapsedMilliseconds; window = $wins[0] }))
        }
        if ($clock.Elapsed.TotalSeconds -ge $timeout) {
            return (New-Ok ([ordered]@{ timedOut = $true; elapsedMs = $clock.ElapsedMilliseconds; window = $(if ($wins.Count -gt 0) { $wins[0] } else { $null }) }))
        }
        Start-Sleep -Milliseconds $interval
    }
}

$script:ClipboardSnapshots = @{}
$script:ClipboardOps = @{}

function Resolve-ClipboardRestoreArgs($req) {
    $hasSeq = (HasArg $req 'expectedSeq') -and ($null -ne $req.args.expectedSeq)
    $expSeq = $(if ($hasSeq) { [uint32]$req.args.expectedSeq } else { [uint32]0 })
    $hasText = (HasArg $req 'expectedText') -and ($null -ne $req.args.expectedText)
    $expText = $(if ($hasText) { [string]$req.args.expectedText } else { '' })
    $hasPreserve = (HasArg $req 'preserveIfSeq') -and ($null -ne $req.args.preserveIfSeq)
    $preserveSeq = $(if ($hasPreserve) { [uint32]$req.args.preserveIfSeq } else { [uint32]0 })
    $hasOwnerPid = (HasArg $req 'expectedOwnerPid') -and ($null -ne $req.args.expectedOwnerPid) -and ([uint32]$req.args.expectedOwnerPid -gt 0)
    $expOwnerPid = $(if ($hasOwnerPid) { [uint32]$req.args.expectedOwnerPid } else { [uint32]0 })
    $expOwnerTitle = [string](Arg $req 'expectedOwnerTitleContains' '')
    $reqPreserveOnly = $false
    $opId = [string](Arg $req 'opId' '')
    if ($opId) {
        if (-not $hasSeq) {
            if ($script:ClipboardOps.ContainsKey($opId)) {
                $hasSeq = $true
                $expSeq = [uint32]$script:ClipboardOps[$opId]
                $hasText = $false
                $expText = ''
                $hasPreserve = $false
                $preserveSeq = [uint32]0
            } else {
                $hasSeq = $false
                $expSeq = [uint32]0
                $hasText = $false
                $expText = ''
                $hasOwnerPid = $false
                $expOwnerPid = [uint32]0
                $expOwnerTitle = ''
                $reqPreserveOnly = $true
            }
        }
        $null = $script:ClipboardOps.Remove($opId)
    }
    return @{
        HasSeq = $hasSeq
        ExpSeq = $expSeq
        HasText = $hasText
        ExpText = $expText
        HasPreserve = $hasPreserve
        PreserveSeq = $preserveSeq
        ReqPreserveOnly = $reqPreserveOnly
        HasOwnerPid = $hasOwnerPid
        ExpOwnerPid = $expOwnerPid
        ExpOwnerTitle = $expOwnerTitle
    }
}

$DesktopCommands['clipboard'] = { param($req)
    $action = [string](Arg $req 'action' '')
    if ($action -eq 'save') {
        $snap = [WvmNative]::SaveClipboardSnapshot()
        if ($null -eq $snap) {
            return (New-Err 'CLIPBOARD_SAVE_FAILED' 'failed to open Windows clipboard for snapshot')
        }
        $snapId = [guid]::NewGuid().ToString('N')
        $script:ClipboardSnapshots[$snapId] = $snap
        return (New-Ok ([ordered]@{ snapshotId = $snapId; formatCount = $snap.Entries.Count; hasBitmap = ($null -ne $snap.FallbackBitmap); seq = [uint32]$snap.SequenceNumber }))
    }
    if ($action -eq 'restore') {
        $snapId = [string](Arg $req 'snapshotId' '')
        if (-not $snapId -or -not $script:ClipboardSnapshots.ContainsKey($snapId)) {
            return (New-Err 'CLIPBOARD_SNAPSHOT_MISSING' ('unknown clipboard snapshotId: ' + $snapId))
        }
        $snap = $script:ClipboardSnapshots[$snapId]
        $ra = Resolve-ClipboardRestoreArgs $req
        $seqAfter = [uint32]0
        $errReason = [WvmNative]::RestoreClipboardSnapshot($snap, $ra.HasSeq, $ra.ExpSeq, $ra.HasText, $ra.ExpText, $ra.HasPreserve, $ra.PreserveSeq, $ra.ReqPreserveOnly, $ra.HasOwnerPid, $ra.ExpOwnerPid, $ra.ExpOwnerTitle, [ref]$seqAfter)
        if ($errReason -eq 'already-intact') {
            $script:ClipboardSnapshots.Remove($snapId)
            return (New-Ok ([ordered]@{ restored = $true; refused = $false; unchanged = $true; formatCount = $snap.Entries.Count; seq = $seqAfter }))
        }
        if ($errReason -eq 'concurrent-modification') {
            if ($snap.FallbackBitmap) { $snap.FallbackBitmap.Dispose(); $snap.FallbackBitmap = $null }
            $script:ClipboardSnapshots.Remove($snapId)
            return (New-Ok ([ordered]@{ restored = $false; refused = $true; reason = 'clipboard-concurrent-modification' }))
        }
        if ($errReason -ne '') {
            return (New-Err 'CLIPBOARD_RESTORE_FAILED' ('failed to restore Windows clipboard snapshot: ' + $errReason))
        }
        $script:ClipboardSnapshots.Remove($snapId)
        Start-Sleep -Milliseconds 100
        return (New-Ok ([ordered]@{ restored = $true; refused = $false; formatCount = $snap.Entries.Count; seq = $seqAfter }))
    }
    if ($action -eq 'restore_text') {
        $rawText = $(if (HasArg $req 'text') { $req.args.text } else { '' })
        $val = $(if ($null -eq $rawText) { '' } else { [string]$rawText })
        $ra = Resolve-ClipboardRestoreArgs $req
        $seqAfter = [uint32]0
        $errReason = [WvmNative]::SetClipboardTextChecked($val, ($val.Length -eq 0), $ra.HasSeq, $ra.ExpSeq, $ra.HasText, $ra.ExpText, $ra.HasPreserve, $ra.PreserveSeq, $ra.ReqPreserveOnly, $ra.HasOwnerPid, $ra.ExpOwnerPid, $ra.ExpOwnerTitle, $false, [ref]$seqAfter)
        if ($errReason -eq 'already-intact') {
            return (New-Ok ([ordered]@{ restored = $true; refused = $false; unchanged = $true; text = $val; seq = $seqAfter }))
        }
        if ($errReason -eq 'concurrent-modification') {
            return (New-Ok ([ordered]@{ restored = $false; refused = $true; reason = 'clipboard-concurrent-modification' }))
        }
        if ($errReason -ne '') {
            return (New-Err 'CLIPBOARD_RESTORE_FAILED' ('failed to restore Windows clipboard text: ' + $errReason))
        }
        Start-Sleep -Milliseconds 100
        return (New-Ok ([ordered]@{ restored = $true; refused = $false; text = $val; seq = $seqAfter }))
    }
    if ($action -eq 'discard') {
        $snapId = [string](Arg $req 'snapshotId' '')
        if ($snapId -and $script:ClipboardSnapshots.ContainsKey($snapId)) {
            $snap = $script:ClipboardSnapshots[$snapId]
            if ($snap.FallbackBitmap) { $snap.FallbackBitmap.Dispose(); $snap.FallbackBitmap = $null }
            $script:ClipboardSnapshots.Remove($snapId)
            return (New-Ok ([ordered]@{ discarded = $true }))
        }
        return (New-Ok ([ordered]@{ discarded = $false }))
    }
    if (HasArg $req 'text') {
        $rawText = $req.args.text
        $val = $(if ($null -eq $rawText) { '' } else { [string]$rawText })
        $opId = [string](Arg $req 'opId' '')
        $hasSeq = (HasArg $req 'expectedSeq') -and ($null -ne $req.args.expectedSeq)
        $expSeq = $(if ($hasSeq) { [uint32]$req.args.expectedSeq } else { [uint32]0 })
        $hasExpText = (HasArg $req 'expectedText') -and ($null -ne $req.args.expectedText)
        $expText = $(if ($hasExpText) { [string]$req.args.expectedText } else { '' })
        $seqAfter = [uint32]0
        $requireVerify = [bool]$opId
        $errReason = [WvmNative]::SetClipboardTextChecked($val, ($val.Length -eq 0), $hasSeq, $expSeq, $hasExpText, $expText, $false, [uint32]0, $false, $false, [uint32]0, '', $requireVerify, [ref]$seqAfter)
        if ($errReason -eq 'concurrent-modification' -or $errReason -eq 'concurrent-modification-after-write') {
            return (New-Ok ([ordered]@{ refused = $true; reason = $(if ($errReason -eq 'concurrent-modification-after-write') { 'clipboard-concurrent-modification-after-write' } else { 'clipboard-concurrent-modification' }) }))
        }
        if ($errReason -ne '') {
            return (New-Err 'CLIPBOARD_SET_FAILED' ('failed to set Windows clipboard text: ' + $errReason))
        }
        if ($opId) {
            if ($script:ClipboardOps.Count -ge 256) { $script:ClipboardOps.Clear() }
            $script:ClipboardOps[$opId] = $seqAfter
        }
        Start-Sleep -Milliseconds 100
        return (New-Ok ([ordered]@{ refused = $false; text = $val; seq = $seqAfter }))
    }
    $curText = ''
    $curSeq = [uint32]0
    $ownerPid = [uint32]0
    $ownerProc = ''
    if (-not [WvmNative]::GetClipboardTextAndSeq([ref]$curText, [ref]$curSeq, [ref]$ownerPid, [ref]$ownerProc)) {
        return (New-Err 'CLIPBOARD_READ_FAILED' 'failed to open Windows clipboard for read')
    }
    $fg = [WvmNative]::Foreground()
    New-Ok ([ordered]@{ text = $curText; seq = $curSeq; ownerPid = $ownerPid; ownerProcess = $ownerProc; fgHwnd = $(if ($fg) { $fg.Hwnd } else { 0 }); fgPid = $(if ($fg) { $fg.Pid } else { 0 }); fgTitle = $(if ($fg) { $fg.Title } else { '' }) })
}

$script:UiaLoaded = $false
function Ensure-UiaLoaded {
    if (-not $script:UiaLoaded) {
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        $script:UiaLoaded = $true
    }
}

$DesktopCommands['fg'] = { param($req)
    New-Ok ([ordered]@{ foreground = [WvmNative]::Foreground(); cursor = [WvmNative]::Cursor() })
}

$DesktopCommands['hittest'] = { param($req)
    $x = [int](Arg $req 'x'); $y = [int](Arg $req 'y')
    New-Ok ([ordered]@{
        point = [ordered]@{ x = $x; y = $y }
        root = [WvmNative]::HitWindow($x, $y, $true)
        direct = [WvmNative]::HitWindow($x, $y, $false)
    })
}

$DesktopCommands['repair-tray-overflow'] = { param($req)
    $rawHwnd = Arg $req 'hwnd' $null
    if ($null -eq $rawHwnd -or $rawHwnd -is [bool] -or -not ($rawHwnd -is [int] -or $rawHwnd -is [long] -or $rawHwnd -is [string])) {
        throw 'repair-tray-overflow requires a positive integer hwnd'
    }
    if ($rawHwnd -is [string] -and $rawHwnd -notmatch '^\s*\d+\s*$') {
        throw "repair-tray-overflow: invalid hwnd '$rawHwnd'"
    }
    $hwnd = [long]$rawHwnd
    if ($hwnd -le 0) { throw "repair-tray-overflow: hwnd must be positive, got $hwnd" }

    $rawPid = Arg $req 'pid' $null
    if ($null -eq $rawPid -or $rawPid -is [bool] -or -not ($rawPid -is [int] -or $rawPid -is [long] -or $rawPid -is [string])) {
        throw 'repair-tray-overflow requires a positive integer pid'
    }
    if ($rawPid -is [string] -and $rawPid -notmatch '^\s*\d+\s*$') {
        throw "repair-tray-overflow: invalid pid '$rawPid'"
    }
    $expectedPid = [int]$rawPid
    if ($expectedPid -le 0) { throw "repair-tray-overflow: pid must be positive, got $expectedPid" }

    $rawClass = Arg $req 'class' $null
    if ($null -eq $rawClass -or -not ($rawClass -is [string]) -or [string]::IsNullOrWhiteSpace($rawClass)) {
        throw 'repair-tray-overflow requires a non-empty string class'
    }
    $expectedClass = [string]$rawClass

    $rawProcess = Arg $req 'process' $null
    if ($null -eq $rawProcess -or -not ($rawProcess -is [string]) -or [string]::IsNullOrWhiteSpace($rawProcess)) {
        throw 'repair-tray-overflow requires a non-empty string process'
    }
    $expectedProcess = [string]$rawProcess

    $hPtr = [IntPtr]$hwnd
    $exists = [bool][WvmNative]::IsWindow($hPtr)
    $actual = $null
    if ($exists) {
        $actual = [WvmNative]::Describe($hwnd)
        if (-not [WvmNative]::IsWindow($hPtr)) {
            $exists = $false
            $actual = $null
        }
    }
    $idMatch = $false
    if ($exists -and $null -ne $actual) {
        $classOk = [string]::Equals([string]$actual.Class, $expectedClass, [System.StringComparison]::Ordinal)
        $pidOk = ([int]$actual.Pid -eq $expectedPid)
        $procOk = [string]::Equals([string]$actual.Process, $expectedProcess, [System.StringComparison]::OrdinalIgnoreCase)
        $idMatch = ($classOk -and $pidOk -and $procOk)
    }
    if (-not $idMatch) {
        return (New-Ok ([ordered]@{
            refused = $true
            reason = 'identity-changed'
            expected = [ordered]@{
                hwnd = $hwnd
                pid = $expectedPid
                class = $expectedClass
                process = $expectedProcess
            }
            actual = $actual
            touched = $false
        }))
    }

    $wasMinimized = [bool][WvmNative]::IsIconic($hPtr)
    $wasVisible = [bool][WvmNative]::IsWindowVisible($hPtr)
    # ``restored`` means "not minimized" - the state the chevron needs. Explorer may hide the flyout again right
    # after SW_RESTORE, so visibility is not part of it (waiting for it spent the whole timeout and misreported).
    $restored = (-not $wasMinimized)
    $touched = $false
    $how = 'none'
    if ($wasMinimized) {
        $touched = $true
        [void][WvmNative]::ShowWindow($hPtr, 9)
        $restoreClock = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            if (-not [WvmNative]::IsWindow($hPtr)) { break }
            if (-not [WvmNative]::IsIconic($hPtr)) {
                $restored = $true
                break
            }
            if ($restoreClock.ElapsedMilliseconds -ge 1500) { break }
            Start-Sleep -Milliseconds 50
        }
    }
    if ($wasVisible) { $touched = $true }

    if ($touched) {
        $fg = [WvmNative]::Foreground()
        if ($null -ne $fg -and [long]$fg.Hwnd -eq $hwnd) {
            $mode = Get-InputMode
            if ($mode -eq 'post') {
                [void][WvmNative]::PostCombo($hwnd, [WvmNative]::ResolveCombo('escape'), $true)
            } else {
                [WvmNative]::Key('escape')
            }
            $how = 'escape-' + $mode
        } else {
            [void][WvmNative]::ShowWindow($hPtr, 0)
            $how = 'sw-hide'
        }
    }

    $closeClock = [Diagnostics.Stopwatch]::StartNew()
    $finalExists = $false
    $finalMinimized = $false
    $finalVisible = $false
    while ($true) {
        $finalExists = [bool][WvmNative]::IsWindow($hPtr)
        if (-not $finalExists) {
            $finalMinimized = $false
            $finalVisible = $false
            break
        }
        $finalMinimized = [bool][WvmNative]::IsIconic($hPtr)
        $finalVisible = [bool][WvmNative]::IsWindowVisible($hPtr)
        if ((-not $finalVisible) -or $finalMinimized) {
            if (-not [WvmNative]::IsWindow($hPtr)) {
                $finalExists = $false
                $finalMinimized = $false
                $finalVisible = $false
            }
            break
        }
        if ($closeClock.ElapsedMilliseconds -ge 1500) { break }
        Start-Sleep -Milliseconds 50
    }
    # ``closed`` = nothing is in the way any more: the window is gone, or hidden and not minimized. A window that is
    # still minimized is the broken state this command exists to clear, so it is never reported as closed.
    $closed = (-not $finalExists) -or ((-not $finalVisible) -and (-not $finalMinimized))
    New-Ok ([ordered]@{
        refused = $false
        touched = $touched
        hwnd = $hwnd
        class = $expectedClass
        pid = $expectedPid
        process = $expectedProcess
        wasMinimized = $wasMinimized
        wasVisible = $wasVisible
        restored = $restored
        how = $how
        closed = $closed
        final = [ordered]@{
            exists = $finalExists
            minimized = $finalMinimized
            visible = $finalVisible
        }
        foreground = [WvmNative]::Foreground()
    })
}

$DesktopCommands['menu'] = { param($req)
    $procName = [string](Arg $req 'process' 'CalDesk')
    $pidFilter = [int](Arg $req 'pid' 0)
    $menus = @([WvmNative]::PopupMenuWindows($procName, $pidFilter))
    $items = @([WvmNative]::MenuItems($procName, $pidFilter))
    New-Ok ([ordered]@{
        count = $items.Count
        items = $items
        menuWindow = $(if ($menus.Count -gt 0) { $menus[0] } else { $null })
        menuWindows = $menus
    })
}

$DesktopCommands['stop-explorer-if-quiet'] = { param($req)
    $mySession = (Get-Process -Id $PID).SessionId
    $fileOpClasses = @('cabinetwclass', 'explorewclass', 'operationstatuswindow', 'operatestatuswindow', 'progressdialog')
    $fileOpTitleRx = '\u590D\u5236|\u79FB\u52A8|\u5220\u9664|\u6B63\u5728|\u66FF\u6362|\u8DF3\u8FC7|\u51B2\u7A81|copy|move|delet|progress|replace|skip|conflict'
    $urls = @()
    $folderCount = -1
    $comError = $null
    $sh = $null
    try {
        $sh = New-Object -ComObject Shell.Application
        foreach ($w in $sh.Windows()) { $urls += [string]$w.LocationURL }
        $folderCount = $urls.Count
    } catch {
        $folderCount = -1
        $comError = $_.Exception.Message
    } finally {
        if ($null -ne $sh) {
            try { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($sh) } catch { }
        }
    }
    $procs = @(Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $mySession })
    $sessionPids = @($procs | ForEach-Object { [int]$_.Id })
    $allExpWins = @([WvmNative]::Windows(0, '', 'explorer', $true))
    $busyWins = @()
    foreach ($w in $allExpWins) {
        if ($sessionPids.Count -gt 0 -and -not ($sessionPids -contains [int]$w.Pid)) { continue }
        $cls = ([string]$w.Class).ToLowerInvariant()
        $ttl = [string]$w.Title
        if (($fileOpClasses -contains $cls) -or ($ttl -imatch $fileOpTitleRx)) {
            $busyWins += [ordered]@{ hwnd = [long]$w.Hwnd; pid = [int]$w.Pid; class = [string]$w.Class; title = $ttl }
        }
    }
    if ($folderCount -ne 0 -or $busyWins.Count -gt 0) {
        return (New-Ok ([ordered]@{
            stopped = $false
            conflict = $true
            sessionId = $mySession
            folderWindows = $folderCount
            folderWindowUrls = $urls
            fileOperationWindows = $busyWins
            comError = $comError
            pids = $sessionPids
        }))
    }
    if ($sessionPids.Count -eq 0) {
        return (New-Ok ([ordered]@{
            stopped = $false
            conflict = $false
            reason = 'no-explorer-in-session'
            sessionId = $mySession
            folderWindows = 0
            folderWindowUrls = @()
            fileOperationWindows = @()
            pids = @()
            stillRunning = @()
        }))
    }
    $stoppedPids = @()
    foreach ($p in $sessionPids) {
        Stop-Process -Id $p -Force -ErrorAction Stop
        $stoppedPids += $p
    }
    $still = @()
    $deadline = (Get-Date).AddMilliseconds(1500)
    do {
        $still = @($stoppedPids | Where-Object { $null -ne (Get-Process -Id $_ -ErrorAction SilentlyContinue) })
        if ($still.Count -eq 0) { break }
        Start-Sleep -Milliseconds 150
    } while ((Get-Date) -lt $deadline)
    New-Ok ([ordered]@{
        stopped = ($still.Count -eq 0)
        conflict = $false
        sessionId = $mySession
        folderWindows = 0
        folderWindowUrls = @()
        fileOperationWindows = @()
        pids = $stoppedPids
        stillRunning = $still
    })
}

$DesktopCommands['children'] = { param($req)
    $hwnd = [long](Arg $req 'hwnd')
    $items = @([WvmNative]::ChildControls($hwnd))
    New-Ok ([ordered]@{ count = $items.Count; items = $items })
}

$DesktopCommands['uia'] = { param($req)
    Ensure-UiaLoaded
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $hwnd = Arg $req 'hwnd' $null
    $procName = Arg $req 'process' 'CalDesk'
    $targetPid = [int](Arg $req 'pid' 0)
    $winTitle = Arg $req 'title' $null
    $exactTitle = [bool](Arg $req 'exactTitle' $false)
    $nameFilter = Arg $req 'name' $null
    $autoIdFilter = Arg $req 'automationId' $null
    $typeFilter = Arg $req 'controlType' $null
    $exact = [bool](Arg $req 'exact' $false)
    $maxItems = [int](Arg $req 'limit' 250)

    $roots = @()
    if ($hwnd) {
        $el = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]([long]$hwnd))
        if ($el) { $roots += $el }
    } else {
        $pids = @()
        if ($targetPid -gt 0) { $pids = @($targetPid) }
        elseif ($procName) { $pids = @(Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }) }
        if ($targetPid -gt 0 -or $procName) {
            foreach ($p in $pids) {
                $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$p)
                $found = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
                for ($i = 0; $i -lt $found.Count; $i++) { $roots += $found.Item($i) }
            }
        } else {
            $found = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
            for ($i = 0; $i -lt $found.Count; $i++) { $roots += $found.Item($i) }
        }
    }

    if ($winTitle) {
        $matched = @()
        foreach ($r in $roots) {
            $rName = ''
            try { $rName = [string]$r.Current.Name } catch { continue }
            $isMatch = if ($exactTitle) { $rName -eq $winTitle } else { $rName -like "*$winTitle*" }
            if ($isMatch) {
                $matched += $r
            } else {
                $winCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
                $subWins = $r.FindAll([System.Windows.Automation.TreeScope]::Children, $winCond)
                for ($j = 0; $j -lt $subWins.Count; $j++) {
                    $sw = $subWins.Item($j)
                    try {
                        $swName = [string]$sw.Current.Name
                        $swMatch = if ($exactTitle) { $swName -eq $winTitle } else { $swName -like "*$winTitle*" }
                        if ($swMatch) { $matched += $sw }
                    } catch { }
                }
            }
        }
        $roots = $matched
    }

    $searchCond = [System.Windows.Automation.Condition]::TrueCondition
    if ($typeFilter) {
        $ctKey = ($typeFilter -replace '^ControlType\.', '')
        $ctMap = @{
            'Button' = [System.Windows.Automation.ControlType]::Button
            'CheckBox' = [System.Windows.Automation.ControlType]::CheckBox
            'ComboBox' = [System.Windows.Automation.ControlType]::ComboBox
            'Document' = [System.Windows.Automation.ControlType]::Document
            'Edit' = [System.Windows.Automation.ControlType]::Edit
            'List' = [System.Windows.Automation.ControlType]::List
            'ListItem' = [System.Windows.Automation.ControlType]::ListItem
            'Menu' = [System.Windows.Automation.ControlType]::Menu
            'MenuItem' = [System.Windows.Automation.ControlType]::MenuItem
            'Pane' = [System.Windows.Automation.ControlType]::Pane
            'RadioButton' = [System.Windows.Automation.ControlType]::RadioButton
            'Tab' = [System.Windows.Automation.ControlType]::Tab
            'TabItem' = [System.Windows.Automation.ControlType]::TabItem
            'Text' = [System.Windows.Automation.ControlType]::Text
            'Window' = [System.Windows.Automation.ControlType]::Window
        }
        if ($ctMap.ContainsKey($ctKey)) {
            $searchCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ctMap[$ctKey])
        }
    }

    $items = @()
    $scanned = 0; $skipped = 0; $rootErrors = 0; $truncated = $false
    foreach ($w in $roots) {
        try {
            $wName = [string]$w.Current.Name
            $wHwnd = [long]$w.Current.NativeWindowHandle
            $wPid = [int]$w.Current.ProcessId
            $all = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $searchCond)
        } catch { $rootErrors++; continue }
        for ($i = 0; $i -lt $all.Count; $i++) {
            $scanned++
            try {
                $e = $all.Item($i)
                $cur = $e.Current
                $elName = [string]$cur.Name
                $elId = [string]$cur.AutomationId
                $elClass = [string]$cur.ClassName
                $elType = [string]$cur.ControlType.ProgrammaticName
                $shortType = $elType -replace '^ControlType\.', ''
                if ($nameFilter) {
                    if ($exact) { if ($elName -ne $nameFilter) { continue } }
                    elseif ($elName -notlike "*$nameFilter*") { continue }
                }
                if ($autoIdFilter -and $elId -ne $autoIdFilter) { continue }
                if ($typeFilter -and $shortType -ne $typeFilter -and $elType -ne $typeFilter) { continue }
                if ($items.Count -ge $maxItems) { $truncated = $true; break }

                $r = $cur.BoundingRectangle
                $rectObj = $null
                if (-not [double]::IsNaN($r.Left) -and -not [double]::IsInfinity($r.Left) -and
                    -not [double]::IsNaN($r.Width) -and -not [double]::IsInfinity($r.Width) -and
                    $r.Width -gt 0 -and $r.Height -gt 0) {
                    $rx = [int][math]::Round($r.Left); $ry = [int][math]::Round($r.Top)
                    $rw = [int][math]::Round($r.Width); $rh = [int][math]::Round($r.Height)
                    $rectObj = [ordered]@{ x = $rx; y = $ry; width = $rw; height = $rh; cx = [int][math]::Round($r.Left + $r.Width / 2.0); cy = [int][math]::Round($r.Top + $r.Height / 2.0) }
                }

                $val = $null; $valTrunc = $null
                $vp = $null
                if ($e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) {
                    try {
                        $val = Normalize-EditorText ([string]$vp.Current.Value)
                        $valTrunc = $false
                    } catch { }
                } elseif ($shortType -eq 'Edit' -or $shortType -eq 'Document') {
                    $txtp = $null
                    if ($e.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$txtp)) {
                        try {
                            $capProbe = [string]$txtp.DocumentRange.GetText(4098)
                            if ($capProbe.Length -gt 4096) {
                                $valTrunc = $true
                                $cut = 4096
                                if ([char]::IsHighSurrogate($capProbe[4095])) { $cut = 4095 }
                                $val = Normalize-EditorText ($capProbe.Substring(0, $cut))
                            } else {
                                $valTrunc = $false
                                $val = Normalize-EditorText $capProbe
                            }
                        } catch { }
                    }
                }
                if ($null -eq $val -and $elClass -eq 'Edit' -and [long]$cur.NativeWindowHandle -gt 0) {
                    $ed = [WvmNative]::ReadEditText([long]$cur.NativeWindowHandle, 4096)
                    if ($ed.Ok) {
                        $valTrunc = [bool]$ed.Truncated
                        if (-not $ed.Truncated) { $val = $ed.Text }
                    }
                }
                $tog = $null
                $tp = $null
                if ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) {
                    try { $tog = [string]$tp.Current.ToggleState } catch { }
                }

                $items += [ordered]@{
                    windowHwnd = $wHwnd; windowTitle = $wName; pid = $wPid
                    name = $elName; automationId = $elId; className = $elClass
                    controlType = $shortType; isEnabled = [bool]$cur.IsEnabled
                    isOffscreen = [bool]$cur.IsOffscreen; hasFocus = [bool]$cur.HasKeyboardFocus
                    value = $val; valueTruncated = $valTrunc; toggleState = $tog; rect = $rectObj
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {
                $skipped++; continue
            } catch [System.Runtime.InteropServices.COMException] {
                $skipped++; continue
            } catch [System.InvalidOperationException] {
                $skipped++; continue
            }
        }
        if ($truncated) { break }
    }
    New-Ok ([ordered]@{ count = $items.Count; items = $items; truncated = $truncated; scanned = $scanned; skipped = $skipped; rootErrors = $rootErrors; foreground = [WvmNative]::Foreground() })
}

function Test-NotepadPidExclusiveVictim([int]$targetPid, [string]$victimToken, [object]$expectedEditorText = $null, [bool]$hasExpectedEditorText = $false) {
    if ($targetPid -le 0 -or -not $victimToken) { return $false }
    try {
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$targetPid" -ErrorAction Stop
        if (-not $cim -or [string]$cim.Name -ine 'notepad.exe') { return $false }
        $cl = [string]$cim.CommandLine
        if ($cl.IndexOf($victimToken, [System.StringComparison]::Ordinal) -lt 0) { return $false }
    } catch { return $false }

    Ensure-UiaLoaded
    $visWins = @([WvmNative]::Windows($targetPid, '', '', $false))
    $allWins = @([WvmNative]::Windows($targetPid, '', '', $true))
    $visHwnds = New-Object 'System.Collections.Generic.HashSet[long]'
    foreach ($vw in $visWins) { [void]$visHwnds.Add([long]$vw.Hwnd) }
    $tabCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)

    $checkedHwnds = New-Object 'System.Collections.Generic.HashSet[long]'
    foreach ($w in @($visWins + $allWins)) {
        $wh = [long]$w.Hwnd
        if (-not $checkedHwnds.Add($wh)) { continue }
        $cls = [string]$w.Class
        if ($cls -eq 'MSCTFIME UI' -or $cls -eq 'IME') { continue }
        $title = [string]$w.Title
        $hasArea = ([int]$w.Width -gt 0 -and [int]$w.Height -gt 0)
        $isDoc = $visHwnds.Contains($wh) -or ($cls -eq 'Notepad') -or ($title.Trim().Length -gt 0 -and $hasArea)
        if (-not $isDoc) { continue }
        if ($title.IndexOf($victimToken, [System.StringComparison]::Ordinal) -lt 0) { return $false }
        try {
            $el = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$wh)
            if ($null -eq $el) { return $false }
            $tabs = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tabCond)
            if ($tabs.Count -gt 1) { return $false }
            if ($tabs.Count -eq 1) {
                $tName = [string]$tabs.Item(0).Current.Name
                if ([string]::IsNullOrWhiteSpace($tName) -or $tName.IndexOf($victimToken, [System.StringComparison]::Ordinal) -lt 0) {
                    return $false
                }
            }
        } catch { return $false }
        if (-not $hasExpectedEditorText) { return $false }
        if ($null -eq $expectedEditorText) { return $false }
        $expNorm = Normalize-EditorText ([string]$expectedEditorText)
        $cap = [Math]::Max(4096, $expNorm.Length * 2 + 4)
        $ed = Get-EditorTextState $wh $cap
        if (-not $ed.ok -or $ed.truncated -or (-not [string]::Equals([string]$ed.text, $expNorm, [System.StringComparison]::Ordinal))) {
            return $false
        }
    }
    return $true
}

$DesktopCommands['kill'] = { param($req)
    Ensure-ProcHelper
    $ids = @(Arg $req 'pids' @() | ForEach-Object { [int]$_ })
    $name = [string](Arg $req 'name' '')
    $tok = [string](Arg $req 'requireVictimToken' '')
    $hasExpectedEditor = HasArg $req 'requireEditorText'
    $expectedEditor = $(if ($hasExpectedEditor) { $req.args.requireEditorText } else { $null })
    $expectedLeaves = ''
    if ($ids.Count -eq 0 -and $name) {
        $ids = @(Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
        if ($ids.Count -eq 0) {
            return (New-Ok ([ordered]@{ killed = @(); remaining = 0; refused = $false; errors = @() }))
        }
        $expectedLeaves = $name + '.exe'
    }
    if ($ids.Count -eq 0) {
        return (New-Ok ([ordered]@{ killed = @(); remaining = 0; refused = $true; reason = 'missing-pid-or-token'; errors = @() }))
    }
    if ($name -and -not $expectedLeaves) { $expectedLeaves = $name + '.exe' }
    $hasNotepadPid = $false
    foreach ($cid in $ids) {
        $cp = Get-Process -Id $cid -ErrorAction SilentlyContinue
        if ($cp -and $cp.ProcessName -match '(?i)^notepad') { $hasNotepadPid = $true; break }
    }
    $requireVictim = [bool]($tok -or $name -match '(?i)^notepad' -or $hasNotepadPid)
    if ($requireVictim -and -not $tok) {
        return (New-Ok ([ordered]@{ killed = @(); remaining = $ids.Count; refused = $true; reason = 'missing-pid-or-token'; errors = @() }))
    }
    if ($requireVictim) { $expectedLeaves = 'notepad.exe' }
    $killed = @()
    $errors = @()
    foreach ($id in $ids) {
        $startUtc = ''
        $h = [WvmProc]::OpenValidated($id, $expectedLeaves, '', [ref]$startUtc)
        if ($h -eq [IntPtr]::Zero) { continue }
        try {
            if ($requireVictim -and -not (Test-NotepadPidExclusiveVictim $id $tok $expectedEditor $hasExpectedEditor)) {
                return (New-Ok ([ordered]@{ killed = $killed; remaining = @(Get-Process -Id ([int[]]$ids) -ErrorAction SilentlyContinue).Count; refused = $true; reason = 'unrelated-notepad-content'; errors = $errors }))
            }
            if (-not [WvmProc]::IsStillValid($h, $startUtc)) { continue }
            if ([WvmProc]::TerminateHandle($h)) {
                $killed += $id
            } else {
                $errors += ('pid ' + $id + ': TerminateProcess failed')
            }
        } finally {
            [WvmProc]::Close($h)
        }
    }
    $deadline = (Get-Date).AddSeconds(5)
    $remaining = @(Get-Process -Id ([int[]]$ids) -ErrorAction SilentlyContinue)
    while ((Get-Date) -lt $deadline -and $remaining.Count -gt 0) { Start-Sleep -Milliseconds 200; $remaining = @(Get-Process -Id ([int[]]$ids) -ErrorAction SilentlyContinue) }
    New-Ok ([ordered]@{ killed = $killed; remaining = $remaining.Count; refused = $false; errors = $errors })
}

$DesktopCommands['stop'] = { param($req)
    $actTok = [string](Arg $req 'activeLockToken' '')
    $inProof = [string](Arg $req 'gateProof' '')
    if (Test-GateProof $inProof) {
        $lockChk = Test-ScenarioLockAllowsAgent $actTok
        if (-not $lockChk.allowed) {
            return (New-Err 'AGENT_LOCKED' ('refusing desktop stop while guest lock is held: ' + $lockChk.lockPath))
        }
        $script:StopRequested = $true
        return (New-Ok ([ordered]@{ stopping = $true; pid = $PID }))
    }
    $localGate = $null
    try {
        $localGate = Enter-ScenarioGate 90
    } catch {
        return (New-Err 'AGENT_MUTEX_TIMEOUT' $_.Exception.Message)
    }
    $lockChk = Test-ScenarioLockAllowsAgent $actTok
    if (-not $lockChk.allowed) {
        Exit-ScenarioGate $localGate
        return (New-Err 'AGENT_LOCKED' ('refusing desktop stop while guest lock is held: ' + $lockChk.lockPath))
    }
    if ($null -eq $script:StopGateStream) {
        $script:StopGateStream = $localGate
    } else {
        Exit-ScenarioGate $localGate
    }
    $script:StopRequested = $true
    New-Ok ([ordered]@{ stopping = $true; pid = $PID })
}

function Invoke-DesktopCommand($req) {
    $name = [string]$req.cmd
    if (-not $DesktopCommands.ContainsKey($name)) { return (New-Err 'UNKNOWN_COMMAND' "desktop command not supported: $name") }
    $out = @(& ($DesktopCommands[$name]) $req)
    if ($out.Count -eq 0) { throw "command $name returned nothing" }
    return $out[-1]
}

# ----------------------------------------------------------------------------- host commands (relay)

$HostCommands = @{}

$HostCommands['ping'] = { param($req)
    New-Ok ([ordered]@{ role = 'relay'; pid = $PID; session = (Get-Process -Id $PID).SessionId; user = "$env:USERDOMAIN\$env:USERNAME"; computer = $env:COMPUTERNAME })
}

$HostCommands['info'] = { param($req)
    $os = Get-CimInstance Win32_OperatingSystem
    $cs = Get-CimInstance Win32_ComputerSystem
    $cpuName = $null
    try { $cpuName = [string](Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1 -ExpandProperty Name) } catch { }
    $agent = Get-AgentState
    if ($agent -and -not (Test-AgentPort $agent)) { $agent = $null }
    $appliedDpi = $null
    try { $appliedDpi = (Get-ItemProperty 'HKCU:\Control Panel\Desktop\WindowMetrics' -ErrorAction Stop).AppliedDPI } catch { }
    New-Ok ([ordered]@{
        computer = $env:COMPUTERNAME
        user = "$env:USERDOMAIN\$env:USERNAME"
        elevated = Test-Elevated
        powershell = $PSVersionTable.PSVersion.ToString()
        os = [ordered]@{
            caption = $os.Caption; version = $os.Version; build = $os.BuildNumber
            displayLanguage = (Get-UICulture).Name; culture = (Get-Culture).Name; systemLocale = (Get-WinSystemLocale).Name
            userLanguages = @(Get-WinUserLanguageList | ForEach-Object { $_.LanguageTag })
        }
        machine = [ordered]@{ memoryGB = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1); logicalProcessors = $cs.NumberOfLogicalProcessors; cpu = $cpuName }
        drives = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { [ordered]@{ drive = $_.DeviceID; freeGB = [math]::Round($_.FreeSpace / 1GB, 1); sizeGB = [math]::Round($_.Size / 1GB, 1) } })
        video = @(Get-CimInstance Win32_VideoController | ForEach-Object { [ordered]@{ name = $_.Name; width = $_.CurrentHorizontalResolution; height = $_.CurrentVerticalResolution } })
        interactive = Get-InteractiveSession
        appliedDpi = $appliedDpi
        dotnetRuntimes = @(Get-DotnetRuntimes)
        cjkFonts = @(Get-ChildItem (Join-Path $env:SystemRoot 'Fonts') -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(msyh|simhei|simsun|Deng|simkai|simfang)' } | ForEach-Object { $_.Name })
        agent = $agent
        app = Get-CurrentApp
        root = $Root
    })
}

$HostCommands['app'] = { param($req)
    $app = Get-CurrentApp
    if (-not $app) { return (New-Err 'APP_NOT_INSTALLED' 'no install record; run: python3 tools/winvm.py install') }
    New-Ok $app
}

$HostCommands['shell'] = { param($req)
    $script = [string](Arg $req 'script' '')
    if (-not $script) { throw 'script is empty' }
    $ErrorActionPreference = 'Continue'
    $text = (& ([scriptblock]::Create($script)) *>&1 | Out-String)
    New-Ok ([ordered]@{ text = [string]$text })
}

$HostCommands['ps'] = { param($req)
    $name = [string](Arg $req 'name' 'CalDesk')
    $processes = @(Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        $start = $null; $startUtc = $null; $path = $null; $cpuMs = $null; $privateMB = $null; $handles = $null
        try {
            $st = $_.StartTime
            $start = $st.ToString('o')
            $startUtc = $st.ToUniversalTime().ToString('o')
        } catch { }
        try { $path = $_.Path } catch { }
        try { $cpuMs = [math]::Round($_.TotalProcessorTime.TotalMilliseconds, 1) } catch { }
        try { $privateMB = [math]::Round($_.PrivateMemorySize64 / 1MB, 1) } catch { }
        try { $handles = $_.HandleCount } catch { }
        [ordered]@{
            id = $_.Id; name = $_.ProcessName; session = $_.SessionId; startTime = $start; startTimeUtc = $startUtc; path = $path; title = $_.MainWindowTitle
            workingSetMB = [math]::Round($_.WorkingSet64 / 1MB, 1); responding = $_.Responding; threads = $_.Threads.Count
            cpuMs = $cpuMs; privateMB = $privateMB; handles = $handles
        }
    })
    New-Ok ([ordered]@{ count = $processes.Count; processes = $processes })
}

$HostCommands['kill'] = { param($req)
    $ids = @(Arg $req 'pids' @() | ForEach-Object { [int]$_ })
    $hasName = (HasArg $req 'name') -and ($null -ne $req.args.name) -and ([string]$req.args.name -ne '')
    $name = $(if ($hasName) { [string]$req.args.name } elseif ($ids.Count -eq 0) { 'CalDesk' } else { '' })
    if (HasArg $req 'requireVictimToken') {
        $tok = [string](Arg $req 'requireVictimToken' '')
        if ($ids.Count -eq 0 -or -not $tok) {
            return (New-Ok ([ordered]@{ killed = @(); remaining = $ids.Count; refused = $true; reason = 'missing-pid-or-token'; errors = @() }))
        }
        return (Send-ToAgent $req)
    }
    Ensure-ProcHelper
    $expStartMap = Arg $req 'expectedStartUtcByPid' $null
    $expPathMap = Arg $req 'expectedPathsByPid' $null
    $hasStartOrPathGuard = ($null -ne $expStartMap) -or ($null -ne $expPathMap)
    if ($ids.Count -eq 0) {
        if ($hasStartOrPathGuard) {
            return (New-Ok ([ordered]@{ killed = @(); remaining = 0; refused = $true; reason = 'missing-pids-for-guarded-kill'; errors = @() }))
        }
        $ids = @(Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    }
    $expectedLeaves = $(if ($name) { $name + '.exe' } else { '' })
    $killedMeta = @()
    $failedMeta = @()
    $skipped = @()
    $errors = @()
    foreach ($id in $ids) {
        $key = [string]$id
        $wantStart = ''
        $wantPath = ''
        if ($null -ne $expStartMap -and $expStartMap.PSObject.Properties[$key]) {
            $wantStart = [string]$expStartMap.$key
        }
        if ($null -ne $expPathMap -and $expPathMap.PSObject.Properties[$key]) {
            $wantPath = [string]$expPathMap.$key
        }
        if ($hasStartOrPathGuard -and -not $wantStart -and -not $wantPath) {
            $skipped += $id
            continue
        }
        $actualStart = ''
        $actualPath = ''
        $h = [WvmProc]::OpenValidatedWithPath($id, $expectedLeaves, $wantPath, $wantStart, [ref]$actualStart, [ref]$actualPath)
        if ($h -eq [IntPtr]::Zero) {
            if ($null -ne (Get-Process -Id $id -ErrorAction SilentlyContinue)) { $skipped += $id }
            continue
        }
        try {
            if (-not [WvmProc]::IsStillValid($h, $actualStart)) { continue }
            if ([WvmProc]::TerminateHandle($h)) {
                $killedMeta += @{ pid = $id; start = $actualStart; path = $actualPath }
            } else {
                $failedMeta += @{ pid = $id; start = $actualStart; path = $actualPath }
                $errors += ('pid ' + $id + ': TerminateProcess failed')
            }
        } finally {
            [WvmProc]::Close($h)
        }
    }
    $deadline = (Get-Date).AddSeconds(5)
    $liveMatchCount = {
        $n = 0
        foreach ($km in @($killedMeta + $failedMeta)) {
            $s2 = ''; $p2 = ''
            $h2 = [WvmProc]::OpenValidatedWithPath([int]$km.pid, $expectedLeaves, [string]$km.path, [string]$km.start, [ref]$s2, [ref]$p2)
            if ($h2 -ne [IntPtr]::Zero) { [WvmProc]::Close($h2); $n++ }
        }
        return $n
    }
    $rem = & $liveMatchCount
    while ((Get-Date) -lt $deadline -and $rem -gt 0) { Start-Sleep -Milliseconds 200; $rem = & $liveMatchCount }
    $totalRem = $rem + $skipped.Count
    $wasRefused = ($skipped.Count -gt 0 -or $errors.Count -gt 0)
    $refReason = $(if ($skipped.Count -gt 0) { 'target-skipped-or-validation-failed' } elseif ($errors.Count -gt 0) { 'terminate-failed' } else { $null })
    New-Ok ([ordered]@{ killed = @($killedMeta | ForEach-Object { $_.pid }); skipped = $skipped; remaining = $totalRem; refused = $wasRefused; reason = $refReason; errors = $errors })
}

$HostCommands['events'] = { param($req)
    $hours = [double](Arg $req 'hours' 24)
    $max = [int](Arg $req 'count' 30)
    $pattern = [string](Arg $req 'pattern' 'CalDesk')
    $events = @()
    $queryErrors = @()
    try {
        $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddHours(-$hours) } -ErrorAction Stop |
            Where-Object { $_.ProviderName -match '^(\.NET Runtime|Application Error|Application Hang|Windows Error Reporting)$' -and $_.Message -match [regex]::Escape($pattern) } |
            Select-Object -First $max | ForEach-Object { [ordered]@{ time = $_.TimeCreated.ToString('o'); provider = $_.ProviderName; id = $_.Id; message = $_.Message } })
    } catch {
        if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') {
            $queryErrors += ('Get-WinEvent: ' + $_.Exception.Message)
        }
    }
    $reports = @()
    foreach ($dir in @("$env:LOCALAPPDATA\Microsoft\Windows\WER\ReportArchive", "$env:LOCALAPPDATA\Microsoft\Windows\WER\ReportQueue", "$env:ProgramData\Microsoft\Windows\WER\ReportArchive", "$env:ProgramData\Microsoft\Windows\WER\ReportQueue")) {
        try {
            if (Test-Path -LiteralPath $dir -ErrorAction Stop) {
                $reports += @(Get-ChildItem -LiteralPath $dir -Directory -ErrorAction Stop | Where-Object { $_.Name -match [regex]::Escape($pattern) } | ForEach-Object { [ordered]@{ path = $_.FullName; modified = $_.LastWriteTime.ToString('o') } })
            }
        } catch {
            $queryErrors += ('WER(' + $dir + '): ' + $_.Exception.Message)
        }
    }
    New-Ok ([ordered]@{ hours = $hours; events = $events; werReports = $reports; errors = $queryErrors })
}

$HostCommands['logs'] = { param($req)
    $lines = [int](Arg $req 'lines' 80)
    $all = [bool](Arg $req 'all' $false)
    $filter = Arg $req 'file' $null
    $dirs = @()
    $app = Get-CurrentApp
    if ($app -and $app.dest) { $dirs += (Join-Path ([string]$app.dest) 'logs') }
    $dirs += (Join-Path $env:APPDATA 'CalDesk')
    $files = @($dirs | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-ChildItem -LiteralPath $_ -File -Filter '*.log' -ErrorAction SilentlyContinue } | Sort-Object LastWriteTime)
    if ($filter) { $files = @($files | Where-Object { $_.Name -like "*$filter*" }) }
    $text = ''
    if ($files.Count -gt 0) {
        $selected = @($files)
        if (-not $all) { $selected = @($files[-1]) }
        $chunks = @()
        foreach ($f in $selected) {
            $chunks += "## $($f.FullName)"
            if ($all) { $chunks += (Get-Content -LiteralPath $f.FullName -Encoding UTF8 -ErrorAction SilentlyContinue) } else { $chunks += (Get-Content -LiteralPath $f.FullName -Encoding UTF8 -Tail $lines -ErrorAction SilentlyContinue) }
        }
        $text = ($chunks -join "`n")
    }
    New-Ok ([ordered]@{
        files = @($files | ForEach-Object { [ordered]@{ path = $_.FullName; size = $_.Length; modified = $_.LastWriteTime.ToString('o') } })
        text = $text
    })
}

$HostCommands['ls'] = { param($req)
    $path = [string](Arg $req 'path' '')
    if (-not $path) { $path = $Root }
    if (-not (Test-Path -LiteralPath $path)) { throw "path not found: $path" }
    $item = Get-Item -LiteralPath $path
    if ($item.PSIsContainer) {
        New-Ok ([ordered]@{ path = $item.FullName; directory = $true; entries = @(Get-ChildItem -LiteralPath $path -Force -ErrorAction SilentlyContinue | ForEach-Object { [ordered]@{ name = $_.Name; directory = $_.PSIsContainer; length = $(if ($_.PSIsContainer) { $null } else { $_.Length }); modified = $_.LastWriteTime.ToString('o') } }) })
    } else {
        New-Ok ([ordered]@{ path = $item.FullName; directory = $false; length = $item.Length; modified = $item.LastWriteTime.ToString('o') })
    }
}

$HostCommands['read'] = { param($req)
    $path = [string](Arg $req 'path' '')
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "file not found: $path" }
    $binary = [bool](Arg $req 'binary' $false)
    if ($binary) {
        New-Ok ([ordered]@{ path = $path; length = (Get-Item -LiteralPath $path).Length; b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) })
    } else {
        New-Ok ([ordered]@{ path = $path; length = (Get-Item -LiteralPath $path).Length; text = [string](Get-Content -LiteralPath $path -Raw -Encoding UTF8) })
    }
}

function Resolve-SettingsPath {
    $p = Join-Path $env:APPDATA 'CalDesk\settings.json'
    if (Test-Path -LiteralPath $p) { return $p }
    return $null
}

$HostCommands['settings'] = { param($req)
    $path = Resolve-SettingsPath
    $candidates = @(Join-Path $env:APPDATA 'CalDesk\settings.json')
    $text = $null
    if ($path) { $text = [string](Get-Content -LiteralPath $path -Raw -Encoding UTF8) }
    New-Ok ([ordered]@{ path = $path; candidates = $candidates; text = $text })
}

$HostCommands['install'] = { param($req)
    $srcExe = [string](Arg $req 'exe' '')
    $zip = [string](Arg $req 'zip' '')
    $expected = [string](Arg $req 'sha256' '')
    $dest = [string](Arg $req 'dest' '')
    $fresh = [bool](Arg $req 'fresh' $false)
    if (-not $dest) { throw 'dest is required' }
    $artifact = if ($srcExe) { $srcExe } else { $zip }
    if (-not $artifact -or -not (Test-Path -LiteralPath $artifact)) { throw "artifact not found: $artifact" }
    $actual = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($expected -and $actual -ne $expected.ToLowerInvariant()) { throw "sha256 mismatch: expected $expected, got $actual" }
    Get-Process -Name CalDesk -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $deadline = (Get-Date).AddSeconds(8)
    while ((Get-Date) -lt $deadline -and @(Get-Process -Name CalDesk -ErrorAction SilentlyContinue).Count -gt 0) { Start-Sleep -Milliseconds 200 }
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    if ($fresh) {
        Get-ChildItem -LiteralPath $dest -Force | Remove-Item -Recurse -Force
    }
    $exe = Join-Path $dest 'CalDesk.exe'
    if ($srcExe) {
        Copy-Item -LiteralPath $srcExe -Destination $exe -Force
        icacls $exe /reset | Out-Null
    } else {
        $payload = Join-Path $Root 'payload'
        $staging = Join-Path $payload ('extract-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $staging | Out-Null
        Expand-Archive -LiteralPath $zip -DestinationPath $staging -Force
        $top = @(Get-ChildItem -LiteralPath $staging -Force)
        $source = $staging
        if ($top.Count -eq 1 -and $top[0].PSIsContainer) { $source = $top[0].FullName }
        if (-not (Test-Path -LiteralPath (Join-Path $source 'CalDesk.exe'))) { throw 'CalDesk.exe is missing in the archive' }
        Get-ChildItem -LiteralPath $source -Force | Move-Item -Destination $dest -Force
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
    $version = $null
    try { $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion } catch { }
    $record = [ordered]@{ exe = $exe; dest = $dest; version = $version; artifact = $artifact; sha256 = $actual; installedAt = (Get-Date).ToString('o'); fresh = $fresh }
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    [IO.File]::WriteAllText($CurrentJson, (To-Json $record), (New-Object Text.UTF8Encoding($false)))
    New-Ok $record
}

$HostCommands['reset-config'] = { param($req)
    $paths = @(Join-Path $env:APPDATA 'CalDesk')
    $removed = @()
    foreach ($p in $paths) {
        if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force; $removed += $p }
    }
    New-Ok ([ordered]@{ removed = $removed })
}

function Test-ScenarioLockAllowsAgent([string]$activeLockToken) {
    $bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
    $lockPath = Join-Path $bakBase 'scenario.lock'
    if (-not (Test-Path -LiteralPath $lockPath)) { return @{ allowed = $true; lockPath = $lockPath } }
    $holderTok = ''
    try {
        $rawLock = [IO.File]::ReadAllText($lockPath, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json -ErrorAction Stop
        if ($rawLock -and $rawLock.token) { $holderTok = [string]$rawLock.token }
    } catch { }
    if (-not $activeLockToken -or -not $holderTok -or $holderTok -ne $activeLockToken) {
        return @{ allowed = $false; lockPath = $lockPath }
    }
    return @{ allowed = $true; lockPath = $lockPath }
}

$HostCommands['agent-start'] = { param($req)
    $interactive = Get-InteractiveSession
    if (-not $interactive) { return (New-Err 'NO_INTERACTIVE_SESSION' 'no signed-in desktop session (explorer.exe in session > 0); sign in to the VM console and keep it unlocked') }
    $me = "$env:USERDOMAIN\$env:USERNAME"
    if (-not (Test-SameAccount $interactive.user $me)) { return (New-Err 'SESSION_USER_MISMATCH' "the desktop session belongs to $($interactive.user) but SSH is $me; use the same account") }
    $actTok = [string](Arg $req 'activeLockToken' '')
    $gateStream = $null
    try {
        $gateStream = Enter-ScenarioGate 90
    } catch {
        return (New-Err 'AGENT_MUTEX_TIMEOUT' $_.Exception.Message)
    }
    try {
        $lockChk = Test-ScenarioLockAllowsAgent $actTok
        if (-not $lockChk.allowed) {
            return (New-Err 'AGENT_LOCKED' ('refusing agent-start while guest lock is held: ' + $lockChk.lockPath))
        }
        $existing = $null
        try { $existing = Get-AgentState -ThrowOnError -AllowCorruptFallback } catch { return (New-Err 'AGENT_STATE_ERROR' $_.Exception.Message) }
        if ($existing -and (Test-AgentPort $existing)) {
            $proof = New-GateProof
            try {
                $stopPayload = To-Json ([ordered]@{ cmd = 'stop'; args = ([ordered]@{ activeLockToken = $actTok; gateProof = $proof }) })
                try { $null = Invoke-LoopbackHttp ([int]$existing.port) ([string]$existing.token) $stopPayload 5 } catch { }
                Start-Sleep -Milliseconds 800
                $stale = $null
                try { $stale = Get-AgentState -ThrowOnError -AllowCorruptFallback } catch { return (New-Err 'AGENT_STATE_ERROR' $_.Exception.Message) }
                if ($stale) { $null = Stop-ValidatedAgentProcess $stale -ThrowOnCimError }
            } finally {
                Remove-GateProof
            }
        } else {
            $stale = $null
            try { $stale = Get-AgentState -ThrowOnError -AllowCorruptFallback } catch { return (New-Err 'AGENT_STATE_ERROR' $_.Exception.Message) }
            if ($stale) { $null = Stop-ValidatedAgentProcess $stale -ThrowOnCimError }
        }
        Remove-Item -LiteralPath $AgentJson -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force -Path $Root | Out-Null
        $exe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$($script:SelfPath)`" -Mode serve -Root `"$Root`" -IdleMinutes $IdleMinutes"
        $action = New-ScheduledTaskAction -Execute $exe -Argument $arguments -WorkingDirectory $Root
        $principalUser = $interactive.sid
        if (-not $principalUser) { $principalUser = $env:USERNAME }
        $principal = New-ScheduledTaskPrincipal -UserId $principalUser -LogonType Interactive -RunLevel Limited
        Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Force | Out-Null
        Start-ScheduledTask -TaskName $TaskName
        $deadline = (Get-Date).AddSeconds(45)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
            $state = $null
            try { $state = Get-AgentState -ThrowOnError } catch { return (New-Err 'AGENT_STATE_ERROR' $_.Exception.Message) }
            if ($state -and (Test-AgentPort $state)) {
                $ping = $null
                try { $ping = (Invoke-LoopbackHttp ([int]$state.port) ([string]$state.token) '{"cmd":"ping","args":{}}' 10) } catch { }
                return (New-Ok ([ordered]@{ started = $true; agent = $state; task = $TaskName; ping = $ping }))
            }
        }
        $stateText = ''
        try { $stateText = [string](Get-ScheduledTask -TaskName $TaskName | Select-Object TaskName, State | Out-String) } catch { }
        $infoText = ''
        try { $infoText = [string](Get-ScheduledTaskInfo -TaskName $TaskName | Select-Object LastRunTime, LastTaskResult | Out-String) } catch { }
        Remove-Item -LiteralPath $AgentJson -ErrorAction SilentlyContinue
        New-Err 'AGENT_START_TIMEOUT' ("the agent did not come up within 45 s; task: $stateText $infoText log: " + [string](Get-Content -LiteralPath $LogFile -Raw -ErrorAction SilentlyContinue))
    } finally {
        Exit-ScenarioGate $gateStream
    }
}

$HostCommands['agent-stop'] = { param($req)
    $actTok = [string](Arg $req 'activeLockToken' '')
    $inProof = [string](Arg $req 'gateProof' '')
    $parentVerifiedGate = Test-GateProof $inProof
    $gateStream = $null
    if (-not $parentVerifiedGate) {
        try {
            $gateStream = Enter-ScenarioGate 90
        } catch {
            return (New-Err 'AGENT_MUTEX_TIMEOUT' $_.Exception.Message)
        }
    }
    try {
        $lockChk = Test-ScenarioLockAllowsAgent $actTok
        if (-not $lockChk.allowed) {
            return (New-Err 'AGENT_LOCKED' ('refusing to stop resident agent while guest lock is held: ' + $lockChk.lockPath))
        }
        $state = $null
        try {
            $state = Get-AgentState -ThrowOnError -AllowCorruptFallback
        } catch {
            return (New-Err 'AGENT_STOP_FAILED' ('failed validating resident agent state: ' + $_.Exception.Message))
        }
        $stoppedAny = $false
        $forced = $false
        $stoppedPid = $null
        if ($state) {
            $stoppedPid = $state.pid
            $loopProof = $(if ($parentVerifiedGate) { $inProof } else { New-GateProof })
            try {
                $stopPayload = To-Json ([ordered]@{ cmd = 'stop'; args = ([ordered]@{ activeLockToken = $actTok; gateProof = $loopProof }) })
                try { $null = Invoke-LoopbackHttp ([int]$state.port) ([string]$state.token) $stopPayload 5 } catch { }
                $deadline = (Get-Date).AddSeconds(4)
                while ((Get-Date) -lt $deadline) {
                    try {
                        if (-not (Test-ValidatedAgentProcess $state -ThrowOnCimError)) { break }
                    } catch {
                        return (New-Err 'AGENT_STOP_FAILED' ('failed polling resident agent exit: ' + $_.Exception.Message))
                    }
                    Start-Sleep -Milliseconds 200
                }
                try {
                    $forced = Stop-ValidatedAgentProcess $state -ThrowOnCimError
                    if (Test-ValidatedAgentProcess $state -ThrowOnCimError) {
                        return (New-Err 'AGENT_STOP_FAILED' ('resident agent PID ' + $state.pid + ' remained alive after forced stop'))
                    }
                } catch {
                    return (New-Err 'AGENT_STOP_FAILED' ('failed terminating resident agent PID ' + $state.pid + ': ' + $_.Exception.Message))
                }
                $stoppedAny = $true
            } finally {
                if (-not $parentVerifiedGate) { Remove-GateProof }
            }
        }
        $normRoot = [string]$Root.TrimEnd('\', '/')
        $modeRx = '(?i)(?:^|\s)-Mode\s+serve(?:\s|$)'
        $rootRx = '(?i)(?:^|\s)-Root\s+["'']?' + [regex]::Escape($normRoot) + '[\\\/]?["'']?(?:\s|$)'
        $allPs = $null
        $scanErr = $null
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            try {
                $allPs = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop)
                $scanErr = $null
                break
            } catch {
                $scanErr = $_
                Start-Sleep -Milliseconds 100
            }
        }
        if ($null -ne $scanErr) {
            return (New-Err 'AGENT_STOP_FAILED' ('failed scanning processes to verify resident stop: ' + $scanErr.Exception.Message))
        }
        foreach ($p in $allPs) {
            $cl = [string]$p.CommandLine
            if ($cl -and $cl -match '(?i)winvm-agent(?:\.staging\.\d+)?\.ps1' -and $cl -match $modeRx -and $cl -match $rootRx) {
                try {
                    if (Stop-ResidentByPid ([int]$p.ProcessId)) {
                        $stoppedAny = $true
                        $forced = $true
                        if ($null -eq $stoppedPid) { $stoppedPid = [int]$p.ProcessId }
                    }
                } catch {
                    return (New-Err 'AGENT_STOP_FAILED' $_.Exception.Message)
                }
            }
        }
        try {
            $taskInfo = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            if ($taskInfo -and [string]$taskInfo.State -eq 'Running') {
                Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
                $stoppedAny = $true
            }
        } catch { }
        try {
            $afterPs = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop)
            foreach ($p2 in $afterPs) {
                $cl2 = [string]$p2.CommandLine
                if ($cl2 -and $cl2 -match '(?i)winvm-agent(?:\.staging\.\d+)?\.ps1' -and $cl2 -match $modeRx -and $cl2 -match $rootRx) {
                    if (Stop-ResidentByPid ([int]$p2.ProcessId)) {
                        $stoppedAny = $true
                        $forced = $true
                        if ($null -eq $stoppedPid) { $stoppedPid = [int]$p2.ProcessId }
                    }
                }
            }
        } catch {
            return (New-Err 'AGENT_STOP_FAILED' ('failed post-task-stop process verification: ' + $_.Exception.Message))
        }
        Remove-Item -LiteralPath $AgentJson -ErrorAction SilentlyContinue
        if (-not $stoppedAny) { return (New-Ok ([ordered]@{ stopped = $false; reason = 'not running' })) }
        New-Ok ([ordered]@{ stopped = $true; pid = $stoppedPid; forced = $forced })
    } finally {
        Exit-ScenarioGate $gateStream
    }
}

$HostCommands['agent-status'] = { param($req)
    $state = Get-AgentState
    $running = [bool]($state -and (Test-AgentPort $state))
    $task = $null
    try { $task = [string](Get-ScheduledTask -TaskName $TaskName -ErrorAction Stop | Select-Object -ExpandProperty State) } catch { }
    New-Ok ([ordered]@{ running = $running; agent = $state; task = $task; interactive = Get-InteractiveSession; log = ((Get-Content -LiteralPath $LogFile -Tail 20 -ErrorAction SilentlyContinue) -join "`n") })
}

$HostCommands['runtime-check'] = { param($req)
    $runtimes = @(Get-DotnetRuntimes)
    $netcore = @($runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App (\S+)' } | ForEach-Object { $Matches[1] })
    New-Ok ([ordered]@{ runtimes = $runtimes; netCoreApp = $netcore; hasDotnet = ($runtimes.Count -gt 0) })
}

$HostCommands['runtime-install'] = { param($req)
    $version = [string](Arg $req 'version' '')
    if (-not $version) {
        $meta = Invoke-RestMethod -Uri 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json' -UseBasicParsing -TimeoutSec 60
        $version = [string]$meta.'latest-release'
    }
    $name = "dotnet-runtime-$version-win-x64.exe"
    $url = "https://builds.dotnet.microsoft.com/dotnet/Runtime/$version/$name"
    $payload = Join-Path $Root 'payload'
    New-Item -ItemType Directory -Force -Path $payload | Out-Null
    $installer = Join-Path $payload $name
    if (-not (Test-Path -LiteralPath $installer)) {
        Invoke-WebRequest -Uri $url -OutFile $installer -UseBasicParsing -TimeoutSec 900
    }
    $p = Start-Process -FilePath $installer -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
    $runtimes = @(Get-DotnetRuntimes)
    New-Ok ([ordered]@{ version = $version; url = $url; exitCode = $p.ExitCode; runtimes = $runtimes })
}

# ----------------------------------------------------------------------------- serve

function Handle-Client($client, $token) {
    $client.ReceiveTimeout = 120000
    $stream = $client.GetStream()
    try {
        try { $body = Read-HttpRequest $stream } catch {
            if ($_.Exception.Message -like 'client closed the connection*') { return }   # port probe, not an error
            throw
        }
        $m = [regex]::Match($script:RequestHead, '(?im)^Authorization:\s*Bearer\s+(\S+)')
        if (-not $m.Success -or $m.Groups[1].Value -ne $token) {
            Write-HttpResponse $stream '{"ok":false,"error":"UNAUTHORIZED","detail":"bad token"}' 403
            return
        }
        $response = $null
        try {
            $req = $body | ConvertFrom-Json
            $response = Invoke-DesktopCommand $req
        } catch {
            $response = New-Err 'COMMAND_FAILED' (($_.Exception.Message) + "`n" + ($_.ScriptStackTrace))
        }
        Write-HttpResponse $stream (To-Json $response)
    } finally {
        $client.Close()
    }
}

function Start-Serve {
    trap { Add-AgentLog ("fatal: " + ($_ | Out-String)); exit 1 }
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    $script:StartedAt = Get-Date
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    Add-Type -ReferencedAssemblies 'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll' -TypeDefinition $NativeCode
    [WvmNative]::MakeDpiAware()
    $listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), $Port
    $listener.Start()
    $actualPort = $listener.LocalEndpoint.Port
    $bytes = New-Object byte[] 16
    (New-Object System.Security.Cryptography.RNGCryptoServiceProvider).GetBytes($bytes)
    $token = ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''
    Ensure-ProcHelper
    $procStartUtc = ''
    try {
        $sh = [WvmProc]::OpenValidated($PID, '', '', [ref]$procStartUtc)
        if ($sh -ne [IntPtr]::Zero) { [WvmProc]::Close($sh) }
    } catch { }
    if (-not $procStartUtc) {
        try { $procStartUtc = (Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('o') } catch { }
    }
    $state = [ordered]@{
        pid = $PID
        port = $actualPort
        token = $token
        scriptHash = (Get-ScriptHash)
        processStartUtc = $procStartUtc
        session = (Get-Process -Id $PID).SessionId
        user = "$env:USERDOMAIN\$env:USERNAME"
        startedAt = $script:StartedAt.ToString('o')
        idleExitMinutes = $IdleMinutes
    }
    $agentTmp = $AgentJson + '.tmp.' + $PID
    try {
        [IO.File]::WriteAllText($agentTmp, (To-Json $state), (New-Object Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $AgentJson) {
            [IO.File]::Replace($agentTmp, $AgentJson, [NullString]::Value, $true)
        } else {
            [IO.File]::Move($agentTmp, $AgentJson)
        }
    } finally {
        if (Test-Path -LiteralPath $agentTmp) {
            Remove-Item -LiteralPath $agentTmp -Force -ErrorAction SilentlyContinue
        }
    }
    Add-AgentLog "serve started pid=$PID session=$($state.session) port=$actualPort"
    $lastActivity = Get-Date
    try {
        while (-not $script:StopRequested) {
            $pending = $listener.BeginAcceptTcpClient($null, $null)
            $accepted = $false
            while (-not $script:StopRequested) {
                if ($pending.AsyncWaitHandle.WaitOne(1000)) { $accepted = $true; break }
                if (((Get-Date) - $lastActivity).TotalMinutes -ge $IdleMinutes) { break }
            }
            if (-not $accepted) {
                if ($script:StopRequested) { break }
                Add-AgentLog "idle for $IdleMinutes minutes, exiting"
                break
            }
            $client = $listener.EndAcceptTcpClient($pending)
            $lastActivity = Get-Date
            try { Handle-Client $client $token } catch { Add-AgentLog ("request failed: " + ($_ | Out-String)) }
        }
    } finally {
        $listener.Stop()
        Remove-AgentStateIfUnchanged ([pscustomobject]@{ pid = $PID; token = $token })
        Add-AgentLog 'serve stopped'
        if ($null -ne $script:StopGateStream) {
            Exit-ScenarioGate $script:StopGateStream
            $script:StopGateStream = $null
        }
    }
}

# ----------------------------------------------------------------------------- relay

function Start-Relay {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $raw = [Console]::In.ReadLine()
    if ($null -eq $raw) { $raw = '' }
    $response = $null
    try {
        $json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($raw.Trim()))
        $req = $json | ConvertFrom-Json
        $name = [string]$req.cmd
        if ($HostCommands.ContainsKey($name)) {
            $out = @(& ($HostCommands[$name]) $req)
            if ($out.Count -eq 0) { throw "command $name returned nothing" }
            $response = $out[-1]
        } elseif ($DesktopCommands.ContainsKey($name) -and $name -ne 'stop') {
            $response = Send-ToAgent $req
        } else {
            $response = New-Err 'UNKNOWN_COMMAND' "unknown command: $name"
        }
    } catch {
        $response = New-Err 'RELAY_ERROR' (($_.Exception.Message) + "`n" + ($_.ScriptStackTrace))
    }
    if ($response -is [string]) { [Console]::Out.Write($response) } else { [Console]::Out.Write((To-Json $response)) }
}

if ($Mode -eq 'serve') { Start-Serve } else { Start-Relay }
