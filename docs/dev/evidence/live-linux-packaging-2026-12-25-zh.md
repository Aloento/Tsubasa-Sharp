# Linux 打包安装、rollout 与卸载实机证据（2026-12-25，E1，已发布旧产物）

- 性质：单次、受控的 Linux 实机验收记录，针对已发布旧产物。它证明部分打包契约与多个真实缺陷，**不是 M8 完整通过声明**，也不是修复后新产物的验收。
- 被测产物：GitHub Release run `51813733907`（源提交 `ae7c4c0c3ba214901ce4a31cc1904d0340c13eaa`）的 artifact `tsubasa-sharp-release-0.1.0-preview.1`。Linux CLI 归档 `tsubasa-sharp-0.1.0-preview.1-linux-x64.tar.gz`，SHA-256 `9140f5c5d83c0f182a1341c2fb009272ea1d785701c0a28ea57f24a22efb3468`。
- 测试时仓库 HEAD：`800a666`（包含后续源码修复 `c206f82` 与 `800a666`）。这两个修复不在上面的旧产物里；本轮没有构建或实跑新产物。
- 环境：匿名主机标签 **E1**；Ubuntu 24.04.5 LTS，内核 `7.0.0-1013-oracle`，`x86_64`；SSH 用户 `ubuntu`，`sudo -n true` 成功；仅使用 loopback 高位 UDP 端口 `39443`。主机名、私网地址与 SSH 密钥路径不写入本文。
- 凭据边界：`setup server` 使用 `--json`（按 CLI 契约该输出不含口令、分享 URI 或二维码），文档和命令输出未打印配置内容；仅校验配置文件权限、大小与少量非敏感字段。测试公钥来自发布的 bundle，未生成或写入任何新签名密钥；未使用/打印旧 demo 私钥。
- 仓库内仅新增本证据文件；其余仓库改动（`c206f82`、`800a666`）由 lead 完成。

## 1. 基线、产物校验与旧产物的内嵌校验和缺陷

安装前 E1 基线（远端临时目录保存了快照，退出前已删除）：`tsubasa-sharp.service` 不存在（`is-active=inactive`、`is-enabled=not-found`）；`/usr/local/lib/tsubasa-sharp`、`/usr/local/bin/tsubasa-sharp`、`/etc/tsubasa-sharp`、`/etc/systemd/system/tsubasa-sharp.service`、`/var/lib/tsubasa-sharp`、`/run/tsubasa-sharp` 均不存在；无 `tsubasa-sharp` 进程，无 `39443/TCP` 或 `39443/UDP` 监听。已有系统服务未改动。

下载到仓库外本地临时目录后：

- `sha256sum -c tsubasa-sharp-0.1.0-preview.1-linux-x64.tar.gz.sha256` → **OK**。
- 仓库离线验证器 `scripts/release/rollout_manifest.py verify --public-key release-signing-public.pem --artifact ...tar.gz` → **PASS**，`version=0.1.0-preview.1 rid=linux-x64 keyId=tsubasa-demo-2026`。`SIGNING.txt` 显示该 run 的签名模式为 `provided-key`。
- 在 E1 再次 `sha256sum -c` 传输后的归档 sidecar → **OK**。
- `tar -tzf ...` 只有六个根级文件：`tsubasa-sharp`、`VERSION`、`tsubasa-sharp.service`、`install.sh`、`uninstall.sh`、`INSTALL.txt`。**没有 `SHA256SUMS`。**

### 1.1 旧产物的安装阻断：归档缺少内嵌 `SHA256SUMS`

在远端临时解包目录中直接执行 `sudo ./install.sh --version 0.1.0-preview.1`：

- 退出码 **1**；版本与架构检查后、任何安装写入前拒绝：
  `install.sh: error: SHA256SUMS not found next to install.sh; refusing to install an unverified file (local dev builds may pass --skip-verify)`
