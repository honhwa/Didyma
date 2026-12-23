<p align="center"><img src="assets/readme/hero.jpg" alt="Didyma" width="100%"></p>

<h1 align="center">Didyma</h1>

<p align="center"><b>Knows your query before you finish it.</b><br>
Free, open-source, lightning-fast SQL completion and productivity for SQL Server Management Studio 22.</p>

<p align="center">
  <img alt="SSMS 22" src="https://img.shields.io/badge/SSMS-22-8C7BFF">
  <img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-FFC23D">
  <img alt="Status: preview" src="https://img.shields.io/badge/status-preview-1B1446">
</p>

---

Didyma is an SSMS 22 add-in for people who write T-SQL all day. It reads your server's catalog in the
background (every database, every linked server) and turns it into completion that understands
initials, writes your aliases and joins, and expands `*`, `INSERT` and snippets with a single Tab.

It is named after Didyma, the oracle sanctuary of Apollo on the Aegean coast: the place you went to
learn what comes next.

## Highlights

| | |
|---|---|
| **Initials matching** | `AOA` finds `AeroOpsArchive`, `flg` finds `FlightLeg`, and the matched letters light up. Exact, prefix, initials, word-prefix, substring and in-order matches are ranked in that order. |
| **The whole server, not one database** | Tables, views, schemas, databases, **linked servers and their databases** in one list. A space after `FROM`, `JOIN` or `USE` opens it. |
| **Aliases written for you** | Picking a table inserts `ops.FlightLeg AS FL`. A clash becomes `FL2`, a reserved word gets a digit (`ON1`), and `INSERT INTO` / `UPDATE` / `DELETE FROM` targets get none. Columns picked later come with it: `FL.ScheduledDeparture`. Your own rules come first: `*Passenger*=P; fleet.Aircraft=AC; Log*=` in *Settings › Aliases and joins* (an empty alias means none). Each query has its own scope, so the other statements in the window never leak in. |
| **Whole JOINs, even without foreign keys** | After `JOIN` you get `fleet.Aircraft AS A ON A.AircraftId = FL.AircraftId`, from foreign keys or, when a database has none, from `<Table>Id` naming (`CreatedUserId` → `[User]`). After `ON`, the columns that match come as whole conditions (`B.FlightLegId = FL.FlightLegId`), and after `B.FlightLegId =` the other table's `FlightLegId` comes first. |
| **Functions and types** | 140 built-in functions with their parentheses written for you: `GETDATE()` whole, `DATEADD(▌)` with the caret inside, `ROW_NUMBER() OVER (ORDER BY ▌)`. A line above the caret shows the parameters with the one you are typing in bold, a date-part argument lists `DAY`, `MONTH`, `YEAR`…, and `CAST(x AS`, `CONVERT(`, `DECLARE @x` and column definitions list the data types. Inside the quotes, `SERVERPROPERTY('`, `OBJECTPROPERTY(id, '` and the other property functions list their property names, `AT TIME ZONE '` the time zones and `USE HINT ('` the hint names, each with a line on what it is; `DBCC` lists its commands. |
| **Your script counts too** | `#temp` tables, table variables, CTEs and tables the script creates are listed with their columns (from their definition or their `SELECT … INTO` list), and win over the server's. `@` lists the batch's variables and parameters with their types; `@@` the system globals. |
| **Procedures** | `EXEC` lists the database's procedures and the common system ones; Tab writes one named argument per parameter with its type, and `@` inside the call offers the parameters not written yet. The line above the caret shows procedure and user function parameters as you type. |
| **Clauses that write themselves** | `OPTION (` lists the query hints, `GROUP BY` offers all non-aggregated columns in one item, and inside `INSERT … VALUES (` the line above the caret says which column the value goes to. |
| **Tab does the typing** | `SELECT *` + Tab writes the columns of that query's tables. `INSERT INTO table` + Tab writes a typed column/`VALUES` template that skips identity, computed and temporal columns; `UPDATE table` + Tab writes a `SET` line per column, each set to itself, and an open `WHERE` on the key, so nothing runs by accident. `ALTER PROCEDURE name` (or `VIEW`, `FUNCTION`) + Tab reads the current definition from the server and writes it in. A badge under the caret tells you what Tab will do before you press it. |
| **Pick Columns** | *Didyma › Pick Columns…* opens a search box at the caret over the columns of the query there, grouped by table with their types, `#temp` tables and CTEs included. `Space` ticks a column, `Ctrl+A` every column shown, and `Enter` writes them in the order you ticked them, with aliases where completion would write them. Works in the select list, `WHERE`, `GROUP BY`, `ORDER BY` and an `INSERT` column list (unqualified there). |
| **Script clean-up** | In the selection or the whole window, each as one undo step: *Unwrap sp_executesql* turns a call captured from Profiler, Extended Events or an ORM into `DECLARE`s with their values and the statement itself; *Expand All Wildcards* writes out every `SELECT *` from the catalog; *Add Missing Semicolons* ends every statement with `;` (never after `END TRY` and other blocks). |
| **Go to Definition** (`F12`) | On a variable, alias, `#temp` table or CTE it jumps to its declaration; on a table it opens a `CREATE TABLE` script with its keys; on a view, procedure, function or trigger it opens its code as `ALTER` in a new connected window. |
| **70 snippets, and yours** | `createtemp`, `trantry`, `merge`, `dedupe`, `topn`, `blocking`, `waits`, `missingidx`, `backups` and more, in 11 categories, offered in the completion list where a statement begins. Snippets have fields: Tab and Shift+Tab move between them, a field used twice changes in both places, and `$DATE$`, `$USER$`, `$DB$` and friends are filled in. Every snippet is a `.sql` file you can edit. |
| **The Pocket** (`Ctrl+Shift+V`) | One search box over everything you copied anywhere (kept in memory only), your snippet library and your query history. Enter inserts at the caret; `Ctrl+S` saves a selection to the library under a name and category. |
| **Query history** (`Ctrl+Alt+H`) | A document tab with every query you run: whether it succeeded, failed or was cancelled, how long it took, its size, the window it ran in, server, user and database. Search, a period from today to all time, a value filter on the status, source, server, user and database columns, grouping by day or by any of those columns (a folded group stays folded), CSV export, and a colored preview with line numbers; double-click opens a query in a new window. |
| **Its own list** | Drawn by Didyma: compact rows, the selected table's columns with types, keys, `IDENTITY` / `NOT NULL` and row count beside it, with its owner, its description and its columns' (`MS_Description`), its indexes (key order, `DESC`, `INCLUDE`, filter) and any sensitivity classification; classified columns carry a tag in the list, strongest for High and Critical; filter buttons for tables, joins, columns, databases and snippets. Opens at the word you type, follows the SSMS theme and zoom, and keeps the size you drag its corner to. |
| **Never waits for the server** | Catalogs are cached on disk and served instantly in the next session while the server is re-read in the background; what you ask for jumps the queue. A run that creates, alters, drops or renames a table, view or routine reads that database again, so the new table is in the list without a reload. |
| **Table hints** | `WITH (` lists `NOLOCK`, `READPAST`, `UPDLOCK` and the other hints with what each does. After an alias, `w` offers `WITH (NOLOCK)`, and an option adds it to every table you pick in a `SELECT` (never where SQL Server rejects it). |
| **Results grid** | A bar under every grid shows `SUM`, `AVG`, `MIN`, `MAX`, `COUNT` and `DISTINCT` of the selected cells; click a value to copy it. `Ctrl+F` on a grid finds text or a regex in every result set, with match case, whole word and a hit count. Right-click › *Didyma › Copy as* gives CSV, TSV for Excel, JSON, XML, an HTML table (pastes as a table in Word and Outlook), Markdown, the column names (with types), an `IN (...)` list, `WHERE` clauses, `INSERT` and `UPDATE` statements or a `#temp` script typed from the result's own columns; *Script to New Window* opens the scripts in a new query window and *Save Selection As* writes any format to a file. `UPDATE` matches on the first selected column, so start the selection on the key (or Ctrl+click its header first). *Export to Excel…* streams the whole result set, millions of rows included, to an `.xlsx` with real numbers and dates, a bold frozen header and a new sheet every 1,048,576 rows. *Send to #temp Table…* loads the selection straight into a `#temp` table in the window's own session, ready for the next query. *View Cell Value* is a data viewer: JSON and XML pretty-printed, any binary value as a hex dump, images and PDF pages shown in place, text stored in `varbinary` decoded, and *Save* writes the original file (`.png`, `.pdf`, `.docx`…); when SSMS cut a value it says so and where to raise the limit. |
| **Format** | `Ctrl+K, Ctrl+D` runs SSMS 22's built-in SQL Formatter; *Didyma › Format Current Statement* runs it on the statement at the caret only. |
| **Crash recovery** | New queries and unsaved edits are autosaved every 30 seconds. If SSMS closes unexpectedly, the next start offers to restore them, on the same server and database when that connection is open again. *Didyma › Restore Last Session* brings back the last session's windows however it ended; *Close Unmodified Query Windows* tidies up. |
| **Query Insights** | After every run the status bar says what it cost: `2.1 s · CPU 840 ms · 45,210 reads (353 MB) · waits PAGEIOLATCH_SH 820 ms`. *Didyma › Query Insights* adds the `SET STATISTICS IO / TIME` output as a table per table and per statement, and the findings of the plan with what to do about each: missing indexes with a ready `CREATE INDEX`, implicit conversions, lookups, large scans, spills, row estimates far off, memory grants. *Didyma › Analyze Plan* compiles the statement at the caret without running it. The query history records each run's CPU and reads and marks a run far costlier than the earlier runs of the same query. |
| **Your way** | *Didyma › Settings* opens Didyma's own settings window: sections for completion, aliases and joins, Tab, the editor, the catalog, history, safety and the results grid, a search over every setting, and each change saved as you make it. |
| **Editor navigation** | The name or `@variable` at the caret lights up wherever its batch uses it, and `BEGIN`, `END` or `CASE` lights up its partner. Hover a table, alias, column, function or variable to see its columns, type or signature, with the same descriptions, indexes and classifications as the list. Statements can be selected, stepped through and run one at a time, aliases and variables renamed with `F2`, and `--region name` … `--endregion` blocks fold. *Didyma › Document Outline* shows the window's regions, modules and statements as a tree (`UPDATE dbo.Orders`, `SELECT … FROM dbo.Lines`) and a click goes there. |
| **SQL Search** (`Ctrl+Alt+F`) | Finds a table, column or any piece of text across every database on the server as you type: in names, columns, and the code of procedures, views, functions, triggers, constraints and SQL Agent jobs. A preview shows the code with every match lit up, and `Enter` opens it as `ALTER` at that line. |
| **Updates itself** | SSMS says when there is a new Didyma. One click downloads it, installs it and opens SSMS again. |
| **Assistant** | *Didyma › Assistant* docks a panel beside the editor. Press `Ctrl+Alt+Space` and talk: it answers when you pause, and you can talk over it. Or type; drag in or `Ctrl+V` a picture with it. "In AOA get today's FL legs out of IST that haven't departed" finds `AeroOpsArchive` and `ops.FlightLeg` by their initials and writes a three-part query into the active window as one undo step, with Undo and Copy on its card. Only read-only SQL runs, and only once you press Run (or say yes), unless you chose to be asked only on Production servers; anything that changes data is written, never run. Voice and typing use your own Gemini API key. |

