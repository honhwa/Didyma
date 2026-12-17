namespace Didyma.Core.Catalog;

/// <summary>
/// The per-database catalog batch. Five result sets, read in this order by
/// <see cref="CatalogLoader.LoadDatabaseAsync"/>: objects, columns, primary keys, foreign keys, parameters.
/// </summary>
public static class CatalogSql
{
    public static string ForDatabase(string database)
    {
        var db = SqlTypeFormatter.QuoteName(database);
        return $@"
SELECT s.name, o.name, o.type, o.object_id,
       (SELECT SUM(p.rows) FROM {db}.sys.partitions AS p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1))
FROM {db}.sys.objects AS o
JOIN {db}.sys.schemas AS s ON s.schema_id = o.schema_id
WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','SN','P','FN','IF','TF');

SELECT c.object_id, c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity,
       CASE WHEN c.is_computed = 1 OR t.name IN ('timestamp', 'rowversion')
              OR ISNULL(COLUMNPROPERTY(c.object_id, c.name, 'GeneratedAlwaysType'), 0) <> 0 THEN 0 ELSE 1 END
FROM {db}.sys.columns AS c
JOIN {db}.sys.types AS t ON t.user_type_id = c.user_type_id
JOIN {db}.sys.objects AS o ON o.object_id = c.object_id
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

SELECT p.object_id, p.name, t.name, p.max_length, p.precision, p.scale, p.is_output
FROM {db}.sys.parameters AS p
JOIN {db}.sys.types AS t ON t.user_type_id = p.user_type_id
JOIN {db}.sys.objects AS o ON o.object_id = p.object_id
WHERE o.is_ms_shipped = 0 AND o.type IN ('P','FN','IF','TF') AND p.parameter_id > 0
ORDER BY p.object_id, p.parameter_id;";
    }
}
