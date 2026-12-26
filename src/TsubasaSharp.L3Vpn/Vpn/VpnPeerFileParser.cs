using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Vpn;

internal sealed class VpnPeerFileEntry
{
    public required string Name { get; init; }
    public required string Password { get; init; }
    public required IReadOnlyList<L3VpnCidr> AllowedInnerPrefixes { get; init; }
    public bool StreamsOnly { get; init; }
    public string? RefuseReason { get; init; }
}

/// <summary>
/// Reads the section-per-client peers file:
/// <code>
/// [alice]
/// password = "a secret of her own"
/// ips = ["10.9.0.2", "192.168.1.0/24"]
/// 
/// [browser]
/// password = "another secret"
/// ips = "none"
/// </code>
/// Supported keys are password, ips and refuse. Values may be quoted or bare, arrays
/// may span lines, and '#' starts a comment outside quotes. No error message contains
/// a value from the file.
/// </summary>
internal static class VpnPeerFileParser
{
    /// <summary>Largest peers file accepted.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    public static IReadOnlyList<VpnPeerFileEntry> Parse(string text, string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text, sourceName ?? "peers");
        return parser.Parse();
    }

    private sealed class Section
    {
        public Section(string name, int line)
        {
            Name = name;
            Line = line;
        }

        public string Name { get; }
        public int Line { get; }
        public string? Password { get; set; }
        public string[]? Ips { get; set; }
        public string? Refuse { get; set; }
    }

    private sealed class Parser
    {
        private readonly string _source;
        private readonly string[] _lines;
        private readonly List<Section> _sections = [];
        private readonly Dictionary<string, Section> _byName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
        private Section? _current;
        private int _line;

        public Parser(string text, string source)
        {
            _source = source;
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            _lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        }

        public IReadOnlyList<VpnPeerFileEntry> Parse()
        {
            int i = 0;
            while (i < _lines.Length)
            {
                _line = i + 1;
                string line = StripComment(_lines[i]).Trim();
                i++;
                if (line.Length == 0) continue;

                if (line[0] == '[')
                {
                    if (line.Length < 3 || line[^1] != ']') Fail("malformed [client] section header");
                    string name = line[1..^1].Trim();
                    if (!VpnPeer.IsValidName(name)) Fail("invalid client name in section header");
                    _current = GetOrAddSection(name);
                    continue;
                }
                if (_current is null) Fail("keys must be inside a [client] section");
                int equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0) Fail("expected key = value");
                string key = line[..equals].Trim();
                if (!IsKeyName(key)) Fail("invalid key name");
                if (key is not ("password" or "ips" or "refuse")) Fail($"unknown key '{key}' (want password, ips, refuse)");
                if (!_seenKeys.Add(_current.Name + "." + key)) Fail($"duplicate key '{key}' in [{_current.Name}]");

                string rhs = line[(equals + 1)..].Trim();
                if (rhs.Length == 0) Fail("missing value");
                bool isArray = rhs[0] == '[';
                if (isArray)
                {
                    var joined = new StringBuilder(rhs);
                    while (!ArrayIsClosed(joined.ToString()))
                    {
                        if (i >= _lines.Length) Fail("array missing closing ]");
                        string more = StripComment(_lines[i]).Trim();
                        i++;
                        if (more.StartsWith('[')) Fail("array missing closing ]");
                        if (more.Length == 0) continue;
                        joined.Append('\n').Append(more);
                        if (joined.Length > 256 * 1024) Fail("value is too long");
                    }
                    rhs = joined.ToString();
                }
                else if (rhs[^1] == ']')
                {
                    Fail("array missing opening [");
                }

                string[] values = isArray ? ParseArray(rhs) : [ParseAtom(rhs)];
                switch (key)
                {
                    case "password":
                        if (isArray) Fail("password must be a single value");
                        _current.Password = values[0];
                        break;
                    case "refuse":
                        if (isArray) Fail("refuse must be a single value");
                        _current.Refuse = values[0];
                        break;
                    default:
                        _current.Ips = values;
                        break;
                }
            }

            if (_sections.Count == 0) Fail("no [client] sections");
            var entries = new List<VpnPeerFileEntry>(_sections.Count);
            foreach (Section section in _sections)
            {
                if (string.IsNullOrEmpty(section.Password)) FailAt(section.Line, $"[{section.Name}] has no password");
                if (section.Ips is null) FailAt(section.Line, $"[{section.Name}] has no ips: give the inner addresses it may hold, or ips = \"none\" for a client served streams only");

                string[] ips = section.Ips;
                bool streamsOnly = ips.Length == 1 && ips[0].Trim() == "none";
                var allowed = new List<L3VpnCidr>();
                if (!streamsOnly)
                {
                    foreach (string value in ips)
                    {
                        string raw = value.Trim();
                        if (raw == "none")
                            FailAt(section.Line, $"[{section.Name}]: \"none\" stands alone, for a client served streams only, not beside addresses");
                        if (!TryParseInnerPrefix(raw, out L3VpnCidr? prefix, out bool unmasked, out string? suggestion) || prefix is null)
                            FailAt(section.Line, $"[{section.Name}]: {raw} is neither an address nor a CIDR");
                        if (unmasked)
                            FailAt(section.Line, $"[{section.Name}]: {raw} has bits set beyond its prefix length (did you mean {suggestion}?)");
                        foreach (L3VpnCidr existing in allowed)
                        {
                            if (VpnPeer.SamePrefix(existing, prefix)) FailAt(section.Line, $"[{section.Name}] repeats the inner prefix {prefix}");
                        }
                        allowed.Add(prefix);
                    }
                    if (allowed.Count == 0) FailAt(section.Line, $"[{section.Name}] has no ips");
                }

                string? refuse = string.IsNullOrWhiteSpace(section.Refuse) ? null : section.Refuse.Trim();
                entries.Add(new VpnPeerFileEntry
                {
                    Name = section.Name,
                    Password = section.Password,
                    AllowedInnerPrefixes = allowed,
                    StreamsOnly = streamsOnly,
                    RefuseReason = refuse,
                });
            }
            if (entries.Count > VpnPeerDirectory.MaxKeys)
                FailAt(_line, $"{entries.Count} clients, at most {VpnPeerDirectory.MaxKeys}");
            return entries;
        }

        private Section GetOrAddSection(string name)
        {
            if (_byName.TryGetValue(name, out Section? existing)) return existing;
            var section = new Section(name, _line);
            _byName.Add(name, section);
            _sections.Add(section);
            return section;
        }

        private string[] ParseArray(string text)
        {
            string trimmed = text.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '[' || trimmed[^1] != ']') Fail("malformed array (expected [ ... ])");
            string inner = trimmed[1..^1];
            var parts = new List<string>();
            var part = new StringBuilder();
            bool inQuote = false;
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (c == '"' && !IsEscaped(inner, i)) inQuote = !inQuote;
                if (c == ',' && !inQuote)
                {
                    parts.Add(part.ToString());
                    part.Clear();
                    continue;
                }
                part.Append(c);
            }
            if (inQuote) Fail("unterminated quoted string");
            parts.Add(part.ToString());

            var values = new List<string>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
            {
                string item = parts[i].Trim();
                if (item.Length == 0)
                {
                    if (i == parts.Count - 1) continue; // one trailing comma is allowed
                    Fail("array contains an empty element");
                }
                values.Add(ParseAtom(item));
            }
            return [.. values];
        }

        private string ParseAtom(string text)
        {
            string atom = text.Trim();
            if (atom.Length == 0) Fail("missing value");
            if (atom[0] != '"')
            {
                if (atom.IndexOfAny(['"', '[', ']']) >= 0) Fail("unexpected quote or bracket in value");
                return atom;
            }
            if (atom.Length < 2 || atom[^1] != '"' || IsEscaped(atom, atom.Length - 1)) Fail("unterminated quoted string");

            var value = new StringBuilder(atom.Length - 2);
            for (int i = 1; i < atom.Length - 1; i++)
            {
                char c = atom[i];
                if (c == '"') Fail("unexpected quote in value");
                if (c is '\n' or '\r') Fail("unterminated quoted string");
                if (c != '\\')
                {
                    value.Append(c);
                    continue;
                }
                i++;
                if (i >= atom.Length - 1) Fail("unterminated quoted string");
                char escape = atom[i];
                switch (escape)
                {
                    case '"': value.Append('"'); break;
                    case '\\': value.Append('\\'); break;
                    case '/': value.Append('/'); break;
                    case 'n': value.Append('\n'); break;
                    case 'r': value.Append('\r'); break;
                    case 't': value.Append('\t'); break;
                    case 'b': value.Append('\b'); break;
                    case 'f': value.Append('\f'); break;
                    case 'u': i = AppendEscape(value, atom, i, 4); break;
                    case 'U': i = AppendEscape(value, atom, i, 8); break;
                    case 'x': i = AppendEscape(value, atom, i, 2); break;
                    default: Fail("invalid escape in quoted string"); break;
                }
            }
            return value.ToString();
        }

        private int AppendEscape(StringBuilder value, string atom, int index, int digits)
        {
            if (index + digits >= atom.Length) Fail("invalid escape in quoted string");
            if (!int.TryParse(atom.AsSpan(index + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code))
                Fail("invalid escape in quoted string");
            if (code is >= 0xD800 and <= 0xDFFF || code > 0x10FFFF) Fail("invalid escape in quoted string");
            if (code <= 0xFFFF) value.Append((char)code);
            else value.Append(char.ConvertFromUtf32(code));
            return index + digits;
        }

        [DoesNotReturn]
        private void Fail(string message) => FailAt(_line, message);

        [DoesNotReturn]
        private void FailAt(int line, string message) =>
            throw new VpnPeerReloadException($"{_source}: line {line}: {message}");

        private static string StripComment(string line)
        {
            bool inQuote = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"' && !IsEscaped(line, i)) inQuote = !inQuote;
                else if (c == '#' && !inQuote) return line[..i];
            }
            return line;
        }

        private static bool ArrayIsClosed(string text)
        {
            bool inQuote = false;
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"' && !IsEscaped(text, i))
                {
                    inQuote = !inQuote;
                    continue;
                }
                if (inQuote) continue;
                if (c == '[') depth++;
                else if (c == ']')
                {
                    depth--;
                    if (depth == 0) return true;
                }
            }
            return false;
        }

        private static bool IsEscaped(string text, int index)
        {
            int backslashes = 0;
            for (int i = index - 1; i >= 0 && text[i] == '\\'; i--) backslashes++;
            return (backslashes & 1) == 1;
        }

        private static bool IsKeyName(string key)
        {
            if (key.Length == 0 || key.Length > 32) return false;
            foreach (char c in key)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
            }
            return true;
        }

        private static bool TryParseInnerPrefix(string text, out L3VpnCidr? prefix, out bool unmasked, out string? suggestion)
        {
            prefix = null;
            unmasked = false;
            suggestion = null;
            if (text.Length == 0 || text.Contains('%', StringComparison.Ordinal)) return false;

            int slash = text.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0)
            {
                if (slash == 0 || slash != text.LastIndexOf('/') || slash == text.Length - 1) return false;
                string addressText = text[..slash];
                if (!IPAddress.TryParse(addressText, out IPAddress? address)) return false;
                if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return false;
                if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) return false;
                if (!L3VpnCidr.TryParse(text, out prefix) || prefix is null) return false;
                if (!prefix.Network.Equals(address))
                {
                    unmasked = true;
                    suggestion = prefix.ToString();
                }
                return true;
            }

            if (!IPAddress.TryParse(text, out IPAddress? single)) return false;
            if (single.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return false;
            if (single.AddressFamily == AddressFamily.InterNetworkV6 && single.ScopeId != 0) return false;
            int bits = single.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            return L3VpnCidr.TryParse($"{single}/{bits}", out prefix) && prefix is not null;
        }
    }
}
