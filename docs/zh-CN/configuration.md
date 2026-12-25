# 配置与本地数据

> 最后更新：2026-12-25 · 状态：客户端预览档案 v1；不是完整客户端配置模型

**简体中文** · [English](../en/configuration.md)

## 先分清两类“配置”

当前真正落盘并被预览 UI 使用的是**客户端预览档案 v1**：它保存一个服务端地址、端口、口令环境变量名，以及 FEC/HARQ/重排/混淆选项。它**不**包含规则、DNS、TUN、代理组或其他完整客户端配置。[PLAN](../PLAN.md) 第 6.2 节描述的完整 Profile（节点、代理组、规则、DNS、TUN 偏好等）是目标设计；目前没有 Clash YAML/Mihomo/sing-box 配置导入，也没有订阅、云同步或 WebDAV 备份。分享 URI 与去密导入/导出已有库实现（见下文），但还没有接入 UI/CLI。

## 档案 JSON 格式

UI 档案目录使用严格的外层信封，字段为 camelCase：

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

上例只展示语法，使用保留文档地址和测试值，**不代表可以连接**。真实口令不写在此文件里，只保存环境变量名；不要把真实口令或私有服务器地址写入示例、文档或提交。

| 字段 | 约束 |
|---|---|
| `schema` / `version` | 必须分别为 `tsubasa-sharp.client-profile` 和整数 `1`；不支持 v0/v2 迁移 |
| `name` | 非空、已去除首尾空白、最多 64 字符、无控制字符 |
| `serverHost` | 非空主机名或 IP，不含空白或控制字符 |
| `serverPort` | `1..65535` |
| `passwordEnvironmentVariable` | 只保存变量名，匹配 `[A-Z][A-Z0-9_]{0,127}` |
| `fecGeneration` | `1..256` |
| `fecRepairs` | `0..256`；`harq: true` 时必须大于 0 |
| `harq` / `reorder` | 布尔值；表示该档案的预览引擎选项，不代表真实网络效果 |
| `obfsPrefix` | 小写 `off`、`tls` 或 `random`；`tls`/`random` 在 `socks5 --profile` 中会隐含启用混淆 |

未知字段、重复字段、缺失必需字段、错误类型、错误枚举值、非对象根或超过 **16 KiB** 的文档都会被拒绝。预览档案文件是 UTF-8 JSON，没有可执行脚本或环境变量展开。

## 本地存储与档案目录

UI 数据根目录是操作系统的 `LocalApplicationData` 下的 `TsubasaSharp`：Windows 通常为 `%LOCALAPPDATA%\TsubasaSharp`；Linux 通常为 `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp`；其他平台由 .NET 的本地应用数据目录决定。当前没有安装器，因此这些目录只会在 UI 写入时创建。

| 路径（位于数据根内） | 内容 |
|---|---|
| `profiles/` | 每个档案一个 `{id}.profile.json` |
| `profiles/active-profile` | 只含一个活动档案 ID（加换行）的文本指针 |
| `shell-theme.txt` | `Light`、`Dark` 或 `System` |
| `shell-language.txt` | `zh-Hans`（默认）或 `en-US` |
| `system-proxy-ledger.json` | 系统代理恢复账本；只在系统代理管理器实际使用时出现，不要手工当作普通设置编辑 |

UI 关键词：档案 ID 必须匹配 `[a-z0-9][a-z0-9-]{0,39}`，不能是 Windows 保留设备名；目录最多容纳 **64** 个顶层 `*.profile.json`（包括损坏文件）。保存采用同目录临时文件、写入后移动的方式；默认不覆盖已有文件，UI 编辑走显式覆盖。没有跨进程写锁或父目录 `fsync` 保证，损坏文件不会被静默替换。CLI 的 `--profile PATH` 可直接读取任意路径的单个档案，不必放在此目录，也不要求 ID 规则。

## 预设与默认值不是一回事

- CLI 引擎默认保持保守：FEC、HARQ、重排和混淆默认关闭（`client`/`server` 的默认自适应探测见 [CLI 参考](cli.md)）；`socks5` 从不应用档案中的 FEC/HARQ/重排字段，只会给出忽略警告。
- 创建新档案时，表单默认值取自候选预设 `china-lossy-v1`：`fecGeneration=16`、`fecRepairs=8`、`harq=false`、`reorder=false`、`obfsPrefix=off`。它来自 v19 公网测试中 CN–NL 链路的唯一 goodput 正收益配置，**不是**全局最优、无损方案、自动策略或新性能验收。详细数据见 [v19 报告](../dev/benchmarks/public-links-v19-zh.md)。
- 该预设不会自动接管你的会话；你仍需创建/选择活动档案、提供口令并明确启动。没有自动载体切换或默认 TUN。

## 界面如何找到 CLI

桌面预览启动本地 SOCKS5 会话前需要找到 CLI。查找顺序为：

1. 会话选项中的显式覆盖（仅嵌入/测试用）；
2. 环境变量 `TSUBASA_CLI_PATH`；
3. 应用所在目录中名为 `tsubasa-sharp` 的 `.exe`/无扩展文件/`.dll`，随后兼容旧的 `TsubasaSharp.Cli` 名称；
4. 从应用目录向上查找仓库的 `src/TsubasaSharp.Cli/bin/Release/net11.0`，再查 `Debug` 下的同名文件。

