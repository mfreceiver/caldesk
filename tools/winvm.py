#!/usr/bin/env python3
"""通过 SSH 驱动局域网里的 Windows 11 虚拟机，实机调试 CalDesk（tools/winvm.py）。

角色类似 adb 之于安卓模拟器：本机经 ssh/scp 连到虚拟机，由虚拟机上的 tools/winvm-agent.ps1
代为执行。文件、进程、日志、安装这类操作在 SSH 会话里直接完成；启动程序、截图、按键、点击
这类需要桌面的操作，转交给运行在「已登录桌面会话」里的常驻代理（首次由计划任务拉起，空闲
数小时后自行退出）。

连接：--target 用户@主机 或环境变量 WVM_TARGET；密码登录时用 WVM_PASSWORD_FILE 指向密码
文件（经 sshpass -f 读取，脚本不接触密码内容），否则沿用本机 ssh 配置与密钥。
截图等产物写入 .build/winvm/<日期>/。

示例：
  python3 tools/winvm.py info                        # 虚拟机、运行时、桌面会话、代理、已装应用
  python3 tools/winvm.py agent start                 # 把桌面代理拉进已登录的桌面会话
  python3 tools/winvm.py runtime check               # 检查 .NET 11 运行时
  python3 tools/winvm.py install                     # 发布并推送 release/CalDesk.exe
  python3 tools/winvm.py launch --wait --shot        # 在桌面启动 CalDesk 并截图
  python3 tools/winvm.py windows                     # 列出 CalDesk 窗口与坐标/DPI
  python3 tools/winvm.py zorder --json               # 按 Z 序列出顶层窗口（index 0 = 最顶层），含 Topmost/NoActivate/ToolWindow
  python3 tools/winvm.py logs --lines 80             # 取 %AppData%\\CalDesk\\caldesk.log
  python3 tools/winvm.py smoke --install             # 实机烟测（启动 → 窗口 → 截图 → 日志/崩溃检查）
"""

from __future__ import annotations

import argparse
import base64
import datetime as dt
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

# Local import (tools/ is the script's directory, and on sys.path in the tests): this file is loaded two ways -
# imported as the module ``winvm`` and run as the script (``python3 tools/winvm.py scenario batch3``) - and the
# error ``need`` raises must be the same class in both, see tools/winvm_errors.py.
from winvm_errors import WvmError

ROOT = Path(__file__).resolve().parent.parent
AGENT_PS1 = ROOT / "tools" / "winvm-agent.ps1"
REMOTE_ROOT = "C:/ProgramData/CalDesk/wvm"
REMOTE_ROOT_WIN = REMOTE_ROOT.replace("/", "\\")
DEFAULT_DEST = r"C:\CalDesk"
DEFAULT_PROCESS = "CalDesk"
DEFAULT_RUNTIME_MIN = "11.0.0"
STATE_DIR = ROOT / ".build" / "winvm"
SSH_OPTIONS = [
    "-o", "StrictHostKeyChecking=accept-new",
    "-o", "ConnectTimeout=10",
    "-o", "ServerAliveInterval=15",
    "-o", "ServerAliveCountMax=4",
]
RELAY_COMMAND = (
    "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text "
    f"-File {REMOTE_ROOT_WIN}\\winvm-agent.ps1 -Mode relay"
)
SAFE_RETRY_COMMANDS = frozenset({
    "ping", "info", "app", "ps", "events", "logs", "ls", "read", "settings", "runtime-check", "windows", "zorder", "shot", "wait",
})


def need(response: dict):
    """代理响应 ok 时返回 data，否则抛 WvmError（tools/winvm_errors.py，入口两种加载方式共用同一类）。"""
    if not response.get("ok"):
        raise WvmError(response.get("error", "ERROR"), response.get("detail", ""))
    return response.get("data")


def emit_json(value) -> None:
    print(json.dumps(value, ensure_ascii=False, indent=1))


def parse_ints(text: str, count: int) -> list[int]:
    values = [int(piece) for piece in re.split(r"[,\s]+", text.strip()) if piece]
    if len(values) != count:
        raise SystemExit(f"需要 {count} 个整数，实际 {len(values)} 个：{text}")
    return values