- 随后检查 `/usr/local/lib/tsubasa-sharp` 仍不存在。
- 除该失败外，解包内容自身完整：`tsubasa-sharp`、`install.sh`、`uninstall.sh` 为 0755，其它为 0644；`./tsubasa-sharp version` 报告 `version: 0.1.0-preview.1`、`buildCommit: ae7c4c0...`、`runtime: NativeAOT`、`runtimeVersion: .NET 11.0.1`、`runtimeIdentifier: linux-x64`；`bash -n install.sh uninstall.sh` 通过。

**测试 harness 的真实性边界**：归档 sidecar 和签名清单验证通过后，在远端临时解包目录里对六个文件计算 SHA-256 生成了临时 `SHA256SUMS`，用作后续安装测试的输入。这一步只是让旧包的 `install.sh` 能继续执行，**不等于旧产物自带了发布者提供的该文件**；它不能替代对上架发布物内嵌校验和的验证。

源码修复 `c206f82` 已改为把 `SHA256SUMS` 纳入归档条目并静态检查；本轮没有新构建的发布归档，故修复后的归档内嵌校验和**未实跑**，必须在下一次构建/发布后复验。

## 2. 第一轮：原版本 `0.1.0-preview.1` 的安装、配置与 bootstrap

### 2.1 `install.sh` 与安装布局（成功，退出码 0）

命令：`cd <remote-tmp>/unpacked && sudo ./install.sh`。使用上面临时生成的 `SHA256SUMS`；archive 的 `VERSION` 文件给出 `0.1.0-preview.1`。

观察到的布局与权限（全部 root:root）：

| 对象 | 观察 |
|---|---|
| `/usr/local/lib/tsubasa-sharp/releases/0.1.0-preview.1/tsubasa-sharp` | 0755，10,905,744 字节；SHA-256 `83da14d89cf87a8308fd0bd2f6acaa4cc67a4a91c1ecedd7443fb6dc795e2b7a`，与解包二进制一致 |
| 同目录 `VERSION` | 0644，内容 `0.1.0-preview.1` |
| `/usr/local/lib/tsubasa-sharp/current` | 符号链接 → `releases/0.1.0-preview.1` |
| `/usr/local/bin/tsubasa-sharp` | 符号链接 → `../lib/tsubasa-sharp/current/tsubasa-sharp`；`realpath` 指向 seed 的发布目录 |
| `/etc/systemd/system/tsubasa-sharp.service` | 0644 |
| `/usr/local/lib/tsubasa-sharp/uninstall.sh` | 0755 |
| `/etc/tsubasa-sharp` | 0700（仅目录，尚无配置） |

`install.sh` 明确报告 `SHA-256 verified: tsubasa-sharp` 与 `VERSION`，并报告未启动服务、未调用 bootstrap、未改防火墙。安装后 `command -v tsubasa-sharp` 为 `/usr/local/bin/tsubasa-sharp`，`tsubasa-sharp version` 正常。

首次启动前 systemd 状态：`LoadState=loaded`、`ActiveState=inactive`、`SubState=dead`、`UnitFileState=disabled`；`ExecStart={ path=/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp ; argv[]=... serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json ; ... }`。安装器没有 enable、start 或 restart 服务。

### 2.2 `setup server`（成功，无 secret 输出）

命令：`sudo tsubasa-sharp setup server --port 39443 --listen 127.0.0.1:39443 --host 127.0.0.1 --json`。退出码 **0**；JSON 关键字段：`ok=true`、`started=false`、`serviceManaged=false`、`lookSiteChecked=false`、`containsSecret=false`、`shareUri=null`、`terminalQr=false`、`listen=127.0.0.1:39443`、`advertise=127.0.0.1:39443`。输出带 loopback-only 警告，并说明未改防火墙。

`/etc/tsubasa-sharp/server.json`：root:root，**0600**，314 字节；`/etc/tsubasa-sharp` 为 root:root 0700。解析配置仅确认顶层键含 `listen`/`password` 等（没有输出 password 值）；`listen` 端口为 `39443`。`setup` 后服务仍 `inactive`，端口 `39443` 监听数 **0**。

