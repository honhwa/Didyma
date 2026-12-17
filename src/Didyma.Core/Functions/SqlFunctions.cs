using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Functions;

/// <summary>
/// A built-in T-SQL function. Parameters in brackets are optional; null Parameters means the
/// function is written without parentheses (CURRENT_TIMESTAMP). Body is what completion inserts,
/// with $cursor$ where the caret goes.
/// </summary>
public sealed record SqlFunction(string Name, IReadOnlyList<string>? Parameters, string Description, string Category, string? Over = null)
{
    public string Signature => Parameters is null ? Name : $"{Name}({string.Join(", ", Parameters)})";

    /// <summary>NAME() when nothing is required, NAME($cursor$) otherwise; window functions get their OVER clause.</summary>
    public string Body
    {
        get
        {
            if (Parameters is null) return Name;
            var required = Parameters.Any(p => !p.StartsWith("[", StringComparison.Ordinal));
            var call = required ? $"{Name}({Snippets.Snippet.CursorMarker})" : $"{Name}()";
            return Over is null ? call
                : required ? $"{call} OVER ({Over})"
                : $"{call} OVER ({Over}{Snippets.Snippet.CursorMarker})";
        }
    }

    /// <summary>The first argument is a date part: DATEADD(DAY, ...).</summary>
    public bool TakesDatePart => Parameters is { Count: > 0 } && Parameters[0] == "datepart";
}

/// <summary>The built-in functions completion offers in expressions, with their parameters and a line on what each does.</summary>
public static class SqlFunctions
{
    private static readonly string[] None = Array.Empty<string>();

    private static SqlFunction F(string name, string parameters, string description, string category, string? over = null) =>
        new(name, parameters.Length == 0 ? None : parameters.Split(new[] { ", " }, StringSplitOptions.None), description, category, over);

    private static SqlFunction Bare(string name, string description, string category) => new(name, null, description, category);

