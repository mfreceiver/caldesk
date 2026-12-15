#!/usr/bin/env bash
# scripts/release.sh — CalDesk 发版唯一入口（打 semver tag）。
# 详见 docs/VERSIONING.md。版本模型（go-around pattern，移植自 ocdroid）：
#   版本号不写在任何文件里，唯一来源是 git——
#     InformationalVersion/Version = git describe --tags --always --dirty（去前导 v）
#     FileVersion 第 4 段          = git rev-list --count HEAD（单调递增）
#   详见 Directory.Version.props。
#
# 本脚本只做「给仓库打一个新 semver tag + 质量门禁」：
#   1. 校验 类型、分支=main、已跟踪文件干净
#   2. 质量门禁：完整运行 scripts/check.sh（依赖方向/敏感文件/零警告编译/格式/全套测试）
#   3. 由最新 git tag 推算下一版本（patch|minor|major）
#   4. 生成 changelog（上个 tag..HEAD 的提交分组）
#   5. 创建 annotated tag（注释 = changelog）——不 commit 任何版本文件、不自动 push
#   6. 打印 push 命令 + 发布命令（./scripts/publish.sh -Version <tag> / publish.ps1 -Version <tag>）
#
# 「同版本族重发小修复」：tag 后的小修，直接 commit →
#   跑 scripts/publish.sh 或 scripts\publish.ps1（不带 -Version）→ EXE 自带 <tag>-<hash>、
#   文件版本号更高，可覆盖升级，无需新 tag。只有里程碑式发版才跑本脚本打新 tag。

set -euo pipefail

TYPE="${1:-}"
[[ "$TYPE" =~ ^(patch|minor|major)$ ]] || { echo "用法: ./scripts/release.sh <patch|minor|major>"; exit 1; }

REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"
REPO_ROOT="$(git rev-parse --show-toplevel 2>/dev/null || printf '%s' "$REPO_ROOT")"
cd "$REPO_ROOT"

# --- 1. git 前置校验 ---
BRANCH=$(git branch --show-current)
[[ "$BRANCH" == "main" ]] || { echo "❌ 当前分支=$BRANCH，发版必须在 main"; exit 1; }

# 允许 untracked，但已跟踪文件不能有改动
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "❌ 已跟踪文件有未提交改动，先 commit 或 stash："; git status -s; exit 1
fi

# --- 2. 质量门禁（完整运行 scripts/check.sh，绝不跳过或静默放行）---
if ! command -v dotnet >/dev/null 2>&1; then
  echo "❌ 未找到 dotnet SDK，拒绝打发版 tag。" >&2
  exit 1
fi
CHECK_SCRIPT="$REPO_ROOT/scripts/check.sh"
if [[ ! -f "$CHECK_SCRIPT" ]]; then
  echo "❌ 缺少统一门禁脚本 $CHECK_SCRIPT，拒绝打发版 tag。" >&2
  exit 1
fi
echo "==> 运行统一质量门禁（scripts/check.sh）"
bash "$CHECK_SCRIPT"

# --- 3. 推算下一版本 ---
LATEST="$(git describe --tags --abbrev=0 2>/dev/null || true)"
if [[ -z "$LATEST" ]]; then
  echo "（无历史 tag，初始化为 0.1.0）"
  NEXT="0.1.0"
else
  BASE="${LATEST#v}"
  MAJOR="$(echo "$BASE" | cut -d. -f1)"
  MINOR="$(echo "$BASE" | cut -d. -f2)"
  PATCH="$(echo "$BASE" | cut -d. -f3)"
  PATCH="${PATCH:-0}"
  case "$TYPE" in
    major) MAJOR=$((MAJOR+1)); MINOR=0; PATCH=0;;
    minor) MINOR=$((MINOR+1)); PATCH=0;;
    patch) PATCH=$((PATCH+1));;
  esac
  NEXT="$MAJOR.$MINOR.$PATCH"
fi
TAG="v$NEXT"

echo "==> 下一版本: $TAG （基于 $([ -n "$LATEST" ] && echo "$LATEST" || echo "无tag")，bump=$TYPE）"

# --- 4. changelog（上个 tag..HEAD，按 conventional 前缀分组）---
RANGE="$([ -n "$LATEST" ] && echo "$LATEST..HEAD" || echo "HEAD")"
# 提交主题一行一条（新→旧，不含 merge），按前缀分组：feat/add/新增/支持 → 「新增」，fix/修复/修正 → 「修复」，
# 其余 → 「其他」。ASCII 类型须带 conventional 分隔（可带 (scope)，再接 : 或 ：），免得 "address" 之类被当作 add；
# 中文类型直接按前缀匹配。输出仍是「- subject」，组内顺序与 git log 一致（新→旧）。
SUBJECTS="$(git log "$RANGE" --pretty=format:"%s" --no-merges 2>/dev/null || true)"
FEAT_RE='^(feat|add)(\([^)]*\))?(:|：)|^(新增|支持)'
FIX_RE='^fix(\([^)]*\))?(:|：)|^(修复|修正)'
KNOWN_RE='^(feat|fix|add)(\([^)]*\))?(:|：)|^(新增|支持|修复|修正)'
feat=""; fix=""; other=""
if [[ -n "$SUBJECTS" ]]; then
  feat="$(printf '%s\n' "$SUBJECTS" | grep -iE "$FEAT_RE" | sed 's/^/- /' || true)"
  fix="$(printf '%s\n' "$SUBJECTS" | grep -iE "$FIX_RE" | sed 's/^/- /' || true)"
  other="$(printf '%s\n' "$SUBJECTS" | grep -ivE "$KNOWN_RE" | sed 's/^/- /' || true)"
fi
BUILD_CREATED=0
if [[ ! -d "$REPO_ROOT/.build" ]]; then
  mkdir -p "$REPO_ROOT/.build"
  BUILD_CREATED=1
fi
CHANGELOG_FILE="$(mktemp "$REPO_ROOT/.build/caldesk-changelog.XXXXXX")"
cleanup_changelog() {
  rm -f -- "${CHANGELOG_FILE:-}"
  if [[ "${BUILD_CREATED:-0}" -eq 1 ]]; then
    rmdir "$REPO_ROOT/.build" 2>/dev/null || true
  fi
}
trap cleanup_changelog EXIT
{
  echo "CalDesk $NEXT"
  echo ""
  if [[ -n "$feat" ]]; then echo "## 新增 / Features"; echo "$feat"; echo ""; fi
  if [[ -n "$fix" ]]; then echo "## 修复 / Fixes"; echo "$fix"; echo ""; fi
  if [[ -n "$other" ]]; then echo "## 其他"; echo "$other"; echo ""; fi
} > "$CHANGELOG_FILE"
echo "--- changelog ---"; cat "$CHANGELOG_FILE"; echo "-----------------"

# --- 5. 创建 annotated tag（不 push）---
git tag -a "$TAG" -F "$CHANGELOG_FILE"
echo ""
echo "✅ 已创建 tag $TAG（未 push）"
echo ""
echo "下一步（人工确认后执行）："
echo "  git push origin main $TAG"
echo "  # 然后发布带干净版本号的 EXE（任一平台，产物 → release/CalDesk.exe）："
echo "  ./scripts/publish.sh -Version $TAG          # Linux / macOS"
echo "  powershell -ExecutionPolicy Bypass -File scripts\\publish.ps1 -Version $TAG   # Windows"
