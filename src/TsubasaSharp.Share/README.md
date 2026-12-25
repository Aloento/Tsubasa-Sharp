# TsubasaSharp.Share

无新增 NuGet 依赖、AOT 友好的版本化分享 URI 库。只引用 `TsubasaSharp.Client.Core` 的 `ClientProfile` / `ObfsPrefix`；
不渲染二维码（URI 是纯 ASCII 文本，可直接交给任意 QR 编码器），不落盘、不改环境变量、不接 UI/CLI。
扫码导入按 PLAN 属 M9，不在本库范围。

## v1 分享 URI

```
tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...
```

| 字段 | 必填 | 规则 |
|---|---|---|
| `host` | 是 | 规范 IPv4 点分十进制；IPv6 字面量（可带一层 `[]`，存为裸地址）；DNS 名（IDNA 转小写 ASCII / `xn--`）。不接受 zone id、末尾点、简写或八进制式 IPv4（如 `127.1`、`192.168.001.1`）、下划线、结尾全数字 TLD。DNS 名 ≤253、单标签 ≤63。 |
| `port` | 是 | 规范十进制 1..65535，无前导零、无符号。 |
| `name` | 是 | 与 `ClientProfile.Validate` 一致：非空、已 trim、≤64 个 UTF-16 code unit、合法 Unicode；拒绝控制/格式字符（`char.IsControl` 与 Unicode 类别 Cf）。 |
| `fecGeneration` | 是 | 规范十进制 1..256。 |
| `fecRepairs` | 是 | 规范十进制 0..256；`harq=true` 时必须 >0。 |
| `harq` | 是 | 仅 `true` / `false`。 |
| `reorder` | 是 | 仅 `true` / `false`。 |
| `obfsPrefix` | 是 | 仅 `off` / `tls` / `random`。 |
| `env` | 否 | 默认 `TSUBASA_PASSWORD`；`[A-Z][A-Z0-9_]{0,127}`，与 `ClientProfile.PasswordEnvironmentVariable` 一致。 |
| `secret` | 是 | 密码明文；32..1024 UTF-8 字节，拒绝控制/格式字符。 |

规范化规则：

- scheme 与 authority `v1` 按 ASCII 大小写不敏感接受，编码输出固定小写；path 必须精确为 `/share`；拒绝 fragment。
- 参数顺序解码时任意，`Encode` 固定按上表顺序输出（`env` 总在 `secret` 前，缺省 env 也会写出）。
- 值使用严格 UTF-8 percent-encoding：仅 RFC 3986 unreserved `A-Z a-z 0-9 - . _ ~` 原样保留，其余 `%XX`（编码输出大写）；
  不接受表单式 `+`（字面 `+` 必须写 `%2B`）、原始非 ASCII、原始空格/保留字符；非法 hex、截断 `%`、非法 UTF-8 分别报错。
- 未知 key、重复 key（含 `env`）、空段、缺 `=`、空 key、缺必填字段、未知版本、非 `v1` authority 均明确失败。
- 整体长度上限 8192 个 UTF-16 code unit；控制/格式字符在原文与解码后字段中都拒绝。
- 所有错误为稳定枚举 `ShareUriError`，`ShareUriException.Error` / `Parameter` 可安全展示；异常消息只由固定文本与已知字段名构成，
  不包含输入值、未知 key 或密码。`ShareProfile.ToString()` 同样脱敏。

## 公共 API

```csharp
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

// 生成部署/分享输入
string password = SharePassword.Generate();            // 32 个 RandomNumberGenerator 字节 -> 43 字符无填充 base64url
var share = new ShareProfile
{
    Name = "my-node",
    ServerHost = "vpn.example.com",
    ServerPort = 443,
    FecGeneration = 16,
    FecRepairs = 8,
    Harq = false,
    Reorder = false,
    ObfsPrefix = ObfsPrefix.Off,
    Password = password,                               // env 默认 TSUBASA_PASSWORD
};
ShareUriDocument doc = ShareUriCodec.EncodeDocument(share);
Console.WriteLine(doc.Warning);                        // 含秘密警告（英文固定文本，UI 需本地化）
Console.WriteLine(doc.Uri);                            // 打印/写文件/生成 QR 的内容（秘密）

// 客户端粘贴/文件导入
ShareImportResult pasted = ShareImport.ImportText(text);          // 仅去除一个前导 BOM 与两端 ASCII 空白
ShareImportResult file = ShareImport.ImportFile(path);            // 严格 UTF-8；默认上限 64 KiB
if (file.Success)
{
    ShareProfile imported = file.Profile!;
    ClientProfile profile = imported.ToClientProfile();            // 仅内存映射；密码需另存安全存储/按 env 注入
    string diagnostics = ShareExport.ToText(imported);             // 去密诊断
    string json = ShareExport.ToJson(imported);                    // 去密 JSON（版本化 + SHA-256 校验）
}
```

