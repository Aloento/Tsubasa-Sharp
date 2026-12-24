using System.Text;

namespace TsubasaSharp.Config.Tool;

public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return ConfigToolEntry.Run(args, Console.Out, Console.Error, Console.In);
    }
}

/// <summary>只读命令行入口：sample 生成到 stdout，validate 只读文件或 stdin；不写任何文件。</summary>
public static class ConfigToolEntry
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, TextReader? stdin = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 1 && IsHelp(args[0]))
        {
            WriteHelp(stdout);
            return 0;
        }

        if (args.Length == 1 && args[0] == "sample")
        {
            stdout.Write(SetupConfigJson.Serialize(SetupConfigExamples.CreateChinaQuicDefaults()));
            stdout.Write('\n');
            return 0;
        }

        if (args.Length == 2 && args[0] == "validate")
        {
            string text;
            if (args[1] == "-")
            {
                text = (stdin ?? Console.In).ReadToEnd();
            }
            else
            {
                try
                {
                    text = File.ReadAllText(args[1]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    stderr.WriteLine($"error[E_IO] {args[1]}: {ex.Message}");
                    return 2;
                }
            }

            ConfigLoadResult result = SetupConfigLoader.Load(text);
            if (result.IsValid)
            {
                stdout.WriteLine("OK: tsubasa-sharp.setup schemaVersion=1 profile=china");
                return 0;
            }

            foreach (ConfigDiagnostic diagnostic in result.Diagnostics)
            {
                stderr.WriteLine($"error[{diagnostic.Code}] {diagnostic.Path}: {diagnostic.Message}");
            }

            return 2;
        }

        stderr.WriteLine("error[E_USAGE] $: 未知命令或参数数量错误；使用 --help 查看用法。");
        return 2;
    }

    private static bool IsHelp(string arg) => arg is "-h" or "--help" or "help" or "/?";

    private static void WriteHelp(TextWriter stdout)
    {
        stdout.WriteLine("tsubasa-sharp-config - 读取/生成 Tsubasa-Sharp setup 配置的只读工具（未接入默认 CLI）");
        stdout.WriteLine("用法:");
        stdout.WriteLine("  tsubasa-sharp-config --help");
        stdout.WriteLine("  tsubasa-sharp-config sample");
        stdout.WriteLine("  tsubasa-sharp-config validate <path|->");
        stdout.WriteLine("");
        stdout.WriteLine("sample    输出 china 默认示例 JSON 到 stdout（使用 *.example 占位，不含时间戳，不读取秘密，不写文件）。");
        stdout.WriteLine("validate  严格解析并校验 JSON 文件（或 stdin），不探测网络、不读取密码值。");
        stdout.WriteLine("");
        stdout.WriteLine("退出码: 0 有效/帮助/sample；2 用法、IO 或配置校验失败（诊断在 stderr）。");
        stdout.WriteLine("schema: tsubasa-sharp.setup / schemaVersion 1 / profile china（自有格式，尚非运行中客户端 Profile）。");
    }
}