class Vm:
    def __init__(self, ns):
        self.target = ns.target or os.environ.get("WVM_TARGET") or ""
        if not self.target:
            raise SystemExit("缺少目标：用 --target 用户@主机，或设置 WVM_TARGET。")
        self.password_file = ns.password_file or os.environ.get("WVM_PASSWORD_FILE") or ""
        self.identity = ns.identity or os.environ.get("WVM_SSH_KEY") or ""
        self.dest = ns.dest or os.environ.get("WVM_DEST") or DEFAULT_DEST
        default_artifacts = STATE_DIR / dt.datetime.now().strftime("%Y-%m-%d")
        self.artifacts = Path(ns.artifacts or os.environ.get("WVM_ARTIFACTS") or default_artifacts)
        self.default_timeout = ns.timeout
        self.autostart = not ns.no_autostart
        self.read_only = False  # True: requests neither update nor (re)start the desktop agent (diagnostics of a refused run)

    # ------------------------------------------------------------------ transport

    def _ssh_prefix(self) -> list[str]:
        command = ["sshpass", "-f", self.password_file] if self.password_file else []
        command += ["ssh", *SSH_OPTIONS]
        if self.password_file:
            command += ["-o", "PubkeyAuthentication=no", "-o", "PreferredAuthentications=keyboard-interactive,password"]
        else:
            command += ["-o", "BatchMode=yes"]
        return command + self._identity_options()

    def _identity_options(self) -> list[str]:
        if not self.identity:
            return []
        return ["-i", os.path.expanduser(self.identity), "-o", "IdentitiesOnly=yes"]

    def _run(self, argv: list[str], stdin: bytes | None, timeout: float) -> subprocess.CompletedProcess:
        try:
            return subprocess.run(argv, input=stdin, capture_output=True, timeout=timeout)
        except subprocess.TimeoutExpired as error:
            raise SystemExit(f"等待虚拟机超过 {timeout:g} 秒，已放弃。") from error
        except FileNotFoundError as error:
            if error.filename == "sshpass":
                raise SystemExit("未安装 sshpass：apt install sshpass，或改用密钥登录。") from error
            raise

    @staticmethod
    def _explain_ssh_failure(proc: subprocess.CompletedProcess, what: str) -> str:
        stderr = proc.stderr.decode("utf-8", "replace").strip()
        stdout = proc.stdout.decode("utf-8", "replace").strip()
        if "connect to host" in stderr or "Connection refused" in stderr or "timed out" in stderr:
            return f"连不上虚拟机的 SSH 端口：{stderr}"
        if "Permission denied" in stderr or proc.returncode == 5:
            return f"SSH 认证失败（密码文件或密钥不对）：{stderr}"
        return f"{what}失败（退出码 {proc.returncode}）：{stderr or stdout or '没有输出'}"

    def ssh(self, remote_command: str, stdin: bytes | None = None, timeout: float | None = None) -> subprocess.CompletedProcess:
        return self._run(self._ssh_prefix() + [self.target, remote_command], stdin, timeout or self.default_timeout)

    def run_powershell(self, script: str, timeout: float | None = None) -> str:
        """在虚拟机的 SSH 会话里直接执行一段 PowerShell，返回输出文本。"""
        prefix = "$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = [Text.Encoding]::UTF8; $ErrorActionPreference = 'Continue';\n"
        encoded = base64.b64encode((prefix + script).encode("utf-16-le")).decode("ascii")
        proc = self.ssh(
            f"powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand {encoded}",
            timeout=timeout,
        )
        text = proc.stdout.decode("utf-8", "replace")
        if proc.returncode != 0 and not text.strip():
            raise SystemExit(self._explain_ssh_failure(proc, "在虚拟机上执行 PowerShell"))
        return text

    def _stop_resident_agent(self) -> None:
        """Stop any already-running desktop agent via relay without triggering ensure_agent_script recursion."""
        stop_args: dict[str, str] = {}
        active_tok = str(getattr(self, "active_guest_lock_token", "") or "")
        if active_tok:
            stop_args["activeLockToken"] = active_tok
        payload = base64.b64encode(json.dumps({"cmd": "agent-stop", "args": stop_args}, ensure_ascii=False).encode("utf-8")) + b"\n"
        proc = self.ssh(RELAY_COMMAND, payload, 30)
        if proc.returncode != 0:
            raise SystemExit(self._explain_ssh_failure(proc, "停止旧版桌面代理"))

    def ensure_agent_script(self, force: bool = False) -> None:
        """保证虚拟机上的 winvm-agent.ps1 与本机一致（按内容哈希缓存，少走一次 scp），并在更新后停掉旧常驻代理。"""
        digest = hashlib.sha256(AGENT_PS1.read_bytes()).hexdigest()
        key = hashlib.sha256(f"{self.target}|{self.password_file}|{self.identity}".encode()).hexdigest()[:16]
        state_path = STATE_DIR / "agent-upload.json"
        state: dict = {}
        if state_path.exists():
            try:
                state = json.loads(state_path.read_text(encoding="utf-8"))
            except ValueError:
                state = {}
        if not force and state.get(key) == digest:
            return
        active_tok = str(getattr(self, "active_guest_lock_token", "") or "")
        tok_ps = active_tok.replace("'", "''")
        gate_begin = f"""
$ErrorActionPreference = 'Stop'
$bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
New-Item -ItemType Directory -Force -Path $bakBase | Out-Null
$lockPath = Join-Path $bakBase 'scenario.lock'
$gatePath = Join-Path $bakBase 'scenario-gate.lock'
$gateFs = $null
$gateDeadline = (Get-Date).AddSeconds(90)
while ($null -eq $gateFs) {{
    try {{
        $gateFs = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }} catch [System.IO.IOException] {{
        if ((Get-Date) -ge $gateDeadline) {{ throw 'Timed out waiting for CalDesk scenario-gate.lock' }}
        Start-Sleep -Milliseconds 30
    }}
}}
$proofFile = $null
try {{
    $rootWinGate = '{REMOTE_ROOT}'.Replace('/', '\\')
    $staleProof = Join-Path $rootWinGate 'gate.proof'
    if (Test-Path -LiteralPath $staleProof) {{ Remove-Item -LiteralPath $staleProof -Force -ErrorAction SilentlyContinue }}
    if (Test-Path -LiteralPath $lockPath) {{
        $raw = $null
        try {{ $raw = [IO.File]::ReadAllText($lockPath, [Text.UTF8Encoding]::new($false)) | ConvertFrom-Json }} catch {{}}
        $holderTok = if ($raw -and $raw.token) {{ [string]$raw.token }} else {{ '' }}
        if (-not '{tok_ps}' -or $holderTok -ne '{tok_ps}') {{
            throw ("Refusing to restart resident agent while active guest lock exists: " + $lockPath)
        }}
    }}
"""
        gate_end = """
} finally {
    if ($null -ne $proofFile -and (Test-Path -LiteralPath $proofFile)) {
        Remove-Item -LiteralPath $proofFile -Force -ErrorAction SilentlyContinue
    }
    if ($null -ne $gateFs) { try { $gateFs.Dispose() } catch {} }
}
"""
        self.run_powershell(gate_begin + f"    New-Item -ItemType Directory -Force -Path '{REMOTE_ROOT}' | Out-Null\n" + gate_end)
        staging_name = f"winvm-agent.staging.{os.getpid()}.ps1"
        staging_remote = f"{REMOTE_ROOT}/{staging_name}"
        argv = (["sshpass", "-f", self.password_file] if self.password_file else []) + ["scp", *SSH_OPTIONS]
        argv += self._identity_options() + [str(AGENT_PS1), f"{self.target}:{staging_remote}"]
        proc = self._run(argv, None, 60)
        if proc.returncode != 0:
            raise SystemExit(self._explain_ssh_failure(proc, "上传 winvm-agent.ps1"))
        # Under the shared cross-session scenario gate lock, write a live-process-bound gate.proof,
        # invoke the NEW uploaded staging script for agent-stop (with async stream reads before WaitForExit),
        # atomically replace winvm-agent.ps1, drain any non-gate-waiting pre-swap relays, and always run a final
        # agent-stop sweep via the swapped script before releasing the gate lock.
        activate_ps = gate_begin + f"""
    $rootWin = '{REMOTE_ROOT}'.Replace('/', '\\')
    $stagingWin = '{staging_remote}'.Replace('/', '\\')
    $finalWin = '{REMOTE_ROOT}/winvm-agent.ps1'.Replace('/', '\\')
    $proofFile = Join-Path $rootWin 'gate.proof'
    $gateProof = ([Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N'))
    $holderFt = (Get-Process -Id $PID).StartTime.ToFileTimeUtc()
    $proofPayload = ([ordered]@{{ proof = $gateProof; pid = [int]$PID; startFt = [int64]$holderFt }} | ConvertTo-Json -Compress)
    [IO.File]::WriteAllText($proofFile, $proofPayload, [Text.UTF8Encoding]::new($false))
    $stopPayloadJson = ([ordered]@{{
        cmd = 'agent-stop'
        args = ([ordered]@{{ activeLockToken = '{tok_ps}'; gateProof = $gateProof }})
    }} | ConvertTo-Json -Compress)
    $stopPayloadB64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($stopPayloadJson))
    $invokeRelayStop = {{
        param([string]$scriptPath)
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = 'powershell.exe'
        $psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$scriptPath`" -Mode relay"
        $psi.UseShellExecute = $false
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true
        $sp = [System.Diagnostics.Process]::Start($psi)
        $sp.StandardInput.WriteLine($stopPayloadB64)
        $sp.StandardInput.Close()
        $outTask = $sp.StandardOutput.ReadToEndAsync()
        $errTask = $sp.StandardError.ReadToEndAsync()
        if (-not $sp.WaitForExit(35000)) {{
            try {{ $sp.Kill() }} catch {{}}
            throw 'Timed out stopping resident agent via staging script'
        }}
        $stopOut = $outTask.GetAwaiter().GetResult()
        $stopErr = $errTask.GetAwaiter().GetResult()
        if ($sp.ExitCode -ne 0) {{ throw ("Failed stopping resident agent via staging script: " + $stopErr + " " + $stopOut) }}
        $stopTrim = ($stopOut.Trim() -split "`n")[-1].Trim()
        if ($stopTrim.StartsWith('{{')) {{
            $stopJson = $stopTrim | ConvertFrom-Json
            if ($stopJson.ok -eq $false) {{ throw ("Staging agent-stop error [" + $stopJson.error + "]: " + $stopJson.detail) }}
            if (-not $stopJson.data -or (-not [bool]$stopJson.data.stopped -and [string]$stopJson.data.reason -ne 'not running')) {{
                throw ("Staging agent-stop did not confirm resident stop: " + $stopOut)
            }}
        }} else {{
            throw ("Unexpected staging agent-stop output: " + $stopOut + " " + $stopErr)
        }}
    }}
    & $invokeRelayStop $stagingWin
    if (Test-Path -LiteralPath $finalWin) {{
        [IO.File]::Replace($stagingWin, $finalWin, [NullString]::Value, $true)
    }} else {{
        [IO.File]::Move($stagingWin, $finalWin)
    }}
    $swapCutoffUtc = (Get-Date).ToUniversalTime()
    $waitOldDeadline = (Get-Date).AddSeconds(50)
    $hadOldRelays = $false
    try {{
        while ($true) {{
            $allPs = $null
            $cimErr = $null
            for ($attempt = 0; $attempt -lt 3; $attempt++) {{
                try {{
                    $allPs = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop)
                    $cimErr = $null
                    break
                }} catch {{
                    $cimErr = $_
                    Start-Sleep -Milliseconds 100
                }}
            }}
            if ($null -ne $cimErr) {{
                throw ("Failed enumerating relay processes after script activation: " + $cimErr.Exception.Message)
            }}
            $oldRelays = @($allPs | Where-Object {{
                $c = [string]$_.CommandLine
                $waitMarker = Join-Path $rootWin ('gate-waiter.' + $_.ProcessId)
                $_.ProcessId -ne $PID -and $c -and $c -match '(?i)winvm-agent\\.ps1' -and $c -match '(?i)(?:^|\\s)-Mode\\s+relay(?:\\s|$)' -and (-not $_.CreationDate -or $_.CreationDate.ToUniversalTime() -lt $swapCutoffUtc) -and (-not (Test-Path -LiteralPath $waitMarker))
            }})
            if ($oldRelays.Count -eq 0) {{ break }}
            $hadOldRelays = $true
            if ((Get-Date) -ge $waitOldDeadline) {{
                throw ("Timed out waiting for pre-swap relay process(es) to exit: " + (($oldRelays | ForEach-Object {{ $_.ProcessId }}) -join ','))
            }}
            Start-Sleep -Milliseconds 150
        }}
        if ($hadOldRelays) {{ Start-Sleep -Milliseconds 250 }}
    }} finally {{
        & $invokeRelayStop $finalWin
    }}
""" + gate_end
        try:
            out = self.run_powershell(activate_ps)
            if "error" in out.lower() and "staged" in out.lower():
                raise SystemExit(f"激活新代理脚本失败：{out.strip()}")
        except BaseException:
            try:
                self.run_powershell(f"Remove-Item -LiteralPath '{staging_remote}' -Force -ErrorAction SilentlyContinue")
            except BaseException:
                pass
            raise
        state[key] = digest
        state_path.parent.mkdir(parents=True, exist_ok=True)
        state_path.write_text(json.dumps(state), encoding="utf-8")

    def scp(self, local: str, remote: str, recursive: bool = False) -> None:
        argv = (["sshpass", "-f", self.password_file] if self.password_file else []) + ["scp", *SSH_OPTIONS]
        argv += self._identity_options() + (["-r"] if recursive else []) + [local, f"{self.target}:{remote}"]
        proc = self._run(argv, None, 600)
        if proc.returncode != 0:
            raise SystemExit(self._explain_ssh_failure(proc, f"上传 {local}"))

    def request(self, cmd: str, args: dict | None = None, timeout: float | None = None, retry: bool = True) -> dict:
        """调用虚拟机代理；桌面代理不在时会自动拉起并重试一次。设置 WVM_TRACE=1 可把每条请求的耗时打到 stderr。

        ``read_only`` 为真时请求只使用现有代理：不同步脚本、不重启、不自动拉起（代理不在就直接报错），
        因此一次请求不会在虚拟机里留下任何变化。"""
        if not self.read_only:
            self.ensure_agent_script()
        timeout = timeout or self.default_timeout
        send_args = dict(args or {})
        if cmd in ("agent-start", "agent-stop") and "activeLockToken" not in send_args:
            active_tok = str(getattr(self, "active_guest_lock_token", "") or "")
            if active_tok:
                send_args["activeLockToken"] = active_tok
        payload = base64.b64encode(json.dumps({"cmd": cmd, "args": send_args}, ensure_ascii=False).encode("utf-8")) + b"\n"
        started = time.monotonic()
        try:
            proc = self.ssh(RELAY_COMMAND, payload, timeout)
        except SystemExit as error:
            if not retry or cmd not in SAFE_RETRY_COMMANDS or "等待虚拟机超过" not in str(error):
                raise
            if os.environ.get("WVM_TRACE"):
                print(f"[trace] {cmd} 超时，重试一次", file=sys.stderr, flush=True)
            time.sleep(1)
            return self.request(cmd, args, timeout, retry=False)
        finally:
            if os.environ.get("WVM_TRACE"):
                trace_args = dict(args or {})
                for secret_key in ("text", "requireClipboardText", "expectedText", "requireEditorText", "password", "token", "secret"):
                    if secret_key in trace_args:
                        val = trace_args.get(secret_key)
                        n = len(val) if isinstance(val, str) else 0
                        trace_args[secret_key] = f"<redacted:{n}chars>" if val else ""
                brief = json.dumps(trace_args, ensure_ascii=False)
                print(f"[trace] {cmd} {brief[:160]} … {time.monotonic() - started:.1f}s", file=sys.stderr, flush=True)
        text = proc.stdout.decode("utf-8", "replace").strip()
        if not text.startswith("{"):
            if retry and cmd in SAFE_RETRY_COMMANDS and not self.read_only:
                self.ensure_agent_script(force=True)
                return self.request(cmd, args, timeout, retry=False)
            raise SystemExit(
                self._explain_ssh_failure(proc, f"代理命令 {cmd}") if not text else f"代理命令 {cmd} 返回了非 JSON 输出：{text[:500]}"
            )
        response = json.loads(text)
        err_code = response.get("error") if response.get("ok") is False else None
        if self.autostart and retry and not self.read_only and (
            err_code == "AGENT_NOT_RUNNING"
            or (err_code in ("AGENT_UNREACHABLE", "UNKNOWN_COMMAND") and cmd in SAFE_RETRY_COMMANDS)
        ):
            if err_code == "UNKNOWN_COMMAND":
                self.ensure_agent_script(force=True)
                self.request("agent-stop", timeout=30, retry=False)
            started_resp = self.request("agent-start", timeout=120, retry=False)
            need(started_resp)
            return self.request(cmd, args, timeout, retry=False)
        return response

    # ------------------------------------------------------------------ helpers

    def artifact_path(self, name: str, explicit: str | None, suffix: str) -> Path:
        if explicit:
            return Path(explicit)
        safe = re.sub(r"[\\/:*?\"<>|\s]+", "-", name).strip("-") or "shot"
        self.artifacts.mkdir(parents=True, exist_ok=True)
        used = [int(match.group(1)) for path in self.artifacts.iterdir() if (match := re.match(r"(\d{3})-", path.name))]
        return self.artifacts / f"{(max(used) + 1 if used else 1):03d}-{safe}{suffix}"

    def installed_app(self) -> dict:
        return need(self.request("app"))


