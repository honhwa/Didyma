using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>
/// A statement from its first token to its last (its semicolon included). A BEGIN … END block,
/// a TRY … CATCH, an IF or WHILE with its body, and a procedure, function or trigger with its
/// body hold the statements inside them as children.
/// </summary>
public sealed record SqlStatement(int Start, int End, IReadOnlyList<SqlStatement> Children)
{
    public TextSpan Span => new(Start, End);
}

/// <summary>
/// Splits a script into statements without parsing it: a statement ends at a semicolon, at the
/// END or ELSE of what holds it, or where a keyword starts the next one. Forgiving, so it
/// works on half-written scripts; it never throws.
/// </summary>
public static class StatementSplitter
{
    public static IReadOnlyList<SqlStatement> Split(string text)
    {
        var statements = new List<SqlStatement>();
        foreach (var batch in ScriptTokens.Batches(SqlTokenizer.Tokenize(text)))
        {
            statements.AddRange(new Parser(batch).Statements(inBlock: false));
        }

        return statements;
    }

    /// <summary>
    /// The innermost statement at the caret, or else the last one that ends before the caret on
    /// its line ("SELECT 1;   |"). Null on a blank line between statements.
    /// </summary>
    public static SqlStatement? At(string text, int caret)
    {
        var statements = Split(text);
        var found = Innermost(statements, caret);
        if (found is not null) return found;

        SqlStatement? before = null;
        foreach (var s in Flatten(statements))
        {
            if (s.End <= caret && (before is null || s.End >= before.End)) before = s;
        }

        return before is not null && text.IndexOf('\n', before.End, caret - before.End) < 0 ? before : null;
    }

    /// <summary>Where the next statement after the caret starts, nested ones included.</summary>
    public static int? Next(string text, int caret) =>
        Flatten(Split(text)).Select(s => s.Start).Where(s => s > caret).OrderBy(s => s).Cast<int?>().FirstOrDefault();

    /// <summary>Where the statement before the caret starts: the caret's own one when the caret is inside it.</summary>
    public static int? Previous(string text, int caret) =>
        Flatten(Split(text)).Select(s => s.Start).Where(s => s < caret).OrderByDescending(s => s).Cast<int?>().FirstOrDefault();

    /// <summary>
    /// Where <paramref name="text"/> first holds <paramref name="sql"/> as whole statements: from the
    /// start of one statement to the end of the same or a later one, so not commented out, inside a
    /// string or extended. Line endings, and blanks and comments around the SQL, do not count. Null when it is not there.
    /// </summary>
    public static TextSpan? Find(string text, string sql)
    {
        var own = Split(sql);
        if (own.Count == 0) return null;

        var core = sql.Substring(own[0].Start, own[own.Count - 1].End - own[0].Start).Replace("\r\n", "\n");
        var statements = Flatten(Split(text)).ToList();
        var ends = new HashSet<int>(statements.Select(s => s.End));
        foreach (var statement in statements)
        {
            if (MatchEnd(text, statement.Start, core) is { } end && ends.Contains(end)) return new TextSpan(statement.Start, end);
        }

        return null;
    }

    /// <summary>Where <paramref name="core"/> ends in <paramref name="text"/> when the text holds it from <paramref name="start"/> on, a "\r\n" there matching its "\n".</summary>
    private static int? MatchEnd(string text, int start, string core)
    {
        var i = start;
        foreach (var c in core)
        {
            if (c == '\n' && i + 1 < text.Length && text[i] == '\r' && text[i + 1] == '\n') i++;
            if (i >= text.Length || text[i] != c) return null;
            i++;
        }

        return i;
    }

    internal static SqlStatement? Innermost(IReadOnlyList<SqlStatement> statements, int caret)
    {
        // The last one that holds the caret: in "SELECT 1;|SELECT 2" that is the second.
        var holder = statements.LastOrDefault(s => s.Start <= caret && caret <= s.End);
        return holder is null ? null : Innermost(holder.Children, caret) ?? holder;
    }

    internal static IEnumerable<SqlStatement> Flatten(IEnumerable<SqlStatement> statements) =>
        statements.SelectMany(s => new[] { s }.Concat(Flatten(s.Children)));

