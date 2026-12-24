using System.Text.Json;
using System.Text.Json.Serialization;

namespace TsubasaSharp.Config;

/// <summary>
/// JSON 枚举只接受 <see cref="JsonStringEnumMemberNameAttribute"/> 标注的字符串名，
/// 不接受数字，也不依赖运行时反射。
/// </summary>
public sealed class StrictStringEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public StrictStringEnumConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}