def window_args(ns) -> dict:
    """把 --pid/--hwnd/--title/--process 汇总成代理的窗口定位参数。"""
    args: dict = {}
    if getattr(ns, "hwnd", None):
        args["hwnd"] = int(ns.hwnd, 0) if isinstance(ns.hwnd, str) else int(ns.hwnd)
    if getattr(ns, "pid", None):
        args["pid"] = int(ns.pid)
    if getattr(ns, "title", None):
        args["title"] = ns.title
    process = getattr(ns, "process", None)
    if process and process != DEFAULT_PROCESS:
        args["process"] = process
    return args


def read_app_version() -> str:
    proc = subprocess.run(
        ["git", "describe", "--tags", "--always", "--dirty"],
        cwd=ROOT,
        capture_output=True,
        text=True,
    )
    if proc.returncode == 0 and proc.stdout.strip():
        return proc.stdout.strip().lstrip("v")
    return "0.0.0-dev"


def print_windows(data: dict) -> None:
    print(f"窗口 {data.get('count', 0)} 个")
    for win in data.get("windows", []):
        if not isinstance(win, dict):
            continue
        print(
            f"  hwnd=0x{win['Hwnd']:X} pid={win['Pid']} {win['Process']} "
            f"rect=({win['Left']},{win['Top']}) {win['Width']}x{win['Height']} "
            f"frame=({win['FrameLeft']},{win['FrameTop']}) {win['FrameWidth']}x{win['FrameHeight']} "
            f"dpi={win['Dpi']} min={win['Minimized']} fg={win['Foreground']} title={win['Title']!r} class={win['Class']}"
        )
    foreground = data.get("foreground")
    if isinstance(foreground, dict):
        print(f"  前台: pid={foreground.get('Pid')} {foreground.get('Process')} title={foreground.get('Title')!r}")


