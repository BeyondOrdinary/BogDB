using System;
using System.Collections.Generic;
using System.Text;

namespace BogDb.Core.Processor.Operator.Persistent.Reader.CSV;

/// <summary>
/// Splits CSV records into cells.
/// <list type="bullet">
/// <item>A field that starts with a double quote runs to the matching quote. Inside it, <c>""</c> is a
/// literal quote, and commas and line breaks belong to the value.</item>
/// <item>In a list column, commas inside <c>[...]</c> or <c>{...}</c> belong to the value, so
/// <c>1,[1.5,2.5]</c> has two cells, as in Kùzu. Brackets and commas inside a quoted element,
/// such as <c>[']','x']</c>, do not count.</item>
/// <item>Unquoted cells are trimmed. Quoted cells keep their inner whitespace.</item>
/// </list>
/// </summary>
internal static class CsvRecordSplitter
{
    /// <param name="line">The record's first line.</param>
    /// <param name="nextLine">Reads the next physical line when a quoted field spans lines.</param>
    /// <param name="isListColumn">Whether brackets group commas in the given column.</param>
    public static List<string> Split(string line, Func<string?>? nextLine = null, Func<int, bool>? isListColumn = null)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;     // this cell started with a quote
        var inQuotes = false;
        var depth = 0;
        var elementQuote = '\0'; // the quote of a string element inside a list, such as ']' in [']','x']

        void EndCell()
        {
            cells.Add(quoted ? cell.ToString() : cell.ToString().Trim());
            cell.Clear();
            quoted = false;
            depth = 0;
            elementQuote = '\0';
        }

        var text = line;
        var i = 0;
        while (true)
        {
            if (i >= text.Length)
            {
                if (inQuotes && nextLine?.Invoke() is { } continuation)
                {
                    cell.Append('\n');
                    text = continuation;
                    i = 0;
                    continue;
                }
                break;
            }

            var c = text[i++];
            if (inQuotes)
            {
                if (c != '"')
                    cell.Append(c);
                else if (i < text.Length && text[i] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else
                    inQuotes = false;
                continue;
            }

            if (c == '"' && !quoted && depth == 0 && IsBlank(cell))
            {
                cell.Clear();
                quoted = true;
                inQuotes = true;
                continue;
            }

            if (elementQuote != '\0')
            {
                if (c == elementQuote) elementQuote = '\0';
                cell.Append(c);
                continue;
            }
            if (isListColumn?.Invoke(cells.Count) == true)
            {
                if (c is '[' or '{') depth++;
                else if (c is ']' or '}' && depth > 0) depth--;
                else if (c is '\'' or '"' && depth > 0)
                {
                    elementQuote = c;
                    cell.Append(c);
                    continue;
                }
            }

            if (c == ',' && depth == 0)
            {
                EndCell();
                continue;
            }
            // Text after a closing quote, such as spaces before the comma, is not part of the value.
            if (quoted && !inQuotes)
            {
                if (!char.IsWhiteSpace(c))
                    throw new InvalidOperationException($"Unexpected character '{c}' after a quoted CSV field: {line}");
                continue;
            }
            cell.Append(c);
        }

        if (inQuotes)
            throw new InvalidOperationException($"A quoted CSV field is not closed: {line}");
        EndCell();
        return cells;
    }

    private static bool IsBlank(StringBuilder builder)
    {
        for (var i = 0; i < builder.Length; i++)
            if (!char.IsWhiteSpace(builder[i])) return false;
        return true;
    }
}
