using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant;

/// <summary>A result set's shape: its row count and column names, with no data values.</summary>
public sealed record ResultShape(long Rows, IReadOnlyList<string> Columns);

/// <summary>
/// What a run reported: success or a SQL error, the shapes of any result sets, and the raw
/// Messages pane text. <see cref="ToJson"/> turns this into what the assistant is told, masking
/// every data value out of the error text below <see cref="AssistantDataLevel.Results"/>.
/// </summary>
public sealed record RunOutcome(bool Succeeded, int? ErrorNumber, int? Severity, string? Message, IReadOnlyList<ResultShape> ResultSets)
{
    // Named alternatives, tried left to right at each position: a quoted run (single or double
    // quotes, '' / "" escapes kept as part of the same run), the same but unterminated (masks to
    // the end of the text), a parenthesised list, a bracketed run, or a bare number - except the
    // number right after Msg, Level, State or Line, which SQL Server always prints and which
    // carries no data.
    private static readonly Regex Literal = new(
        @"(?<sq>'(?:[^']|'')*')|(?<squ>'(?:[^']|'')*$)|(?<dq>""(?:[^""]|"""")*"")|(?<dqu>""(?:[^""]|"""")*$)|(?<paren>\([^()]*\))|(?<brack>\[[^\[\]]*\])|(?<num>(?<!\d)(?<!\b(?:Msg|Level|State|Line)\s)\d+)",
        RegexOptions.IgnoreCase);

    /// <summary>Replaces every quoted literal, parenthesised value list, bracketed run and bare number in <paramref name="message"/> with an ellipsis.</summary>
    public static string Mask(string message) => Literal.Replace(message, m =>
        m.Groups["sq"].Success ? "'…'" :
        m.Groups["squ"].Success ? "'…" :
        m.Groups["dq"].Success ? "\"…\"" :
        m.Groups["dqu"].Success ? "\"…" :
        m.Groups["paren"].Success ? "(…)" :
        m.Groups["brack"].Success ? "[…]" :
        "…");

    /// <summary>What the assistant is told about this run at <paramref name="level"/>: never a raw data value below <see cref="AssistantDataLevel.Results"/>.</summary>
    public JObject ToJson(AssistantDataLevel level)
    {
        var json = new JObject { ["succeeded"] = Succeeded };

        if (!Succeeded)
        {
            var full = level == AssistantDataLevel.Results;
            json["error"] = new JObject
            {
                ["number"] = ErrorNumber,
                ["severity"] = Severity,
                ["message"] = Message is null ? null : full ? Message : Mask(Message),
            };
        }

        if (level >= AssistantDataLevel.NamesAndChecks)
        {
            json["resultSets"] = new JArray(ResultSets.Select(shape => new JObject
            {
                ["rows"] = shape.Rows,
                ["columns"] = new JArray(shape.Columns),
            }));
        }

        if (level == AssistantDataLevel.Results && Message is not null) json["message"] = Message;

        return json;
    }
}