# -------------------------------------------------------------------- commands

def cmd_info(vm: Vm, ns) -> None:
    emit_json(need(vm.request("info")))


def cmd_shell(vm: Vm, ns) -> None:
    script = Path(ns.file).read_text(encoding="utf-8") if ns.file else (ns.script or sys.stdin.read())
    if not script.strip():
        raise SystemExit("shell 需要一段 PowerShell：位置参数、-f 文件或标准输入。")
    print(need(vm.request("shell", {"script": script}))["text"])


def cmd_eval(vm: Vm, ns) -> None:
    """在桌面代理（交互会话）里执行诊断片段。"""
    script = Path(ns.file).read_text(encoding="utf-8") if ns.file else (ns.script or sys.stdin.read())
    data = need(vm.request("eval", {"script": script}))
    if data.get("text"):
        print(data["text"].rstrip())
    if data.get("error"):
        print(data["error"].rstrip(), file=sys.stderr)
        sys.exit(1)


def cmd_agent(vm: Vm, ns) -> None:
    if ns.action == "restart":
        vm.request("agent-stop", retry=False)
    name = {"start": "agent-start", "stop": "agent-stop", "restart": "agent-start", "status": "agent-status"}[ns.action]
    emit_json(need(vm.request(name, timeout=120, retry=False)))


def cmd_runtime(vm: Vm, ns) -> None:
    if ns.action == "check":
        emit_json(need(vm.request("runtime-check")))
        return
    check = need(vm.request("runtime-check"))
    required = DEFAULT_RUNTIME_MIN
    args = {}
    if ns.version:
        args["version"] = ns.version
    elif not ns.force:
        have = [tuple(int(piece) for piece in version.split(".")[:3]) for version in check.get("netCoreApp", []) if re.match(r"^\d+\.\d+\.\d+", version)]
        need_version = tuple(int(piece) for piece in required.split("."))
        if any(version >= need_version for version in have):
            print(f"已装 Microsoft.NETCore.App {', '.join(check.get('netCoreApp', []))}，满足 >= {required}；要重装用 --force 或 --version。")
            return
        print(f"已装运行时 {check.get('netCoreApp') or '无'} 不满足 >= {required}，安装最低版本 {required}。")
        args["version"] = required
    print("下载并安装 .NET 11 运行时（约 30 MB，视网络需要一两分钟）……")
    emit_json(need(vm.request("runtime-install", args, timeout=1200, retry=False)))


def pick_artifact(ns) -> tuple[str, Path]:
    if getattr(ns, "zip", None):
        return ("zip", Path(ns.zip))
    exe = Path(ns.exe) if getattr(ns, "exe", None) else (ROOT / "release" / "CalDesk.exe")
    if exe.exists():
        return ("exe", exe)
    if ns.no_build:
        raise SystemExit(f"找不到 {exe}；去掉 --no-build 让脚本调用 scripts/publish.sh，或用 --exe 指定。")
    env = dict(os.environ)
    dotnet_dir = Path.home() / ".dotnet"
    if dotnet_dir.is_dir():
        env["DOTNET_ROOT"] = str(dotnet_dir)
        env["PATH"] = f"{dotnet_dir}:{env.get('PATH', '')}"
    command = ["bash", str(ROOT / "scripts" / "publish.sh")]
    print(f"本地没有 {exe}，先发布：{' '.join(command)}")
    subprocess.run(command, cwd=ROOT, env=env, check=True)
    if not exe.exists():
        raise SystemExit(f"发布后仍找不到 {exe}。")
    return ("exe", exe)


def cmd_install(vm: Vm, ns) -> None:
    kind, artifact = pick_artifact(ns)
    digest = hashlib.sha256(artifact.read_bytes()).hexdigest()
    dest = ns.dest or vm.dest
    remote_path = f"{REMOTE_ROOT_WIN}\\payload\\{artifact.name}"
    vm.run_powershell(f"New-Item -ItemType Directory -Force -Path '{REMOTE_ROOT}/payload' | Out-Null")
    print(f"上传 {artifact}（{artifact.stat().st_size / 1048576:.1f} MB）……")
    vm.scp(str(artifact), f"{REMOTE_ROOT}/payload/{artifact.name}")
    req_args = {kind: remote_path, "sha256": digest, "dest": dest, "fresh": ns.fresh}
    result = need(vm.request("install", req_args, timeout=300, retry=False))
    print(f"已安装 {result.get('version') or read_app_version()} -> {result['exe']}（sha256 {digest[:12]}…）")


def installed_exe(vm: Vm) -> str:
    app = vm.installed_app()
    if not app or not app.get("exe"):
        raise WvmError("APP_NOT_INSTALLED", "")
    return app["exe"]


def cmd_launch(vm: Vm, ns) -> None:
    args: dict = {"exe": ns.exe or installed_exe(vm), "args": ns.args or [], "cwd": ns.cwd, "capture": ns.capture}
    pid = need(vm.request("launch", args))["pid"]
    print(f"已启动 pid={pid} {args['exe']}")
    if not (ns.wait or ns.rect or ns.shot):
        return
    wait_seconds = ns.wait_timeout
    found = need(vm.request("wait", {"pid": pid, "timeoutSec": wait_seconds}, timeout=wait_seconds + 60))
    if found.get("timedOut"):
        print(f"{wait_seconds} 秒内没有等到窗口。")
        return
    window = found.get("window") or {}
    print(f"窗口 hwnd=0x{window.get('Hwnd', 0):X} rect=({window.get('Left')},{window.get('Top')}) {window.get('Width')}x{window.get('Height')} title={window.get('Title')!r}")
    if ns.rect:
        x, y, width, height = parse_ints(ns.rect, 4)
        window = need(vm.request("setrect", {"hwnd": window.get("Hwnd"), "x": x, "y": y, "width": width, "height": height}))["window"]
        print(f"窗口已摆到 ({window['Left']},{window['Top']}) {window['Width']}x{window['Height']}")
    if ns.shot:
        time.sleep(ns.settle / 1000)
        take_shot(vm, ns, {"hwnd": window.get("Hwnd")} if ns.window_shot else {})


def take_shot(vm: Vm, ns, args: dict | None = None) -> Path:
    """截一张图存到产物目录，打印路径并返回 Path。"""
    args = dict(args or {})
    args.update(window_args(ns))
    if getattr(ns, "crop", None):
        x, y, width, height = parse_ints(ns.crop, 4)
        args.pop("hwnd", None)
        args.pop("pid", None)
        args.pop("title", None)
        args.update({"x": x, "y": y, "width": width, "height": height})
    if getattr(ns, "marks", None):
        args["marks"] = parse_ints(" ".join(ns.marks), 2 * len(ns.marks))
    data = need(vm.request("shot", args, timeout=180))
    png = base64.b64decode(data["png"])
    out = vm.artifact_path(getattr(ns, "name", None) or "shot", getattr(ns, "out", None), ".png")
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(png)
    print(f"{out}（{data['width']}x{data['height']}，左上角屏幕坐标 {data['x']},{data['y']}{'，屏幕读取被拒，按窗口拼合' if data.get('composed') else ''}）")
    return out


def cmd_ps(vm: Vm, ns) -> None:
    data = need(vm.request("ps", {"name": ns.name}))
    if ns.json:
        emit_json(data)
        return
    print(f"进程 {data.get('count', 0)} 个")
    for proc in data.get("processes", []):
        print(
            f"  pid={proc['id']} session={proc['session']} 内存={proc['workingSetMB']}MB 响应={proc['responding']} 线程={proc['threads']} "
            f"启动={proc['startTime']} title={proc['title']!r}\n      {proc['path']}"
        )


def cmd_kill(vm: Vm, ns) -> int:
    res = need(vm.request("kill", {"name": None if ns.pid else ns.name, "pids": [int(ns.pid)] if ns.pid else []}))
    emit_json(res)
    if isinstance(res, dict) and (
        res.get("refused") or res.get("skipped") or res.get("errors") or int(res.get("remaining") or 0) > 0
    ):
        return 1
    return 0


