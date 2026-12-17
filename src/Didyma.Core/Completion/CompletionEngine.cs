using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Functions;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

/// <summary>
/// Builds the completion list for a caret: tables and containers after FROM, whole JOIN clauses
/// after JOIN, columns in expressions. Items are unfiltered; the host filters them as the user
/// types with <see cref="Matching.NameMatcher"/>. Pure and synchronous: it only reads what the
/// catalog has loaded and never waits on the database.
/// </summary>
public static class CompletionEngine
{
    public const string LoadingText = "Loading catalog…";

    /// <summary>Words that start a statement or a clause, offered with the snippets where a statement begins.</summary>
    private static readonly string[] StatementKeywords =
    {
        "SELECT", "INSERT INTO", "UPDATE", "DELETE FROM", "WITH", "DECLARE", "SET", "EXEC", "IF", "ELSE", "BEGIN", "END",
        "BEGIN TRANSACTION", "COMMIT TRANSACTION", "ROLLBACK TRANSACTION", "CREATE TABLE", "ALTER TABLE", "DROP TABLE",
        "TRUNCATE TABLE", "MERGE INTO", "USE", "PRINT", "RETURN", "WHILE", "GO", "FROM", "WHERE", "GROUP BY", "ORDER BY",
        "HAVING", "INNER JOIN", "LEFT JOIN", "CROSS APPLY", "OUTER APPLY", "UNION ALL", "OPTION (RECOMPILE)",
    };

    /// <param name="snippets">Offered where a statement begins: at the start of a line, or anywhere on Ctrl+Space.</param>
    /// <param name="invoked">The list was asked for (Ctrl+Space) rather than opened by typing.</param>
    public static CompletionList Complete(string text, int caret, ICatalogSource catalog, string? windowDatabase,
        IReadOnlyList<Snippets.Snippet>? snippets = null, bool invoked = false, CompletionOptions? options = null)
    {
        var context = ContextAnalyzer.Analyze(text, caret);
        if (context.InsideStringOrComment)
        {
            return new CompletionList(context, Array.Empty<CompletionCandidate>());
        }

        if (context.Clause == ClauseKind.ValueList)
        {
            return new CompletionList(context, ValueItems(text, context));
        }

        if (context.Clause == ClauseKind.None)
        {
            var statementStart = context.Qualifiers.Count == 0 && (invoked || AtLineStart(text, context.ReplaceStart));
            return new CompletionList(context, statementStart ? StatementItems(snippets) : Array.Empty<CompletionCandidate>());
        }

        var builder = new Builder(text, context, catalog, context.UseDatabase ?? windowDatabase, options ?? CompletionOptions.Default);
        switch (context.Clause)
        {
            case ClauseKind.TableSource:
                builder.TableSource();
                break;
            case ClauseKind.Join:
                builder.Join();
                builder.TableSource();
                break;
            case ClauseKind.Column:
                builder.Columns();
                break;
            case ClauseKind.Database:
                builder.Databases();
                break;
            case ClauseKind.TableHint:
                builder.TableHints();
                break;
            case ClauseKind.AfterTable:
                builder.AfterTable();
                break;
            case ClauseKind.DataType:
                builder.DataTypes();
                break;
            case ClauseKind.Variable:
                builder.Variables();
                break;
            case ClauseKind.Procedure:
                builder.Procedures();
                break;
            case ClauseKind.QueryHint:
                builder.QueryHints();
                break;
        }

        return new CompletionList(context, builder.Items);
    }

    private static bool AtLineStart(string text, int position)
    {
        for (var i = position - 1; i >= 0 && text[i] != '\n'; i--)
        {
            if (!char.IsWhiteSpace(text[i])) return false;
        }

        return true;
    }

