#!/usr/bin/env bash
# scripts/publish.sh — 发布 CalDesk 为单文件 EXE（在 Linux、macOS 或 Windows 上均可运行）
#
# 用法:
#   scripts/publish.sh                  # 版本 = git describe（开发/试用构建）
#   scripts/publish.sh -Version <tag>   # 里程碑版本：tag 必须存在于 HEAD（先用 scripts/release.sh 打 tag）
#
# 产物: <repo>/release/CalDesk.exe  （单文件、framework-dependent；目标机需要 x64 .NET Runtime 11）
# 与 scripts/publish.ps1 等价：同一份源码在两个平台产出同一形状的包。Linux 上不需要任何交叉工具链。

set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"

props=()
case "${1:-}" in
  "")
    ;;
  -Version|-version|--version|-v)
    version="${2:-}"
    if [[ $# -ne 2 || -z "$version" ]]; then
      echo "用法: scripts/publish.sh [-Version <tag>]" >&2
      exit 1
    fi
    tag="v${version#v}"
    if ! git rev-parse -q --verify "refs/tags/$tag^{commit}" >/dev/null; then
      echo "❌ tag $tag 不存在。里程碑版本先运行 scripts/release.sh <patch|minor|major> 打 tag。" >&2
      exit 1
    fi
    if [[ "$(git rev-list -n 1 "$tag")" != "$(git rev-parse HEAD)" ]]; then
      echo "❌ tag $tag 不在 HEAD 上：带干净版本号的发布只能在打 tag 的那个提交上进行。" >&2
      exit 1
    fi
    props=("-p:ReleaseVersion=${tag#v}")
    ;;
  *)
    echo "用法: scripts/publish.sh [-Version <tag>]" >&2
    exit 1
    ;;
esac

# 每次都清空 release/，目录里只留本次产物。
rm -rf -- "$root/release"
mkdir -p -- "$root/release"

echo "==> dotnet publish -> release/  (版本: $([[ ${#props[@]} -gt 0 ]] && echo "${props[0]#-p:ReleaseVersion=}" || echo 'git describe'))"
dotnet publish src/CalDesk.App/CalDesk.App.csproj -c Release -r win-x64 \
  --self-contained false -o "$root/release" \
  -p:DebugType=none -p:DebugSymbols=false "${props[@]}"

# 单文件必须是唯一产物。
shopt -s nullglob dotglob
files=("$root"/release/*)
if [[ ${#files[@]} -ne 1 || ! -f "$root/release/CalDesk.exe" ]]; then
  echo "❌ release/ 应当只包含 CalDesk.exe，实际有 ${#files[@]} 项:" >&2
  printf '   %s\n' "${files[@]}" >&2
  exit 1
fi

size=$(du -h "$root/release/CalDesk.exe" | cut -f1)
echo "✅ OK: $root/release/CalDesk.exe ($size)"
echo "   单文件、framework-dependent —— 目标机需要安装 x64 .NET Runtime 11"

dotnet msbuild scripts/package.proj -nologo