    public static IReadOnlyList<SqlFunction> All { get; } = new[]
    {
        // Date and time
        F("GETDATE", "", "Current date and time of the server, as datetime.", "date"),
        F("GETUTCDATE", "", "Current UTC date and time, as datetime.", "date"),
        F("SYSDATETIME", "", "Current date and time, as datetime2(7).", "date"),
        F("SYSUTCDATETIME", "", "Current UTC date and time, as datetime2(7).", "date"),
        F("SYSDATETIMEOFFSET", "", "Current date and time with the server's time zone offset.", "date"),
        Bare("CURRENT_TIMESTAMP", "Current date and time; the standard SQL form of GETDATE().", "date"),
        F("DATEADD", "datepart, number, date", "Adds number dateparts to date; a negative number goes back.", "date"),
        F("DATEDIFF", "datepart, startdate, enddate", "How many datepart boundaries lie between the two dates, as int.", "date"),
        F("DATEDIFF_BIG", "datepart, startdate, enddate", "DATEDIFF as bigint, for spans that overflow int.", "date"),
        F("DATEPART", "datepart, date", "One part of a date as a number: year, month, weekday...", "date"),
        F("DATENAME", "datepart, date", "One part of a date as text: the month or weekday name.", "date"),
        F("DATETRUNC", "datepart, date", "The date cut down to the start of its datepart (SQL Server 2022).", "date"),
        F("DATE_BUCKET", "datepart, number, date, [origin]", "The start of the fixed-width bucket the date falls in (SQL Server 2022).", "date"),
        F("DATEFROMPARTS", "year, month, day", "A date built from its parts.", "date"),
        F("DATETIMEFROMPARTS", "year, month, day, hour, minute, seconds, milliseconds", "A datetime built from its parts.", "date"),
        F("DATETIME2FROMPARTS", "year, month, day, hour, minute, seconds, fractions, precision", "A datetime2 built from its parts.", "date"),
        F("SMALLDATETIMEFROMPARTS", "year, month, day, hour, minute", "A smalldatetime built from its parts.", "date"),
        F("TIMEFROMPARTS", "hour, minute, seconds, fractions, precision", "A time built from its parts.", "date"),
        F("EOMONTH", "start_date, [month_to_add]", "The last day of the month, optionally months later.", "date"),
        F("YEAR", "date", "The year of a date.", "date"),
        F("MONTH", "date", "The month of a date, 1 to 12.", "date"),
        F("DAY", "date", "The day of the month of a date.", "date"),
        F("ISDATE", "expression", "1 when the text is a valid date or time, else 0.", "date"),
        F("SWITCHOFFSET", "datetimeoffset, time_zone", "The same moment shown in another time zone offset.", "date"),
        F("TODATETIMEOFFSET", "datetime, time_zone", "A datetime with a time zone offset attached.", "date"),

        // Text
        F("LEN", "string", "Number of characters, trailing spaces not counted.", "string"),
        F("DATALENGTH", "expression", "Number of bytes the value takes.", "string"),
        F("LEFT", "string, count", "The first count characters.", "string"),
        F("RIGHT", "string, count", "The last count characters.", "string"),
        F("SUBSTRING", "string, start, length", "Part of a string; start counts from 1.", "string"),
        F("CHARINDEX", "substring, string, [start]", "Where substring first occurs in string, from 1; 0 when absent.", "string"),
        F("PATINDEX", "pattern, string", "Where a LIKE pattern such as '%[0-9]%' first matches; 0 when absent.", "string"),
        F("REPLACE", "string, search, replacement", "Every occurrence of search replaced.", "string"),
        F("STUFF", "string, start, length, insert", "Deletes length characters at start and inserts text there.", "string"),
        F("UPPER", "string", "The string in upper case.", "string"),
        F("LOWER", "string", "The string in lower case.", "string"),
        F("TRIM", "string", "The string without leading and trailing spaces.", "string"),
        F("LTRIM", "string, [characters]", "The string without leading spaces (or the given characters).", "string"),
        F("RTRIM", "string, [characters]", "The string without trailing spaces (or the given characters).", "string"),
        F("CONCAT", "value1, value2, [...]", "Joins values as text; NULL counts as empty.", "string"),
        F("CONCAT_WS", "separator, value1, value2, [...]", "Joins values with a separator, skipping NULLs.", "string"),
        F("REPLICATE", "string, count", "The string repeated count times.", "string"),
        F("REVERSE", "string", "The string backwards.", "string"),
        F("SPACE", "count", "A string of count spaces.", "string"),
        F("FORMAT", "value, format, [culture]", "A number or date as text in a .NET format such as 'yyyy-MM-dd' or 'N2'.", "string"),
        F("QUOTENAME", "string, [quote_char]", "The name in brackets, safe to use in dynamic SQL.", "string"),
        F("TRANSLATE", "string, characters, translations", "Replaces each character of characters with the one at the same place in translations.", "string"),
        F("STRING_ESCAPE", "text, type", "Escapes special characters; type is 'json'.", "string"),
        F("STR", "number, [length], [decimals]", "A number as right-aligned text.", "string"),
        F("ASCII", "character", "The ASCII code of the first character.", "string"),
        F("CHAR", "code", "The character for an ASCII code: CHAR(13) + CHAR(10) is a new line.", "string"),
        F("UNICODE", "character", "The Unicode code point of the first character.", "string"),
        F("NCHAR", "code", "The Unicode character for a code point.", "string"),
        F("SOUNDEX", "string", "A four-character code for how the string sounds.", "string"),
        F("DIFFERENCE", "string1, string2", "How alike two strings sound, 0 to 4.", "string"),

        // Numbers
        F("ABS", "number", "The number without its sign.", "math"),
        F("CEILING", "number", "The smallest integer not below the number.", "math"),
        F("FLOOR", "number", "The largest integer not above the number.", "math"),
        F("ROUND", "number, length, [truncate]", "Rounded to length decimals; a non-zero third argument truncates instead.", "math"),
        F("POWER", "number, exponent", "The number raised to the exponent.", "math"),
        F("SQRT", "number", "The square root.", "math"),
        F("SQUARE", "number", "The number times itself.", "math"),
        F("EXP", "number", "e raised to the number.", "math"),
        F("LOG", "number, [base]", "The natural logarithm, or the logarithm in base.", "math"),
        F("LOG10", "number", "The base-10 logarithm.", "math"),
        F("SIGN", "number", "-1, 0 or 1.", "math"),
        F("PI", "", "The constant pi.", "math"),
        F("RAND", "[seed]", "A random float from 0 to 1; the same for every row of a query.", "math"),
        F("GREATEST", "value1, value2, [...]", "The largest of the values (SQL Server 2022).", "math"),
        F("LEAST", "value1, value2, [...]", "The smallest of the values (SQL Server 2022).", "math"),

        // Conversion
        F("CAST", "expression AS data_type", "Converts a value to a type: CAST(x AS INT).", "conversion"),
        F("TRY_CAST", "expression AS data_type", "CAST that returns NULL instead of failing.", "conversion"),
        F("CONVERT", "data_type, expression, [style]", "Converts a value to a type; style picks a date or number format (120 = yyyy-mm-dd hh:mi:ss).", "conversion"),
        F("TRY_CONVERT", "data_type, expression, [style]", "CONVERT that returns NULL instead of failing.", "conversion"),
        F("PARSE", "string AS data_type", "Reads text as a date or number in a culture: PARSE('1,5' AS DECIMAL(9,2) USING 'de-DE').", "conversion"),
        F("TRY_PARSE", "string AS data_type", "PARSE that returns NULL instead of failing.", "conversion"),
        F("ISNUMERIC", "expression", "1 when the text can convert to some number type.", "conversion"),

        // NULL and choices
        F("ISNULL", "check_expression, replacement", "The replacement when the first value is NULL; typed as the first value.", "logical"),
        F("COALESCE", "value1, value2, [...]", "The first value that is not NULL.", "logical"),
        F("NULLIF", "value1, value2", "NULL when the two values are equal, else the first.", "logical"),
        F("IIF", "condition, true_value, false_value", "One of two values depending on a condition.", "logical"),
        F("CHOOSE", "index, value1, value2, [...]", "The value at a 1-based position.", "logical"),

        // Aggregates
        F("COUNT", "expression", "How many non-NULL values; COUNT(*) counts every row, COUNT(DISTINCT x) each value once.", "aggregate"),
        F("COUNT_BIG", "expression", "COUNT as bigint.", "aggregate"),
        F("SUM", "expression", "The total of the values; SUM(DISTINCT x) adds each value once.", "aggregate"),
        F("AVG", "expression", "The average; an integer column gives an integer average.", "aggregate"),
        F("MIN", "expression", "The smallest value.", "aggregate"),
        F("MAX", "expression", "The largest value.", "aggregate"),
        F("STRING_AGG", "expression, separator", "Joins the values of a group into one string; add WITHIN GROUP (ORDER BY ...) to order them.", "aggregate"),
        F("APPROX_COUNT_DISTINCT", "expression", "A fast, close estimate of the distinct values.", "aggregate"),
        F("STDEV", "expression", "The standard deviation of a sample.", "aggregate"),
        F("VAR", "expression", "The variance of a sample.", "aggregate"),
        F("GROUPING", "column", "1 when the row is a ROLLUP or CUBE subtotal for the column.", "aggregate"),

        // Window functions
        F("ROW_NUMBER", "", "The row's position within its partition, from 1.", "window", "ORDER BY "),
        F("RANK", "", "The rank within the partition; ties share a rank and leave gaps.", "window", "ORDER BY "),
        F("DENSE_RANK", "", "The rank within the partition; ties share a rank without gaps.", "window", "ORDER BY "),
        F("NTILE", "groups", "Which of n equal groups the row falls in.", "window", "ORDER BY "),
        F("LAG", "expression, [offset], [default]", "A value from an earlier row of the partition.", "window", "ORDER BY "),
        F("LEAD", "expression, [offset], [default]", "A value from a later row of the partition.", "window", "ORDER BY "),
        F("FIRST_VALUE", "expression", "The value of the first row of the window frame.", "window", "ORDER BY "),
        F("LAST_VALUE", "expression", "The value of the last row of the window frame.", "window", "ORDER BY "),

        // JSON
        F("JSON_VALUE", "json, path", "A scalar from a JSON text: JSON_VALUE(doc, '$.customer.name').", "json"),
        F("JSON_QUERY", "json, [path]", "An object or array from a JSON text.", "json"),
        F("JSON_MODIFY", "json, path, new_value", "The JSON text with one value changed.", "json"),
        F("ISJSON", "expression", "1 when the text is valid JSON.", "json"),

        // System and metadata
        F("NEWID", "", "A new random uniqueidentifier.", "system"),
        F("SCOPE_IDENTITY", "", "The identity value last inserted in this scope.", "system"),
        F("IDENT_CURRENT", "table_name", "The last identity value of a table, from any session.", "system"),
        F("ERROR_MESSAGE", "", "The message of the error that sent control to CATCH.", "system"),
        F("ERROR_NUMBER", "", "The number of the error caught in CATCH.", "system"),
        F("ERROR_LINE", "", "The line of the error caught in CATCH.", "system"),
        F("ERROR_PROCEDURE", "", "The procedure of the error caught in CATCH.", "system"),
        F("ERROR_SEVERITY", "", "The severity of the error caught in CATCH.", "system"),
        F("ERROR_STATE", "", "The state of the error caught in CATCH.", "system"),
        F("XACT_STATE", "", "1 in a committable transaction, -1 in a doomed one, 0 outside.", "system"),
        F("HOST_NAME", "", "The client computer's name.", "system"),
        F("APP_NAME", "", "The connection's application name.", "system"),
        F("SUSER_SNAME", "[sid]", "The login name.", "system"),
        F("USER_NAME", "[user_id]", "The database user name.", "system"),
        Bare("SYSTEM_USER", "The login name of the session.", "system"),
        Bare("CURRENT_USER", "The database user of the session.", "system"),
        F("DB_NAME", "[database_id]", "The database name; the current one without an argument.", "metadata"),
        F("DB_ID", "[database_name]", "The database id.", "metadata"),
        F("OBJECT_ID", "object_name, [object_type]", "The object's id, or NULL: OBJECT_ID('tempdb..#T') checks a temp table.", "metadata"),
        F("OBJECT_NAME", "object_id, [database_id]", "The object's name.", "metadata"),
        F("OBJECT_SCHEMA_NAME", "object_id, [database_id]", "The schema of an object.", "metadata"),
        F("SCHEMA_NAME", "[schema_id]", "The schema name.", "metadata"),
        F("COL_NAME", "table_id, column_id", "A column's name.", "metadata"),
        F("COLUMNPROPERTY", "id, column, property", "A property of a column, such as 'IsIdentity'.", "metadata"),
        F("OBJECTPROPERTY", "id, property", "A property of an object, such as 'IsUserTable'.", "metadata"),
        F("SERVERPROPERTY", "property", "A server property, such as 'ProductVersion' or 'Edition'.", "metadata"),
        F("DATABASEPROPERTYEX", "database, property", "A database property, such as 'Recovery' or 'Status'.", "metadata"),
        F("TYPE_NAME", "type_id", "The name of a data type.", "metadata"),
        F("CHECKSUM", "expression, [...]", "A hash of the values, for change detection and hash indexes.", "system"),
        F("HASHBYTES", "algorithm, input", "A hash such as 'SHA2_256' of the input, as varbinary.", "system"),
        F("COMPRESS", "expression", "The value GZIP-compressed, as varbinary(max).", "system"),
        F("DECOMPRESS", "expression", "A COMPRESS result back as varbinary(max).", "system"),
        F("SESSION_CONTEXT", "key", "A value stored with sp_set_session_context.", "system"),
    };