    /// <summary>Snippets first, grouped by category in library order, then the statement keywords.</summary>
    private static IReadOnlyList<CompletionCandidate> StatementItems(IReadOnlyList<Snippets.Snippet>? snippets)
    {
        var items = new List<CompletionCandidate>();
        var categories = (snippets ?? Array.Empty<Snippets.Snippet>()).Select(s => s.Category).Distinct().ToList();
        foreach (var s in snippets ?? Array.Empty<Snippets.Snippet>())
        {
            items.Add(new CompletionCandidate(s.Name, s.Name, s.Name, CandidateKind.Snippet,
                string.IsNullOrEmpty(s.Category) ? "snippet" : s.Category, null, false, 40 + categories.IndexOf(s.Category), s));
        }

        foreach (var keyword in StatementKeywords)
        {
            items.Add(new CompletionCandidate(keyword, keyword + " ", keyword, CandidateKind.Keyword, "keyword", null, false, 200));
        }

        return items;
    }

    /// <summary>
    /// A property name, time zone, USE HINT name or DBCC command, in the list's order. Inside quotes
    /// only the name is written, with the closing quote when the text has none right after the caret.
    /// </summary>
    private static IReadOnlyList<CompletionCandidate> ValueItems(string text, CaretContext context)
    {
        var values = ValueLists.For(context.ValueList ?? "");
        var caret = context.ReplaceStart + context.ReplaceLength;
        // A value in quotes starts right after its opening quote; DBCC's command after a space.
        var quoted = context.ReplaceStart > 0 && text[context.ReplaceStart - 1] == '\'';
        var close = quoted && (caret >= text.Length || text[caret] != '\'') ? "'" : "";
        var items = new CompletionCandidate[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var (name, description) = values[i];
            items[i] = new CompletionCandidate(name, name + close, name, CandidateKind.Value, description, null, false, i);
        }

        return items;
    }

    /// <summary>The table hints of T-SQL, most used first.</summary>
    private static readonly (string Hint, string Detail)[] TableHintList =
    {
        ("NOLOCK", "read without shared locks; may read uncommitted rows"),
        ("READUNCOMMITTED", "the same as NOLOCK"),
        ("READPAST", "skip rows other transactions have locked"),
        ("UPDLOCK", "take update locks, held to the end of the transaction"),
        ("ROWLOCK", "lock rows rather than pages or the table"),
        ("HOLDLOCK", "hold shared locks to the end of the transaction (serializable)"),
        ("TABLOCK", "a shared lock on the whole table"),
        ("TABLOCKX", "an exclusive lock on the whole table"),
        ("PAGLOCK", "lock pages"),
        ("XLOCK", "take exclusive locks"),
        ("NOWAIT", "fail at once on a locked row instead of waiting"),
        ("SERIALIZABLE", "the same as HOLDLOCK"),
        ("REPEATABLEREAD", "keep the rows read locked to the end of the transaction"),
        ("READCOMMITTED", "read committed, as the database is set up"),
        ("READCOMMITTEDLOCK", "read committed with locks, even with read committed snapshot on"),
        ("SNAPSHOT", "snapshot isolation (memory-optimized tables)"),
        ("FORCESEEK", "use an index seek"),
        ("FORCESCAN", "use a scan"),
        ("NOEXPAND", "use the indexed view's own index"),
        ("INDEX(", "use the index named in the parentheses"),
    };

    /// <summary>The query hints of OPTION (...), most used first.</summary>
    private static readonly (string Hint, string Detail)[] QueryHintList =
    {
        ("RECOMPILE", "compile a fresh plan for this run's values"),
        ("MAXDOP ", "most processors this query may use; MAXDOP 1 runs it on one"),
        ("OPTIMIZE FOR UNKNOWN", "plan for typical values, not the first ones seen"),
        ("OPTIMIZE FOR (", "plan for the values given: OPTIMIZE FOR (@id = 1)"),
        ("MAXRECURSION ", "deepest a recursive CTE may go; 0 for no limit"),
        ("FORCE ORDER", "join the tables in the order the query writes them"),
        ("HASH JOIN", "use hash joins only"),
        ("LOOP JOIN", "use nested loop joins only"),
        ("MERGE JOIN", "use merge joins only"),
        ("HASH GROUP", "group with hashing"),
        ("ORDER GROUP", "group by sorting"),
        ("FAST ", "favor returning the first n rows quickly"),
        ("KEEPFIXED PLAN", "never recompile for statistics changes"),
        ("USE HINT ('", "a named hint, such as 'DISABLE_PARAMETER_SNIFFING'"),
        ("NO_PERFORMANCE_SPOOL", "no spool operators in the plan"),
        ("QUERYTRACEON ", "turn a trace flag on for this query"),
    };

