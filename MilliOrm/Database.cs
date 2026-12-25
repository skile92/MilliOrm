using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;

namespace MilliOrm;

internal sealed class Database : IDatabase
{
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

        var query = $"SELECT * FROM [{tableName}]";

        if (top != null && skip == null)
        {
            query = $"SELECT TOP {top} * FROM [{tableName}]";
        }

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand())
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
                query += $" ORDER BY [{columnName}] {(ascending ? "ASC" : "DESC")}";
            }

            if (skip != null)
            {
                if (orderBy == null)
                    query += " ORDER BY 1";

                query += $" OFFSET {skip} ROWS";
                query += $" FETCH NEXT {(top ?? int.MaxValue)} ROWS ONLY";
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

        var query = $"DELETE FROM [{tableName}]";

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand())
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

        var columnNames = string.Join(", ", props.Select(p => $"[{p.Name}]"));

        await ExecuteForEachAsync(items, (item, parameters) =>
        {
            var values = string.Join(", ", props.Select(p => SqlHelper.AddParameter(parameters, p.GetValue(item))));

            return $"INSERT INTO [{tableName}] ({columnNames}) VALUES ({values})";
        });
    }

    public async Task<long?> AddAsync<T>(T item)
    {
        if (item == null)
            return null;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var props = SqlHelper.GetProperties<T>()
                             .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
                             .ToArray();

        var columnNames = string.Join(", ", props.Select(p => $"[{p.Name}]"));

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand())
        {
            var values = string.Join(", ", props.Select(p => SqlHelper.AddParameter(cmd.Parameters, p.GetValue(item))));

            cmd.Connection = conn;
            cmd.CommandText = $"INSERT INTO [{tableName}] ({columnNames}) VALUES ({values}); SELECT SCOPE_IDENTITY();";

            await conn.OpenAsync();
            var id = await cmd.ExecuteScalarAsync();

            // SCOPE_IDENTITY is a decimal, or null when the table has no identity column.
            return id is decimal number ? (long)number : null;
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

        await ExecuteForEachAsync(items, (item, parameters) => BuildUpdate(tableName, item, props, pkProps, parameters));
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

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand())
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

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand())
        {
            var query = $"UPDATE [{tableName}] SET [{columnName}] = {SqlHelper.AddParameter(cmd.Parameters, value)}";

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
        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd, parameters);

            await conn.OpenAsync();
            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task<List<T>> ExecuteRawQueryAsync<T>(string sql, object parameters = null) where T : new()
    {
        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd, parameters);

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

        using (var conn = new SqlConnection(_conString))
        using (var cmd = new SqlCommand(sql, conn))
        {
            SqlHelper.AddNamedParameters(cmd, parameters);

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

        using (var conn = new SqlConnection(_conString))
        {
            await conn.OpenAsync();

            await BulkCopyAsync(conn, $"[{tableName}]", props, items, SqlBulkCopyOptions.Default);
        }
    }

    public async Task BulkUpdateAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var allProps = SqlHelper.GetProperties<T>()
            .Where(p => p.CanRead)
            .ToList();

        var props = allProps
            .Where(p => !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToList();

        var pkProps = allProps
            .Where(p => Attribute.IsDefined(p, typeof(PrimaryKey)))
            .ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [PrimaryKey] properties.");

        using (var conn = new SqlConnection(_conString))
        {
            await conn.OpenAsync();

            var tempTableName = "#TmpUpdate";

            // Copying the column types from the target table keeps values exact, e.g. the scale of decimals.
            var columnList = string.Join(", ", allProps.Select(p => $"[{p.Name}]"));
            var sqlCreate = $"SELECT TOP 0 {columnList} INTO {tempTableName} FROM [{tableName}];";

            using (var cmd = new SqlCommand(sqlCreate, conn))
                await cmd.ExecuteNonQueryAsync();

            // An identity column is copied as well. KeepIdentity stops it from replacing the IDs of the items with new ones.
            await BulkCopyAsync(conn, tempTableName, allProps, items, SqlBulkCopyOptions.KeepIdentity);

            var setters = props.Where(p => !pkProps.Contains(p))
                .Select(p => $"t.[{p.Name}] = s.[{p.Name}]");

            var joins = pkProps
                .Select(p => $"t.[{p.Name}] = s.[{p.Name}]");

            var updateSql = $"UPDATE t SET {string.Join(", ", setters)} FROM [{tableName}] t " +
                $"JOIN {tempTableName} s ON {string.Join(" AND ", joins)};";

            using (var cmd = new SqlCommand(updateSql, conn))
            {
                cmd.CommandTimeout = 0;
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private static string BuildUpdate<T>(string tableName, T item, List<PropertyInfo> props, List<PropertyInfo> pkProps,
        SqlParameterCollection parameters)
    {
        var setters = props
            .Where(p => !pkProps.Contains(p))
            .Select(p => $"[{p.Name}] = {SqlHelper.AddParameter(parameters, p.GetValue(item))}")
            .ToList();

        var filters = pkProps
            .Select(p => $"[{p.Name}] = {SqlHelper.AddParameter(parameters, p.GetValue(item))}")
            .ToList();

        return $"UPDATE [{tableName}] SET {string.Join(", ", setters)} WHERE {string.Join(" AND ", filters)}";
    }

    // Runs one command per item in a single transaction, so either all items are saved or none.
    private async Task ExecuteForEachAsync<T>(List<T> items, Func<T, SqlParameterCollection, string> buildSql)
    {
        using (var conn = new SqlConnection(_conString))
        {
            await conn.OpenAsync();

            // Within a TransactionScope the connection already takes part in that transaction.
            using (var transaction = System.Transactions.Transaction.Current == null ? conn.BeginTransaction() : null)
            {
                // A batch sends many commands at once. As the commands are small and alike, SQL Server can reuse
                // their execution plans, which is much faster than one large command with a new text every time.
                foreach (var group in items.Chunk(1000))
                {
                    using (var batch = new SqlBatch(conn, transaction))
                    {
                        foreach (var item in group)
                        {
                            var cmd = new SqlBatchCommand();
                            cmd.CommandText = buildSql(item, cmd.Parameters);
                            batch.BatchCommands.Add(cmd);
                        }

                        await batch.ExecuteNonQueryAsync();
                    }
                }

                transaction?.Commit();
            }
        }
    }

    private static async Task BulkCopyAsync<T>(SqlConnection conn, string destination, IReadOnlyList<PropertyInfo> props,
        List<T> items, SqlBulkCopyOptions options)
    {
        var table = new DataTable();

        foreach (var prop in props)
            table.Columns.Add(prop.Name, typeof(object));

        foreach (var item in items)
            table.Rows.Add(props.Select(p => SqlHelper.ToBulkValue(p.GetValue(item))).ToArray());

        using (var bulk = new SqlBulkCopy(conn, options, null))
        {
            bulk.DestinationTableName = destination;
            bulk.BatchSize = 10000;
            bulk.BulkCopyTimeout = 0;

            foreach (var prop in props)
                bulk.ColumnMappings.Add(prop.Name, prop.Name);

            await bulk.WriteToServerAsync(table);
        }
    }
}