    /// <summary>Keywords that start a statement where they are not part of the one before.</summary>
    private static readonly HashSet<string> Starters = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "SET", "IF", "WHILE", "BEGIN", "EXEC", "EXECUTE",
        "PRINT", "RETURN", "CREATE", "ALTER", "DROP", "TRUNCATE", "USE", "RAISERROR", "GRANT", "REVOKE", "DENY",
        "BACKUP", "RESTORE", "DBCC", "COMMIT", "ROLLBACK", "SAVE", "OPEN", "CLOSE", "FETCH", "DEALLOCATE", "BREAK",
        "CONTINUE", "GOTO", "WAITFOR", "KILL", "CHECKPOINT", "RECONFIGURE", "SHUTDOWN", "BULK", "READTEXT",
        "WRITETEXT", "UPDATETEXT", "SETUSER", "REVERT",
    };

    /// <summary>After these a statement keyword continues the statement: UNION SELECT, CURSOR FOR SELECT, VIEW … AS SELECT, CREATE OR ALTER.</summary>
    private static readonly HashSet<string> Joiners = new(StringComparer.OrdinalIgnoreCase)
        { "UNION", "ALL", "EXCEPT", "INTERSECT", "FOR", "WITH", "AS", "BULK", "OR" };

    private static readonly HashSet<string> Dml = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE" };

    private sealed class Parser
    {
        private readonly List<Token> _sig;
        private int _i;

        public Parser(List<Token> sig) => _sig = sig;

        private bool At(int i, string word) => i < _sig.Count && ScriptTokens.Is(_sig[i], word) && _sig[i].Kind is TokenKind.Keyword or TokenKind.Identifier;

        /// <summary>Statements up to the end of the batch, or up to the END of the block being read (left for the caller).</summary>
        public List<SqlStatement> Statements(bool inBlock)
        {
            var statements = new List<SqlStatement>();
            while (_i < _sig.Count)
            {
                var t = _sig[_i];
                if (KeywordPairs.IsBlockEnd(_sig, _i))
                {
                    if (inBlock) break;
                    _i++; // an END with no BEGIN
                }
                else if (t.Kind == TokenKind.Semicolon || t.IsKeyword("ELSE"))
                {
                    _i++; // an empty statement, or an ELSE with no IF
                }
                else
                {
                    statements.Add(Statement());
                }
            }

            return statements;
        }

        /// <summary>Reads one statement; always moves past at least one token.</summary>
        private SqlStatement Statement()
        {
            var t = _sig[_i];
            if (KeywordPairs.IsBlockBegin(_sig, _i)) return Block();
            if (t.IsKeyword("IF") || t.IsKeyword("WHILE")) return Conditional();
            if (IsModuleStart(_i)) return Module() ?? Simple();
            return Simple();
        }

        /// <summary>BEGIN … END, or BEGIN TRY … END TRY BEGIN CATCH … END CATCH as one statement.</summary>
        private SqlStatement Block()
        {
            var start = _sig[_i].Start;
            var end = _sig[_i].End;
            var isTry = At(_i + 1, "TRY");
            if (isTry) end = _sig[_i + 1].End;
            _i += isTry ? 2 : 1;
            var children = Statements(inBlock: true);
            end = BlockEnd(children, end);
            if (isTry && _i < _sig.Count && KeywordPairs.IsBlockBegin(_sig, _i) && At(_i + 1, "CATCH"))
            {
                end = _sig[_i + 1].End;
                _i += 2;
                var handler = Statements(inBlock: true);
                children.AddRange(handler);
                end = BlockEnd(handler, end);
            }

            return new SqlStatement(start, Semicolon(end), children);
        }

        /// <summary>Takes the END [TRY|CATCH] that closes a block; an unclosed block ends with its last statement.</summary>
        private int BlockEnd(List<SqlStatement> children, int headerEnd)
        {
            if (_i >= _sig.Count) return children.Count > 0 ? Math.Max(headerEnd, children[children.Count - 1].End) : headerEnd;
            var end = _sig[_i].End;
            _i++;
            if (KeywordPairs.IsTryOrCatch(_sig, _i))
            {
                end = _sig[_i].End;
                _i++;
            }

            return end;
        }

        private int Semicolon(int end)
        {
            if (_i < _sig.Count && _sig[_i].Kind == TokenKind.Semicolon) return _sig[_i++].End;
            return end;
        }

        /// <summary>IF condition body [ELSE body], WHILE condition body.</summary>
        private SqlStatement Conditional()
        {
            var start = _sig[_i].Start;
            var isIf = _sig[_i].IsKeyword("IF");
            var end = Condition();
            var children = new List<SqlStatement>();
            if (HasBody())
            {
                var body = Statement();
                children.Add(body);
                end = body.End;
            }

            if (isIf && _i < _sig.Count && _sig[_i].IsKeyword("ELSE"))
            {
                end = _sig[_i].End;
                _i++;
                if (HasBody())
                {
                    var other = Statement();
                    children.Add(other);
                    end = other.End;
                }
            }

            return new SqlStatement(start, end, children);
        }

        private bool HasBody() =>
            _i < _sig.Count && _sig[_i].Kind != TokenKind.Semicolon && !_sig[_i].IsKeyword("ELSE") && !KeywordPairs.IsBlockEnd(_sig, _i);

        /// <summary>Reads IF or WHILE and its condition, up to the statement that is its body.</summary>
        private int Condition()
        {
            var end = _sig[_i].End;
            _i++;
            for (int depth = 0, caseDepth = 0; _i < _sig.Count; _i++)
            {
                var t = _sig[_i];
                if (t.Kind == TokenKind.OpenParen) depth++;
                else if (t.Kind == TokenKind.CloseParen) depth = Math.Max(0, depth - 1);
                else if (depth == 0)
                {
                    if (t.Kind == TokenKind.Semicolon) break;
                    if (t.IsKeyword("CASE")) caseDepth++;
                    else if (t.IsKeyword("END"))
                    {
                        if (caseDepth == 0) break;
                        caseDepth--;
                    }
                    else if (caseDepth == 0 && (t.IsKeyword("ELSE") || (StartsStatement(_i) && !IsUpdatedCheck(_i)))) break;
                }

                end = t.End;
            }

            return end;
        }

        /// <summary>"IF UPDATE(Col)" in a trigger tests a column; it is not an UPDATE statement.</summary>
        private bool IsUpdatedCheck(int i) =>
            _sig[i].IsKeyword("UPDATE") && i + 1 < _sig.Count && _sig[i + 1].Kind == TokenKind.OpenParen &&
            _sig[i - 1].Kind == TokenKind.Keyword && (At(i - 1, "IF") || At(i - 1, "WHILE") || At(i - 1, "AND") || At(i - 1, "OR") || At(i - 1, "NOT"));

        /// <summary>CREATE [OR ALTER] or ALTER PROCEDURE, FUNCTION or TRIGGER: its body runs to the end of the batch.</summary>
        private bool IsModuleStart(int i)
        {
            if (!(_sig[i].IsKeyword("CREATE") || _sig[i].IsKeyword("ALTER"))) return false;
            var j = i + 1;
            if (At(j, "OR") && At(j + 1, "ALTER")) j += 2;
            return At(j, "PROC") || At(j, "PROCEDURE") || At(j, "FUNCTION") || At(j, "TRIGGER");
        }

        /// <summary>The module's header up to the AS that starts its body, then the body's statements as children.</summary>
        private SqlStatement? Module()
        {
            var start = _sig[_i].Start;
            var inline = false;
            var body = -1;
            for (int j = _i + 1, depth = 0; j < _sig.Count && body < 0; j++)
            {
                var t = _sig[j];
                if (t.Kind == TokenKind.OpenParen) depth++;
                else if (t.Kind == TokenKind.CloseParen) depth = Math.Max(0, depth - 1);
                else if (depth > 0) continue;
                else if (At(j, "RETURNS") && j + 1 < _sig.Count && _sig[j + 1].IsKeyword("TABLE")) inline = true;
                // Not "@p AS int" (a parameter) nor "EXECUTE AS OWNER".
                else if (t.IsKeyword("AS") && _sig[j - 1].Kind != TokenKind.Variable && !At(j - 1, "EXECUTE") && !At(j - 1, "EXEC")) body = j + 1;
            }

            if (body < 0) return null;
            if (inline)
            {
                // RETURNS TABLE AS RETURN SELECT …: one statement.
                var last = _sig[_sig.Count - 1].End;
                _i = _sig.Count;
                return new SqlStatement(start, last, Array.Empty<SqlStatement>());
            }

            _i = body;
            var children = Statements(inBlock: false);
            var end = children.Count > 0 ? children[children.Count - 1].End : _sig[body - 1].End;
            return new SqlStatement(start, end, children);
        }

        /// <summary>A statement with no statements inside it: up to its semicolon or the start of the next one.</summary>
        private SqlStatement Simple()
        {
            var first = _i;
            var kind = IsCteStart(first) ? "WITH" : _sig[first].Text.ToUpperInvariant();
            var source = false; // INSERT has its SELECT, EXEC or VALUES
            var set = false;    // UPDATE or ALTER has its SET
            var end = _sig[first].End;
            for (int depth = 0, caseDepth = 0; _i < _sig.Count; _i++)
            {
                var t = _sig[_i];
                if (t.Kind == TokenKind.OpenParen) depth++;
                else if (t.Kind == TokenKind.CloseParen) depth = Math.Max(0, depth - 1);
                else if (depth == 0)
                {
                    if (t.Kind == TokenKind.Semicolon)
                    {
                        end = t.End;
                        _i++;
                        break;
                    }

                    if (t.IsKeyword("CASE")) caseDepth++;
                    else if (t.IsKeyword("END") && _i > first) // a first END is END CONVERSATION
                    {
                        if (caseDepth == 0) break;
                        caseDepth--;
                    }
                    else if (caseDepth == 0 && _i > first)
                    {
                        if (t.IsKeyword("ELSE")) break;
                        if (t.IsKeyword("VALUES")) source = true;
                        if (StartsStatement(_i) && !Continues(first, ref kind, ref source, ref set)) break;
                    }
                }

                end = t.End;
            }

            return new SqlStatement(_sig[first].Start, end, Array.Empty<SqlStatement>());
        }

        private bool StartsStatement(int i) =>
            _sig[i].Kind == TokenKind.Keyword && (Starters.Contains(_sig[i].Text) || IsCteStart(i));

        /// <summary>Whether the statement keyword at <c>_i</c> belongs to the statement that began at <paramref name="first"/>.</summary>
        private bool Continues(int first, ref string kind, ref bool source, ref bool set)
        {
            var i = _i;
            var word = _sig[i].Text.ToUpperInvariant();
            var previous = _sig[i - 1];
            if (kind == "MERGE") return true; // MERGE must end with a semicolon, and its WHEN … THEN clauses hold UPDATE, INSERT and DELETE
            if (word == "WITH")
            {
                // A CTE inside the statement: CREATE VIEW v AS WITH …; its own SELECT then continues too.
                if (!(previous.Kind == TokenKind.Keyword && Joiners.Contains(previous.Text))) return false;
                kind = "WITH";
                return true;
            }

            if (previous.Kind == TokenKind.Comma || (previous.Kind == TokenKind.Keyword && Joiners.Contains(previous.Text))) return true;
            if (kind == "WITH" && Dml.Contains(word))
            {
                kind = word; // the statement the CTEs are for
                return true;
            }

            if (kind == "INSERT" && !source && word is "SELECT" or "EXEC" or "EXECUTE") return source = true;
            if (kind is "CREATE" or "ALTER" && At(i - 1, "ON") && word is "DELETE" or "UPDATE") return true; // ON DELETE CASCADE
            if (kind is "CREATE" or "ALTER" && word == "SET" && i > 1 && At(i - 2, "ON")) return true;    // ON DELETE SET NULL
            if (kind is "UPDATE" or "ALTER" && word == "SET" && !set) return set = true;
            if (kind is "GRANT" or "REVOKE" or "DENY" && i - 1 == first) return true;                      // GRANT SELECT
            if (kind is "DROP" or "ALTER" && word == "IF" && i > 1 && At(i - 2, "DROP")) return true;      // DROP TABLE IF EXISTS
            if (kind == "ALTER" && word is "ALTER" or "DROP" && (At(i + 1, "COLUMN") || At(i + 1, "CONSTRAINT"))) return true;
            if (word == "FETCH" && (At(i - 1, "ROWS") || At(i - 1, "ROW"))) return true;                   // OFFSET … ROWS FETCH NEXT
            return false;
        }

        /// <summary>WITH name [(columns)] AS ( or WITH XMLNAMESPACES: a CTE, not a table hint or an option.</summary>
        private bool IsCteStart(int i)
        {
            if (!_sig[i].IsKeyword("WITH")) return false;
            var j = i + 1;
            if (At(j, "XMLNAMESPACES")) return true;
            if (j >= _sig.Count || !_sig[j].IsName) return false;
            j++;
            if (j < _sig.Count && _sig[j].Kind == TokenKind.OpenParen) j = ScriptTokens.Matching(_sig, j) + 1;
            return j + 1 < _sig.Count && _sig[j].IsKeyword("AS") && _sig[j + 1].Kind == TokenKind.OpenParen;
        }
    }
}