    /// <summary>What usually follows a table that already has its alias.</summary>
    private static readonly string[] AfterTableKeywords =
        { "WHERE", "INNER JOIN", "LEFT JOIN", "JOIN", "CROSS APPLY", "OUTER APPLY", "GROUP BY", "ORDER BY", "UNION ALL" };

    private sealed class Builder
    {
        // After the current database's tables: linked servers and their databases, then this server's databases.
        private const int JoinPriority = 10, AliasPriority = 15, ObjectPriority = 20, DatabasePriority = 30,
            LinkedDatabasePriority = 25, LinkedServerPriority = 24, SchemaPriority = 50, ColumnPriority = 100, MatchingColumnPriority = 12,
            DatePartPriority = 1, FunctionPriority = 5000, ScriptTablePriority = 18, VariablePriority = 10, GlobalPriority = 300;

        private readonly CaretContext _context;
        private readonly ICatalogSource _catalog;
        private readonly string? _currentDb;
        private readonly bool _aliasWanted;
        private readonly bool _noLockWanted;
        private readonly CompletionOptions _options;
        private readonly List<string> _usedAliases;
        private readonly string _typed;
        private readonly bool _parenFollows;
        private readonly ScriptCatalog _script;
        private readonly string _text;

        public Builder(string text, CaretContext context, ICatalogSource catalog, string? currentDb, CompletionOptions options)
        {
            _context = context;
            _catalog = catalog;
            _currentDb = currentDb;
            _options = options;
            var aliasAfter = HasAliasAfter(text, context.ReplaceStart + context.ReplaceLength);
            _aliasWanted = options.AutoAlias && context.AliasAllowed && !aliasAfter;
            // SQL Server rejects NOLOCK on the target of INSERT, UPDATE, DELETE and MERGE.
            _noLockWanted = options.AddNoLock && context.AliasAllowed && context.Statement == "SELECT" && !aliasAfter;
            _usedAliases = context.TablesInScope.Concat(context.OuterTables ?? Array.Empty<TableRef>()).Select(t => t.Alias ?? t.Name).ToList();
            _typed = text.Substring(context.ReplaceStart, context.ReplaceLength);
            var after = context.ReplaceStart + context.ReplaceLength;
            _parenFollows = after < text.Length && text[after] == '(';
            _script = ScriptCatalog.Build(text, context.ReplaceStart, catalog, currentDb);
            _text = text;
        }

        public List<CompletionCandidate> Items { get; } = new();

