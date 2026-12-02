using System.Globalization;
using System.Text.RegularExpressions;
using Kusto.Language;
using Kusto.Language.Syntax;

namespace Kusto.Cli;

/// <summary>
/// Guidance that keeps saved notes durable: shared help/hint wording, plus non-blocking stderr warnings for
/// snippets with fixed dates and for notes that read like corrections of another note.
/// </summary>
internal static partial class NoteGuidance
{
    /// <summary>One line used by 'notes add' help, the save-notes hint, and context's getting-started text.</summary>
    public const string Hygiene = "Don't save one-off results or temporary time windows; fix a note with 'kusto notes update <ref>'.";

    public const string FixedDatesWarning =
        "kusto: warning: This snippet has fixed datetime(...) values, which go stale. Prefer a function with start/end parameters, " +
        "such as 'let events = (start:datetime, end:datetime) { T | where Timestamp between (start .. end) };'.";

    public static string CreateCorrectionWarning(string? noteRef)
        => $"kusto: warning: To fix an existing note, update it instead of adding a correction: kusto notes update {noteRef ?? "<ref>"} \"...\" (refs are in 'kusto notes list').";

    /// <summary>Whether KQL snippet text contains a <c>datetime(...)</c> literal (comments and strings don't count).</summary>
    public static bool HasDateTimeLiteral(string snippetText)
    {
        var code = KustoCode.Parse(snippetText + "\nprint 0");
        return code.Syntax.GetDescendants<LiteralExpression>(literal => literal.Kind == SyntaxKind.DateTimeLiteralExpression).Count > 0;
    }

    /// <summary>
    /// Whether note text reads like a correction of another note: it starts with "Correction" or refers to a note
    /// ref (<c>note #2</c>, <c>global#1</c>, <c>help/Samples#2</c>). <paramref name="noteRef"/> is the referenced ref
    /// when one can be named.
    /// </summary>
    public static bool LooksLikeCorrection(KustoConfig config, NoteScope scope, string text, out string? noteRef)
    {
        noteRef = null;
        var match = NoteRefPattern().Match(text);
        if (match.Success)
        {
            if (match.Groups["full"].Success)
            {
                noteRef = match.Groups["full"].Value;
            }
            else if (int.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            {
                noteRef = NoteReferences.TryFormat(config, scope, id);
            }

            return true;
        }

        return text.TrimStart().StartsWith("Correction", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\bnotes?\s+#(?<id>\d+)\b|(?<![\w#])(?<full>(?:global|[\w.\-]+(?:/[\w.\-]+){1,2})#\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoteRefPattern();
}