若找到的是 `.dll`，运行宿主按 `DOTNET_HOST_PATH`、`DOTNET_ROOT`、当前宿主/`PATH`、用户目录 `.dotnet` 的顺序定位 `dotnet`。源码快速开始先构建 CLI 即可让桌面找到它；安装移动后的应用若找不到，请设 `TSUBASA_CLI_PATH` 指向实际 CLI 文件并重启应用。

## CLI 使用档案时的优先级

`socks5 --profile PATH` 只从档案取得默认服务端地址/端口、混淆前缀与口令环境变量名；显式 `--server`、`--listen`、`--password`、`--obfs`、`--obfs-prefix` 会覆盖相应档案值。没有 `--listen` 时默认 `127.0.0.1:1080`，`--listen` 接受端口 0 以取得系统分配端口。档案仍会完整校验，但其中 FEC、HARQ、重排字段在 SOCKS5 流模式中**被忽略**，并在标准错误给出一个警告。完整选项与示例见 [CLI 命令参考](cli.md)。

`doctor --profile PATH` 复用同一严格档案校验，但仅检查文件，不会连接、不读取或打印档案指定的口令环境变量，也不检查系统服务；见 [doctor](cli.md#doctor离线预检)。

## 分享 URI 与去密导出（仅库，尚无 UI/CLI）

`TsubasaSharp.Share` 库（`6aa92d5`）已经实现版本化分享 URI、密码生成与去密导入/导出；`TsubasaSharp.Qr`（`068704c`）提供终端和 PNG 二维码渲染库。它们在**已提交基线**中**没有**接入 UI 或 CLI：没有分享/导入入口、扫码、远程订阅、Clash/YAML 导入或自动写入档案目录。库本身不写盘、不修改环境变量、不把密码放进 `ClientProfile`。当前已提交界面无法粘贴分享 URI 并导入连接；下面的 API 是给集成方与测试使用的库边界。2026-12-25 撰写时，工作树出现了未提交的 `share inspect/export` CLI 预览，但它未经本文验收，不属已交付命令，下文不把它写成可用功能。

- **URI 形态：** `tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...`。`env` 可省略并默认 `TSUBASA_PASSWORD`；`secret` 必填，是 **32..1024 UTF-8 字节的明文密码**。整条 URI 上限 8192 个 UTF-16 单元，字段顺序、严格 percent-encoding、未知/重复键与字段取值都有严格校验。URI 含秘密，不应写入日志、截图或公开渠道。
- **密码生成：** `SharePassword.Generate(byteCount = 32)` 用加密随机数生成密码；默认 32 字节编码为 43 字符无填充 base64url，允许 32..1024 字节。这不会自动安全存储密码。
- **URI 编解码：** `ShareUriCodec.Encode` / `Decode` / `TryDecode` / `EncodeDocument`；`ShareProfile` 有 `Validate()` 与 `ToClientProfile()`，后者只做内存映射，不设置环境变量或落盘。
- **导入：** `ShareImport.ImportText` / `ImportFile` 返回结果对象而非抛出校验异常；`ImportFile` 严格读取 UTF-8，默认文件上限 64 KiB，文本去空白后上限 8192；只去除一个前导 BOM 与两端 ASCII 空白。
- **去密导出：** `ShareExport.ToJson` / `ToText` 输出脱敏的诊断/导出，schema 为 `tsubasa-sharp.share.export` v1，`containsSecret=false`、`encrypted=false`；`integritySha256` 是无密钥校验和，只防误改，**不是 MAC、签名或加密备份**，无法从导出恢复连接密码。

- **二维码渲染库：** `TsubasaSharp.Qr.QrCodeRenderer` 可把 UTF-8 文本（含分享 URI）渲染为终端字符或 PNG 字节并保存；最大载荷 2331 UTF-8 字节，校验与错误消息不回显载荷。它不会加密 URI，也不是二维码扫描器。当前已提交 CLI/UI 未调用该库，工作树未提交的 `setup server`/`share` 预览也不生成二维码。

实现细节、错误安全约定与接线约定见 [Share 库 README](../../src/TsubasaSharp.Share/README.md)。

## 尚未实现的配置能力

没有图形化规则/DNS 编辑器、TUN 路由、节点组、延迟优选组、进程规则、规则集下载、已交付 UI/CLI 的分享 URI/二维码/扫码、把分享 URI 自动导入为档案、加密备份、代理组、远程订阅或多配置生成。`Share` 与 `Qr` 的库 API 不写档案目录；已提交 UI/CLI 未调用它们。工作树中未提交的 `share` CLI 预览只做去密描述/导出，不保存档案或生成二维码。未提交的 `setup server` 预览使用新的服务端配置 schema，不应与本文的客户端 v1 档案混淆，也不是正式安装流程。PLAN 的目标行为不能通过手工编辑当前客户端 v1 档案启用。安全与隐私边界见[安全与隐私](security-privacy.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
