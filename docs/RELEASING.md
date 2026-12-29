# 发布与推送流程（Releasing & Pushing）

CalDesk 的发布动作：**日常开发推送（GitHub origin）**、**打版本 tag（release.sh）**、
**公开仓库脱敏自检（GitHub，保持无私人信息）**。版本号模型见 [`VERSIONING.md`](./VERSIONING.md)。

## 1. 日常开发 → GitHub（origin，公开单线）
> 2026-12 起开发主仓已迁移至公开 GitHub `mfreceiver/caldesk`（原私有 Gitea 历史已清理），仅保留干净起点提交。

常规：
```bash
git add -A && git commit -m "..."
git push origin main
```
- 远端：`origin` = `https://github.com/mfreceiver/caldesk.git`（或 SSH `git@github.com:mfreceiver/caldesk.git`）。
- 作者邮箱：必须使用 GitHub noreply 地址（`16054496+mfreceiver@users.noreply.github.com`），否则推送会被 GitHub 邮箱隐私策略拒绝。
- **不要**把个人信息（server/token/密码）写进任何已跟踪文件——放 `docs/LOCAL.md`（gitignored）。

## 2. 打版本 tag（里程碑发版）
版本号**只来自 git tag**，不手写。用 `scripts/release.sh`：
```bash
./scripts/release.sh <patch|minor|major>
# 它会：校验 main+干净 → 完整运行 scripts/check.sh 门禁（缺 SDK 或任一步失败均中止）→ 推算下一 semver → 生成 changelog → 创建 annotated tag
# 不自动 push；打印 push + 发布命令。
git push origin main <new-tag>            # e.g. v0.1.1
```
首次发版（无历史 tag）→ `./scripts/release.sh patch` 初始化为 `v0.1.0`。

**发布带干净版本号的 EXE**（任一平台；产物 → `<repo>\release\CalDesk.exe`，目标机需装 x64 .NET Runtime 11）：
```bash
./scripts/publish.sh -Version <tag>                                          # Linux / macOS
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version <tag>   # Windows（或 ssh winbuild）
# 不带 -Version 则 versionName 自带 <tag>-<hash>（同版本族小修复可直接发，文件版本号更高、可覆盖升级）
```
> `scripts/publish.ps1` = single-file + 去 pdb + framework-dependent，输出到 `release\`（gitignored）。

### Release 正文

annotated tag 的提交分组用于维护追溯；GitHub Release 正文由维护者根据该 tag 的实际变化编写，不直接粘贴提交清单。先写升级必做操作及数据影响，再用简短条目说明用户可见变化、适用范围和已知限制；列明 `CalDesk.exe` 的 Windows 11 x64、.NET Runtime 11 要求与 SHA256 校验入口。核对正文、tag、构建来源和附件一致后再发布。没有经过核实的内容或只有占位文字时，保留草稿并停止发布。历史 Release 不因此改写。

两个发布脚本都会生成 `release/CalDesk.exe` 和 `.build/dist/CalDesk.zip` 并打印两份 SHA-256。将同一次构建的两个附件一起上传到草稿，确认 ZIP 根目录只有 CalDesk.exe，解压后与独立附件逐字节一致，并核对 GitHub 两份 digest。旧客户端依赖 EXE，新客户端优先下载 ZIP，两个文件名均须保留。

## 3. 公开镜像 → GitHub（干净单提交历史）
**为什么不能直接推全历史**：历史里曾含私人 CalDAV 密码/URL（即使在私有 Gitea 也别推到公开）。
GitHub 仓库 `mfreceiver/caldesk` 维护为**干净的单提交镜像**（一个 initial commit，无私人信息）。

### 3.1 首次发布（已做过一次）
```bash
# 从私有 origin 的 main 导出已跟踪文件（自动排除 gitignored 的 docs/LOCAL.md/.env）
rm -rf /tmp/opencode/caldesk-public && mkdir -p /tmp/opencode/caldesk-public
git -C <repo> archive main | tar -x -C /tmp/opencode/caldesk-public
cd /tmp/opencode/caldesk-public
git init -q -b main
git -c user.name=mfreceiver -c user.email=16054496+mfreceiver@users.noreply.github.com commit -q -m "CalDesk — public release"
git remote add origin git@github.com:mfreceiver/caldesk.git
git push -u origin main
```
> **认证**：GitHub HTTPS PAT 对该仓库只读；**用 SSH（`git@github.com:...` + 本机 `~/.ssh/id_rsa`）推**。

### 3.2 更新公开镜像
公开仓库保持**单个提交**（无历史可回溯）：每次同步重建一棵新树并强制推送，旧提交从 `main` 上消失。
```bash
cd /tmp/opencode/caldesk-public                     # 已 clone 的公开仓库（只有 .git 保留）
find . -mindepth 1 -maxdepth 1 ! -name .git -exec rm -rf {} +   # 清掉旧树，避免已删除文件残留
git -C <私有repo> archive main | tar -x -C .        # 覆盖为最新干净工作树（只含已跟踪文件）
# 先跑 §3.3 自检（私有值零命中），再提交：
git checkout --orphan clean-main
git add -A
git -c user.name=mfreceiver -c user.email=16054496+mfreceiver@users.noreply.github.com \
    commit -m "CalDesk — public sync (<describe>)"