- `ShareUriCodec.Encode(ShareProfile)` / `Decode(string)` / `TryDecode(string?, out ShareProfile?, out ShareUriError)` / `EncodeDocument(ShareProfile)`。
  `Encode` 会先规范化 host（不修改入参对象）；`Decode` 返回的 host 已是规范形式。
- `ShareProfile.Validate()`：与解码相同的字段校验；`ToClientProfile(name?, passwordEnvironmentVariable?)` 生成并通过 `ClientProfile.Validate()`，
  **不设置环境变量、不写盘、不把密码放进 `ClientProfile`**；默认 env 仍为 `TSUBASA_PASSWORD`，与 `ClientProfile.DefaultChinaLossy`/`Basic` 一致，
  也遵循 URI 的 `env`。`Password` 属性仍是秘密；`ToString()` 脱敏。
- `SharePassword.Generate(byteCount = 32)`：`RandomNumberGenerator.GetBytes` + `Base64Url.EncodeToString`，编码后清零缓冲；
  `byteCount` 允许 32..1024，超界抛 `ArgumentOutOfRangeException`。
- `ShareImport.ImportText` / `ImportFile`：不抛 URI 校验异常，返回 `ShareImportResult`（`Error`、`UriError`、安全 `Message`）。
  文件严格 UTF-8；UTF-16（带 BOM 或裸 ASCII+NUL）不会被悄悄转码。文本长度上限默认 8192（trim 后），文件默认 64 KiB 字节上限。
- `ShareExport.ToJson` / `ToText`：`ToJson` 的 schema 为 `tsubasa-sharp.share.export` v1，
  `containsSecret=false`、`encrypted=false`、固定 warning、`integritySha256`（对规范化 profile 紧凑 JSON 的无密钥 SHA-256，
  仅防误改，不是 MAC/签名，**不是加密备份**）；文档不含密码或其派生摘要。`TryVerifyJson` 严格校验结构、未知/重复/缺失字段、
  字段取值、规范 host、校验和，并容忍一个前导 BOM。去密导出无法还原连接密码。
- 二维码：`ShareUriDocument.Uri` 为纯 ASCII URI 文本，可直接送入二维码编码器；本库不新增任何渲染依赖。

## 接线约定（给 CLI / UI）

1. CLI setup：`SharePassword.Generate()` → 组 `ShareProfile`（默认传输参数必须显式给出）→ `EncodeDocument`；
   先显示 `doc.Warning` 再显示 `doc.Uri`；终端/PNG 的警告与权限收紧由调用方负责；不要把 `doc.Uri` 写进通用日志。
2. 客户端“粘贴 URI”：`ShareImport.ImportText`；“导入文件”：系统文件选择器取得路径后 `ShareImport.ImportFile`。
   失败时按 `result.Error` / `result.UriError` / `result.Message` 展示，不拼接原始输入。
3. 导入成功后：把 `Profile.Password` 写入系统安全存储（或由宿主按 env 名注入进程环境），把 `Profile.ToClientProfile()` 作为
   待用户确认的 `ClientProfile` 返回；由现有 Profile 编辑/保存流程决定是否持久化，本库不自动保存。
4. 展示/复制/导出默认走 `ShareExport.ToText` / `ToJson` 或 `ShareProfile.ToString()`；只有用户明确要求“含密码分享”时才展示 `doc.Uri`。
5. 诊断与日志中绝不直接输出 `ShareProfile.Password`、`ShareUriDocument.Uri` 或原始 URI 文本。

## 验证

```bash
~/.dotnet/dotnet.exe test tests/TsubasaSharp.Share.Tests/TsubasaSharp.Share.Tests.csproj -c Release
```

测试覆盖 round-trip、字段边界、IPv6/IDNA 规范化、每个 `ShareUriError`/`ShareImportError`/`ShareExportError` 分支、
密码生成与长度边界、敏感值不出现在异常/`ToString`/导入文件错误/去密导出中、重复/未知参数、版本、文件大小与编码限制等。
