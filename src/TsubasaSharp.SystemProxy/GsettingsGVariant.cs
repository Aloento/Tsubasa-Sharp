using System.Globalization;
using System.Text;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Minimal reader/writer for the GVariant text printed and accepted by <c>gsettings get/set</c>:
/// quoted strings (with C-style escapes) and arrays of quoted strings. Only the shapes needed by the
/// GNOME proxy backend are supported; anything else raises <see cref="FormatException"/>.
/// </summary>
internal static class GsettingsGVariant
{
    public static string ParseString(string text)
    {
        var input = text.AsSpan().Trim();
        var position = 0;
        var value = ReadQuotedString(input, ref position);
        SkipWhitespace(input, ref position);
        if (position != input.Length)
        {
            throw new FormatException($"Unexpected trailing content in gsettings string value: '{text.Trim()}'.");
        }

        return value;
    }

    public static string[] ParseStringArray(string text)
    {
        var input = text.AsSpan().Trim();
        var position = 0;
        SkipWhitespace(input, ref position);

        // gsettings may print an explicit type annotation, e.g. "@as []".
        if (position < input.Length && input[position] == '@')
        {
            var start = position;
            position++;
            while (position < input.Length && (char.IsLetterOrDigit(input[position]) || input[position] == '_'))
            {
                position++;
            }

            if (!input[start..position].SequenceEqual("@as"))
            {
                throw new FormatException($"Unsupported type annotation in gsettings array value: '{text.Trim()}'.");
            }

            SkipWhitespace(input, ref position);
        }

        if (position >= input.Length || input[position] != '[')
        {
            throw new FormatException($"Expected '[' in gsettings array value: '{text.Trim()}'.");
        }

        position++;
        var items = new List<string>();
        SkipWhitespace(input, ref position);
        if (position < input.Length && input[position] == ']')
        {
            position++;
            SkipWhitespace(input, ref position);
            if (position != input.Length)
            {
                throw new FormatException($"Unexpected trailing content in gsettings array value: '{text.Trim()}'.");
            }

            return [];
        }

        while (true)
        {
            SkipWhitespace(input, ref position);
            if (position >= input.Length)
            {
                throw new FormatException($"Unterminated gsettings array value: '{text.Trim()}'.");
            }

            items.Add(ReadQuotedString(input, ref position));
            SkipWhitespace(input, ref position);
            if (position >= input.Length)
            {
                throw new FormatException($"Unterminated gsettings array value: '{text.Trim()}'.");
            }

            if (input[position] == ',')
            {
                position++;
                SkipWhitespace(input, ref position);
                if (position < input.Length && input[position] == ']')
                {
                    position++;
                    break;
                }

                continue;
            }

            if (input[position] == ']')
            {
                position++;
                break;
            }

            throw new FormatException($"Expected ',' or ']' in gsettings array value: '{text.Trim()}'.");
        }

        SkipWhitespace(input, ref position);
        if (position != input.Length)
        {
            throw new FormatException($"Unexpected trailing content in gsettings array value: '{text.Trim()}'.");
        }

        return items.ToArray();
    }

    public static int ParsePort(string text)
    {
        var input = text.AsSpan().Trim();
        if (input.StartsWith("uint32", StringComparison.Ordinal))
        {
            input = input[6..].TrimStart();
        }

        if (!int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 0 or > 65535)
        {
            throw new FormatException($"'{text.Trim()}' is not a valid gsettings proxy port.");
        }

        return port;
    }

    public static string FormatString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        AppendQuoted(builder, value);
        return builder.ToString();
    }

    public static string FormatStringArray(IEnumerable<string> values)
    {
        var builder = new StringBuilder("[");
        var first = true;
        foreach (var value in values)
        {
            if (!first)
            {
                builder.Append(", ");
            }

            first = false;
            AppendQuoted(builder, value);
        }

        builder.Append(']');
        return builder.ToString();
    }

    private static void AppendQuoted(StringBuilder builder, string value)
    {
        builder.Append('\'');
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\'':
                    builder.Append("\\'");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (char.IsControl(character))
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('\'');
    }

    private static string ReadQuotedString(ReadOnlySpan<char> input, ref int position)
    {
        SkipWhitespace(input, ref position);
        if (position >= input.Length || (input[position] != '\'' && input[position] != '"'))
        {
            throw new FormatException("Expected a quoted string in gsettings output.");
        }

        var quote = input[position++];
        var builder = new StringBuilder();
        while (position < input.Length)
        {
            var character = input[position++];
            if (character == quote)
            {
                return builder.ToString();
            }

            if (character != '\\')
            {
                builder.Append(character);
                continue;
            }

            if (position >= input.Length)
            {
                throw new FormatException("Unterminated escape sequence in gsettings output.");
            }

            var escape = input[position++];
            switch (escape)
            {
                case 'a':
                    builder.Append('\a');
                    break;
                case 'b':
                    builder.Append('\b');
                    break;
                case 'f':
                    builder.Append('\f');
                    break;
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case 'v':
                    builder.Append('\v');
                    break;
                case '\\':
                    builder.Append('\\');
                    break;
                case '\'':
                    builder.Append('\'');
                    break;
                case '"':
                    builder.Append('"');
                    break;
                case 'u':
                    AppendUnicode(builder, input, ref position, 4);
                    break;
                case 'U':
                    AppendUnicode(builder, input, ref position, 8);
                    break;
                default:
                    throw new FormatException($"Unsupported escape sequence '\\{escape}' in gsettings output.");
            }
        }

        throw new FormatException("Unterminated quoted string in gsettings output.");
    }

    private static void AppendUnicode(StringBuilder builder, ReadOnlySpan<char> input, ref int position, int digits)
    {
        if (position + digits > input.Length ||
            !int.TryParse(input.Slice(position, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codePoint) ||
            codePoint is < 0 or > 0x10FFFF ||
            codePoint is >= 0xD800 and <= 0xDFFF)
        {
            throw new FormatException("Invalid Unicode escape in gsettings output.");
        }

        position += digits;
        if (codePoint <= 0xFFFF)
        {
            builder.Append((char)codePoint);
        }
        else
        {
            builder.Append(char.ConvertFromUtf32(codePoint));
        }
    }

    private static void SkipWhitespace(ReadOnlySpan<char> input, ref int position)
    {
        while (position < input.Length && char.IsWhiteSpace(input[position]))
        {
            position++;
        }
    }
}