## SQL Search

*Didyma › SQL Search*, its toolbar button or `Ctrl+Alt+F` opens it as a tab beside your queries, with
whatever is selected in the editor already searched for; right-click a name in the editor and choose
*Find in SQL Search* for the same.

- **What it searches**: object names, column names, and the code of procedures, views, functions,
  triggers, check and default constraints, computed columns and SQL Agent job steps, in every database
  you can read (not `master`, `model`, `msdb` and `tempdb`) or only the ones you tick. Narrow it to names
  or code, and to the kinds of object you want.
- **How it matches**: plain text, whole words only, `*` and `?` wildcards, or a regular expression.
- **What you get**: one row per object with its database, kind and number of matches, and the code below
  with line numbers and every match highlighted. `F8` and `Shift+F8` go through the matches. `Enter` or
  a double-click opens the object as `ALTER` in a window connected to its own database, at the line of
  the match, its code read from the server at that moment; the right-click menu copies rows and names and
  selects the object in Object Explorer.
- **Why it is instant**: the code is read once in the background, two databases at a time, and kept on
  your disk. After that only objects that changed on the server are read again (job steps every time).

## Assistant

*Didyma › Assistant* (or `Ctrl+Alt+Space`) docks a panel beside the editor: one conversation for
voice, typed text and pasted pictures, using your own Gemini API key from
[aistudio.google.com](https://aistudio.google.com).

- **Talk or type**: press `Ctrl+Alt+Space`, or the mic button, to turn voice mode on and just talk: the
  assistant answers when you pause, and you can talk over it. Press it again, or `Esc` in the panel, to
  turn voice mode off. `Enter` sends a typed message, `Shift+Enter` starts
  a new line, and `Ctrl+V` or dragging in a picture attaches it to the next message (copied text
  still pastes as text) — a screenshot of a spreadsheet, an error dialog or a diagram all work. An
  attached picture waits under the box, where you can remove it, and goes with the next message you
  type or, if you talk first, ahead of what you say. It is sent without its metadata (camera, GPS).
- **Finds things by shorthand**: the same matching Didyma's completion uses resolves "AOA" to
  `AeroOpsArchive` and "FL" or "flight leg" to `ops.FlightLeg` before any SQL is written.
- **Knows where things are used**: "which procedures update `ops.FlightLeg`?" searches the server's code
  with SQL Search and names what it finds.
- **Writes, and only runs what you confirm**: a request writes T-SQL into the active query window as
  one undo step; its card offers Undo and Copy. A statement the assistant wants to run waits on a card
  that shows all of it, with Run and Not now; saying or typing yes works too. Only a read-only
  statement can run, and only after you confirm, unless you chose *ask only on Production servers*
  and the server is not Production — *Settings › Assistant* offers ask every time (default), ask
  only on Production servers, or never run, write only. Whether a server is Production comes from
  your environment rules for the query window's server and database. Anything that changes data is
  written, never run; you press F5.
- **What it may see** (*Settings › Assistant*, default level 2):
  1. **Names only** — database, schema, table and column names, types, descriptions, and the
     editor's text.
  2. **Names and small checks** — plus sampled distinct values for one column at a time, a run's row
     count and columns, Query Insights summaries, and the first matching line of each object a code
     search finds with its strings masked; never result rows, nor, at any level, the text of a SQL Agent
     job step. Error text below level 3 has
     its values masked (quoted strings, parenthesised lists and numbers become `…`).
  3. **Results too** — plus the first rows of a run's results, with columns that look classified
     replaced by `(classified)` on a best-effort basis.

  Lowering the level starts the assistant afresh: what it read or said at the higher level is not
  sent again, only your own words.
- **Your key, your model**: voice uses a Gemini Live model (default `gemini-3.8-live`), typing and
  pictures a Gemini text model (default `gemini-3.8-flash`); both drop-downs in *Settings › Assistant*
  list every model your key can use, so a new family appears without a Didyma update. A voice session
  keeps the voice model and voice it started with: changes apply to the next conversation's voice
  session (*New conversation* in the panel's menu).
- **What is sent to Google**: what you say, type and paste, and the SQL in the editor, go to Google's
  Gemini API. On a free key Google may use them to improve its products and people may read them; on
  a key from a billed project it does not.

## Install

**Setup program** — download [`Didyma-Setup.exe`](https://github.com/umutkocak/Didyma/releases/latest/download/Didyma-Setup.exe)
from the [latest release](https://github.com/umutkocak/Didyma/releases/latest) and run it; no need to
clone or build anything. It finds every SSMS 22 on the machine, waits for SSMS to close, and installs
for your Windows user only (no administrator rights). Each release also carries `Didyma.vsix` and its
release notes.

**Updates** — from 1.4.0 on you do this once. Didyma asks GitHub for the newest version when SSMS starts
and once a day; when there is one, a bar at the top of SSMS offers *Update and restart SSMS* or *Update
when I close SSMS*. It downloads the setup program, checks its SHA-256 against the release, installs it
once SSMS is closed and, after a restart, offers your query windows back. *Settings › About* has *Check
for updates*, and lets you choose to be told (default), to install new versions whenever you close SSMS
without being asked, or never to look.

<p align="center"><img src="assets/readme/setup-welcome.png" alt="Didyma setup" width="760"></p>

For scripts and software distribution:

```powershell
Didyma-Setup.exe /quiet              # install or repair
Didyma-Setup.exe /quiet /uninstall   # remove
# exit codes: 0 done, 1 failed, 2 SSMS 22 not found, 3 SSMS is running
```

Requirements: SQL Server Management Studio 22 on Windows (x64 or Arm64). SSMS 22 already brings the
.NET Framework 4.8 that Didyma needs.

## Keyboard

| Keys | Does |
|---|---|
| typing, `Ctrl+Space` | Completion: tables after `FROM`, joins after `JOIN`, columns after `alias.`, databases after `USE`, snippets and keywords where a statement begins |
| `Tab` / `Enter` | Accept the selected item (Space never does) |
| `Tab` after `*` | Expand to columns |
| `Tab` after `INSERT INTO table` | Column and `VALUES` template |
| `Tab` after a snippet name | Expand the snippet |
| `Ctrl+Shift+V` | The Pocket: clipboard, library, history |
| `Ctrl+Alt+H` | Query history window |
| `Ctrl+Alt+F` | SQL Search, with the editor's selection |
| `F8` / `Shift+F8` in SQL Search | Next / previous match in the code |
| `Ctrl+Alt+Space` | Voice mode: talk to the assistant, which answers when you pause; press again (or `Esc` in its window) to turn it off |
| `Ctrl+K, Ctrl+D` | Format the document |
| `Ctrl+F` on a results grid | Find in the results; `Enter` / `Shift+Enter` for the next / previous hit |
| `Alt+Z` | Reopen the query window closed last (*Didyma › Recently Closed…* lists the last 20) |
| `Ctrl+Shift+E` | Execute the statement at the caret, then put the caret back (*Didyma › Execute to Caret* runs everything above it too) |
| `Alt+Shift+A` | Select the statement at the caret |
| `Alt+Shift+PgUp` / `Alt+Shift+PgDn` | Previous / next statement |
| `Shift+F12`, `Ctrl+]` | Jump between `BEGIN`/`END`, `BEGIN TRY`/`END TRY`, `BEGIN CATCH`/`END CATCH`, `CASE`/`END`; `Shift+F12` also jumps between an `INSERT` column and its value |
| `F2` | Rename the table alias or `@variable` at the caret |

## Your snippets

Snippets live in `%APPDATA%\Didyma\Snippets`, one folder per category, one `.sql` file per snippet:

```sql
-- Drop and create a #temp table
DROP TABLE IF EXISTS #$name:Temp$;
CREATE TABLE #$name$
(
    Id INT NOT NULL$cursor$
);
```

The file name is what you type before Tab and the first comment line is the description. In the body:

| Marker | Does |
|---|---|
| `$name$`, `$name:default$` | A field. After the snippet is written the first field is selected; `Tab` / `Shift+Tab` move between fields, and every field with the same name changes as you type in one. |
| `$cursor$` | Where the caret goes when you press `Enter` to finish (`Esc` just leaves the fields). |
| `$DATE$`, `$TIME$`, `$USER$`, `$LOGIN$`, `$SERVER$`, `$DB$` | Filled in when the snippet is written: today, now, your Windows user, and the query window's login, server and database. |

Add, edit or delete files; Didyma picks changes up immediately and never overwrites a file you changed.

## Safety and long runs

- **Before it runs**: `DELETE` or `UPDATE` without a `WHERE` of its own (one in a subquery does not
  count), `DROP` and `TRUNCATE TABLE` ask *Run* or *Cancel* first, with their line numbers. Temp
  tables, table variables and the bodies of procedures being created are left alone. `-- nowarn` on a
  statement's first line skips it; `-- nowarn` on a line of its own skips everything up to `-- endwarn`.
  It can be limited to Production servers.
- **Environments**: rules such as `srv-prod-01/Sandbox*=Sandbox; *prod*=Production; *-test*=Test` (server
  or server/database, `*` and `?` wildcards, first match wins) put a coloured bar above each query
  window: Production red, Test amber, Development green, Sandbox blue.
- **Open transactions**: after each run the bar says when the window's session still has transactions
  open (this needs `VIEW SERVER STATE`).
- **Long runs**: a run longer than 10 seconds (adjustable) that ends while SSMS is in the background
  flashes SSMS in the taskbar and shows a notification with the time and outcome.

## Privacy

Didyma talks only to the SQL Servers your query windows are connected to and, for SQL Search, the one
selected in Object Explorer, with your own credentials, and only reads catalog metadata (`sys.*` views, `sp_catalogs`, `sp_tables_ex`, `sp_columns_ex`), the code
of your databases' objects and SQL Agent job steps for SQL Search and, after a run, the window's own row in `sys.dm_exec_sessions` and its waits. *Analyze Plan* asks the server for a
plan with `SET SHOWPLAN_XML ON`, which never runs the query. It writes only when you ask it to: *Send to
#temp Table* creates a `#temp` table in the window's own session. Nothing leaves your machine, except
what you send to Gemini from the Assistant; see *Settings › Assistant*. The update check downloads one
small file from github.com and sends nothing about you or your servers; *Settings › About* turns it off.
Locally it keeps:

| What | Where |
|---|---|
| Catalog cache (object and column names) | `%LOCALAPPDATA%\Didyma\catalog` — *Didyma › Reload Catalog* deletes it |
| Code for SQL Search (procedures, views, functions, triggers, constraints, job steps) | `%LOCALAPPDATA%\Didyma\catalog\code`, unless *Keep catalogs on disk* is off; *Didyma › Reload Catalog* deletes it |
| A downloaded update | `%LOCALAPPDATA%\Didyma\updates` |
| Gemini API key | `%APPDATA%\Didyma\assistant.key` (DPAPI-encrypted for your Windows user) |
| What you say, type and paste to the Assistant, and the editor's SQL | Google's Gemini API, only while you use the Assistant — see "Assistant" above |
| Query history (90 days by default) | `%APPDATA%\Didyma\history.tsv` |
| Settings | `%APPDATA%\Didyma\settings.ini` |
| Snippets | `%APPDATA%\Didyma\Snippets` |
| Clipboard items | memory only, gone when SSMS closes (can be turned off) |
| Closed query windows (last 20: text, file, server, database; never credentials) | `%APPDATA%\Didyma\closed-tabs.tsv` |
| Autosaved query windows (last 5 sessions: text, caption, file, server, database; never credentials) | `%APPDATA%\Didyma\sessions` |
| A cell shown as a PDF, or opened with *Open in App* | `%TEMP%\Didyma` (a PDF is deleted when its viewer closes) |
| The PDF viewer's browser profile (WebView2) | `%LOCALAPPDATA%\Didyma\WebView2` |

Interactive Entra ID (MFA) connections are skipped for now so that no sign-in window can appear from
the background.

## Build from source

You need the .NET SDK 10 or later and SSMS 22 (the build compiles against its assemblies). Visual
Studio is not required.

```powershell
.\build.ps1      # runs the tests, builds the VSIX and Didyma-Setup.exe
.\install.ps1    # installs the build for your user (close SSMS first); -Uninstall removes it
```

```
src/Didyma.Core        netstandard2.0 — parser, matcher, completion engine, catalog loader, snippets, history (no SSMS types, fully unit tested)
src/Didyma.Ssms        net48 VSIX — the thin SSMS layer: completion source and presenter, commands, Pocket, history window
src/Didyma.Installer   net48 WPF — Didyma-Setup.exe with the VSIX embedded
tests/Didyma.Core.Tests xUnit; catalog queries and snippets are also checked against SQL Server LocalDB when it is installed
```

SSMS does not officially support extensions, and Didyma reaches some SSMS internals (the active
connection, later the results grid). Every such access is guarded: if an SSMS update changes one, that
feature switches itself off and SSMS keeps working.

## Contributing

What changed in each release, and what a patch, minor or major version means, is in
[CHANGELOG.md](CHANGELOG.md). `tools/publish-release.ps1` builds a tagged version and publishes it as a
GitHub release with `Didyma-Setup.exe`, `Didyma.vsix`, that version's changelog as its notes, and the
`update.json` that tells installed copies about it.

Issues and pull requests are welcome. Please keep `dotnet test` green and add a test with every change
to `Didyma.Core`. Commit messages follow Conventional Commits with a leading emoji
(`✨ feat(completion): ...`).

## License

MIT — see [LICENSE](LICENSE). Third-party credits are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Didyma is developed by Umut Koçak.

Didyma is an independent project. It is not affiliated with or endorsed by Microsoft or by any vendor
of commercial SSMS add-ins. SQL Server and SQL Server Management Studio are trademarks of Microsoft.
