# scripts/publish.sh 和 scripts\publish.ps1 做的是同一件事；这个文件给 Windows 用（或 ssh winbuild）。
# 产物: <repo>\release\CalDesk.exe  （单文件、framework-dependent；目标机需要 x64 .NET Runtime 11）
#
# 用法:
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1                # 版本 = git describe
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version 0.1.0 # 里程碑版本：tag 必须在 HEAD 上
param(
    [string]$Version = ""   # 传入时作为 -p:ReleaseVersion=<Version>；为空则版本取 git describe
)

$ErrorActionPreference = "Stop"
$repoRoot  = Split-Path -Parent $PSScriptRoot        # scripts\.. = 仓库根
Set-Location $repoRoot
$releaseDir = Join-Path $repoRoot "release"

$props = @(
    "-p:DebugType=none",          # 不嵌入调试信息
    "-p:DebugSymbols=false"       # 不生成 .pdb
)
if ($Version) {
    $tag = "v$($Version.TrimStart('v'))"
    git rev-parse -q --verify "refs/tags/$tag^{commit}" 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Error "tag $tag 不存在。里程碑版本先运行 scripts/release.sh <patch|minor|major> 打 tag。"; exit 1 }
    $onHead = git rev-list -n 1 $tag
    $head   = git rev-parse HEAD
    if ($onHead -ne $head) { Write-Error "tag $tag 不在 HEAD 上：带干净版本号的发布只能在打 tag 的那个提交上进行。"; exit 1 }
    $props += "-p:ReleaseVersion=$($Version.TrimStart('v'))"
}

# 清空 release/，只留本次产物。
if (Test-Path $releaseDir) { Remove-Item -Recurse -Force $releaseDir }
New-Item -ItemType Directory -Force $releaseDir | Out-Null

$label = if ($Version) { $Version } else { "git-describe" }
Write-Host "==> dotnet publish -> release\  (版本: $label)" -ForegroundColor Cyan
dotnet publish src/CalDesk.App/CalDesk.App.csproj `
    -c Release -r win-x64 --self-contained false `
    -o $releaseDir --nologo @props
if ($LASTEXITCODE -ne 0) { Write-Error "publish 失败 (退出码 $LASTEXITCODE)"; exit $LASTEXITCODE }

# 单文件必须是唯一产物。
$files = @(Get-ChildItem -Force $releaseDir)
if ($files.Count -ne 1 -or $files[0].Name -ne "CalDesk.exe") {
    Write-Error "release\ 应当只包含 CalDesk.exe，实际有: $($files.Name -join ', ')"
    exit 1
}

$mb = [math]::Round((Get-Item (Join-Path $releaseDir "CalDesk.exe")).Length / 1MB, 2)
Write-Host "==> OK: $releaseDir\CalDesk.exe  ($mb MB)" -ForegroundColor Green
Write-Host "    (单文件、framework-dependent —— 目标机需要安装 x64 .NET Runtime 11)"

dotnet msbuild scripts/package.proj -nologo
if ($LASTEXITCODE -ne 0) { throw "CalDesk.zip 打包失败" }
