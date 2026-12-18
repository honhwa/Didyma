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
    // Client-side errors are negative: Msg -2 is Execution Timeout Expired.
    private static readonly Regex ErrorHeader = new(@"^Msg (?<number>-?\d{1,9}), Level (?<level>\d{1,2}), State \d+");

    /// <summary>
    /// A run as SSMS reported it: <paramref name="result"/> is its ScriptExecutionResult as text (Success,
    /// Failure, Cancel, Timeout, Halted, several joined by commas, or "" when unknown) and <paramref name="messages"/>
    /// its Messages tab. Each "Msg N, Level L (above 10), …" header starts an error; the first gives the
    /// number and severity, and each header with the one line after it makes the message. Any other text
    /// (PRINT output, a localized SSMS's errors) is not in the message: it may hold data, so only
    /// <see cref="AllMessages"/>, which level 3 alone sees, has it.
    /// </summary>
    public static RunOutcome FromSsms(string result, string? messages, IReadOnlyList<ResultShape> resultSets)
    {
        var lines = (messages ?? "").Replace("\r\n", "\n").Split('\n');
        var errors = new List<string>();
        int? number = null, severity = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var header = ErrorHeader.Match(lines[i]);
            if (!header.Success || int.Parse(header.Groups["level"].Value) <= 10) continue;

            number ??= int.Parse(header.Groups["number"].Value);
            severity ??= int.Parse(header.Groups["level"].Value);
            var error = lines[i];
            if (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0 && !ErrorHeader.IsMatch(lines[i + 1])) error += "\n" + lines[++i];
            errors.Add(error);
        }

        bool Has(string flag) => result.IndexOf(flag, StringComparison.OrdinalIgnoreCase) >= 0;
        var all = string.IsNullOrWhiteSpace(messages) ? null : messages!.Trim();
        var succeeded = errors.Count == 0 && !Has("Failure") && !Has("Halted") && !Has("Cancel") && !Has("Timeout");
        var message = errors.Count > 0 ? string.Join("\n", errors)
            : succeeded ? null
            : Has("Cancel") ? "The run was cancelled"
            : Has("Timeout") ? "The run timed out"
            : "The run failed";
        return new RunOutcome(succeeded, number, severity, message, resultSets, all);
    }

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
