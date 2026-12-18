using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant;

/// <summary>A result set's shape: its row count and column names, with no data values.</summary>
public sealed record ResultShape(long Rows, IReadOnlyList<string> Columns);

/// <summary>
/// What a run reported: success or a SQL error, the shapes of any result sets, the error text of a
/// failed run (<see cref="Message"/>), and optionally the whole Messages tab (<see cref="AllMessages"/>).
/// <see cref="ToJson"/> turns this into what the assistant is told, masking every data value out of
/// the error text below <see cref="AssistantDataLevel.Results"/>.
/// </summary>
public sealed record RunOutcome(bool Succeeded, int? ErrorNumber, int? Severity, string? Message, IReadOnlyList<ResultShape> ResultSets, string? AllMessages = null)
{
    // A word: a run of letters, digits, underscore, hyphen, period, colon or slash - so a GUID, an
    // IP address or a decimal number stays one token instead of scattering letters between masked digits.
    private static readonly Regex Word = new(@"[A-Za-z0-9_\-.:/]+");
    private static readonly string[] NumberKeywords = { "Msg", "Level", "State", "Line" };

    /// <summary>
    /// Masks a SQL Server message line by line (a line with an odd count of quote characters
    /// <c>' " [ ]</c> cannot be trusted to pair them correctly, so the whole line becomes an
    /// ellipsis), then collapses the widest quoted span, then the widest parenthesised span, then
    /// every word that carries a digit - except the number right after Msg, Level, State or Line,
    /// which SQL Server always prints and which carries no data.
    /// </summary>
    public static string Mask(string message) => string.Join("\n", message.Split('\n').Select(MaskLine));

    private static string MaskLine(string line) => MaskWords(MaskParens(MaskQuotes(line)));

    private static string MaskQuotes(string line)
    {
        var positions = new List<int>();
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] is '\'' or '"' or '[' or ']') positions.Add(i);
        }

        if (positions.Count == 0) return line;
        if (positions.Count % 2 != 0) return "…";

        var first = positions[0];
        var last = positions[positions.Count - 1];
        return line.Substring(0, first) + line[first] + "…" + line[last] + line.Substring(last + 1);
    }

    private static string MaskParens(string line)
    {
        var open = line.IndexOf('(');
        if (open < 0) return line;

        var close = line.LastIndexOf(')');
        if (close < open) return line.Substring(0, open) + "(…";

        return line.Substring(0, open) + "(…)" + line.Substring(close + 1);
    }

    private static string MaskWords(string line)
    {
        string? previous = null;
        return Word.Replace(line, m =>
        {
            var text = m.Value;
            var exempt = previous is not null && NumberKeywords.Contains(previous, StringComparer.OrdinalIgnoreCase);
            previous = text;
            return text.Any(char.IsDigit) && !exempt ? "…" : text;
        });
    }

    /// <summary>What the assistant is told about this run at <paramref name="level"/>: never a raw data value below <see cref="AssistantDataLevel.Results"/>.</summary>
    public JObject ToJson(AssistantDataLevel level)
    {
        var json = new JObject { ["succeeded"] = Succeeded };
        var isLevel3 = level == AssistantDataLevel.Results;

        if (!Succeeded)
        {
            var error = new JObject { ["number"] = ErrorNumber, ["severity"] = Severity };
            if (ErrorNumber >= 50000 && !isLevel3)
            {
                error["messageWithheld"] = true;
            }
            else
            {
                error["message"] = Message is null ? null : isLevel3 ? Message : Mask(Message);
            }

            json["error"] = error;
        }

        if (level >= AssistantDataLevel.NamesAndChecks)
        {
            json["resultSets"] = new JArray(ResultSets.Select(shape => new JObject
            {
                ["rows"] = shape.Rows,
                ["columns"] = new JArray(shape.Columns),
            }));
        }

        if (isLevel3 && (AllMessages ?? Message) is { } fullMessage) json["message"] = fullMessage;

        return json;
    }
}