### 2.3 stock bootstrap 失败：`E_ROLLOUT_BOOTSTRAP_UNHEALTHY` 与 203/EXEC

命令：`sudo tsubasa-sharp rollout bootstrap --version 0.1.0-preview.1 --release-dir /usr/local/lib/tsubasa-sharp/releases/0.1.0-preview.1 --json`。

- 退出码 **1**；JSON `code=E_ROLLOUT_BOOTSTRAP_UNHEALTHY`。消息称该 release 已启动但健康检查失败：15 秒内 `/run/tsubasa-sharp/status.json` 未确认近期运行的服务（`state=stopped, reason=state_file_missing`）；ledger 仍记录为 active，提示修复后重跑。
- 立即检查 systemd：`Result=exit-code`、`ExecMainStatus=203`、`ActiveState=activating`、`SubState=auto-restart`、`NRestarts=5`；journal 重复出现 `Main process exited, code=exited, status=203/EXEC`。`/run/tsubasa-sharp` 与 `status.json` 均不存在。
- 模式对比：安装 seed `/usr/local/lib/tsubasa-sharp/releases/0.1.0-preview.1/tsubasa-sharp` 是 **0755**；bootstrap 复制出的 `/var/lib/tsubasa-sharp/rollout/releases/0.1.0-preview.1-fbbb53869dec/tsubasa-sharp` 是 **0644**。
- `current` 已被改为指向 rollout release `0.1.0-preview.1-fbbb53869dec`；`/usr/local/bin/tsubasa-sharp` 的 realpath 随之落到这个 0644 文件。之后普通 `tsubasa-sharp version` 退出 **126**，`sudo tsubasa-sharp rollout status` 报 command not found（sudo 无法执行非可执行目标）。
- 用仍可执行的 seed 路径二进制运行 `.../releases/0.1.0-preview.1/tsubasa-sharp rollout status --json` 可读到 ledger：`activeVersion=0.1.0-preview.1`、`activeReleaseId=0.1.0-preview.1-fbbb53869dec`、`activeSha256=fbbb53869deca43b82677f89db2ceb44ffbcd2cc2d8220ffa120f847f8732b2d`、`previous=null`、`pendingTransactionId=null`、`generation=1`、`exitCode=0`。
- 随后 `sudo systemctl stop tsubasa-sharp.service` 退出 **0**，停止自动重启循环；服务变为 `inactive/dead`。这一步只停止失败服务，没有修改代码或 ledger。

**根因定位（源码只读检查）**：`src/TsubasaSharp.Rollout/FileSystemOps.cs:38-54` 的 `CopyFile` 使用普通 `FileStream(..., FileMode.Create)` 读写，不保留 Unix 文件模式，目标按 umask 得到 0644；`FileSystemOps.cs:11-36` 的 `CopyDirectory` 同样丢失模式，备份也使用它（`RolloutBackupManager.cs:34,155`）。bootstrap 在 `src/TsubasaSharp.Rollout/RolloutOrchestrator.Bootstrap.cs:148` 调用 `CopyFile`。因此旧产物的 rollout 副本没有执行位，systemd 203/EXEC；`current` 切换后连 CLI 自身入口也失效。

源码修复 `800a666` 已修改复制/备份与 tar/zip 提取逻辑以保留 Unix 权限位（lead 报告 Rollout 180 通过、3 个仅 Unix 测试在 Windows 跳过）；该提交**不在旧产物中，本轮没有重编二进制，也没有实跑修复后的 bootstrap/upgrade**。

### 2.4 harness 辅助后的服务观察（仅在 chmod 后成立）

为继续观察打包单元与服务行为，仅对测试产生的 rollout 副本执行 `sudo chmod 0755 /var/lib/tsubasa-sharp/rollout/releases/0.1.0-preview.1-fbbb53869dec/tsubasa-sharp`，然后重跑同一 bootstrap 命令：

