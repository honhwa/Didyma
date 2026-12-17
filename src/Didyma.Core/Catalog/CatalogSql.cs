namespace Didyma.Core.Catalog;

/// <summary>
/// The per-database catalog batch. Six result sets, read in this order by
/// <see cref="CatalogLoader.LoadDatabaseAsync"/>: objects, columns, primary keys, foreign keys, parameters,
/// and the sensitivity classifications where the server has them.
/// </summary>
public static class CatalogSql
{
    public static string ForDatabase(string database)
    {
        var db = SqlTypeFormatter.QuoteName(database);
        // Descriptions are joined in rather than read as rows of their own: on 3,000 tables with every
        // column described that costs about 20 ms, a separate result set about 70.
        var description = $"CONVERT(nvarchar({CatalogText.MaxDescription + 1}), ep.value)";
        // Classifications (SQL Server 2019 and later, Azure SQL) are read through EXEC so an older server never
        // compiles them; a login without the permission gets no rows or an error the CATCH swallows.
        // shortcut: the view checks every column of the database, classified or not (about 2 µs a column);
        // read it on a second connection beside this batch if that ever shows on very large databases.
        return $@"
SELECT s.name, o.name, o.type, o.object_id,
       (SELECT SUM(p.rows) FROM {db}.sys.partitions AS p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)),
       dp.name, {description}
FROM {db}.sys.objects AS o
JOIN {db}.sys.schemas AS s ON s.schema_id = o.schema_id
LEFT JOIN {db}.sys.database_principals AS dp ON dp.principal_id = COALESCE(o.principal_id, s.principal_id)
LEFT JOIN {db}.sys.extended_properties AS ep ON ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description'
WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','SN','P','FN','IF','TF');

SELECT c.object_id, c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity,
       CASE WHEN c.is_computed = 1 OR t.name IN ('timestamp', 'rowversion')
              OR ISNULL(COLUMNPROPERTY(c.object_id, c.name, 'GeneratedAlwaysType'), 0) <> 0 THEN 0 ELSE 1 END,
       c.column_id, {description}
FROM {db}.sys.columns AS c
JOIN {db}.sys.types AS t ON t.user_type_id = c.user_type_id
JOIN {db}.sys.objects AS o ON o.object_id = c.object_id
LEFT JOIN {db}.sys.extended_properties AS ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = N'MS_Description'
WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','IF','TF')
ORDER BY c.object_id, c.column_id;

SELECT ic.object_id, c.name
FROM {db}.sys.indexes AS i
JOIN {db}.sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN {db}.sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.is_primary_key = 1;

SELECT fk.object_id, fk.parent_object_id, fk.referenced_object_id, pc.name, rc.name
FROM {db}.sys.foreign_keys AS fk
JOIN {db}.sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
JOIN {db}.sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
JOIN {db}.sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
ORDER BY fk.object_id, fkc.constraint_column_id;

SELECT p.object_id, p.name, t.name, p.max_length, p.precision, p.scale, p.is_output, {description}
FROM {db}.sys.parameters AS p
JOIN {db}.sys.types AS t ON t.user_type_id = p.user_type_id
JOIN {db}.sys.objects AS o ON o.object_id = p.object_id
LEFT JOIN {db}.sys.extended_properties AS ep ON ep.class = 2 AND ep.major_id = p.object_id AND ep.minor_id = p.parameter_id AND ep.name = N'MS_Description'
WHERE o.is_ms_shipped = 0 AND o.type IN ('P','FN','IF','TF') AND p.parameter_id > 0
ORDER BY p.object_id, p.parameter_id;

BEGIN TRY
    IF OBJECT_ID(N'{Literal(db)}.sys.sensitivity_classifications') IS NOT NULL
        EXEC(N'SELECT sc.major_id, sc.minor_id, sc.[label], sc.information_type, sc.[rank]
FROM {Literal(db)}.sys.sensitivity_classifications AS sc WHERE sc.class = 1;');
END TRY
BEGIN CATCH
END CATCH;";
    }

    /// <summary>One table's or view's indexes: the indexes, then their key and included columns in order.</summary>
    public static string IndexesFor(string database)
    {
        var db = SqlTypeFormatter.QuoteName(database);
        return $@"
DECLARE @id int = OBJECT_ID(@name);
SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.filter_definition
FROM {db}.sys.indexes AS i
WHERE i.object_id = @id AND i.index_id > 0 AND i.is_hypothetical = 0
ORDER BY i.index_id;

SELECT ic.index_id, c.name, ic.is_descending_key, ic.is_included_column
FROM {db}.sys.index_columns AS ic
JOIN {db}.sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE ic.object_id = @id AND (ic.key_ordinal > 0 OR ic.is_included_column = 1)
ORDER BY ic.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;";
    }

    private static string Literal(string text) => text.Replace("'", "''");
}
