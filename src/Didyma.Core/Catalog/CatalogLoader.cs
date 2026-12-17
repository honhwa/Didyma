using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Didyma.Core.Catalog;

/// <summary>
/// Reads the catalog through any open <see cref="DbConnection"/>. Every database is read with
/// three-part names from the connection it is given, so one connection serves the whole server.
/// </summary>
public static class CatalogLoader
{
    private const int MetadataTimeoutSeconds = 60;
    private const int LinkedTimeoutSeconds = 15;

    public static Task<IReadOnlyList<string>> LoadDatabaseNamesAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ReadStringsAsync(connection,
            "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name;",
            MetadataTimeoutSeconds, null, cancellationToken);

    public static Task<IReadOnlyList<string>> LoadLinkedServersAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ReadStringsAsync(connection,
            "SELECT name FROM sys.servers WHERE is_linked = 1 ORDER BY name;",
            MetadataTimeoutSeconds, null, cancellationToken);

    /// <summary>sp_catalogs works through any provider, not only a SQL Server on the far end.</summary>
    public static Task<IReadOnlyList<string>> LoadLinkedDatabaseNamesAsync(DbConnection connection, string linkedServer, CancellationToken cancellationToken) =>
        ReadStringsAsync(connection, "EXEC sp_catalogs @server_name = @server;", LinkedTimeoutSeconds,
            new Dictionary<string, object> { ["@server"] = linkedServer }, cancellationToken);