- 退出码 **0**，`state=alreadyActive`、`healthProbe=service-state-file`、`ok=true`；ledger 仍为 active preview.1。
- `/usr/local/bin/tsubasa-sharp` 恢复可执行；systemd：`Result=success`、`ActiveState=active`、`SubState=running`、`ExecMainPID=454631`、`NRestarts=0`、`UnitFileState=disabled`。
- 进程：`454631 /usr/local/lib/tsubasa-sharp/current/tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`。监听：`ss -lunpH` 显示 `127.0.0.1:39443`，进程 `tsubasa-sharp`、pid 454631（仅 UDP loopback）。
- `/run/tsubasa-sharp` 0700 root:root；`/run/tsubasa-sharp/status.json` 0600 root:root、226 字节；内容字段：`schema=tsubasa-sharp.service-state`、`state=running`、`pid=454631`、`listen=127.0.0.1:39443`、`updatedAt` 新、`health=unknown`。
- `sudo tsubasa-sharp status --json` 退出 **0**：`state=running`、`health=unknown`、`healthSource=none`、`stale=false`、`reason=state_file_reports_running`；evidence 中 state-file `valid`、process `alive`（PID 与起始时间匹配）、listener `not-checked`、service-manager `unsupported`。这不是网络数据面健康探测。
- `sudo tsubasa-sharp rollout status --json` 退出 **0**，active preview.1，previous/pending 为空。journal 出现 `tsubasa-sharp relay: ready listen=127.0.0.1:39443 capabilities=0x108 ...` 与 `tsubasa-sharp serve: running listen=127.0.0.1:39443 state=/run/tsubasa-sharp/status.json`。

**`doctor`**：`sudo tsubasa-sharp doctor` 退出 **0**；summary `pass=3, fail=0, skipped=2, runtimeOnly=5, unavailable=3`。它把 service、listener-health、local-handshake 等列为未执行/不可用，并自述不查询 systemd；不能把 doctor 退出 0 当作服务/监听真实健康证明。

**幂等重装**：在首轮 ledger 已初始化且服务运行时再次执行 `sudo ./install.sh`（同一解包目录，仍使用临时 `SHA256SUMS`）：退出 **0**；输出 `Existing rollout ledger found ... left the current symlink unchanged (rollout owns it)`；`current` 仍指向 rollout release，服务 PID 重装前后均为 454631，`ActiveState=active`、`SubState=running`、监听数 1。未触发 restart/bootstrap。

## 3. 第二轮：version 覆盖、真实已签名清单的升级尝试与恢复

已发布清单版本为 `0.1.0-preview.1`，而升级要求目标严格新于 active。旧 bundle 的私钥不可用，故本轮没有生成新密钥或新归档；第二轮改用 `sudo ./install.sh --version 0.0.1` 给同一旧二进制写入一个较低 seed 版本标签 `0.0.1`（seed 目录 `releases/0.0.1`），从而让已发布的 `0.1.0-preview.1` 签名清单成为严格更新版本。**`0.0.1` 只是测试标签，不是另一次真实构建；该轮仍针对旧产物。**

- 安装：退出 **0**；输出 `Version: 0.0.1 (from --version)`；`releases/0.0.1/tsubasa-sharp` 为 0755、`VERSION` 为 0644 且内容 `0.0.1`；`current -> releases/0.0.1`。二进制仍是上面 preview.1 的同一字节。
- 再次 `setup server`（同端口、`--json`）：退出 **0**，配置仍为 root:root 0600。
- stock bootstrap `--version 0.0.1 --release-dir /usr/local/lib/tsubasa-sharp/releases/0.0.1 --json`：退出 **1**，`E_ROLLOUT_BOOTSTRAP_UNHEALTHY`；消息为 15 秒内 systemd unit 不 active（systemctl exit code 3）；诊断 `ExecMainStatus=203`、`ActiveState=activating`、`SubState=auto-restart`、rollout 副本 0644、seed 0755、active release `0.0.1-bc33742f4e0b`；`tsubasa-sharp version` 退出 126。随后停止失败的 unit（退出 0）。
- 同样只对测试 rollout 副本做 `chmod 0755`，重跑 bootstrap：退出 **0**，`alreadyActive`；服务 active/running，MainPID 455228，监听 `39443/UDP` 1 条。
- 将 bundle 中的**公钥**安装到 `/etc/tsubasa-sharp/release-public.pem`（0644 root:root）；未在 E1 放置私钥。