        public void TableSource()
        {
            var q = _context.Qualifiers;
            if (q.Count == 0)
            {
                AddScriptTables();
                // "FROM @|": only the table variables.
                if (_typed.StartsWith("@", StringComparison.Ordinal)) return;

                var current = CurrentDatabase();
                if (current is not null)
                {
                    AddObjects(current, o => true, o => Quote(o.Schema) + ".", o => o.Schema);
                    AddSchemas(current);
                }

                var databases = _catalog.Databases;
                if (databases is null) AddLoading();
                foreach (var db in databases ?? Array.Empty<string>())
                {
                    AddContainer(db, "database", Quote(db) + ".", CandidateKind.Database, DatabasePriority);
                }

                foreach (var server in _options.LinkedServers ? _catalog.LinkedServers ?? Array.Empty<string>() : Array.Empty<string>())
                {
                    AddContainer(server, "linked server", Quote(server) + ".", CandidateKind.LinkedServer, LinkedServerPriority);
                    foreach (var db in _catalog.GetLinkedDatabases(server) ?? Array.Empty<string>())
                    {
                        AddContainer(db, server, Quote(server) + "." + Quote(db) + ".", CandidateKind.Database, LinkedDatabasePriority);
                    }
                }
            }
            else if (q.Count == 1)
            {
                var x = q[0];
                var current = CurrentDatabase(addLoading: false);
                if (current is not null)
                {
                    AddObjects(current, o => Eq(o.Schema, x), o => "", o => null);
                }

                if (Contains(_catalog.Databases, x))
                {
                    var db = _catalog.GetDatabase(x);
                    if (db is null) AddLoading();
                    else
                    {
                        AddObjects(db, o => true, o => Quote(o.Schema) + ".", o => o.Schema);
                        AddSchemas(db);
                    }
                }

                if (Contains(_catalog.LinkedServers, x))
                {
                    var databases = _catalog.GetLinkedDatabases(x);
                    if (databases is null) AddLoading();
                    foreach (var db in databases ?? Array.Empty<string>())
                    {
                        AddContainer(db, x, Quote(db) + ".", CandidateKind.Database, DatabasePriority);
                    }
                }
            }
            else if (q.Count == 2)
            {
                string x = q[0], y = q[1];
                if (Contains(_catalog.Databases, x))
                {
                    var db = _catalog.GetDatabase(x);
                    var schema = y.Length == 0 ? "dbo" : y;
                    if (db is null) AddLoading();
                    else AddObjects(db, o => Eq(o.Schema, schema), o => "", o => null);
                }

                if (Contains(_catalog.LinkedServers, x))
                {
                    var db = _catalog.GetLinkedDatabase(x, y);
                    if (db is null) AddLoading();
                    else
                    {
                        AddObjects(db, o => true, o => Quote(o.Schema) + ".", o => o.Schema, remote: true);
                        AddSchemas(db);
                    }
                }
            }
            else if (q.Count == 3 && Contains(_catalog.LinkedServers, q[0]))
            {
                var db = _catalog.GetLinkedDatabase(q[0], q[1]);
                if (db is null) AddLoading();
                else AddObjects(db, o => Eq(o.Schema, q[2]), o => "", o => null, remote: true);
            }
        }

        /// <summary>After USE: this server's databases, inserted bare (USE cannot reach a linked server).</summary>
        public void Databases()
        {
            if (_context.Qualifiers.Count > 0) return;
            var databases = _catalog.Databases;
            if (databases is null) AddLoading();
            foreach (var db in databases ?? Array.Empty<string>())
            {
                Items.Add(new CompletionCandidate(db, Quote(db), db, CandidateKind.Database, "database", null, false, DatabasePriority));
            }
        }

        public void Join()
        {
            if (_context.Qualifiers.Count > 0 || !_aliasWanted)
            {
                return;
            }

            foreach (var s in JoinSuggester.Suggest(ResolveScope(), _usedAliases, _options.JoinsByNaming, _options.UpperCaseAlias, _options.Rules))
            {
                var name = DatabasePrefix(s.Server, s.Database.Name) + Quote(s.Target.Schema) + "." + Quote(s.Target.Name);
                var hint = _noLockWanted && s.Server is null ? NoLock : "";
                var alias = s.Alias.Length == 0 ? "" : _options.AliasSeparator + s.Alias;
                Items.Add(new CompletionCandidate(
                    $"{s.Target.Name}{alias}{hint} ON {s.Condition}",
                    $"{name}{alias}{hint} ON {s.Condition}",
                    s.Target.Name,
                    CandidateKind.Join,
                    s.Source == JoinSource.ForeignKey ? "foreign key" : "naming",
                    s.Target,
                    false,
                    JoinPriority));
            }
        }

