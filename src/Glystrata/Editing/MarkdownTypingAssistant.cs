using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace Glystrata.Editing;

/// <summary>Live typing conveniences for the markdown source editor, inspired by Heptabase's typed
/// shortcuts (see Help → Markdown 語法說明) but scoped to what still leaves valid, portable Markdown
/// behind: block markers like "# " or "- " already ARE their own final syntax in a plain-text markdown
/// file, so there is nothing to convert there. What's actually new is list/checkbox continuation on
/// Enter, and inline symbol auto-replacement for arrows/ellipsis/em dash.</summary>
public static class MarkdownTypingAssistant
{
    // CommonMark caps an ordered-list number at 9 digits; a longer number is not a list, so Enter after
    // it does not continue one. Nor does 999999999: its next number would no longer be a list item.
    private static readonly Regex ListMarkerPattern = new(
        @"^(?<indent>[ \t]*)(?<marker>[-*+]|[0-9]{1,9}[.)])(?<checkbox>\s\[[ xX]\])?(?<rest>\s.*)?$",
        RegexOptions.Compiled);

    private static readonly (string Trigger, string Replacement)[] SymbolReplacements =
    {
        ("<->", "↔"),
        ("->", "→"),
        ("=>", "⇒"),
        (">=", "≥"),
        ("<=", "≤"),
        ("...", "…"),
        ("--", "—")
    };

    private sealed record AutoReplace(int Offset, string Original, string Replacement);

    /// <param name="replaceSymbols">Asked on every keystroke whether "->", "--" and the like should
    /// turn into symbols; a YAML file needs them left exactly as typed.</param>
    public static void Attach(TextEditor editor, Func<bool>? replaceSymbols = null)
    {
        AutoReplace? lastReplace = null;

        editor.TextArea.TextEntered += (_, e) =>
        {
            if (e.Text is "\n" or "\r")
            {
                lastReplace = null;
                ContinueList(editor);
                return;
            }

            lastReplace = replaceSymbols?.Invoke() == false ? null : TryAutoReplaceSymbol(editor);
        };

        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Back || lastReplace is not { } replace || editor.CaretOffset != replace.Offset + replace.Replacement.Length)
            {
                lastReplace = null;
                return;
            }

            editor.Document.Replace(replace.Offset, replace.Replacement.Length, replace.Original);
            editor.CaretOffset = replace.Offset + replace.Original.Length;
            lastReplace = null;
            e.Handled = true;
        };
    }

    private const int MaxListNumber = 999_999_999;

    private static void ContinueList(TextEditor editor)
    {
        var document = editor.Document;
        var caretLine = document.GetLineByOffset(editor.CaretOffset);
        if (caretLine.PreviousLine is not { } previousLine)
        {
            return;
        }

        var previousText = document.GetText(previousLine.Offset, previousLine.Length);
        var match = ListMarkerPattern.Match(previousText);
        if (!match.Success)
        {
            return;
        }

        var rest = match.Groups["rest"].Success ? match.Groups["rest"].Value.Trim() : string.Empty;
        if (rest.Length == 0)
        {
            // An empty list item + Enter clears the marker instead of repeating it (common editor convention).
            document.Remove(previousLine.Offset, previousLine.Length);
            return;
        }

        var indent = match.Groups["indent"].Value;
        var marker = match.Groups["marker"].Value;
        // "1." and "1)" both number a list; the next item keeps whichever was used.
        var nextMarker = marker;
        if (int.TryParse(marker[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (number >= MaxListNumber)
            {
                return;
            }

            nextMarker = $"{number + 1}{marker[^1]}";
        }
        var checkbox = match.Groups["checkbox"].Success ? " [ ]" : string.Empty;

        // AvalonEdit's default indentation strategy has already copied the previous line's indent onto
        // the new line by the time TextEntered fires, so replace that whitespace rather than adding the
        // indent a second time; otherwise every Enter inside a nested list nests one level deeper.
        var leadingWhitespace = TextUtilities.GetLeadingWhitespace(document, caretLine);
        var continuation = $"{indent}{nextMarker}{checkbox} ";
        document.Replace(leadingWhitespace.Offset, leadingWhitespace.Length, continuation);
        editor.CaretOffset = leadingWhitespace.Offset + continuation.Length;
    }

    private static AutoReplace? TryAutoReplaceSymbol(TextEditor editor)
    {
        var document = editor.Document;
        var caretOffset = editor.CaretOffset;

        foreach (var (trigger, replacement) in SymbolReplacements)
        {
            if (caretOffset < trigger.Length)
            {
                continue;
            }

            var start = caretOffset - trigger.Length;
            if (document.GetText(start, trigger.Length) != trigger)
            {
                continue;
            }

            if (trigger == "--" && LooksLikeStructuralDashes(document, start))
            {
                // Leave "---" dividers and "| --- |" table separator rows alone while they're still being typed.
                continue;
            }

            document.Replace(start, trigger.Length, replacement);
            editor.CaretOffset = start + replacement.Length;
            return new AutoReplace(start, trigger, replacement);
        }

        return null;
    }

    private static bool LooksLikeStructuralDashes(ICSharpCode.AvalonEdit.Document.TextDocument document, int offset)
    {
        var line = document.GetLineByOffset(offset);
        var lineSoFar = document.GetText(line.Offset, offset - line.Offset);
        return lineSoFar.All(ch => ch is '-' or ':' or '|' or ' ');
    }
}