    private static readonly Dictionary<string, SqlFunction> ByName = All.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);

    public static SqlFunction? Find(string name) => ByName.TryGetValue(name, out var f) ? f : null;

    /// <summary>The @@ system values most often used in scripts.</summary>
    public static IReadOnlyList<(string Name, string Description)> GlobalVariables { get; } = new[]
    {
        ("@@ROWCOUNT", "Rows affected by the last statement."),
        ("@@TRANCOUNT", "How many transactions are open in this session."),
        ("@@ERROR", "The error number of the last statement, 0 when it succeeded."),
        ("@@IDENTITY", "The last identity value inserted in this session, in any scope; SCOPE_IDENTITY() is usually safer."),
        ("@@SPID", "This session's id."),
        ("@@SERVERNAME", "The server's name."),
        ("@@SERVICENAME", "The SQL Server instance's service name."),
        ("@@VERSION", "The server's version, edition and OS."),
        ("@@FETCH_STATUS", "0 when the last cursor FETCH returned a row."),
        ("@@DATEFIRST", "The first day of the week (SET DATEFIRST)."),
        ("@@LANGUAGE", "The session's language."),
        ("@@NESTLEVEL", "The nesting level of the running procedure."),
        ("@@PROCID", "The object id of the running module."),
        ("@@LOCK_TIMEOUT", "The session's lock timeout in milliseconds, -1 for none."),
        ("@@OPTIONS", "The session's SET options as a bit mask."),
    };

    /// <summary>The date parts DATEADD, DATEDIFF, DATEPART and the like take.</summary>
    public static IReadOnlyList<(string Name, string Description)> DateParts { get; } = new[]
    {
        ("DAY", "day of the month"), ("MONTH", "month"), ("YEAR", "year"), ("HOUR", "hour"), ("MINUTE", "minute"),
        ("SECOND", "second"), ("WEEK", "week of the year"), ("WEEKDAY", "day of the week, 1 = DATEFIRST"),
        ("QUARTER", "quarter"), ("DAYOFYEAR", "day of the year"), ("ISO_WEEK", "ISO 8601 week"),
        ("MILLISECOND", "millisecond"), ("MICROSECOND", "microsecond"), ("NANOSECOND", "nanosecond"),
    };

    /// <summary>The types offered after CAST(x AS, CONVERT(, DECLARE @x and in a table's column list.</summary>
    public static IReadOnlyList<(string Body, string Description)> DataTypes { get; } = new[]
    {
        ("INT", "whole number, 4 bytes"), ("BIGINT", "whole number, 8 bytes"), ("SMALLINT", "whole number, 2 bytes"),
        ("TINYINT", "0 to 255"), ("BIT", "0, 1 or NULL"), ("DECIMAL(18, 2)", "exact decimal; precision, scale"),
        ("NUMERIC(18, 2)", "exact decimal; precision, scale"), ("MONEY", "currency, 4 decimals"), ("FLOAT", "approximate number"),
        ("DATE", "date only"), ("TIME", "time of day"), ("DATETIME", "date and time, 3 ms steps"),
        ("DATETIME2", "date and time, 100 ns steps"), ("DATETIMEOFFSET", "date and time with offset"),
        ("SMALLDATETIME", "date and time to the minute"),
        ("NVARCHAR($cursor$)", "Unicode text up to n characters"), ("NVARCHAR(MAX)", "Unicode text up to 2 GB"),
        ("VARCHAR($cursor$)", "text in the column's code page"), ("VARCHAR(MAX)", "text up to 2 GB"),
        ("NCHAR($cursor$)", "fixed-length Unicode text"), ("CHAR($cursor$)", "fixed-length text"),
        ("UNIQUEIDENTIFIER", "GUID"), ("VARBINARY(MAX)", "binary data"), ("XML", "XML document"), ("SQL_VARIANT", "any base type"),
    };
}