        public void Columns()
        {
            var scope = ResolveScope();
            var q = _context.Qualifiers;
            if (q.Count == 1)
            {
                // The query's own tables first, then those of the queries around it (a correlated subquery).
                var reachable = scope.Concat(ScopeResolver.Resolve(_context.OuterTables ?? Array.Empty<TableRef>(), _catalog, _currentDb, _script.Database)).ToList();
                var table = reachable.FirstOrDefault(r => Eq(r.Qualifier, q[0])) ?? reachable.FirstOrDefault(r => Eq(r.Object.Name, q[0]));
                if (table is null) return;
                if (table.Server is not null && table.Object.Columns.Count == 0) AddLoading();
                AddColumns(table, qualify: false);
            }
            else if (q.Count == 0)
            {
                DateParts();
                OnConditions();
                // GROUP BY |: every expression of the select list that is not an aggregate, in one go.
                if (_context.GroupBy is { Count: > 0 } group)
                {
                    var all = string.Join(", ", group);
                    Items.Add(new CompletionCandidate("All non-aggregated columns", all, all, CandidateKind.Column, "GROUP BY", null, false, 1, null, "GROUP BY\n" + all));
                }

                foreach (var table in scope)
                {
                    Items.Add(new CompletionCandidate(table.Qualifier, Quote(table.Qualifier) + ".", table.Qualifier,
                        CandidateKind.Alias, table.Object.Name, table.Object, true, AliasPriority));
                }

                // With the option on, a column name only one of several tables has is written bare.
                var shared = _options.QualifyOnlyAmbiguous && scope.Count > 1
                    ? new HashSet<string>(scope.SelectMany(t => t.Object.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase))
                        .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.OrdinalIgnoreCase)
                    : null;
                foreach (var table in scope)
                {
                    // Several tables need the qualifier; one table gets its alias when it has one.
                    AddColumns(table, qualify: scope.Count > 1 || (_options.QualifyColumns && !Eq(table.Qualifier, table.Object.Name)), shared);
                }

                Functions();
            }
        }

        /// <summary>
        /// The built-in functions, written with their parentheses: GETDATE() whole, DATEADD(|) with
        /// the caret inside. A date-part function reopens the list on the date parts.
        /// </summary>
        private void Functions()
        {
            foreach (var f in SqlFunctions.All)
            {
                // "GETD|(" already has its parenthesis.
                var call = _parenFollows || f.Parameters is null ? null : new Snippets.Snippet(f.Name, f.Description, f.Body);
                Items.Add(new CompletionCandidate(f.Name, f.Name, f.Name, CandidateKind.BuiltInFunction, f.Category, null,
                    f.TakesDatePart && call is not null, FunctionPriority, call, f.Signature + "\n" + f.Description));
            }
        }

        /// <summary>The first argument of DATEADD, DATEDIFF, DATEPART and the like: DAY, MONTH...</summary>
        private void DateParts()
        {
            if (_context.Call is not { Argument: 0 } call || SqlFunctions.Find(call.Name) is not { TakesDatePart: true }) return;
            // In the list's order (DAY, MONTH, YEAR first), ahead of the columns and aliases.
            for (var i = 0; i < SqlFunctions.DateParts.Count; i++)
            {
                var (name, description) = SqlFunctions.DateParts[i];
                Items.Add(new CompletionCandidate(name, name + ", ", name, CandidateKind.DatePart, description, null, false, DatePartPriority + i));
            }
        }

        /// <summary>After CAST(x AS, CONVERT(, DECLARE @x and a column being defined: the data types.</summary>
        public void DataTypes()
        {
            for (var i = 0; i < SqlFunctions.DataTypes.Count; i++)
            {
                var (body, description) = SqlFunctions.DataTypes[i];
                var name = body.Replace(Snippets.Snippet.CursorMarker, "n");
                var snippet = body.Contains(Snippets.Snippet.CursorMarker) ? new Snippets.Snippet(name, description, body) : null;
                Items.Add(new CompletionCandidate(name, body.Replace(Snippets.Snippet.CursorMarker, ""), body.Split('(')[0], CandidateKind.DataType, description, null, false, i, snippet));
            }
        }

