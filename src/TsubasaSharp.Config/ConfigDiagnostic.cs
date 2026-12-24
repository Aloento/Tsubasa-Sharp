namespace TsubasaSharp.Config;

/// <summary>一条稳定错误码 + JSON 路径 + 人类可读消息的诊断。</summary>
public sealed record ConfigDiagnostic(string Code, string Path, string Message);

public sealed record ConfigValidationResult(IReadOnlyList<ConfigDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.Count == 0;
}

public sealed record ConfigLoadResult(SetupConfig? Config, IReadOnlyList<ConfigDiagnostic> Diagnostics)
{
    public bool IsValid => Config is not null && Diagnostics.Count == 0;
}

public sealed class ConfigGenerationException : Exception
{
    public ConfigGenerationException(string code, string path, string message)
        : this([new ConfigDiagnostic(code, path, message)])
    {
    }

    public ConfigGenerationException(IReadOnlyList<ConfigDiagnostic> diagnostics)
        : base(string.Join("; ", diagnostics.Select(static d => $"error[{d.Code}] {d.Path}: {d.Message}")))
    {
        if (diagnostics.Count == 0)
        {
            throw new ArgumentException("至少需要一条诊断。", nameof(diagnostics));
        }

        Diagnostics = diagnostics;
    }

    public IReadOnlyList<ConfigDiagnostic> Diagnostics { get; }
    public string Code => Diagnostics[0].Code;
    public string Path => Diagnostics[0].Path;
}