### 3.1 已签名升级：签名/归档校验通过，但在 healthCheck 失败并 rollbackFailed

命令：

```text
sudo tsubasa-sharp upgrade --manifest <remote-tmp>/bundle/rollout-manifest-linux-x64.json \
  --artifact-dir <remote-tmp>/bundle --key-id tsubasa-demo-2026 --json
```

观察：

- 退出码 **1**；JSON `operation=upgrade`、`status=rollbackFailed`、`failedStage=healthCheck`、`failureCode=healthCheckFailed`、`manifestError=null`；`targetReleaseId=0.1.0-preview.1-9140f5c5d83c`、`targetVersion=0.1.0-preview.1`。说明已发布的签名清单（`keyId=tsubasa-demo-2026`）和归档哈希已被 CLI 接受，流程至少进入健康检查，而不是签名/清单拒绝。
- 返回状态仍记录 active `0.0.1-bc33742f4e0b`；`recovery.outcome=failed`，`recovery.version=0.0.1`；detail 同时报告新 release 健康检查失败（15 秒内状态文件未确认运行，`state_file_missing`）与恢复旧 release 也健康检查失败。
- 升级后 systemd：`MainPID=0`、`Result=exit-code`、`ExecMainStatus=203`、`NRestarts=5`、`ActiveState=activating`、`SubState=auto-restart`；`current` 被恢复到旧 release `0.0.1-bc33742f4e0b`。
- 文件系统证据：`releases/0.0.1-bc33742f4e0b/tsubasa-sharp`、新提取的 `releases/0.1.0-preview.1-9140f5c5d83c/tsubasa-sharp`、`backups/<id>/payload/tsubasa-sharp` **全部为 0644**；`transaction.json` 残留；新 release 目录包含六个归档文件。
- 随后 `sudo systemctl stop tsubasa-sharp.service` 退出 0 停止自动重启循环。

**结论**：旧产物的真实升级**没有成功**；失败与 bootstrap 同源——权限位在复制/备份/提取中丢失，导致新 release 和自动恢复的旧 release 都无法执行。没有成功升级就没有可回滚的 previous，因此本轮**未验证一次成功回滚**。

### 3.2 harness 修复模式后的 `rollout recover` 与负向测试

在停止失败 unit 后，对测试目录中三个 payload 二进制（old active、新 release、backup payload）执行 `chmod 0755`；用仍可执行的 seed 路径二进制执行：

```text
sudo /usr/local/lib/tsubasa-sharp/releases/0.0.1/tsubasa-sharp rollout recover --key-id tsubasa-demo-2026 --json
```

- 退出码 **0**；`operation=recover`、`status=succeeded`、`recovery.outcome=restored`；detail 为 `Cleaned up an interrupted upgrade that had not switched releases; the recorded active release 0.0.1 is healthy.`；ledger active `0.0.1-bc33742f4e0b`、`generation=3`、previous/pending 为空、`transaction.json` 已移除。
- systemd 恢复为 `ActiveState=active`、`SubState=running`、`MainPID=455460`、`NRestarts=0`、`ExecMainStatus=0`；`current` 指向旧 release；`/usr/local/bin/tsubasa-sharp` 可执行；监听 1 条；`sudo tsubasa-sharp rollout status --json` 退出 0。

负向分支（均在服务 active/running 时执行，结果未改变 PID 455460 或 current）：

- 错误密钥 ID 的升级：`sudo tsubasa-sharp upgrade ... --key-id wrong-key-id --json` → 退出 **1**，`status=failed`、`failedStage=verify`、`failureCode=manifestRejected`、`manifestError=unknownKey`；detail 指出清单签名的 key id `tsubasa-demo-2026` 不受信任。**没有进入 stop/extract/switch**，服务保持 active/running。
- 无 previous 时的回滚：`sudo tsubasa-sharp rollback --key-id tsubasa-demo-2026 --json` → 退出 **1**，`status=failed`、`failedStage=preflight`、`failureCode=noPreviousRelease`；PID 不变、服务仍 active/running、监听 1 条。

