using Npgsql;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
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

        var query = $"SELECT * FROM \"{tableName}\"";
                
        if (where != null)
        {
            var whereClause = SqlExpressionConverter.ToSqlWhere(where);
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

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(query, conn))
        {
            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                var props = typeof(T).GetProperties();
                var items = new List<T>();

                while (await reader.ReadAsync())
                {
                    var item = new T();

                    foreach (var prop in props)
                    {
                        object value = reader[prop.Name];

                        if (value == DBNull.Value)
                            continue;

                        if (prop.PropertyType == typeof(DateTimeOffset) || prop.PropertyType == typeof(DateTimeOffset?))
                        {
                            // Read as DateTimeOffset using GetFieldValue
                            value = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal(prop.Name));
                        }

                        prop.SetValue(item, SqlHelper.ConvertToPropertyType(value, prop.PropertyType));
                    }

                    items.Add(item);
                }

                return items;
            }
        }
    }

    public async Task<T> GetFirstAsync<T>(Expression<Func<T, bool>> where = null) where T : new()
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var query = $"SELECT * FROM \"{tableName}\"";

        if (where != null)
        {
            var whereClause = SqlExpressionConverter.ToSqlWhere(where);
            query += $" WHERE {whereClause}";
        }

        query += " LIMIT 1";

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(query, conn))
        {
            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                var read = await reader.ReadAsync();

                if (!read)
                    return default;

                var props = typeof(T).GetProperties();
                var item = new T();

                foreach (var prop in props)
                {
                    object value = reader[prop.Name];

                    if (value == DBNull.Value)
                        continue;

                    if (prop.PropertyType == typeof(DateTimeOffset) || prop.PropertyType == typeof(DateTimeOffset?))
                    {
                        // Read as DateTimeOffset using GetFieldValue
                        value = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal(prop.Name));
                    }

                    prop.SetValue(item, SqlHelper.ConvertToPropertyType(value, prop.PropertyType));
                }

                return item;
            }
        }
    }

    public async Task<int> DeleteAsync<T>(Expression<Func<T, bool>> where = null)
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var query = $"DELETE FROM \"{tableName}\"";

        if (where != null)
        {
            var whereClause = SqlExpressionConverter.ToSqlWhere(where);
            query += $" WHERE {whereClause}";
        }

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(query, conn))
        {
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
        var props = typeof(T).GetProperties()
            .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToArray();

        var columnNames = string.Join(", ", props.Select(p => $"\"{p.Name}\""));

        var sb = new StringBuilder();
        sb.Append($"INSERT INTO \"{tableName}\" ({columnNames}) VALUES ");

        var rowList = new List<string>();

        foreach (var item in items)
        {
            var valueList = new List<string>();

            foreach (var prop in props)
            {
                var raw = prop.GetValue(item);

                valueList.Add(SqlHelper.ToSqlValue(raw));
            }

            rowList.Add("(" + string.Join(", ", valueList) + ")");
        }

        sb.Append(string.Join(", ", rowList));
        sb.Append(";");

        var finalQuery = sb.ToString();

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(finalQuery, conn))
        {
            await conn.OpenAsync();
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task<int?> AddAsync<T>(T item)
    {
        if (item == null)
            return null;

        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var props = typeof(T).GetProperties()
                             .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
                             .ToArray();

        var columnNames = string.Join(", ", props.Select(p => $"\"{p.Name}\""));
        var paramNames = string.Join(", ", props.Select(p => $"@{p.Name}"));

        var aiProp = typeof(T).GetProperties()
                               .FirstOrDefault(p => Attribute.IsDefined(p, typeof(AutoIncrement)));
        var returningClause = aiProp != null ? $"RETURNING \"{aiProp.Name}\"" : "";

        var query = $"INSERT INTO \"{tableName}\" ({columnNames}) VALUES ({paramNames}) {returningClause};";
        
        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(query, conn))
        {
            foreach (var prop in props)
            {
                var value = prop.GetValue(item) ?? DBNull.Value;
                cmd.Parameters.AddWithValue($"@{prop.Name}", value);
            }

            await conn.OpenAsync();
            var id = await cmd.ExecuteScalarAsync();

            try
            {
                return id == DBNull.Value ? null : Convert.ToInt32(id);
            }
            catch
            {
                return null;
            }
        }
    }

    public async Task UpdateAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var type = typeof(T);
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var props = type.GetProperties()
            .Where(p => p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToList();

        var pkProps = type.GetProperties()
            .Where(p => Attribute.IsDefined(p, typeof(PrimaryKey)))
            .ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [DatabasePrimaryKey] properties.");

        var sb = new StringBuilder();

        foreach (var item in items)
        {
            var setters = props
                .Where(p => !pkProps.Contains(p))
                .Select(p => $"\"{p.Name}\" = {SqlHelper.ToSqlValue(p.GetValue(item))}")
                .ToList();

            var filters = pkProps
                .Select(p => $"\"{p.Name}\" = {SqlHelper.ToSqlValue(p.GetValue(item))}")
                .ToList();

            sb.AppendLine($"UPDATE \"{tableName}\" SET {string.Join(", ", setters)} WHERE {string.Join(" AND ", filters)};");
        }

        var sql = sb.ToString();

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            await conn.OpenAsync();
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task UpdateAsync<T>(T item)
    {
        if (item == null)
            return;

        var type = typeof(T);
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var props = type.GetProperties()
            .Where(p => p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToList();

        var pkProps = type.GetProperties()
            .Where(p => Attribute.IsDefined(p, typeof(PrimaryKey)))
            .ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [DatabasePrimaryKey] properties.");

        var setters = props
            .Where(p => !pkProps.Contains(p))
            .Select(p => $"\"{p.Name}\" = @{p.Name}")
            .ToList();

        var filters = pkProps
            .Select(p => $"\"{p.Name}\" = @PK_{p.Name}")
            .ToList();

        var sql = $"UPDATE \"{tableName}\" SET {string.Join(", ", setters)} WHERE {string.Join(" AND ", filters)};";

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            foreach (var prop in props.Where(p => !pkProps.Contains(p)))
            {
                var value = prop.GetValue(item) ?? DBNull.Value;
                cmd.Parameters.AddWithValue("@" + prop.Name, value);
            }

            foreach (var pk in pkProps)
            {
                var value = pk.GetValue(item) ?? DBNull.Value;
                cmd.Parameters.AddWithValue("@PK_" + pk.Name, value);
            }

            await conn.OpenAsync();
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task<int> UpdateAsync<T>(Expression<Func<T, object>> column, object value, Expression<Func<T, bool>> where = null)
    {
        var tableName = SqlHelper.GetTableName<T>(_pluralize);
        var columnName = SqlHelper.GetColumnName(column);

        var sb = new StringBuilder();
        sb.Append($"UPDATE \"{tableName}\" SET \"{columnName}\" = @Value");

        if (where != null)
        {
            var whereClause = SqlExpressionConverter.ToSqlWhere(where);
            sb.Append($" WHERE {whereClause}");
        }

        var query = sb.ToString();

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(query, conn))
        {
            cmd.Parameters.AddWithValue("@Value", value ?? DBNull.Value);

            await conn.OpenAsync();
            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task<int> ExecuteRawCommandAsync(string sql)
    {
        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            await conn.OpenAsync();
            var rows = await cmd.ExecuteNonQueryAsync();

            return rows;
        }
    }

    public async Task<List<T>> ExecuteRawQueryAsync<T>(string sql) where T : new()
    {
        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                var props = typeof(T).GetProperties();
                var items = new List<T>();

                while (await reader.ReadAsync())
                {
                    var item = new T();

                    foreach (var prop in props)
                    {
                        object value = reader[prop.Name];

                        if (value == DBNull.Value)
                            continue;

                        prop.SetValue(item, SqlHelper.ConvertToPropertyType(value, prop.PropertyType));
                    }

                    items.Add(item);
                }

                return items;
            }
        }
    }

    public async Task<List<T>> ExecuteRawQueryScalarAsync<T>(string sql)
    {
        var results = new List<T>();

        using (var conn = new NpgsqlConnection(_conString))
        using (var cmd = new NpgsqlCommand(sql, conn))
        {
            await conn.OpenAsync();

            using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    object value = reader[0];

                    if (value == DBNull.Value)
                        results.Add(default!);
                    else
                        results.Add((T)Convert.ChangeType(value, typeof(T)));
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

        var props = typeof(T).GetProperties()
            .Where(p => p.CanRead && !Attribute.IsDefined(p, typeof(AutoIncrement)))
            .ToArray();

        using (var conn = new NpgsqlConnection(_conString))
        {
            await conn.OpenAsync();

            var columnList = string.Join(", ", props.Select(p => $"\"{p.Name}\""));

            var copySql = $"COPY \"{tableName}\" ({columnList}) FROM STDIN (FORMAT BINARY)";

            using (var writer = conn.BeginBinaryImport(copySql))
            {
                foreach (var item in items)
                {
                    writer.StartRow();

                    foreach (var prop in props)
                    {
                        var value = prop.GetValue(item);

                        if (value == null)
                        {
                            writer.WriteNull();
                        }
                        else
                        {
                            var type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                            var sqlType = SqlHelper.ToSqlType(type);

                            writer.Write(value, sqlType);
                        }
                    }
                }

                await writer.CompleteAsync();
            }                
        }        
    }

    public async Task BulkUpdateAsync<T>(List<T> items)
    {
        if (items == null || items.Count == 0)
            return;

        var type = typeof(T);
        var tableName = SqlHelper.GetTableName<T>(_pluralize);

        var allProps = type.GetProperties().Where(p => p.CanRead).ToList();
        var props = allProps.Where(p => !Attribute.IsDefined(p, typeof(AutoIncrement))).ToList();
        var pkProps = allProps.Where(p => Attribute.IsDefined(p, typeof(PrimaryKey))).ToList();

        if (pkProps.Count == 0)
            throw new InvalidOperationException($"Type {typeof(T).Name} has no [PrimaryKey] properties.");

        using (var conn = new NpgsqlConnection(_conString))
        {
            await conn.OpenAsync();

            var tempTableName = "tmp_update";

            var columnsSql = allProps.Select(p =>
            {
                var typeClr = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                var sqlType = SqlHelper.ToSqlType(typeClr);
                return $"\"{p.Name}\" {sqlType}";
            });

            var createTempSql = $"CREATE TEMP TABLE \"{tempTableName}\" ({string.Join(", ", columnsSql)});";

            using (var cmd = new NpgsqlCommand(createTempSql, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            var columnList = string.Join(", ", allProps.Select(p => $"\"{p.Name}\""));
            var copySql = $"COPY \"{tempTableName}\" ({columnList}) FROM STDIN (FORMAT BINARY)";

            using (var writer = conn.BeginBinaryImport(copySql))
            {
                foreach (var item in items)
                {
                    writer.StartRow();
                    foreach (var p in allProps)
                    {
                        var value = p.GetValue(item);
                        if (value == null)
                            writer.WriteNull();
                        else                        
                            writer.Write(value);                        
                    }
                }

                await writer.CompleteAsync();
            }

            var setClauses = props.Where(p => !pkProps.Contains(p))
                .Select(p => $"\"{p.Name}\" = s.\"{p.Name}\"");

            var joinClauses = pkProps.Select(p => $"t.\"{p.Name}\" = s.\"{p.Name}\"");

            var updateSql = $"UPDATE \"{tableName}\" AS t " +
                            $"SET {string.Join(", ", setClauses)} " +
                            $"FROM \"{tempTableName}\" AS s " +
                            $"WHERE {string.Join(" AND ", joinClauses)};";

            using (var cmd = new NpgsqlCommand(updateSql, conn))
            {
                cmd.CommandTimeout = 0;
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }
}
