using Microsoft.Data.SqlClient;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MilliOrm;

internal static class SqlHelper
{
    // SQL Server allows 2100 parameters per command. Staying below that leaves room for a few extra ones.
    private const int MaxParameters = 2000;

    /// <summary>Public properties that map to a column, i.e. all except those marked with <see cref="Ignore"/>.</summary>
    public static IEnumerable<PropertyInfo> GetProperties<T>()
    {
        return GetProperties(typeof(T));
    }

    /// <summary>Converts a value read from the database to the type of the property it is assigned to.</summary>
    public static object ConvertToPropertyType(object value, Type propertyType)
    {
        if (value == null)
            return null;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (targetType.IsInstanceOfType(value))
            return value;

        if (targetType.IsEnum)
        {
            if (value is string name)
                return Enum.Parse(targetType, name, ignoreCase: true);

            var number = Convert.ChangeType(value, Enum.GetUnderlyingType(targetType), CultureInfo.InvariantCulture);
            return Enum.ToObject(targetType, number);
        }

        if (value is DateTime dt)
        {
            if (targetType == typeof(DateOnly))
                return DateOnly.FromDateTime(dt);

            // The column has no time zone. SQL Server treats such a value as UTC as well.
            if (targetType == typeof(DateTimeOffset))
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), TimeSpan.Zero);
        }

        if (value is TimeSpan time && targetType == typeof(TimeOnly))
            return TimeOnly.FromTimeSpan(time);

        return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    /// <summary>Adds a value to the command and returns the SQL that refers to it.</summary>
    public static string AddParameter(SqlParameterCollection parameters, object value)
    {
        return AddParameter(parameters, $"@p{parameters.Count}", value);
    }

    /// <summary>
    /// Adds a list of values to the command and returns the SQL to put between the parentheses of <c>IN (...)</c>.
    /// </summary>
    public static string AddListParameter(SqlParameterCollection parameters, string name, IEnumerable<object> values)
    {
        var items = values.Select(Normalize).ToList();

        if (items.Count == 0)
            return "SELECT NULL WHERE 1 = 0";

        if (parameters.Count + items.Count <= MaxParameters)
            return string.Join(", ", items.Select((value, i) => AddParameter(parameters, $"{name}_{i}", value)));

        // Too many values for separate parameters, so send them together as JSON.
        var json = JsonSerializer.Serialize(items.Select(v => v is DateTime dt ? DateTime.SpecifyKind(dt, DateTimeKind.Unspecified) : v));
        parameters.Add(new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = json });

        return $"SELECT [value] FROM OPENJSON({name}) WITH ([value] {GetJsonColumnType(items)} '$')";
    }

    /// <summary>
    /// Adds the parameters of a raw SQL statement: one for each property of an object, or for each entry of a dictionary.
    /// </summary>
    public static void AddNamedParameters(SqlCommand cmd, object parameters)
    {
        if (parameters == null)
            return;

        if (parameters is IDictionary<string, object> dictionary)
        {
            foreach (var (name, value) in dictionary)
                AddNamedParameter(cmd, name, value, typeof(object));

            return;
        }

        var props = GetProperties(parameters.GetType()).Where(p => p.CanRead).ToList();

        if (parameters is IEnumerable || props.Count == 0)
            throw new ArgumentException("Pass parameters as an object with named properties, e.g. new { id = 5 }, " +
                                        "or as a Dictionary<string, object>.", nameof(parameters));

        foreach (var prop in props)
            AddNamedParameter(cmd, prop.Name, prop.GetValue(parameters), prop.PropertyType);
    }

    /// <summary>Converts a value to a type that SqlBulkCopy can write.</summary>
    public static object ToBulkValue(object value)
    {
        return Normalize(value) switch
        {
            null => DBNull.Value,
            DateOnly date => date.ToDateTime(TimeOnly.MinValue),
            TimeOnly time => time.ToTimeSpan(),
            var other => other
        };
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
        var tableAttr = (TableName)Attribute.GetCustomAttribute(type, typeof(TableName));
        return tableAttr?.Name ?? type.Name + (pluralize ? "s" : "");
    }

    private static IEnumerable<PropertyInfo> GetProperties(Type type)
    {
        return type.GetProperties().Where(p => !Attribute.IsDefined(p, typeof(Ignore)));
    }

    private static string AddParameter(SqlParameterCollection parameters, string name, object value)
    {
        value = Normalize(value);

        // A null parameter would need the type of the column, which a plain NULL does not.
        if (value == null || value == DBNull.Value)
            return "NULL";

        var parameter = CreateParameter(name, value);

        // By default the precision and scale follow the value, so SQL Server would need a new plan for almost every one.
        // 38 digits with 9 decimals has room for any value, unless the value itself has more decimals.
        // It has to be a SqlDecimal, because a large decimal would overflow when the decimals are added.
        if (value is decimal number)
        {
            parameter.Value = new SqlDecimal(number);
            parameter.Precision = 38;
            parameter.Scale = Math.Max((byte)9, number.Scale);
        }

        parameters.Add(parameter);

        return name;
    }

    private static SqlParameter CreateParameter(string name, object value)
    {
        if (value is DateTime dt)
        {
            // datetime and datetime2 columns store fractions of a second differently, so a typed parameter only equals
            // the values of one of them. Text takes on the type of the column it is compared with and works for both.
            // This format does not depend on the language of the login, but datetime accepts no more than milliseconds.
            // A more precise value cannot come from a datetime column anyway, so it is sent as datetime2.
            if (dt.Ticks % TimeSpan.TicksPerMillisecond != 0)
                return new SqlParameter(name, SqlDbType.DateTime2) { Value = dt };

            value = dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        // Comparing a varchar column with nvarchar converts the column, so its index cannot be used.
        // varchar works for both kinds of columns, but is only safe for ASCII characters.
        if (value is string text)
            return Ascii.IsValid(text)
                ? new SqlParameter(name, SqlDbType.VarChar, text.Length <= 8000 ? 8000 : -1) { Value = text }
                : CreateUnicodeParameter(name, text);

        return new SqlParameter(name, value);
    }

    private static SqlParameter CreateUnicodeParameter(string name, string text)
    {
        return new SqlParameter(name, SqlDbType.NVarChar, text.Length <= 4000 ? 4000 : -1) { Value = text };
    }

    private static void AddNamedParameter(SqlCommand cmd, string name, object value, Type type)
    {
        name = "@" + name.TrimStart('@');
        value = Normalize(value);

        if (value is IEnumerable list && value is not string && value is not byte[])
        {
            var sql = AddListParameter(cmd.Parameters, name, list.Cast<object>());
            cmd.CommandText = Regex.Replace(cmd.CommandText, $@"(?<![\w@]){Regex.Escape(name)}\b", _ => sql, RegexOptions.IgnoreCase);
        }
        else if (value == null || value == DBNull.Value)
            cmd.Parameters.Add(CreateNullParameter(name, type));
        else if (value is string text)
            cmd.Parameters.Add(CreateUnicodeParameter(name, text));
        else
            cmd.Parameters.Add(CreateParameter(name, value));
    }

    // The size and scale matter for expressions like ISNULL(@name, [Name]), which take on the type of the parameter.
    private static SqlParameter CreateNullParameter(string name, Type type)
    {
        var dbType = GetDbType(type);
        var parameter = new SqlParameter(name, dbType) { Value = DBNull.Value };

        if (dbType == SqlDbType.NVarChar)
            parameter.Size = 4000;

        if (dbType == SqlDbType.VarBinary)
            parameter.Size = -1;

        if (dbType == SqlDbType.Decimal)
        {
            parameter.Precision = 38;
            parameter.Scale = 10;
        }

        return parameter;
    }

    private static SqlDbType GetDbType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        // For an enum this is the type code of its underlying number.
        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean:
                return SqlDbType.Bit;
            case TypeCode.Byte:
                return SqlDbType.TinyInt;
            case TypeCode.SByte:
            case TypeCode.Int16:
                return SqlDbType.SmallInt;
            case TypeCode.UInt16:
            case TypeCode.Int32:
                return SqlDbType.Int;
            case TypeCode.UInt32:
            case TypeCode.Int64:
                return SqlDbType.BigInt;
            case TypeCode.UInt64:
            case TypeCode.Decimal:
                return SqlDbType.Decimal;
            case TypeCode.Single:
                return SqlDbType.Real;
            case TypeCode.Double:
                return SqlDbType.Float;
            case TypeCode.DateTime:
                return SqlDbType.DateTime2;
        }

        if (type == typeof(Guid)) return SqlDbType.UniqueIdentifier;
        if (type == typeof(DateTimeOffset)) return SqlDbType.DateTimeOffset;
        if (type == typeof(DateOnly)) return SqlDbType.Date;
        if (type == typeof(TimeOnly) || type == typeof(TimeSpan)) return SqlDbType.Time;
        if (type == typeof(byte[])) return SqlDbType.VarBinary;

        return SqlDbType.NVarChar;
    }

    private static string GetJsonColumnType(List<object> items)
    {
        var type = items.Find(v => v != null)?.GetType() ?? typeof(string);

        return GetDbType(type) switch
        {
            SqlDbType.NVarChar => "nvarchar(max)",
            SqlDbType.Decimal => $"decimal(38, {items.OfType<decimal>().Max(d => d.Scale)})",
            SqlDbType.VarBinary => "varbinary(max)",
            var dbType => dbType.ToString().ToLowerInvariant()
        };
    }

    // Replaces CLR types SQL Server has no counterpart for with the closest type it does have.
    private static object Normalize(object value)
    {
        if (value is Enum)
            value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);

        return value switch
        {
            char c => c.ToString(),
            sbyte sb => (short)sb,
            ushort us => (int)us,
            uint ui => (long)ui,
            ulong ul => (decimal)ul,
            _ => value
        };
    }
}