## 4. 卸载与基线恢复

1. **第一轮**：服务 active 时执行已安装的 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh --purge` → 退出 **0**。它停止服务，移除 unit 并 daemon-reload，移除命令符号链接、`current` 符号链接（目标为 rollout release）、seed 发布目录、安装的 uninstaller 与 `/usr/local/lib/tsubasa-sharp`，并删除 `/etc/tsubasa-sharp`。随后确认 unit `not-found`、`inactive`、无进程、`39443` 监听 0、`/run/tsubasa-sharp` 不存在；安装路径全部不存在，**rollout state 仍被保留**。为重置第二轮，手动移除测试创建的 `/var/lib/tsubasa-sharp/rollout` 与空的 `/var/lib/tsubasa-sharp`（基线本不存在）。
2. **第二轮默认卸载（不带 `--purge`）**：服务 active 时执行已安装的 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh` → 退出 **0**。服务停止、unit/符号链接/seed 目录/安装目录移除；`/etc/tsubasa-sharp` 保留，`server.json`（0600）与 `release-public.pem`（0644）仍在；rollout state 保留。
3. 再用解包目录的 `sudo <remote-tmp>/unpacked/uninstall.sh --purge` → 退出 **0**；删除 `/etc/tsubasa-sharp`。随后手动移除测试创建的 `/var/lib/tsubasa-sharp/rollout` 及空父目录。没有删除任何基线存在或来源不明的文件。
4. 删除远端临时目录 `/tmp/tsubasa-m8-*`（已核对确切路径）；检查本次用过的 `$HOME` 临时文件名无残留；仓库外本地下载临时目录在证据整理后清理。未执行任何 git add/commit/checkout/restore 等写操作。

最终基线复核（2026-12-25T16:54:56Z）：

- `systemctl is-active tsubasa-sharp.service` → `inactive`；`is-enabled` → `not-found`；`systemctl list-unit-files/list-units 'tsubasa-sharp*'` 无条目。
- 以 sudo 检查：`/usr/local/lib/tsubasa-sharp`、`/usr/local/bin/tsubasa-sharp`、`/etc/tsubasa-sharp`、`/etc/systemd/system/tsubasa-sharp.service`、`/var/lib/tsubasa-sharp`、`/run/tsubasa-sharp` **全部不存在**；在 `/etc`、`/usr/local/lib`、`/usr/local/bin`、`/var/lib`、`/run` 下 `find -iname '*tsubasa*'` 无结果。
- 无 `tsubasa-sharp` 进程；`39443/TCP|UDP` 监听 0；`/tmp/tsubasa*` 无条目；临时文件无残留。
- 残留：systemd journal 中仍保有本次 unit 的 101 行追加式日志（未清理/轮转宿主机日志）；没有残留 unit、文件、配置、公钥或进程。防火墙从未修改；E1 上其它服务未被操作。

## 5. 验收结论、限制与后续

**可据实确认的观察**：发布产物 sidecar 与已签名清单离线校验通过；旧包的安装/权限/符号链接/unit 路径在临时 SHA256SUMS 辅助下正确；`setup server --json` 不输出 secret 且配置 0600；安装器不启动/不 enable 服务；服务在 harness 恢复执行位后可 active/running、仅监听指定 loopback UDP、写状态文件，CLI status 与 rollout status 可读；doctor 离线摘要符合预期；幂等重装不改 current/PID；两种卸载路径与 rollout 状态保留/配置清理符合设计；失败后 ledger/current 可诊断并清理。

