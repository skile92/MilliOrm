using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;

namespace MilliOrm;

internal sealed class Database : IDatabase
{
    // PostgreSQL allows at most 65535 parameters per statement.
    private const int MaxParameters = ushort.MaxValue;

    private readonly string _conString;
    private readonly bool _pluralize;

    public Database(string conString, bool pluralizeTableNames = false)
    {
        _conString = conString;
        _pluralize = pluralizeTableNames;
    }

    public async Task<List<T>> GetAsync<T>(Expression<Func<T, bool>> where = null, int? top = null, 
        Expression<Func<T, object>> orderBy = null, bool ascending = true, int? skip = null) where T : new()
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var query = $"SELECT * FROM \"{tableName}\"";

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand())
        {
            cmd.Connection = conn;

            if (where != null)
            {
                var whereClause = SqlExpressionConverter.ToSqlWhere(where, cmd.Parameters);
                query += $" WHERE {whereClause}";
            }

            if (orderBy != null)
            {
                var columnName = SqlHelper.GetColumnName(orderBy);
                query += $" ORDER BY \"{columnName}\" {(ascending ? "ASC" : "DESC")}";
            }

            if (top != null)
            {
                query += $" LIMIT {top}";
            }

            if (skip != null)
            {
                query += $" OFFSET {skip}";
            }

            cmd.CommandText = query;

            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                return await RowMapper.ReadAllAsync<T>(reader);
            }
        }
    }

    public async Task<T> GetFirstAsync<T>(Expression<Func<T, bool>> where = null) where T : new()
    {
        var items = await GetAsync(where, top: 1);

        return items.FirstOrDefault();
    }

    public async Task<int> DeleteAsync<T>(Expression<Func<T, bool>> where = null)
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var query = $"DELETE FROM \"{tableName}\"";

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand())
        {
            cmd.Connection = conn;

            if (where != null)
            {
                var whereClause = SqlExpressionConverter.ToSqlWhere(where, cmd.Parameters);
                query += $" WHERE {whereClause}";
            }

            cmd.CommandText = query;

            await conn.OpenAsync();

            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task AddAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var props = SqlHelper.GetProperties<T>()
            .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToArray();

        var columnNames = string.Join(", ", props.Select(p => $"\"{p.Name}\""));

        var rowsPerCommand = Math.Max(1, MaxParameters / Math.Max(1, props.Length));

        // A batch runs as one transaction, so either all rows are added or none.
        using (var conn = new NpgsqlConnection(_conString))
        using (var batch = new NpgsqlBatch(conn))
        {
            foreach (var chunk in items.Chunk(rowsPerCommand))
            {
                var cmd = new NpgsqlBatchCommand();
                var rows = new List<string>();

                foreach (var item in chunk)
                {
                    var values = props.Select(p => SqlHelper.AddParameter(cmd.Parameters, p.GetValue(item)));
                    rows.Add("(" + string.Join(", ", values) + ")");
                }

                cmd.CommandText = $"INSERT INTO \"{tableName}\" ({columnNames}) VALUES {string.Join(", ", rows)}";
                batch.BatchCommands.Add(cmd);
            }

            await conn.OpenAsync();
            await batch.ExecuteNonQueryAsync();
        }
    }

    public async Task<long?> AddAsync<T>(T item)
    {
        if (item == null)
            return null;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var props = SqlHelper.GetProperties<T>()
                             .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
                             .ToArray();

        var columnNames = string.Join(", ", props.Select(p => $"\"{p.Name}\""));

        var aiProp = SqlHelper.GetProperties<T>()
                               .FirstOrDefault(p => Attribute.IsDefined(p, typeof(AutoIncrement)));
        var returningClause = aiProp != null ? $"RETURNING \"{aiProp.Name}\"" : "";

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand())
        {
            var values = string.Join(", ", props.Select(p => SqlHelper.AddParameter(cmd.Parameters, p.GetValue(item))));

            cmd.Connection = conn;
            cmd.CommandText = $"INSERT INTO \"{tableName}\" ({columnNames}) VALUES ({values}) {returningClause};";

            await conn.OpenAsync();
            var id = await cmd.ExecuteScalarAsync();

            // There is no number to return without an identity column, or when the key is of another type, e.g. uuid.
            return id is long or int or short or decimal ? Convert.ToInt64(id) : null;
        }
    }

    public async Task UpdateAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var props = SqlHelper.GetProperties<T>()
            .Where(p => p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToList();

        var pkProps = SqlHelper.GetProperties<T>()
            .Where(p => Attribute.IsDefined(p, typeof(PrimaryKey)))
            .ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [DatabasePrimaryKey] properties.");

        // A batch runs as one transaction, so either all rows are updated or none.
        using (var conn = new NpgsqlConnection(_conString))
        using (var batch = new NpgsqlBatch(conn))
        {
            foreach (var item in items)
            {
                var cmd = new NpgsqlBatchCommand();
                cmd.CommandText = BuildUpdate(tableName, item, props, pkProps, cmd.Parameters);
                batch.BatchCommands.Add(cmd);
            }

            await conn.OpenAsync();
            await batch.ExecuteNonQueryAsync();
        }
    }

    public async Task UpdateAsync<T>(T item)
    {
        if (item == null)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var props = SqlHelper.GetProperties<T>()
            .Where(p => p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToList();

        var pkProps = SqlHelper.GetProperties<T>()
            .Where(p => Attribute.IsDefined(p, typeof(PrimaryKey)))
            .ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [DatabasePrimaryKey] properties.");

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand())
        {
            cmd.Connection = conn;
            cmd.CommandText = BuildUpdate(tableName, item, props, pkProps, cmd.Parameters);

            await conn.OpenAsync();
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task<int> UpdateAsync<T>(Expression<Func<T, object>> column, object value, Expression<Func<T, bool>> where = null)
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var columnName = SqlHelper.GetColumnName(column);

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand())
        {
            var query = $"UPDATE \"{tableName}\" SET \"{columnName}\" = {SqlHelper.AddParameter(cmd.Parameters, value)}";

            if (where != null)
            {
                var whereClause = SqlExpressionConverter.ToSqlWhere(where, cmd.Parameters);
                query += $" WHERE {whereClause}";
            }

            cmd.Connection = conn;
            cmd.CommandText = query;

            await conn.OpenAsync();
            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task<int> ExecuteRawCommandAsync(string sql, object parameters = null)
    {
        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd.Parameters, parameters);

            await conn.OpenAsync();
            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task<List<T>> ExecuteRawQueryAsync<T>(string sql, object parameters = null) where T : new()
    {
        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd.Parameters, parameters);

            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                return await RowMapper.ReadAllAsync<T>(reader);
            }
        }
    }

    public async Task<List<T>> ExecuteRawQueryScalarAsync<T>(string sql, object parameters = null)
    {
        var results = new List<T>();

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd.Parameters, parameters);

            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    object value = reader[0];

                    if (value == DBNull.Value)
                        results.Add(default!);
                    else
                        results.Add((T)SqlHelper.ConvertToPropertyType(value, typeof(T)));
                }
            }
        }

        return results;
    }

    public async Task BulkAddAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var props = SqlHelper.GetProperties<T>()
            .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToArray();

        using (var conn = new NpgsqlConnection(_conString))
        {
            await conn.OpenAsync();

            await CopyAsync(conn, tableName, props, items);
        }
    }

    public async Task BulkUpdateAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var allProps = SqlHelper.GetProperties<T>().Where(p => p.CanRead).ToList();
        var props = allProps.Where(p => !Attribute.IsDefined(p, typeof(AutoIncrement))).ToList();
        var pkProps = allProps.Where(p => Attribute.IsDefined(p, typeof(PrimaryKey))).ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [PrimaryKey] properties.");

        using (var conn = new NpgsqlConnection(_conString))
        {
            await conn.OpenAsync();

            // The name is unique because the connection, and any temp table on it, is reused within a TransactionScope.
            var tempTableName = $"milliorm_{Guid.NewGuid():N}";
            var columnList = string.Join(", ", allProps.Select(p => $"\"{p.Name}\""));

            // Copying the column types from the target table keeps values exact, e.g. the scale of decimals.
            var createTempSql = $"CREATE TEMP TABLE \"{tempTableName}\" AS SELECT {columnList} FROM \"{tableName}\" WITH NO DATA;";

            using (var cmd = new NpgsqlCommand(createTempSql, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            await CopyAsync(conn, tempTableName, allProps, items);

            var setClauses = props.Where(p => !pkProps.Contains(p))
                .Select(p => $"\"{p.Name}\" = s.\"{p.Name}\"");

            var joinClauses = pkProps.Select(p => $"t.\"{p.Name}\" = s.\"{p.Name}\"");

            var updateSql = $"UPDATE \"{tableName}\" AS t " +
                            $"SET {string.Join(", ", setClauses)} " +
                            $"FROM \"{tempTableName}\" AS s " +
                            $"WHERE {string.Join(" AND ", joinClauses)}; " +
                            $"DROP TABLE \"{tempTableName}\";";

            using (var cmd = new NpgsqlCommand(updateSql, conn))
            {
                cmd.CommandTimeout = 0;
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private static string BuildUpdate<T>(string tableName, T item, List<PropertyInfo> props, List<PropertyInfo> pkProps,
        NpgsqlParameterCollection parameters)
    {
        var setters = props
            .Where(p => !pkProps.Contains(p))
            .Select(p => $"\"{p.Name}\" = {SqlHelper.AddParameter(parameters, p.GetValue(item))}")
            .ToList();

        var filters = pkProps
            .Select(p => $"\"{p.Name}\" = {SqlHelper.AddParameter(parameters, p.GetValue(item))}")
            .ToList();

        return $"UPDATE \"{tableName}\" SET {string.Join(", ", setters)} WHERE {string.Join(" AND ", filters)}";
    }

    private static async Task CopyAsync<T>(NpgsqlConnection conn, string tableName, IReadOnlyList<PropertyInfo> props, List<T> items)
    {
        var columnList = string.Join(", ", props.Select(p => $"\"{p.Name}\""));
        var columnTypes = new List<string>();

        // Binary COPY requires the exact column types, so take them from the table instead of guessing from the property types.
        using (var cmd = new NpgsqlCommand($"SELECT {columnList} FROM \"{tableName}\" LIMIT 0", conn))
        using (var reader = await cmd.ExecuteReaderAsync())
        {
            for (var i = 0; i < reader.FieldCount; i++)
                columnTypes.Add(SqlHelper.GetCopyTypeName(reader.GetPostgresType(i)));
        }

        using (var writer = conn.BeginBinaryImport($"COPY \"{tableName}\" ({columnList}) FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var item in items)
            {
                writer.StartRow();

                for (var i = 0; i < props.Count; i++)
                {
                    var value = props[i].GetValue(item);

                    if (value == null)
                        writer.WriteNull();
                    else
                        writer.Write(SqlHelper.ToColumnValue(value, columnTypes[i]), columnTypes[i]);
                }
            }

            await writer.CompleteAsync();
        }
    }
}
