#!/usr/bin/env bash
# scripts/check.sh — CalDesk 统一质量门禁（"一条命令全绿才算完成"）
# 步骤：依赖方向 → 敏感文件 → Python 工具静态检查 → 零警告编译 → 格式 → 全套测试
# 用法：./scripts/check.sh [--skip-format]
set -euo pipefail

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

SKIP_FORMAT=0
if [[ "${1:-}" == "--skip-format" ]]; then
  SKIP_FORMAT=1
fi

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

echo "==> [1/6] 依赖方向与架构边界检查"
python3 - <<'PY'
import os, re, sys, xml.etree.ElementTree as ET

root = os.getcwd()
errors = []

def csproj_refs(rel):
    tree = ET.parse(os.path.join(root, rel))
    projs = [el.attrib.get("Include", "") for el in tree.findall(".//ProjectReference")]
    pkgs = [el.attrib.get("Include", "") for el in tree.findall(".//PackageReference")]
    return projs, pkgs

core_projs, core_pkgs = csproj_refs("src/CalDesk.Core/CalDesk.Core.csproj")
if core_projs or core_pkgs:
    errors.append(f"CalDesk.Core must stay 0-dependency, found refs={core_projs} pkgs={core_pkgs}")

for proj in ("CalDesk.Storage", "CalDesk.CalDav"):
    projs, _ = csproj_refs(f"src/{proj}/{proj}.csproj")
    for p in projs:
        if "CalDesk.Core.csproj" not in p.replace("\\", "/"):
            errors.append(f"{proj} may only reference CalDesk.Core, found: {p}")

def scan_usings(rel_dir, forbidden_prefixes):
    base = os.path.join(root, rel_dir)
    for cur, dirs, files in os.walk(base):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
        for fn in files:
            if not fn.endswith(".cs"):
                continue
            fp = os.path.join(cur, fn)
            with open(fp, encoding="utf-8", errors="ignore") as f:
                for lineno, line in enumerate(f, 1):
                    m = re.match(r"^\s*using\s+(CalDesk\.[A-Za-z0-9_.]+)\s*;", line)
                    if not m:
                        continue
                    ns = m.group(1)
                    if any(ns == p or ns.startswith(p + ".") for p in forbidden_prefixes):
                        rel = os.path.relpath(fp, root)
                        errors.append(f"Forbidden dependency {ns} in {rel}:{lineno}")

scan_usings("src/CalDesk.Core", ("CalDesk.Storage", "CalDesk.CalDav", "CalDesk.App"))
scan_usings("src/CalDesk.Storage", ("CalDesk.CalDav", "CalDesk.App"))
scan_usings("src/CalDesk.CalDav", ("CalDesk.Storage", "CalDesk.App"))
scan_usings("src/CalDesk.App/Views", ("CalDesk.Storage", "CalDesk.CalDav"))

if errors:
    for e in errors:
        print("ERROR:", e, file=sys.stderr)
    sys.exit(1)
print("OK: 依赖方向与分层边界干净")
PY

echo "==> [2/6] 敏感文件与密钥防呆检查"
for secret_file in docs/LOCAL.md .env secrets.json; do
  if git ls-files --error-unmatch "$secret_file" >/dev/null 2>&1; then
    echo "ERROR: $secret_file 不得被 Git 跟踪！" >&2
    exit 1
  fi
done
if git grep -nE "BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY" -- ':!.build' ':!tests' >/dev/null 2>&1; then
  echo "ERROR: 检测到私钥文本！" >&2
  exit 1
fi
echo "OK: 敏感文件未被跟踪"

echo "==> [3/6] Python 工具静态检查（语法 + 未定义名）、实机 agent 脚本纯 ASCII、实机工具回归测试"
# tools/ 下的实机脚本要跑几十分钟，一个只在某一步才执行到的未定义名等于白跑一趟：这里提前拦下。
python3 scripts/py_check.py --self-test
python3 scripts/py_check.py tools scripts/py_check.py
# tools/winvm-agent.ps1 由 Windows PowerShell 5.1 按本地代码页读取（无 BOM）：出现非 ASCII 字节就会被读坏。
python3 - <<'PY'
import sys

path = "tools/winvm-agent.ps1"
data = open(path, "rb").read()
bad = [n for n, line in enumerate(data.split(b"\n"), 1) if any(b > 0x7F for b in line)]
if bad:
    print(f"ERROR: {path} 必须是纯 ASCII，这些行含非 ASCII 字节: {bad[:20]}", file=sys.stderr)
    sys.exit(1)
print(f"OK: {path} 是纯 ASCII")
PY

# 实机工具的回归测试（标准库 unittest，不需要 VM；输入是 guest 真实回报过的数据）
python3 -m unittest discover -s tools/tests -p "test_*.py"

echo "==> [4/6] 零警告编译（-warnaserror）"
dotnet build CalDesk.slnx -c Debug --no-incremental -warnaserror

if [[ "$SKIP_FORMAT" -eq 0 ]]; then
  echo "==> [5/6] 代码格式检查（dotnet format --verify-no-changes）"
  dotnet format CalDesk.slnx --no-restore --verify-no-changes
else
  echo "==> [5/6] 已跳过格式检查（--skip-format）"
fi

echo "==> [6/6] 全套自动化测试（Core + CalDav + Storage + App 无头）"
dotnet test CalDesk.slnx --no-build --verbosity minimal

if command -v lizard >/dev/null 2>&1; then
  echo "==> [附加信号] 圈复杂度检查（lizard -C 25）"
  lizard src -l csharp -C 25 --warnings_only -x '*/obj/*' -x '*/bin/*' || true
fi

echo "✅ ALL CHECKS PASSED"
