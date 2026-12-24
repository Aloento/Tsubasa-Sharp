using System.Text.Json;

namespace TsubasaSharp.Config;

public static class SetupConfigJson
{
    public static string Serialize(SetupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return JsonSerializer.Serialize(config, SetupConfigJsonContext.Default.SetupConfig);
    }

    /// <summary>
    /// 只执行 JSON 反序列化；未知字段、数字枚举值、非法枚举名都作为 E_JSON_INVALID 返回。
    /// 字段/策略校验由 <see cref="SetupConfigLoader.Load"/> 完成。
    /// </summary>
    public static bool TryParse(
        string? json,
        out SetupConfig? config,
        out IReadOnlyList<ConfigDiagnostic> diagnostics)
    {
        config = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            diagnostics = [new ConfigDiagnostic("E_JSON_INVALID", "$", "JSON 文本为空。")];
            return false;
        }

        try
        {
            SetupConfig? parsed = JsonSerializer.Deserialize(json, SetupConfigJsonContext.Default.SetupConfig);
            if (parsed is null)
            {
                diagnostics = [new ConfigDiagnostic("E_JSON_INVALID", "$", "根节点必须是 JSON 对象。")];
                return false;
            }

            config = parsed;
            diagnostics = Array.Empty<ConfigDiagnostic>();
            return true;
        }
        catch (JsonException ex)
        {
            string path = string.IsNullOrWhiteSpace(ex.Path) ? "$" : ex.Path!;
            diagnostics = [new ConfigDiagnostic("E_JSON_INVALID", path, ex.Message)];
            return false;
        }
    }
}

public static class SetupConfigLoader
{
    /// <summary>严格解析并校验一份 setup 配置；不读取密码、不做网络探测、不修改输入文件。</summary>
    public static ConfigLoadResult Load(string? json)
    {
        if (!SetupConfigJson.TryParse(json, out SetupConfig? config, out IReadOnlyList<ConfigDiagnostic> parseDiagnostics))
        {
            return new ConfigLoadResult(null, parseDiagnostics);
        }

        ConfigValidationResult validation = ConfigValidator.Validate(config!);
        return new ConfigLoadResult(config, validation.Diagnostics);
    }
}