    public static async Task<DatabaseCatalog> LoadLinkedDatabaseAsync(DbConnection connection, string linkedServer, string database, CancellationToken cancellationToken)
    {
        using var command = Command(connection, "EXEC sp_tables_ex @table_server = @server, @table_catalog = @catalog;", LinkedTimeoutSeconds,
            new Dictionary<string, object> { ["@server"] = linkedServer, ["@catalog"] = database });
        var objects = new List<DbObject>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var type = reader["TABLE_TYPE"] as string;
                var kind = type == "TABLE" ? ObjectKind.Table : type == "VIEW" ? ObjectKind.View : (ObjectKind?)null;
                if (kind is null) continue;
                objects.Add(new DbObject(reader["TABLE_SCHEM"] as string ?? "", (string)reader["TABLE_NAME"], kind.Value, Array.Empty<ColumnInfo>()));
            }
        }

        return new DatabaseCatalog(database, objects, Array.Empty<ForeignKey>());
    }

    public static async Task<IReadOnlyList<ColumnInfo>> LoadLinkedColumnsAsync(DbConnection connection, string linkedServer, string database, string schema, string table, CancellationToken cancellationToken)
    {
        using var command = Command(connection,
            "EXEC sp_columns_ex @table_server = @server, @table_name = @table, @table_schema = @schema, @table_catalog = @catalog;",
            LinkedTimeoutSeconds,
            new Dictionary<string, object> { ["@server"] = linkedServer, ["@table"] = table, ["@schema"] = schema, ["@catalog"] = database });
        var columns = new List<ColumnInfo>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var typeName = (reader["TYPE_NAME"] as string ?? "").ToUpperInvariant();
            var size = reader["COLUMN_SIZE"] is DBNull ? (int?)null : Convert.ToInt32(reader["COLUMN_SIZE"]);
            var type = size is > 0 && (typeName.Contains("CHAR") || typeName.Contains("BINARY")) ? $"{typeName}({size})" : typeName;
            columns.Add(new ColumnInfo((string)reader["COLUMN_NAME"], type, Convert.ToInt32(reader["NULLABLE"]) != 0, false, false));
        }

        return columns;
    }

    public static async Task<DatabaseCatalog> LoadDatabaseAsync(DbConnection connection, string database, CancellationToken cancellationToken)
    {
        using var command = Command(connection, CatalogSql.ForDatabase(database), MetadataTimeoutSeconds, null);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var headers = new Dictionary<int, (string Schema, string Name, ObjectKind Kind, long? Rows, string? Owner, string? Description)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var kind = KindOf(reader.GetString(2).Trim());
            if (kind is not null)
            {
                // Interned: a database has a handful of owners and tens of thousands of objects.
                var owner = reader.IsDBNull(5) ? null : string.Intern(reader.GetString(5));
                headers[reader.GetInt32(3)] = (reader.GetString(0), reader.GetString(1), kind.Value, reader.IsDBNull(4) ? (long?)null : Convert.ToInt64(reader.GetValue(4)),
                    owner, DescriptionAt(reader, 6));
            }
        }

        var columns = new Dictionary<int, List<(string Name, string Type, bool Nullable, bool Identity, bool Insertable, int Id, string? Description)>>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var objectId = reader.GetInt32(0);
            if (!columns.TryGetValue(objectId, out var list)) columns[objectId] = list = new();
            var type = SqlTypeFormatter.Format(reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5));
            list.Add((reader.GetString(1), type, SqlTypeFormatter.IsTrue(reader.GetValue(6)), SqlTypeFormatter.IsTrue(reader.GetValue(7)), SqlTypeFormatter.IsTrue(reader.GetValue(8)),
                reader.GetInt32(9), DescriptionAt(reader, 10)));
        }

        var primaryKeys = new HashSet<(int, string)>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            primaryKeys.Add((reader.GetInt32(0), reader.GetString(1).ToUpperInvariant()));
        }

        var fkRows = new List<(int Id, int From, int To, string FromColumn, string ToColumn)>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            fkRows.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4)));
        }

        // Older servers or a result set the batch did not reach: routines simply show no parameters.
        var parameters = new Dictionary<int, List<ParameterInfo>>();
        var classifications = new Dictionary<(int, int), Classification>();
        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var objectId = reader.GetInt32(0);
                if (!parameters.TryGetValue(objectId, out var list)) parameters[objectId] = list = new();
                var type = SqlTypeFormatter.Format(reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5));
                list.Add(new ParameterInfo(reader.GetString(1), type, SqlTypeFormatter.IsTrue(reader.GetValue(6)), DescriptionAt(reader, 7)));
            }

            // Only where the server has sensitivity classifications and the login may see them.
            if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    classifications[(reader.GetInt32(0), reader.GetInt32(1))] =
                        new Classification(StringAt(reader, 2), StringAt(reader, 3), reader.IsDBNull(4) ? null : reader.GetInt32(4));
                }
            }
        }

        var objects = headers.Select(h => new DbObject(h.Value.Schema, h.Value.Name, h.Value.Kind,
                columns.TryGetValue(h.Key, out var list)
                    ? list.Select(c => new ColumnInfo(c.Name, c.Type, c.Nullable, c.Identity, primaryKeys.Contains((h.Key, c.Name.ToUpperInvariant())), c.Insertable,
                        c.Description, classifications.TryGetValue((h.Key, c.Id), out var classification) ? classification : null)).ToList()
                    : (IReadOnlyList<ColumnInfo>)Array.Empty<ColumnInfo>(),
                h.Value.Rows,
                h.Value.Kind is ObjectKind.Procedure or ObjectKind.ScalarFunction or ObjectKind.TableFunction
                    ? parameters.TryGetValue(h.Key, out var routine) ? routine : Array.Empty<ParameterInfo>()
                    : null,
                h.Value.Owner, h.Value.Description))
            .ToList();

        var foreignKeys = fkRows
            .GroupBy(r => r.Id)
            .Where(g => headers.ContainsKey(g.First().From) && headers.ContainsKey(g.First().To))
            .Select(g =>
            {
                var from = headers[g.First().From];
                var to = headers[g.First().To];
                return new ForeignKey(from.Schema, from.Name, to.Schema, to.Name, g.Select(r => new KeyColumnPair(r.FromColumn, r.ToColumn)).ToList());
            })
            .ToList();

        return new DatabaseCatalog(database, objects, foreignKeys);
    }

    /// <summary>
    /// A table's or view's indexes, primary key first. Read per table as it is shown: reading every
    /// index of a database at once would add about half to its catalog's read.
    /// </summary>
    public static async Task<IReadOnlyList<IndexInfo>> LoadIndexesAsync(DbConnection connection, string database, string schema, string name, CancellationToken cancellationToken)
    {
        var qualified = string.Join(".", new[] { database, schema, name }.Select(SqlTypeFormatter.QuoteName));
        using var command = Command(connection, CatalogSql.IndexesFor(database), MetadataTimeoutSeconds, new Dictionary<string, object> { ["@name"] = qualified });
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var indexes = new List<(int Id, string Name, string Type, bool Unique, bool PrimaryKey, string? Filter)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            indexes.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4), StringAt(reader, 5)));
        }

        var keys = indexes.ToDictionary(i => i.Id, _ => new List<IndexColumn>());
        var included = indexes.ToDictionary(i => i.Id, _ => new List<string>());
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt32(0);
            if (!keys.ContainsKey(id)) continue;
            if (reader.GetBoolean(3)) included[id].Add(reader.GetString(1));
            else keys[id].Add(new IndexColumn(reader.GetString(1), reader.GetBoolean(2)));
        }

        return indexes
            .OrderByDescending(i => i.PrimaryKey)
            .Select(i => new IndexInfo(i.Name, i.Type, i.Unique, i.PrimaryKey, keys[i.Id], included[i.Id], i.Filter))
            .ToList();
    }

    private static string? StringAt(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string? DescriptionAt(DbDataReader reader, int ordinal) => CatalogText.Description(StringAt(reader, ordinal));

    private static ObjectKind? KindOf(string type) => type switch
    {
        "U" => ObjectKind.Table,
        "V" => ObjectKind.View,
        "SN" => ObjectKind.Synonym,
        "P" => ObjectKind.Procedure,
        "FN" => ObjectKind.ScalarFunction,
        "IF" or "TF" => ObjectKind.TableFunction,
        _ => null,
    };

    private static async Task<IReadOnlyList<string>> ReadStringsAsync(DbConnection connection, string sql, int timeout, Dictionary<string, object>? parameters, CancellationToken cancellationToken)
    {
        using var command = Command(connection, sql, timeout, parameters);
        var names = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0)) names.Add(reader.GetString(0));
        }

        return names;
    }

    private static DbCommand Command(DbConnection connection, string sql, int timeout, Dictionary<string, object>? parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        if (parameters is not null)
        {
            foreach (var pair in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = pair.Key;
                parameter.Value = pair.Value;
                command.Parameters.Add(parameter);
            }
        }

        return command;
    }
}
