# Changelog

What changed in each release of Didyma. Versions follow [Semantic Versioning](https://semver.org):

- **Patch** (1.0.**1**): fixes only. Safe to take at any time.
- **Minor** (1.**1**.0): new features. Settings, snippets, history and sessions carry over unchanged.
- **Major** (**2**.0.0): something you rely on changes: a stored file format that cannot be read back,
  a removed feature or setting, or a dropped SSMS version.

The version lives in one place, `src/Didyma.Ssms/source.extension.vsixmanifest`; every assembly, the
VSIX and `Didyma-Setup.exe` take it from there. Each release is a commit tagged `vX.Y.Z`.

## 1.4.0 - 2026-12-23

### Added

- **SQL Search**: *Didyma › SQL Search*, its toolbar button or `Ctrl+Alt+F` finds text in object names,
  column names and the code of procedures, views, functions, triggers, constraints, computed columns and
  SQL Agent job steps, across every database on the server, as you type. Plain text, whole words,
  wildcards or a regular expression; filters for databases, kinds, and names or code.
- Its preview shows an object's code with line numbers and every match highlighted; `F8` goes to the next
  match, `Enter` opens the object as `ALTER` at that line, and *Find in SQL Search* in the editor's
  right-click menu starts from a name in your query.
- The code is indexed in the background and kept on disk, so a search does not wait for the server;
  *Settings › SQL Search* has the choices.
- **Updates from inside SSMS**: Didyma says when there is a new version, downloads it, checks it and
  installs it, then opens SSMS again or waits until you close it. *Settings › About* has *Check for
  updates* and lets you choose to be told, to have updates installed whenever you close SSMS, or neither.
  Older versions cannot do this yet: run `Didyma-Setup.exe` once more to get 1.4.0.
- The assistant can say which procedures, views and jobs use a table or column, by searching their code.

### Changed

- Updating takes about half the time: the setup program no longer removes the old version first.
- Menus in Query History follow the SSMS theme.

### Fixed

- *Go to Definition* on an object of another database opens it in a window connected to that database.
- Restoring query windows asks once for each server instead of once for each window.
- A failed update leaves the version you had in place.

## 1.3.0 - 2026-12-18

### Added

- **Assistant**: *Didyma › Assistant* (or `Ctrl+Alt+Space`) docks a panel beside the editor for one
  conversation of voice, typed text and pasted pictures, using your own Gemini API key. Press
  `Ctrl+Alt+Space` to talk and again to send.
- It finds tables and columns by the same shorthand Didyma's completion understands and writes T-SQL
  into the active query window as one undo step; a written statement's card has Undo and Copy, a
  statement waiting to run has Run and Not now.
- Only read-only SQL can run, and only after you confirm, unless you chose to be asked only on
  Production servers and the query window's server and database are not Production by your
  environment rules; *Settings › Assistant* offers ask every time (default), ask only on Production
  servers, or never run, write only.
- Lowering the data level starts the assistant afresh; voice model and voice changes apply to the
  next conversation's voice session.
- A data level setting (default 2) decides what the assistant may see, from names only up to sampled
  values, run outcomes and, at level 3, the first rows of a result with classified columns masked.
- Voice uses a Gemini Live model, typing and pictures a Gemini text model, both chosen in
  *Settings › Assistant* from your API key's own model list.
- *Settings › Assistant*: the API key (encrypted for your Windows user, never in `settings.ini`),
  the voice and text models, the run-confirmation and data-level choices, and what is sent to Google.

### Changed

- *Settings › About* notes that the Assistant sends what you ask it to Gemini.

## 1.2.0 - 2026-12-18

### Added

- Every release on GitHub carries `Didyma-Setup.exe` and `Didyma.vsix` to download, with its changes
  as the release notes.
- *Settings › About*, the setup program and the SSMS extension list say who develops Didyma and link
  to its GitHub page and release notes.

## 1.1.0 - 2026-12-18

### Added

- Query Insights: each run's time, CPU, logical, physical and LOB reads, writes, rows and top waits, in
  the status bar and in *Didyma › Query Insights*.
- `SET STATISTICS IO / TIME` output turned into a table per object, with % of reads and totals, and CPU
  and elapsed time per statement; also from the clipboard.
- Plan findings from the actual plan, from *Didyma › Analyze Plan* (estimated, nothing runs), from a
  `.sqlplan` file or from the clipboard: missing indexes with `CREATE INDEX`, implicit conversions, key
  and RID lookups, large scans, tempdb spills, row estimates more than 10x off, memory grant warnings,
  joins without a predicate, parallelism skew.
- Query history: CPU and Reads columns, and a mark on runs far above the earlier runs of the same query.
- *Settings › Insights*: run cost and the status bar line.

### Changed

- The open-transactions notice works without `VIEW SERVER STATE`.

## 1.0.2 - 2026-12-17

### Fixed

- Data viewer: flat buttons that follow the theme, the views as one segmented control with the chosen
  one in the accent colour, and Save standing out.
- Hover: the index and classification markers sit beside the column name, where a narrow hover
  no longer cuts them off.
- Setup says Update to 1.0.2 (or Go back to) when another version is installed, and shows which one.

### Changed

- The setup demo, the settings and the README use a made-up airline for their examples.

## 1.0.1 - 2026-12-17

### Fixed

- The key, index and classification icons in the completion list and its info box were drawn dark
  on a dark theme and could not be seen.
- The aggregates bar under the results is easier to read: values in the text colour at steady places, the accent
  colour only under the mouse, and no logo.

## 1.0.0 - 2026-12-17

The first stable release: the version numbers now follow the rules above.

### Added

- Query history: group the runs by day, status, source, server, user or database; a folded group
  stays folded while new runs come in.
- Results grid: *Export to Excel…* streams a whole result set, millions of rows included, to an
  `.xlsx` with real numbers and dates, continuing on a new sheet every 1,048,576 rows.
- Results grid: *Send to #temp Table…* loads the selected cells into a `#temp` table in the query
  window's own session.
- Data viewer: binary values as a hex dump, images and PDF pages shown in place, text stored in
  `varbinary` decoded, and the original file saved with its extension; binary values up to the
  Maximum Characters Retrieved setting now arrive whole instead of at half of it.
- Completion info box and hover: owners and `MS_Description` of tables, views, routines, columns and
  parameters, a table's indexes (read when first shown, about a millisecond each) and sensitivity
  classifications (SQL Server 2019 and later); classified columns carry a tag in the list, which
  *Settings › Completion › Mark classified columns* turns off.

### Changed

- One version number for every assembly and the setup program, read from the VSIX manifest.
- The catalog cache moves to format 3; an older cache file is read again from the server once.

### Fixed

- Query history: a column you sorted on keeps its order when the grid refills after the next run.

## 0.12.0 - 2026-12-17

### Added

- Snippet fields: Tab and Shift+Tab move between them, a field used twice changes in both places,
  and `$DATE$`, `$USER$`, `$DB$` and friends are filled in.
- Your own alias rules with wildcards (`*Customer*=C`), ahead of the generated initials.
- Pick Columns: a search box at the caret to tick the query's columns, written in the order picked.
- Crash recovery: open query windows are saved every 30 seconds and offered back after a crash;
  Restore Last Session and Close Unmodified commands.
- Add Missing Semicolons, Expand All Wildcards and Format Current Statement.
- Execute to Caret: runs the script from the top down to the statement at the caret.
- `ALTER PROCEDURE name` (or `VIEW`, `FUNCTION`) + Tab writes the object's current definition.
- The catalog reloads a database after a run creates, alters or drops its tables, views or routines.
- Shift+F12 jumps between an `INSERT` column and its value.
- Query history: a value filter on the status, source, server, user and database columns.
- Value lists inside quotes: property names for the `*PROPERTY` functions, time zones after
  `AT TIME ZONE`, `USE HINT` names and `DBCC` commands.
- Document Outline: the query window's regions, modules and statements as a tree.
- An option to alias only the column names that several tables share.
- Setup: a live completion demo on the welcome screen.

## 0.11.0 - 2026-12-17

### Added

- Go to Definition (F12) for variables, aliases, `#temp` tables, CTEs and server objects, and
  scripting objects as `CREATE` or `ALTER`.
- Query history rebuilt as a document grid of runs with their result, size, duration, source,
  server, user and database.

### Fixed

- The Pocket opens on Ctrl+Shift+V in the SSMS 22 shell.

## 0.10.0 - 2026-12-17

First public version: completion with fuzzy matching, joins and aliases; Tab expansions; snippets;
the Pocket; query history; execution warnings and the environment bar; results grid aggregates,
Copy As and find; editor highlights, hover, rename and regions; Didyma's own settings window and
setup program.

