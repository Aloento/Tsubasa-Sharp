# 配置与本地数据

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：客户端预览档案 v1，另有独立的服务端配置 v1；不是完整客户端配置模型

**简体中文** · [English](../en/configuration.md)

## 几个不同的配置对象

预览 UI 持久化并使用的客户端档案是**客户端预览档案 v1**：服务器端点、端口、密码环境变量名，以及 FEC/HARQ/重排/混淆选项。它**不**含规则、DNS、TUN、代理组或其他完整客户端设置。[PLAN](../PLAN.md) 6.2 的完整 Profile 是目标设计。没有 Clash YAML/Mihomo/sing-box 导入、订阅、云同步或 WebDAV 备份。

share URI 现已接入 UI（导入与有条件复制）和 CLI（`share inspect|export|qr`、`setup server`）；生成的服务器配置是独立的 **`tsubasa-sharp.server.config` v1**，见下文。精确命令见 [CLI 参考](cli.md)。

## 客户端档案 JSON 格式

UI 档案使用严格外层信封与 camelCase 字段：

```json
{
  "schema": "tsubasa-sharp.client-profile",
  "version": 1,
  "profile": {
    "name": "doc-example",
    "serverHost": "198.51.100.10",
    "serverPort": 443,
    "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
    "fecGeneration": 16,
    "fecRepairs": 8,
    "harq": false,
    "reorder": false,
    "obfsPrefix": "off"
  }
}
```

仅语法示例：使用保留文档地址和测试值，**不是可工作的连接**。这里不存真实密码，只存环境变量名。不要在示例、文档或提交中放真实密码或私有服务器地址。

| 字段 | 约束 |
|---|---|
| `schema` / `version` | 必须为 `tsubasa-sharp.client-profile` 与整数 `1`；没有 v0/v2 迁移 |
| `name` | 非空、已 trim、最多 64 字符、无控制字符 |
| `serverHost` | 非空主机名或 IP，无空白或控制字符 |
| `serverPort` | `1..65535` |
| `passwordEnvironmentVariable` | 只存变量名；`[A-Z][A-Z0-9_]{0,127}` |
| `fecGeneration` | `1..256` |
| `fecRepairs` | `0..256`；`harq: true` 时必须大于 0 |
| `harq` / `reorder` | 布尔值；预览引擎选项，不证明真实网络行为 |
| `obfsPrefix` | 小写 `off`、`tls` 或 `random`；`socks5 --profile` 下 `tls`/`random` 隐含启用混淆 |

未知字段、重复字段、缺失必填字段、类型错误、无效枚举值、非对象根，或文档超过 **16 KiB** 都会被拒绝。档案是 UTF-8 JSON，没有可执行脚本或环境变量展开。share URI 在内存中解码成该档案；share 密码不会写进档案。

## 本地存储与档案目录

UI 数据根目录是操作系统 `LocalApplicationData` 下的 `TsubasaSharp`：Windows 正常为 `%LOCALAPPDATA%\TsubasaSharp`，Linux 为 `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp`；其他平台遵循 .NET 本地应用数据目录。源码运行时，这些目录只在 UI 写入时创建。安装脚本与发布工作流不会改变本页描述的 profile 格式。

| 数据根目录下的路径 | 内容 |
|---|---|
| `profiles/` | 每个档案一个 `{id}.profile.json` |
| `profiles/active-profile` | 文本指针，含一个活动档案 ID（加换行） |
| `shell-theme.txt` | `Light`、`Dark` 或 `System` |
| `shell-language.txt` | `zh-Hans`（默认）或 `en-US` |
| `system-proxy-ledger.json` | 系统代理恢复账本；只在管理器使用时出现，不要当普通设置编辑 |

档案 ID 必须匹配 `[a-z0-9][a-z0-9-]{0,39}`，且不能是保留的 Windows 设备名。目录最多保存 **64** 个顶层 `*.profile.json` 文件（损坏文件也计数）。保存先写同目录临时文件再移动；默认不覆盖已有文件，而 UI 编辑或已确认的 share 导入显式覆盖。UI share 导入派生 slug 风格 ID，替换该 ID 前会询问。没有跨进程写锁或父目录 `fsync` 保证，也不会静默替换损坏文件。CLI `--profile PATH` 从任意路径读取一个档案，不要求该目录或 ID 规则。