        /// <summary>After "JOIN t ON": whole conditions between t and the tables written before it.</summary>
        private void OnConditions()
        {
            if (_context.OnTable is not { } on || ScopeResolver.Resolve(on, _catalog, _currentDb, _script.Database) is not { } joined) return;
            var earlier = ScopeResolver.Resolve(_context.TablesInScope.Where(t => t.Position < on.Position), _catalog, _currentDb, _script.Database);
            var conditions = JoinSuggester.Conditions(joined, earlier, _options.JoinsByNaming);
            for (var i = 0; i < conditions.Count; i++)
            {
                var c = conditions[i];
                var detail = c.Source switch { JoinSource.ForeignKey => "foreign key", JoinSource.Naming => "naming", _ => "same name" };
                Items.Add(new CompletionCandidate(c.Condition, c.Condition, c.Column, CandidateKind.Join, detail, null, false, JoinPriority));
            }
        }

        /// <summary>Inside OPTION (...): the query hints.</summary>
        public void QueryHints()
        {
            if (_context.Qualifiers.Count > 0) return;
            for (var i = 0; i < QueryHintList.Length; i++)
            {
                var (hint, detail) = QueryHintList[i];
                var name = hint.TrimEnd(' ', '(', '\'');
                // "USE HINT ('" reopens the list on the hint names.
                Items.Add(new CompletionCandidate(name, hint, name, CandidateKind.Hint, detail, null, hint.EndsWith("'", StringComparison.Ordinal), 300 + i));
            }
        }

        /// <summary>Inside a table's WITH (...): the table hints.</summary>
        public void TableHints()
        {
            if (_context.Qualifiers.Count > 0) return;
            for (var i = 0; i < TableHintList.Length; i++)
            {
                var (hint, detail) = TableHintList[i];
                Items.Add(new CompletionCandidate(hint.TrimEnd('('), hint, hint.TrimEnd('('), CandidateKind.Hint, detail, null, false, 300 + i));
            }
        }

        /// <summary>After a table that has its alias: WITH (NOLOCK) in a SELECT, and the clauses that usually come next.</summary>
        public void AfterTable()
        {
            if (_context.Statement == "SELECT")
            {
                Items.Add(new CompletionCandidate(NoLock.Trim(), NoLock.Trim(), "WITH", CandidateKind.Keyword, "table hint", null, false, 200));
            }

            foreach (var keyword in AfterTableKeywords)
            {
                // A join or apply opens the list of tables straight after it.
                var opensList = keyword.EndsWith("JOIN", StringComparison.Ordinal) || keyword.EndsWith("APPLY", StringComparison.Ordinal);
                Items.Add(new CompletionCandidate(keyword, keyword + " ", keyword, CandidateKind.Keyword, "keyword", null, opensList, 201));
            }
        }

        private void AddColumns(ResolvedTable table, bool qualify, HashSet<string>? onlyThese = null)
        {
            for (var i = 0; i < table.Object.Columns.Count; i++)
            {
                var column = table.Object.Columns[i];
                var qualified = qualify && (onlyThese is null || onlyThese.Contains(column.Name));
                var insert = qualified ? Quote(table.Qualifier) + "." + Quote(column.Name) : Quote(column.Name);
                var detail = qualify ? table.Qualifier + "  " + column.Type : column.Type;
                // "S.Barcode = |": the Barcode of the other tables comes first.
                var matches = _context.Compared is { } compared && Eq(compared.Name, column.Name) && !Eq(compared.Qualifier, table.Qualifier);
                Items.Add(new CompletionCandidate(column.Name, insert, column.Name, CandidateKind.Column, detail, null, false, matches ? MatchingColumnPriority : ColumnPriority + i,
                    Column: column));
            }
        }

        private List<ResolvedTable> ResolveScope() => ScopeResolver.Resolve(_context.TablesInScope, _catalog, _currentDb, _script.Database);

