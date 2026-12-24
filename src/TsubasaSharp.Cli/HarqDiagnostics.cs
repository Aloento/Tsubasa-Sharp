using System.Text;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

/// <summary>Compact logging of due NACK entries; bounded so a scan cannot flood stderr.</summary>
internal static class HarqDiagnostics
{
    public static string Describe(IReadOnlyList<NackEntry> entries)
    {
        var text = new StringBuilder();
        int shown = Math.Min(4, entries.Count);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) text.Append(',');
            NackEntry entry = entries[i];
            text.Append("g").Append(entry.Gen).Append("/h").Append(entry.Have).Append("/t").Append(entry.Try);
        }
        if (entries.Count > shown) text.Append(",+").Append(entries.Count - shown);
        return text.ToString();
    }
}
