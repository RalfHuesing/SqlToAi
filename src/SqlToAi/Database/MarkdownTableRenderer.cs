using System.Text;

namespace SqlToAi.Database;

// Only the pipe character is escaped; cell content is trusted single-line text, so newlines are intentionally not escaped.
internal static class MarkdownTableRenderer
{
    public static string Render(string[] headers, List<string[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append("| ").Append(string.Join(" | ", headers)).AppendLine(" |");
        sb.Append("| ").Append(string.Join(" | ", headers.Select(_ => "---"))).AppendLine(" |");
        foreach (var row in rows)
        {
            sb.Append("| ").Append(string.Join(" | ", row.Select(r => r?.Replace("|", "\\|") ?? ""))).AppendLine(" |");
        }
        return sb.ToString();
    }
}