## 预设不是默认值

- `client`/`server` 未加 `--basic` 或显式 FEC 时使用自适应丢包探测：若一轮探测回复返回不足 80%，该发送方启用外层 FEC（generation 16、repairs 8）+ HARQ。无丢包路径保持 basic。`socks5` 与 `tun` 忽略档案的 FEC/HARQ/reorder 字段并警告。`serve` 更严格：只接受 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`，其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝。
- 新建档案表单使用候选预设 `china-lossy-v1` 默认值：`fecGeneration=16`、`fecRepairs=8`、`harq=false`、`reorder=false`、`obfsPrefix=off`。它来自 v19 公网基准 CN–NL 路径唯一 goodput 为正的配置；**不是**全局最优、无损方案、自动策略或性能验收。数据见 [v19 报告](../dev/benchmarks/public-links-v19-zh.md)。
- 预设不会自动接管会话。仍需创建/选择活动档案、提供密码并显式启动。没有自动 carrier 切换或默认 TUN。

## 界面如何找到 CLI

桌面预览启动本地混合代理会话前必须找到 CLI。搜索顺序：

1. 显式会话选项覆盖（仅嵌入/测试用）；
2. 环境变量 `TSUBASA_CLI_PATH`；
3. 应用程序旁的 `tsubasa-sharp`（`.exe`、无扩展名、`.dll`），再找兼容旧名的 `TsubasaSharp.Cli`；
4. 从 app 目录向上走到仓库的 `src/TsubasaSharp.Cli/bin/Release/net11.0`，再试 `Debug`，检查相同名称。

对 `.dll`，宿主通过 `DOTNET_HOST_PATH`、`DOTNET_ROOT`、当前宿主/`PATH` 和用户 `.dotnet` 目录定位 `dotnet`。按快速开始构建 CLI 就足够桌面源码运行。若移动后的安装找不到它，把 `TSUBASA_CLI_PATH` 设为实际 CLI 文件并重启 app。

## CLI 使用档案时的优先级

`socks5 --profile PATH` 从档案读取默认服务器主机/端口、混淆前缀和密码环境变量名。显式 `--server`、`--listen`、`--password`、`--obfs`、`--obfs-prefix` 覆盖对应档案值。没有 `--listen` 时默认 `127.0.0.1:1080`；`--listen` 接受端口 0。档案仍会完整校验，但流模式下其 FEC、HARQ、reorder 字段被**忽略**并给出一条 stderr 警告。全部选项见 [CLI 命令参考](cli.md)。

`tun --profile PATH` 用同一严格档案提供服务器主机/端口、密码环境变量名与混淆前缀；显式 `--password`/`--obfs`/`--obfs-prefix` 覆盖。规则、DNS、接口、MTU 与日志是独立 CLI 选项，不是档案字段；它忽略档案 FEC/HARQ/reorder 并警告。`serve` 使用独立的严格服务器配置 v1，不是客户端档案。

`doctor --profile PATH` 复用严格档案校验但只检查文件：不连接、不读取/打印命名密码环境变量、不检查系统服务。见 [doctor](cli.md#doctor离线预检)。

## 分享 URI、导入导出与二维码

**已提交的接线（`07c7488`、`c8668f7`、`fac46c2`）：**

- **UI 导入：** 分享按钮打开模态框，接受粘贴文本或只含一个 URI 的 UTF-8 文件（文件上限 64 KiB，trim 后文本上限 8192）。导入在本地校验、派生档案 ID、若已存在则询问覆盖、保存档案，并把密码放入本次运行的内存专用存储。没有活动档案时会设为活动档案。导入密码不持久化。
- **UI 导出：** 仅当活动档案的密码当前在内存中且可编码（32–1024 UTF-8 字节）时，Dashboard 可复制 share URI。含明文密码的完整 URI 写入 OS 剪贴板，报告成功/失败。UI 不渲染二维码、不扫描、不保存 share 文件。
- **CLI：** `share inspect`/`share export` 校验一个 URI 并输出脱敏、无机密文本或 JSON（`containsSecret=false`、`encrypted=false`）；`share qr` 把完整 URI 渲染到终端和/或仅所有者可读 PNG（显式机密输出；`--json` 永不含机密）。`setup server` 创建独立服务端配置及 share URI/终端 QR，可用 `--uri-file`/`--qr-png`。见 [CLI 参考](cli.md)。

**分享格式与库边界：**

- **URI 形状：** `tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...`。`env` 可省略（默认 `TSUBASA_PASSWORD`）；`secret` 必填，是**明文密码，32..1024 UTF-8 字节**。整个 URI 上限 8192 UTF-16 单元。校验字段顺序、严格百分号编码、未知/重复键与字段范围。把 URI 当凭据：绝不记录日志、截图或公开发布。
- **密码生成：** `SharePassword.Generate(byteCount = 32)` 使用密码学随机数；默认 32 字节变为 43 个无填充 base64url 字符，允许 32..1024 字节。它不会替你安全存储密码。
- **URI 编解码：** `ShareUriCodec.Encode` / `Decode` / `TryDecode` / `EncodeDocument`；`ShareProfile` 提供 `Validate()` 与 `ToClientProfile()`，只在内存中映射，不设环境变量也不写文件。
- **导入：** `ShareImport.ImportText` / `ImportFile` 返回结果对象，不抛校验异常。`ImportFile` 读取严格 UTF-8，默认文件上限 64 KiB；trim 后文本上限 8192。移除一个开头 BOM 和两端 ASCII 空白。
- **脱敏导出：** `ShareExport.ToJson` / `ToText` 产出 schema `tsubasa-sharp.share.export` v1，`containsSecret=false`、`encrypted=false`。`integritySha256` 只是检测意外改动的无密钥校验和，**不是 MAC、签名或加密备份**，不能恢复密码。
- **二维码渲染：** `TsubasaSharp.Qr.QrCodeRenderer` 把 UTF-8 文本（含 share URI）渲染到终端字符或 PNG 字节并保存；最大载荷 2331 UTF-8 字节；校验/错误信息不回显载荷。它不加密也不扫描二维码。它接入了 `share qr` 与 `setup server`；UI 不调用它。

细节见 [Share 库 README](../../src/TsubasaSharp.Share/README.md) 与 `src/TsubasaSharp.Qr` 项目。

## 服务端配置（由 `setup server` 生成）

服务端配置**不是**客户端档案，也不由 UI 使用。`setup server` 创建严格 UTF-8 JSON schema `tsubasa-sharp.server.config`、version `1`、mode `relay`，字段 `schema`、`version`、`mode`、`listen`、`advertise`、`name`、`password`、`fecGeneration`、`fecRepairs`、`harq`、`reorder`、`obfsPrefix`。`serve` 拒绝未知/重复/缺失字段；文件含服务器密码且仅所有者可读写。默认 Linux 路径 `/etc/tsubasa-sharp/server.json`；Windows/macOS 用用户目录。`serve --config PATH` 是已提交读取者；它只接受 relay 基线调优（`fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`），并为 `status` 写状态文件。见 [CLI 参考](cli.md)、[安装](installation.md)与 [Linux 打包切片](installation.md)。

## 尚未实现的配置能力

没有图形化规则/DNS 编辑器、UI TUN 控制、节点组、延迟组、进程规则、规则集下载、二维码扫描、Clash/订阅导入、加密备份、云同步或多配置生成。UI 不渲染 QR、不保存 share 文件，也没有更新入口。DoH/DoT 传输、内置 `data/rule-data` 与签名更新校验/HTTPS 暂存是独立库，不是 profile 字段，也未接 TUN/UI/CLI 更新流程。手改当前 v1 档案不能启用 PLAN 的目标行为。见[安全与隐私](security-privacy.md)。

---

[简体中文](configuration.md) · [English](../en/configuration.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
