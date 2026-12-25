using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace MilliOrm;

/// <summary>
/// Maps query results to entities. Used by every query method, so they all convert values the same way.
/// </summary>
internal static class RowMapper
{
    public static async Task<List<T>> ReadAllAsync<T>(DbDataReader reader) where T : new()
    {
        var columns = MatchColumns<T>(reader);
        var items = new List<T>();

        while (await reader.ReadAsync())
        {
            var item = new T();

            foreach (var (ordinal, prop) in columns)
            {
                var value = reader.GetValue(ordinal);

                if (value == DBNull.Value)
                    continue;

                prop.SetValue(item, SqlHelper.ConvertToPropertyType(value, prop.PropertyType));
            }

            items.Add(item);
        }

        return items;
    }

    // Properties without a setter or without a matching column are skipped.
    // An exact name match wins over one that differs only in case.
    private static List<(int Ordinal, PropertyInfo Property)> MatchColumns<T>(DbDataReader reader)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var columns = new List<(int, PropertyInfo)>();

        foreach (var prop in SqlHelper.GetProperties<T>().Where(p => p.CanWrite))
        {
            var ordinal = names.IndexOf(prop.Name);

            if (ordinal < 0)
                ordinal = names.FindIndex(n => string.Equals(n, prop.Name, StringComparison.OrdinalIgnoreCase));

            if (ordinal >= 0)
                columns.Add((ordinal, prop));
        }

        return columns;
    }
}