**未通过 / 不能声称**：
- 旧发布归档缺少 `SHA256SUMS`，原样解包安装被 `install.sh` 拒绝（退出 1，无写入）。
- 旧二进制的 stock bootstrap 必现 `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`、systemd 203/EXEC、模式 0644，且 `current` 切换后使 `/usr/local/bin/tsubasa-sharp` 不可执行；两次 seed 尝试均复现。
- 使用真实已发布 `0.1.0-preview.1` 签名清单的升级在 healthCheck 失败并报 `rollbackFailed`；未能成功升级，也未能验证一次成功回滚。
- 以上服务运行、`recover` 成功与负向测试均在 harness 对测试 payload 执行 `chmod 0755` 后观察；不得当作 stock 通过。
- 源码修复 `c206f82`（内嵌校验和）与 `800a666`（保留 Unix 权限位）在当前 HEAD `800a666` 已存在，但不在本轮旧产物中；本轮没有重新构建/下载新产物，也没有实跑修复后的 bootstrap/upgrade/rollback。必须在下一次构建发布后复验新的归档。

**其它范围限制**：单主机、单次运行；仅 loopback 高位端口 `39443`，未做跨主机 UDP 数据面或防火墙验证；未执行 `sudo systemctl enable`（服务始终 disabled）；未测 host reboot；未测 `--root` 测试前缀或 `--skip-verify`；未测 `setup server` 默认文本路径的 URI/QR 终端输出（使用 `--json` 避免 secret 输出）；未测试默认/自定义 `--config` 分支以外的安装器选项。本轮没有成功升级态，因此 rollback 的“消耗 previous”正向路径未被覆盖。

**后续必须做**：将 `c206f82`、`800a666` 推送到可构建环境并生成新发布产物；验证新 tar 包含 `SHA256SUMS` 且 `sha256sum -c` 通过；在干净主机上不做任何临时校验和/ chmod 辅助，重跑 install → setup → bootstrap → doctor → 用新产物和有效签名的更高级版本 upgrade → rollback → uninstall，并检查升级/回滚后的执行位、current、ledger 与基线恢复。在下一次全新构建产物实跑之前，M8 的 Linux 打包/rollout 验收仍不完整。

## 6. 关键命令复现索引

```text
# 仓库外本地临时目录（无凭证）；仓库根执行离线校验
sha256sum -c <bundle>/tsubasa-sharp-0.1.0-preview.1-linux-x64.tar.gz.sha256
python scripts/release/rollout_manifest.py verify --input <bundle>/rollout-manifest-linux-x64.json \
  --public-key <bundle>/release-signing-public.pem \
  --artifact <bundle>/tsubasa-sharp-0.1.0-preview.1-linux-x64.tar.gz
# 解包后（旧包缺 SHA256SUMS；测试 harness 在远端临时目录补齐）
sudo ./install.sh
sudo tsubasa-sharp setup server --port 39443 --listen 127.0.0.1:39443 --host 127.0.0.1 --json
sudo tsubasa-sharp rollout bootstrap --version 0.1.0-preview.1 \
  --release-dir /usr/local/lib/tsubasa-sharp/releases/0.1.0-preview.1 --json
sudo tsubasa-sharp doctor
sudo tsubasa-sharp rollout status --json
sudo systemctl show tsubasa-sharp.service -p ActiveState -p SubState -p MainPID -p ExecMainStatus
sudo ss -lunpH | grep ':39443'
# 第二轮使用 --version 0.0.1 seed 后，真实签名清单的升级尝试
sudo tsubasa-sharp upgrade --manifest <bundle>/rollout-manifest-linux-x64.json \
  --artifact-dir <bundle> --key-id tsubasa-demo-2026 --json
sudo tsubasa-sharp rollout recover --key-id tsubasa-demo-2026 --json
sudo tsubasa-sharp rollback --key-id tsubasa-demo-2026 --json
sudo /usr/local/lib/tsubasa-sharp/uninstall.sh            # 保留配置
sudo /usr/local/lib/tsubasa-sharp/uninstall.sh --purge    # 删除默认测试配置
```

注：`chmod 0755` 与临时 `SHA256SUMS` 是本文明确标出的测试 harness 补救，不是发布包行为；未修复的旧产物不能直接用这些步骤声称通过。