def cmd_windows(vm: Vm, ns) -> None:
    args = window_args(ns)
    data = need(vm.request("windows", {"pid": args.get("pid", 0), "title": args.get("title"), "process": args.get("process"), "all": ns.all}))
    if ns.json:
        emit_json(data)
    else:
        print_windows(data)


def cmd_zorder(vm: Vm, ns) -> int:
    data = need(vm.request("zorder", {"process": ns.process, "all": ns.all}))
    if ns.json:
        emit_json(data)
        return 0
    print(f"Z 序顶层窗口 {data.get('count', 0)} 个（index 0 = 最顶层）")
    for win in data.get("windows", []):
        if not isinstance(win, dict):
            continue
        flags = [name for name, key in (("topmost", "Topmost"), ("noactivate", "NoActivate"), ("toolwindow", "ToolWindow")) if win.get(key)]
        print(
            f"  z={win.get('ZIndex')} hwnd=0x{win['Hwnd']:X} pid={win['Pid']} {win['Process']} "
            f"rect=({win['Left']},{win['Top']}) {win['Width']}x{win['Height']} min={win['Minimized']} fg={win['Foreground']} "
            f"style={win.get('Style', 0):#x} exstyle={win.get('ExStyle', 0):#x} flags={'|'.join(flags) or '-'} "
            f"title={win['Title']!r} class={win['Class']}"
        )
    return 0


def cmd_window(vm: Vm, ns) -> None:
    args = window_args(ns)
    if ns.maximize is not None:
        result = need(vm.request("maximize", dict(args, maximize=ns.maximize)))
        print(f"窗口 ({result['window']['Left']},{result['window']['Top']}) {result['window']['Width']}x{result['window']['Height']}")
    if ns.rect:
        x, y, width, height = parse_ints(ns.rect, 4)
        result = need(vm.request("setrect", dict(args, x=x, y=y, width=width, height=height)))
        print(f"窗口已摆到 ({result['window']['Left']},{result['window']['Top']}) {result['window']['Width']}x{result['window']['Height']}")
    if ns.activate:
        result = need(vm.request("activate", args))
        print(f"前置方式 {result['how']}；前台={result['window']['Foreground']} title={result['window']['Title']!r}")
    if not (ns.maximize is not None or ns.rect or ns.activate):
        cmd_windows(vm, ns)


def cmd_close(vm: Vm, ns) -> None:
    emit_json(need(vm.request("close", window_args(ns))))


def cmd_wait(vm: Vm, ns) -> None:
    process = ns.process if ns.process and ns.process != DEFAULT_PROCESS else None
    args = {"pid": ns.pid or 0, "title": ns.title, "process": process, "gone": ns.gone, "exit": ns.exit, "timeoutSec": ns.timeout_sec, "intervalMs": ns.interval}
    data = need(vm.request("wait", args, timeout=ns.timeout_sec + 60))
    if ns.exit:
        print("进程已退出" if data.get("exited") else f"{ns.timeout_sec} 秒内进程没有退出")
    elif ns.gone:
        print("窗口已消失" if data.get("gone") else f"{ns.timeout_sec} 秒内窗口没有消失")
    elif data.get("timedOut"):
        print(f"{ns.timeout_sec} 秒内没有等到窗口 title~{ns.title!r}")
    else:
        window = data["window"]
        print(f"等到窗口 hwnd=0x{window['Hwnd']:X} pid={window['Pid']} rect=({window['Left']},{window['Top']}) {window['Width']}x{window['Height']} title={window['Title']!r}，用时 {data['elapsedMs']} ms")
    sys.exit(1 if (data.get("timedOut") or (ns.exit and not data.get("exited")) or (ns.gone and not data.get("gone"))) else 0)


def cmd_shot(vm: Vm, ns) -> None:
    take_shot(vm, ns)


def cmd_fg(vm: Vm, ns) -> None:
    data = need(vm.request("fg"))
    if ns.json:
        emit_json(data)
        return
    fg = data.get("foreground") or {}
    print(f"前台 hwnd=0x{int(fg.get('Hwnd', 0)):X} pid={fg.get('Pid')} proc={fg.get('Process')!r} title={fg.get('Title')!r} cursor={data.get('cursor')}")


def cmd_scenario(vm: Vm, ns) -> int:
    stamp = dt.datetime.now().strftime("%H%M%S")
    if ns.suite == "batch2":
        from winvm_scenarios import run_batch2

        return run_batch2(vm, vm.artifacts / f"batch2-{stamp}", need, lan_host=ns.lan_host, port=ns.port)
    if ns.suite == "batch3":
        from winvm_batch3 import run_batch3

        return run_batch3(vm, vm.artifacts / f"batch3-{stamp}", need, lan_host=ns.lan_host, port=ns.port)
    raise SystemExit(f"未知场景：{ns.suite}")


def cmd_uia(vm: Vm, ns) -> None:
    args = {
        "process": ns.process if ns.process is not None else DEFAULT_PROCESS,
        "pid": int(ns.pid) if ns.pid else 0,
        "hwnd": int(ns.hwnd, 0) if ns.hwnd else None,
        "title": ns.title,
        "name": ns.name,
        "automationId": ns.automation_id,
        "controlType": ns.control_type,
        "exact": ns.exact,
        "limit": ns.limit,
    }
    data = need(vm.request("uia", args))
    items = data.get("items") or []
    clickable = [it for it in items if it.get("rect") and it.get("isEnabled") and not it.get("isOffscreen")]
    if ns.click:
        if not clickable:
            print(f"未找到可点击的 UIA 控件 (name={ns.name!r}, type={ns.control_type!r}, title={ns.title!r})", file=sys.stderr)
            sys.exit(1)
        if ns.index < -len(clickable) or ns.index >= len(clickable):
            print(f"UIA --index {ns.index} 越界（共 {len(clickable)} 个可点击项）", file=sys.stderr)
            sys.exit(1)
        target = clickable[ns.index]
        r = target["rect"]
        need(vm.request("click", {"x": r["cx"], "y": r["cy"], "button": ns.button, "count": ns.count, "modifiers": ""}))
        print(f"已通过 UIA 点击 [{target['controlType']}] {target['name']!r} ({r['cx']},{r['cy']})")
        return
    if ns.json:
        emit_json(data)
        return
    click_idx_by_id = {id(it): ci for ci, it in enumerate(clickable)}
    for it in items:
        r = it.get("rect")
        r_str = f"({r['x']},{r['y']}) {r['width']}x{r['height']} center=({r['cx']},{r['cy']})" if r else "no-rect"
        extra = ""
        if it.get("value") is not None:
            extra += f" val={it['value']!r}"
        if it.get("toggleState") is not None:
            extra += f" toggle={it['toggleState']}"
        tag = f"[{click_idx_by_id[id(it)]}]" if id(it) in click_idx_by_id else "[-]"
        print(f"{tag} ({it['windowTitle']}) {it['controlType']} name={it['name']!r} id={it['automationId']!r} {r_str}{extra}")


def note_mode(data: dict) -> str:
    if data.get("mode") == "post":
        target = data.get("target")
        return f"（桌面无显示器，按窗口消息投递给 0x{int(target):X}）" if target else "（桌面无显示器，按窗口消息投递）"
    return ""


def cmd_key(vm: Vm, ns) -> None:
    args = {"combos": ns.combos, "intervalMs": ns.interval}
    args.update(window_args(ns))
    data = need(vm.request("key", args))
    print(f"已按键 {' '.join(ns.combos)}{note_mode(data)}")
    for warning in data.get("warnings") or []:
        print(f"⚠ {warning}（主键会按无修饰键处理）", file=sys.stderr)


def cmd_type(vm: Vm, ns) -> None:
    text = Path(ns.file).read_text(encoding="utf-8") if ns.file else (ns.text if ns.text is not None else sys.stdin.read())
    args = {"text": text}
    args.update(window_args(ns))
    print(f"已输入 {len(text)} 个字符{note_mode(need(vm.request('text', args)))}")