        /// <summary>The script's #temp tables, table variables, CTEs and created tables, ahead of the server's.</summary>
        private void AddScriptTables()
        {
            foreach (var o in _script.Database.Objects)
            {
                var kind = _script.KindOf(o);
                var insert = (o.Schema.Length > 0 ? Quote(o.Schema) + "." : "") + (kind == DeclaredKind.TableVariable ? o.Name : Quote(o.Name));
                var alias = _aliasWanted ? AliasGenerator.Create(o.Name.TrimStart('#', '@'), _usedAliases, _options.UpperCaseAlias, _options.Rules, o.Schema) : "";
                if (alias.Length > 0) insert += _options.AliasSeparator + alias;
                // NOLOCK only on #temp and ordinary tables: a CTE takes no table hints.
                if (_noLockWanted && kind is DeclaredKind.TempTable or DeclaredKind.Table) insert += NoLock;
                var detail = kind switch { DeclaredKind.TempTable => "temp table", DeclaredKind.TableVariable => "table variable", DeclaredKind.Cte => "CTE", _ => "in this script" };
                Items.Add(new CompletionCandidate(o.Name, insert, o.Name, CandidateKind.Table, detail, o, false, ScriptTablePriority));
            }
        }

        /// <summary>After EXEC: procedures of the current database (or the one named), the system procedures, and databases and schemas to qualify with.</summary>
        public void Procedures()
        {
            var q = _context.Qualifiers;
            void AddProcedures(DatabaseCatalog db, Func<DbObject, bool> include, Func<DbObject, string> qualifier)
            {
                foreach (var o in db.Objects.Where(o => o.Kind == ObjectKind.Procedure && include(o)))
                {
                    Items.Add(new CompletionCandidate(o.Name, qualifier(o) + Quote(o.Name), o.Name, CandidateKind.Procedure, o.Schema, o, false, ObjectPriority));
                }
            }

            if (q.Count == 0)
            {
                if (CurrentDatabase() is { } current)
                {
                    AddProcedures(current, o => true, o => Quote(o.Schema) + ".");
                    AddSchemas(current);
                }

                foreach (var sp in Routines.System)
                {
                    Items.Add(new CompletionCandidate(sp.Name, sp.Name, sp.Name, CandidateKind.Procedure, "system", sp, false, ObjectPriority + 5));
                }

                foreach (var db in _catalog.Databases ?? Array.Empty<string>())
                {
                    AddContainer(db, "database", Quote(db) + ".", CandidateKind.Database, DatabasePriority);
                }
            }
            else if (q.Count == 1)
            {
                if (CurrentDatabase(addLoading: false) is { } current) AddProcedures(current, o => Eq(o.Schema, q[0]), o => "");
                if (Contains(_catalog.Databases, q[0]))
                {
                    if (_catalog.GetDatabase(q[0]) is { } db) AddProcedures(db, o => true, o => Quote(o.Schema) + ".");
                    else AddLoading();
                }
            }
            else if (q.Count == 2 && Contains(_catalog.Databases, q[0]))
            {
                if (_catalog.GetDatabase(q[0]) is { } db) AddProcedures(db, o => Eq(o.Schema, q[1].Length == 0 ? "dbo" : q[1]), o => "");
                else AddLoading();
            }
        }

