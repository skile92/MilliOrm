using System;
using System.Linq.Expressions;

namespace MilliOrm;

internal static class SqlHelper
{
    public static object ConvertToPropertyType(object value, Type propertyType)
    {
        if (value == null)
            return null;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        return Convert.ChangeType(value, targetType);
    }

    public static string ToSqlValue(object value)
    {
        if (value == null)
            return "NULL";

        if (value is string s)
        {
            return $"'{s.Replace("'", "''")}'";
        }

        if (value is DateTime dt)
        {
            return $"'{dt:yyyy-MM-dd HH:mm:ss.fff}'";
        }

        if (value is DateTimeOffset dto)
        {
            return $"'{dto:yyyy-MM-dd HH:mm:ss.fff zzz}'";
        }

        if (value is bool b)
        {
            return b ? "1" : "0";
        }

        if (value is Enum e)
        {
            return Convert.ToInt32(e).ToString();
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
        }

        return $"'{value.ToString().Replace("'", "''")}'";
    }

    public static string ToSqlType(Type type)
    {
        if (type == typeof(int)) return "INT";
        if (type == typeof(long)) return "BIGINT";
        if (type == typeof(short)) return "SMALLINT";
        if (type == typeof(byte)) return "TINYINT";
        if (type == typeof(bool)) return "BIT";

        if (type == typeof(decimal)) return "DECIMAL(18, 4)";
        if (type == typeof(float)) return "REAL";
        if (type == typeof(double)) return "FLOAT";

        if (type == typeof(DateTime)) return "DATETIME2";
        if (type == typeof(Guid)) return "UNIQUEIDENTIFIER";

        if (type == typeof(string)) return "NVARCHAR(MAX)";

        return "NVARCHAR(MAX)";
    }

    public static string GetColumnName<T>(Expression<Func<T, object>> expr)
    {
        if (expr.Body is MemberExpression member)
            return member.Member.Name;

        if (expr.Body is UnaryExpression unary && unary.Operand is MemberExpression unaryMember)
            return unaryMember.Member.Name;

        throw new NotSupportedException("Only simple property access is supported in OrderBy.");
    }

    public static string GetTableName<T>(bool pluralize)
    {
        var type = typeof(T);
        var tableAttr = (TableName?)Attribute.GetCustomAttribute(type, typeof(TableName));
        return tableAttr?.Name ?? type.Name + (pluralize ? "s" : "");
    }
}