def cmd_click(vm: Vm, ns) -> None:
    args = {"x": ns.x, "y": ns.y, "button": ns.button, "count": ns.count, "modifiers": ns.modifiers or ""}
    if ns.hwnd:
        args["hwnd"] = int(ns.hwnd, 0)
    print(f"已点击 ({ns.x},{ns.y}) {ns.button} x{ns.count}{note_mode(need(vm.request('click', args)))}")


def cmd_move(vm: Vm, ns) -> None:
    data = need(vm.request("move", {"x": ns.x, "y": ns.y}))
    print(f"指针已移到 {data.get('cursor', (ns.x, ns.y))}{note_mode(data)}")


def cmd_drag(vm: Vm, ns) -> None:
    if ns.path:
        points = [value for piece in ns.path for value in parse_ints(piece, 2)]
    else:
        points = [ns.x1, ns.y1, ns.x2, ns.y2]
    args = {"points": points, "steps": ns.steps, "intervalMs": ns.interval, "button": ns.button}
    if ns.hwnd:
        args["hwnd"] = int(ns.hwnd, 0)
    print(f"已拖动 {len(points) // 2} 个点{note_mode(need(vm.request('drag', args)))}")


def cmd_scroll(vm: Vm, ns) -> None:
    print(f"已在 ({ns.x},{ns.y}) 滚动 {ns.amount}{note_mode(need(vm.request('scroll', {'x': ns.x, 'y': ns.y, 'amount': ns.amount, 'horizontal': ns.horizontal})))}")


def cmd_logs(vm: Vm, ns) -> None:
    data = need(vm.request("logs", {"lines": ns.lines, "all": ns.all, "file": ns.file}))
    if ns.json:
        emit_json(data)
        return
    if not data.get("files"):
        print("虚拟机上还没有日志文件。")
        return
    print(data["text"].rstrip())


def cmd_pull(vm: Vm, ns) -> None:
    data = need(vm.request("read", {"path": ns.remote, "binary": True}, timeout=300))
    out = Path(ns.out) if ns.out else vm.artifact_path(Path(ns.remote.replace("\\", "/")).name, None, "")
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(base64.b64decode(data["b64"]))
    print(f"{out}（{data['length']} 字节，来自 {data['path']}）")


def cmd_push(vm: Vm, ns) -> None:
    local = Path(ns.local)
    if not local.exists():
        raise SystemExit(f"本机没有 {local}。")
    remote_dir = ns.remote.replace("\\", "/").rstrip("/")
    vm.run_powershell(f"New-Item -ItemType Directory -Force -Path '{remote_dir.replace('/', chr(92))}' | Out-Null")
    vm.scp(str(local) + ("/." if local.is_dir() else ""), remote_dir + "/", recursive=local.is_dir())
    print(f"已推送 {local} -> {ns.remote}")


def remote_write_bytes(vm: Vm, remote_path: str, payload: bytes) -> None:
    escaped = remote_path.replace("'", "''")
    if len(payload) <= 1000:
        encoded = base64.b64encode(payload).decode("ascii")
        vm.request("shell", {"script": f"[IO.File]::WriteAllBytes('{escaped}', [Convert]::FromBase64String('{encoded}'))"})
        return
    with tempfile.NamedTemporaryFile(dir=STATE_DIR if STATE_DIR.exists() else None, prefix="wvm-write-", delete=False) as handle:
        handle.write(payload)
        local = handle.name
    try:
        vm.scp(local, f"{REMOTE_ROOT}\\payload\\write-{os.getpid()}.tmp")
    finally:
        os.unlink(local)
    vm.request("shell", {
        "script": (
            f"Move-Item -LiteralPath '{REMOTE_ROOT}\\payload\\write-{os.getpid()}.tmp' -Destination '{escaped}' -Force; "
            f"icacls '{escaped}' /reset | Out-Null"
        )
    })


def cmd_config(vm: Vm, ns) -> None:
    if ns.action == "reset":
        emit_json(need(vm.request("reset-config")))
        return
    data = need(vm.request("settings"))
    path, text = data.get("path"), data.get("text")
    if ns.action == "path":
        print(f"当前设置文件：{path or '（尚不存在）'}")
        for candidate in data.get("candidates", []):
            print(f"  候选：{candidate}")
        return
    if ns.action == "show":
        print(f"# {path}" if path else "# 尚无设置文件")
        if text:
            try:
                print(json.dumps(json.loads(text.lstrip("\ufeff")), ensure_ascii=False, indent=2))
            except ValueError:
                print(text)
        return
    if not path:
        path = (data.get("candidates") or [r"%APPDATA%\CalDesk\settings.json"])[0]
        raw = b""
    else:
        raw = base64.b64decode(need(vm.request("read", {"path": path, "binary": True}))["b64"])
    settings = json.loads(raw.decode("utf-8-sig") or "{}") if raw.strip() else {}
    for assignment in ns.assignments:
        key, separator, value = assignment.partition("=")
        if not separator or not key.strip():
            raise SystemExit(f"设置项要写成 键=值：{assignment}")
        if ns.json:
            parsed: object = json.loads(value)
        elif value in ("true", "false"):
            parsed = value == "true"
        elif re.fullmatch(r"-?\d+", value):
            parsed = int(value)
        elif re.fullmatch(r"-?\d+\.\d+", value):
            parsed = float(value)
        elif value == "null":
            parsed = None
        else:
            parsed = value
        node = settings
        parts = key.strip().split(".")
        for part in parts[:-1]:
            node = node.setdefault(part, {})
        node[parts[-1]] = parsed
        print(f"{key.strip()} = {json.dumps(parsed, ensure_ascii=False)}")
    payload = json.dumps(settings, ensure_ascii=False, indent=2).encode("utf-8")
    if raw.startswith(b"\xef\xbb\xbf"):
        payload = b"\xef\xbb\xbf" + payload
    parent = path.rsplit("\\", 1)[0]
    vm.run_powershell(f"New-Item -ItemType Directory -Force -Path '{parent}' | Out-Null")
    remote_write_bytes(vm, path, payload)
    print(f"已写入 {path}")


def cmd_events(vm: Vm, ns) -> None:
    data = need(vm.request("events", {"hours": ns.hours, "count": ns.count, "pattern": ns.pattern}))
    if ns.json:
        emit_json(data)
        return
    for event in data.get("events", []):
        print(f"[{event['time']}] {event['provider']} ({event['id']})\n{event['message']}\n")
    for report in data.get("werReports", []):
        print(f"WER 报告：{report['path']}（{report['modified']}）")
    if not data.get("events") and not data.get("werReports"):
        print(f"最近 {ns.hours:g} 小时没有与 {ns.pattern} 相关的崩溃或挂起记录。")