        /// <summary>"@": the batch's variables and parameters with their types, then the @@ globals; "@@" only the globals.</summary>
        public void Variables()
        {
            // "EXEC dbo.P @|": the procedure's parameters not written yet, as "@Name = ".
            if (_context.Exec is { NamingParameter: true } exec && Routines.Find(exec.Name, _catalog, _currentDb) is { Parameters: { } parameters })
            {
                var written = _text.Substring(exec.NameEnd, Math.Max(0, _context.ReplaceStart - exec.NameEnd));
                for (var i = 0; i < parameters.Count; i++)
                {
                    var p = parameters[i];
                    if (System.Text.RegularExpressions.Regex.IsMatch(written, System.Text.RegularExpressions.Regex.Escape(p.Name) + @"\s*=", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                    Items.Add(new CompletionCandidate(p.Name, p.Name + " = ", p.Name.TrimStart('@'), CandidateKind.Variable, p.Type + (p.Output ? " OUTPUT" : ""), null, false, i));
                }

                return;
            }

            if (!_typed.StartsWith("@@", StringComparison.Ordinal))
            {
                foreach (var v in _script.Variables)
                {
                    Items.Add(new CompletionCandidate(v.Name, v.Name, v.Name.TrimStart('@'), CandidateKind.Variable, v.Type, null, false, VariablePriority));
                }
            }

            foreach (var (name, description) in SqlFunctions.GlobalVariables)
            {
                Items.Add(new CompletionCandidate(name, name, name.TrimStart('@'), CandidateKind.Variable, "global", null, false, GlobalPriority, null, $"{name}\n{description}"));
            }
        }

        private DatabaseCatalog? CurrentDatabase(bool addLoading = true)
        {
            if (_currentDb is null) return null;
            var db = _catalog.GetDatabase(_currentDb);
            if (db is null && addLoading) AddLoading();
            return db;
        }

        private const string NoLock = " WITH (NOLOCK)";

        /// <param name="remote">On a linked server: SQL Server allows no locking hints there.</param>
        private void AddObjects(DatabaseCatalog db, Func<DbObject, bool> include, Func<DbObject, string> qualifier, Func<DbObject, string?> detail, bool remote = false)
        {
            foreach (var o in db.Objects)
            {
                if (!o.IsTableLike || !include(o)) continue;
                var insert = qualifier(o) + Quote(o.Name);
                if (o.Kind == ObjectKind.TableFunction)
                {
                    insert += "(";
                }
                else
                {
                    var alias = _aliasWanted ? AliasGenerator.Create(o.Name, _usedAliases, _options.UpperCaseAlias, _options.Rules, o.Schema) : "";
                    if (alias.Length > 0) insert += _options.AliasSeparator + alias;
                    if (_noLockWanted && !remote) insert += NoLock;
                }

                Items.Add(new CompletionCandidate(o.Name, insert, o.Name, KindOf(o.Kind), detail(o), o, false, ObjectPriority));
            }
        }

        private void AddSchemas(DatabaseCatalog db)
        {
            foreach (var schema in db.Objects.Select(o => o.Schema).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                AddContainer(schema, "schema", Quote(schema) + ".", CandidateKind.Schema, SchemaPriority);
            }
        }

        /// <summary>A database, schema or linked server: with its dot, so the list opens on its members, unless that is turned off.</summary>
        private void AddContainer(string name, string detail, string insert, CandidateKind kind, int priority) =>
            Items.Add(_options.DotAfterContainer
                ? new CompletionCandidate(name, insert, name, kind, detail, null, true, priority)
                : new CompletionCandidate(name, insert.TrimEnd('.'), name, kind, detail, null, false, priority));

        private void AddLoading()
        {
            if (Items.Any(i => i.Kind == CandidateKind.Loading)) return;
            Items.Add(new CompletionCandidate(LoadingText, _typed, "", CandidateKind.Loading, null, null, false, int.MaxValue));
        }

        private string DatabasePrefix(string? server, string database) =>
            server is not null ? Quote(server) + "." + Quote(database) + "."
            : Eq(database, _currentDb) ? ""
            : Quote(database) + ".";

        private static CandidateKind KindOf(ObjectKind kind) => kind switch
        {
            ObjectKind.View => CandidateKind.View,
            ObjectKind.Synonym => CandidateKind.Synonym,
            ObjectKind.TableFunction or ObjectKind.ScalarFunction => CandidateKind.Function,
            ObjectKind.Procedure => CandidateKind.Procedure,
            _ => CandidateKind.Table,
        };

        private static string Quote(string name) => SqlIdentifier.Quote(name);

        private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool Contains(IReadOnlyList<string>? names, string name) => names is not null && names.Any(n => Eq(n, name));

        /// <summary>True when the text after the caret on its line already starts with an alias or AS.</summary>
        private static bool HasAliasAfter(string text, int position)
        {
            var end = text.IndexOfAny(new[] { '\r', '\n' }, position);
            var rest = text.Substring(position, (end < 0 ? text.Length : end) - position);
            var next = SqlTokenizer.Tokenize(rest).FirstOrDefault(t => !t.IsTrivia);
            return next is not null && (next.IsName || next.IsKeyword("AS"));
        }
    }
}