git branch -M clean-main main
git push -f origin main
# 需要的话打公开 tag（tagger 也要用 noreply 身份，否则 tag 推送同样被邮箱隐私限制拒绝）：
git -c user.name=mfreceiver -c user.email=16054496+mfreceiver@users.noreply.github.com \
    tag -a v<x.y.z> -m "CalDesk <x.y.z>" && git push origin v<x.y.z>
```
- **作者邮箱必须是 GitHub 的 noreply 地址**（`16054496+mfreceiver@users.noreply.github.com`）。真实邮箱会触发 GitHub 的
  “push declined due to email privacy restrictions”，`mfreceiver@gmail.com` 即如此。
- 不要用“在旧树上叠加提交”的方式同步：那会保留旧提交，历史上出现过的私有值（如一次未脱敏的审计文档）会一直可查。
  重建单提交后，旧 SHA 在 GitHub 上从引用中消失；未被引用的对象由 GitHub 自行回收（若需立即彻底删除，联系 GitHub 支持）。

### 3.3 发布前自检（无私人信息残留）
把 `docs/LOCAL.md` 里记录的每个私有串（服务器域名、token、账号路径、密码）依次 grep，确认公开工作树里**只剩 `docs/LOCAL.md` 命中**：
```bash
# 把下面的占位符换成 docs/LOCAL.md 里的实际私有串
grep -rn -E "<private-domain>|<private-token>|<private-account-path>|<private-password>" \
  --include='*.md' --include='*.cs' --include='*.xaml' . | grep -v docs/LOCAL.md
# 期望：无输出（真实私有值只在 gitignored 的 docs/LOCAL.md）
```

## 4. 硬规则
- **历史里有密码** → 永远不要把私有 origin 的全历史推到公开仓库；公开仓库只走 §3 的干净镜像。
- **不要手写版本号** → 见 `VERSIONING.md`（git 派生）。
- **不要手动 `git tag` 发版** → 用 `release.sh`。
- 个人 token/密码/服务器地址只进 `docs/LOCAL.md`（gitignored），不进已跟踪文件。

## 提交信息规范

提交信息规范属于发版流程的一部分。格式固定为 `<type>(<scope>): <subject>`。

- `type` 必填，只允许：`feat`（新功能）、`fix`（产生 diff 并直接修复问题）、`to`（只产生 diff、暂不自动修复，最终修复用 `fix`）、`docs`（文档）、`style`（不影响代码运行的格式变动）、`refactor`（非新增功能、非修 bug 的代码重构）、`perf`（性能/体验优化）、`test`（增加测试）、`chore`（构建过程或辅助工具变动）、`revert`（回滚到上一版本）、`merge`（代码合并）、`sync`（同步主线或分支的 Bug）。
- `scope` 可选，说明影响范围；影响不止一个范围时用 `*`。
- `subject` 必填，简短描述不超过 50 个字符，使用中文。

提交前建议用 `commit-msg` 钩子校验标题，避免不合规信息进入历史。