def cmd_smoke(vm: Vm, ns) -> int:
    """CalDesk 基础实机烟测：环境检查 →（可选安装）→ 启动 → 等主窗 → 截图 → 检查日志与崩溃。"""
    if ns.install:
        cmd_install(vm, argparse.Namespace(exe=None, zip=None, no_build=False, fresh=False, dest=None))
    out = vm.artifacts / time.strftime("smoke-%H%M%S")
    out.mkdir(parents=True, exist_ok=True)
    vm.artifacts = out
    steps: list[dict] = []

    def record(name: str, ok: bool, detail: str = "") -> bool:
        steps.append({"step": name, "ok": ok, "detail": detail})
        mark = "PASS" if ok else "FAIL"
        print(f"  {mark}  {name}" + (f" ({detail})" if detail else ""))
        return ok

    started = dt.datetime.now(dt.timezone.utc)
    info = need(vm.request("info"))
    interactive = info.get("interactive") or {}
    if not record("桌面会话已登录且未锁屏", bool(interactive) and not interactive.get("locked"), json.dumps(interactive, ensure_ascii=False)):
        return 1
    rt = need(vm.request("runtime-check"))
    has_11 = any(v.startswith("11.") for v in rt.get("netCoreApp", []))
    if not record(".NET 11 运行时就绪", has_11, ", ".join(rt.get("netCoreApp", []))):
        return 1

    need(vm.request("kill", {"name": DEFAULT_PROCESS}))
    exe = installed_exe(vm)
    pid = need(vm.request("launch", {"exe": exe, "args": [], "capture": False}))["pid"]
    found = need(vm.request("wait", {"pid": pid, "process": DEFAULT_PROCESS, "timeoutSec": 25}, timeout=60))
    win = found.get("window") or {}
    if not record("主窗口启动并可见", not found.get("timedOut") and bool(win.get("Hwnd")), f"pid={pid} rect=({win.get('Left')},{win.get('Top')}) {win.get('Width')}x{win.get('Height')}"):
        return 1

    time.sleep(1.0)
    win_shot = take_shot(vm, argparse.Namespace(name="caldesk-window", out=None, hwnd=str(win["Hwnd"]), pid=None, title=None, process=DEFAULT_PROCESS, crop=None, marks=None))
    desk_shot = take_shot(vm, argparse.Namespace(name="caldesk-desktop", out=None, hwnd=None, pid=None, title=None, process=DEFAULT_PROCESS, crop=None, marks=None))
    record("截取窗口与桌面现场", win_shot.exists() and desk_shot.exists(), f"{win_shot.name}, {desk_shot.name}")

    events = need(vm.request("events", {"hours": 1, "count": 20, "pattern": DEFAULT_PROCESS}))
    crashes = [ev for ev in (events.get("events") or []) if "RADAR_PRE_LEAK" not in (ev.get("message") or "")]
    recent_crashes = []
    for ev in crashes:
        try:
            if ev.get("time") and dt.datetime.fromisoformat(ev["time"]).astimezone(dt.timezone.utc) < started:
                continue
        except ValueError:
            pass
        recent_crashes.append(ev)
    record("无应用崩溃或 WER 报告", not recent_crashes and not events.get("werReports"), f"events={len(recent_crashes)}")

    logs = need(vm.request("logs", {"lines": 80}))
    log_text = logs.get("text") or ""
    record("存在 caldesk.log 启动日志", bool(logs.get("files")), f"files={len(logs.get('files') or [])}")

    if not ns.keep:
        try:
            need(vm.request("kill", {"name": DEFAULT_PROCESS}))
        except WvmError:
            pass

    ok = all(s["ok"] for s in steps)
    (out / "result.json").write_text(json.dumps({"ok": ok, "pid": pid, "window": win, "steps": steps, "logTail": log_text[-2000:]}, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\nCalDesk 实机烟测 {'PASS' if ok else 'FAIL'}（{sum(s['ok'] for s in steps)}/{len(steps)} 步通过），产物：{out}")
    return 0 if ok else 1


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="winvm.py",
        description="通过 SSH 驱动局域网里的 Windows 11 虚拟机，实机调试 CalDesk（定位类似 adb）。",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=__doc__.split("示例：", 1)[1] if "示例：" in __doc__ else None,
    )
    parser.add_argument("--target", help="用户@主机，或设 WVM_TARGET")
    parser.add_argument("--password-file", help="密码文件路径（sshpass -f），或设 WVM_PASSWORD_FILE；不给则用密钥")
    parser.add_argument("--identity", "-i", help="SSH 私钥；不给则用 ssh 默认配置")
    parser.add_argument("--dest", help=f"虚拟机上的安装目录，默认 {DEFAULT_DEST}（或 WVM_DEST）")
    parser.add_argument("--artifacts", help="截图等产物的目录，默认 .build/winvm/<日期>（或 WVM_ARTIFACTS）")
    parser.add_argument("--timeout", type=float, default=120, help="单次命令等待秒数，默认 120")
    parser.add_argument("--no-autostart", action="store_true", help="桌面代理不在时不自动拉起")
    commands = parser.add_subparsers(dest="command", required=True, metavar="命令")

    commands.add_parser("info", help="虚拟机、运行时、桌面会话、代理与已装应用一览").set_defaults(handler=cmd_info)

    shell = commands.add_parser("shell", help="在虚拟机的 SSH 会话里执行 PowerShell")
    shell.add_argument("script", nargs="?", help="PowerShell 文本；也可用 -f 文件或标准输入")
    shell.add_argument("-f", "--file", help="从文件读取脚本")
    shell.set_defaults(handler=cmd_shell)

    agent = commands.add_parser("agent", help="桌面代理：start / stop / restart / status")
    agent.add_argument("action", choices=["start", "stop", "restart", "status"])
    agent.set_defaults(handler=cmd_agent)

    eval_ = commands.add_parser("eval", help="在桌面代理（交互会话）里执行 PowerShell 诊断片段")
    eval_.add_argument("script", nargs="?")
    eval_.add_argument("-f", "--file")
    eval_.set_defaults(handler=cmd_eval)

    runtime = commands.add_parser("runtime", help=".NET 11 运行时：check / install")
    runtime.add_argument("action", choices=["check", "install"])
    runtime.add_argument("--version", help=f"指定 11.0.x 版本；默认最低 {DEFAULT_RUNTIME_MIN}")
    runtime.add_argument("--force", action="store_true", help="已满足也重装")
    runtime.set_defaults(handler=cmd_runtime)

    install = commands.add_parser("install", help="推送单文件 CalDesk.exe（或 zip）到虚拟机安装")
    install.add_argument("--exe", help="本地 CalDesk.exe 路径；默认 release/CalDesk.exe")
    install.add_argument("--zip", help="应用 zip 包路径（可选）")
    install.add_argument("--no-build", action="store_true", help="本地没有产物时报错，不自动调用 scripts/publish.sh")
    install.add_argument("--fresh", action="store_true", help="清空安装目录")
    install.add_argument("--dest", help="安装目录，覆盖全局 --dest")
    install.set_defaults(handler=cmd_install)

    launch = commands.add_parser("launch", help="在桌面会话启动 CalDesk")
    launch.add_argument("--exe", help="可执行文件路径")
    launch.add_argument("--cwd", help="工作目录")
    launch.add_argument("--capture", action="store_true", help="把标准输出与错误重定向到虚拟机上的日志文件")
    launch.add_argument("--args", nargs="*", default=[], help="命令行参数")
    launch.add_argument("--wait", action="store_true", help="等到窗口出现")
    launch.add_argument("--wait-timeout", type=float, default=30, help="等窗口的秒数，默认 30")
    launch.add_argument("--rect", help="窗口出现后摆到 x,y,w,h")
    launch.add_argument("--shot", action="store_true", help="窗口出现后截一张图")
    launch.add_argument("--window-shot", action="store_true", help="配合 --shot：只截应用窗口")
    launch.add_argument("--settle", type=int, default=800, help="截图前等待毫秒，默认 800")
    launch.add_argument("--name", help="截图文件名")
    launch.add_argument("--out", help="截图保存路径")
    launch.set_defaults(handler=cmd_launch)

    ps = commands.add_parser("ps", help="列出进程（默认 CalDesk）")
    ps.add_argument("--name", default=DEFAULT_PROCESS)
    ps.add_argument("--json", action="store_true")
    ps.set_defaults(handler=cmd_ps)

    kill = commands.add_parser("kill", help="强制结束进程")
    kill.add_argument("--name", default=DEFAULT_PROCESS)
    kill.add_argument("--pid", type=int, help="只结束这个进程")
    kill.set_defaults(handler=cmd_kill)

    def window_target(parser_):
        parser_.add_argument("--pid", help="按进程号定位窗口")
        parser_.add_argument("--hwnd", help="按窗口句柄定位")
        parser_.add_argument("--title", help="按标题定位")
        parser_.add_argument("--process", help=f"按进程名筛选，默认 {DEFAULT_PROCESS}")

    windows = commands.add_parser("windows", help="列出窗口")
    window_target(windows)
    windows.add_argument("--all", action="store_true", help="包括隐藏与无标题窗口")
    windows.add_argument("--json", action="store_true")
    windows.set_defaults(handler=cmd_windows)

    zorder = commands.add_parser("zorder", help="按 Z 序列出顶层窗口（index 0 = 最顶层），含 Topmost/NoActivate/ToolWindow 样式位")
    zorder.add_argument("--process", help="按进程名筛选（子串、不区分大小写）；不给则列出所有可见顶层窗口")
    zorder.add_argument("--all", action="store_true", help="包括隐藏窗口")
    zorder.add_argument("--json", action="store_true")
    zorder.set_defaults(handler=cmd_zorder)

    window = commands.add_parser("window", help="移动 / 缩放 / 最大化 / 前置窗口")
    window_target(window)
    window.add_argument("--rect", help="摆到 x,y,w,h")
    window.add_argument("--maximize", dest="maximize", action="store_true", default=None)
    window.add_argument("--restore", dest="maximize", action="store_false")
    window.add_argument("--activate", action="store_true")
    window.add_argument("--all", action="store_true")
    window.add_argument("--json", action="store_true")
    window.set_defaults(handler=cmd_window)

    close = commands.add_parser("close", help="向窗口发送 WM_CLOSE")
    window_target(close)
    close.set_defaults(handler=cmd_close)

    wait = commands.add_parser("wait", help="等窗口出现/消失或进程退出")
    wait.add_argument("--title", help="窗口标题子串")
    wait.add_argument("--pid", type=int, default=0)
    wait.add_argument("--process", help=f"按进程名筛选，默认 {DEFAULT_PROCESS}")
    wait.add_argument("--gone", action="store_true")
    wait.add_argument("--exit", action="store_true")
    wait.add_argument("--timeout-sec", type=float, default=30)
    wait.add_argument("--interval", type=int, default=200)
    wait.set_defaults(handler=cmd_wait)

    shot = commands.add_parser("shot", help="截图（桌面、--crop 区域或指定窗口）")
    window_target(shot)
    shot.add_argument("--crop", help="只截 x,y,w,h")
    shot.add_argument("--marks", nargs="*", help="画圈坐标 x,y")
    shot.add_argument("--name", help="文件名")
    shot.add_argument("--out", help="保存路径")
    shot.set_defaults(handler=cmd_shot)

    key = commands.add_parser("key", help="按键，如 key f5 ctrl+n")
    key.add_argument("combos", nargs="+")
    key.add_argument("--interval", type=int, default=60)
    window_target(key)
    key.set_defaults(handler=cmd_key)

    type_ = commands.add_parser("type", help="输入 Unicode 文本")
    type_.add_argument("text", nargs="?")
    type_.add_argument("-f", "--file")
    window_target(type_)
    type_.set_defaults(handler=cmd_type)

    click = commands.add_parser("click", help="鼠标点击")
    click.add_argument("x", type=int)
    click.add_argument("y", type=int)
    click.add_argument("--button", choices=["left", "right", "middle"], default="left")
    click.add_argument("--count", type=int, default=1)
    click.add_argument("--modifiers")
    click.add_argument("--hwnd")
    click.set_defaults(handler=cmd_click)

    move = commands.add_parser("move", help="移动鼠标指针")
    move.add_argument("x", type=int)
    move.add_argument("y", type=int)
    move.set_defaults(handler=cmd_move)

    drag = commands.add_parser("drag", help="鼠标拖动")
    drag.add_argument("x1", type=int, nargs="?")
    drag.add_argument("y1", type=int, nargs="?")
    drag.add_argument("x2", type=int, nargs="?")
    drag.add_argument("y2", type=int, nargs="?")
    drag.add_argument("--path", nargs="*")
    drag.add_argument("--steps", type=int, default=20)
    drag.add_argument("--interval", type=int, default=8)
    drag.add_argument("--button", choices=["left", "right", "middle"], default="left")
    drag.add_argument("--hwnd")
    drag.set_defaults(handler=cmd_drag)

    scroll = commands.add_parser("scroll", help="滚轮")
    scroll.add_argument("x", type=int)
    scroll.add_argument("y", type=int)
    scroll.add_argument("amount", type=int)
    scroll.add_argument("--horizontal", action="store_true")
    scroll.set_defaults(handler=cmd_scroll)

    logs = commands.add_parser("logs", help="查看 %%AppData%%\\CalDesk\\caldesk.log")
    logs.add_argument("--lines", type=int, default=80)
    logs.add_argument("--all", action="store_true")
    logs.add_argument("--file")
    logs.add_argument("--json", action="store_true")
    logs.set_defaults(handler=cmd_logs)

    pull = commands.add_parser("pull", help="拉回虚拟机文件")
    pull.add_argument("remote")
    pull.add_argument("--out")
    pull.set_defaults(handler=cmd_pull)

    push = commands.add_parser("push", help="推送本地文件或目录到虚拟机")
    push.add_argument("local")
    push.add_argument("remote")
    push.set_defaults(handler=cmd_push)

    config = commands.add_parser("config", help="查看或修改 %%AppData%%\\CalDesk\\settings.json")
    config.add_argument("action", choices=["show", "path", "set", "reset"])
    config.add_argument("assignments", nargs="*")
    config.add_argument("--json", action="store_true")
    config.set_defaults(handler=cmd_config)

    events = commands.add_parser("events", help="查看应用崩溃事件与 WER 报告")
    events.add_argument("--hours", type=float, default=24)
    events.add_argument("--count", type=int, default=30)
    events.add_argument("--pattern", default=DEFAULT_PROCESS)
    events.add_argument("--json", action="store_true")
    events.set_defaults(handler=cmd_events)

    smoke = commands.add_parser("smoke", help="CalDesk 基础实机烟测")
    smoke.add_argument("--install", action="store_true")
    smoke.add_argument("--keep", action="store_true")
    smoke.set_defaults(handler=cmd_smoke)

    fg = commands.add_parser("fg", help="查询当前前台窗口句柄、进程和光标坐标")
    fg.add_argument("--json", action="store_true")
    fg.set_defaults(handler=cmd_fg)

    scenario = commands.add_parser("scenario", help="运行 CalDesk 端到端/桌面实机验收场景（batch2 / batch3）")
    scenario.add_argument("suite", choices=["batch2", "batch3"])
    scenario.add_argument("--lan-host", default="", help="CalDAV 测试服务宿主机 IP（默认按 --target 路由自动识别）")
    scenario.add_argument("--port", type=int, default=18440)
    scenario.set_defaults(handler=cmd_scenario)

    uia = commands.add_parser("uia", help="通过 UIA 枚举或点击界面控件")
    window_target(uia)
    uia.add_argument("--name", help="控件名称筛选")
    uia.add_argument("--automation-id", help="AutomationId 筛选")
    uia.add_argument("--control-type", help="ControlType 筛选，如 Button / Edit / CheckBox")
    uia.add_argument("--exact", action="store_true")
    uia.add_argument("--limit", type=int, default=250)
    uia.add_argument("--click", action="store_true", help="点击命中的第 --index 个可见可用控件中心")
    uia.add_argument("--index", type=int, default=0)
    uia.add_argument("--button", choices=["left", "right", "middle"], default="left")
    uia.add_argument("--count", type=int, default=1)
    uia.add_argument("--json", action="store_true")
    uia.set_defaults(handler=cmd_uia)

    return parser


def main(argv: list[str] | None = None) -> int:
    ns = build_parser().parse_args(argv)
    vm = Vm(ns)
    try:
        code = ns.handler(vm, ns)
    except WvmError as error:
        print(f"虚拟机代理报错 [{error.code}]：{error.detail.strip()}", file=sys.stderr)
        return 1
    except json.JSONDecodeError as error:
        print(f"JSON 解析失败：{error}", file=sys.stderr)
        return 2
    return code if isinstance(code, int) else 0


if __name__ == "__main__":
    sys.exit(main())
