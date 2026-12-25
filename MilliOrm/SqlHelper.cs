using Npgsql;
using Npgsql.PostgresTypes;
using NpgsqlTypes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace MilliOrm;

internal static class SqlHelper
{
    // By default Npgsql stores DateTime.MinValue/MaxValue as -infinity/infinity. Dates sent as text follow the same switch.
    private static readonly bool UseDateInfinity =
        !(AppContext.TryGetSwitch("Npgsql.DisableDateTimeInfinityConversions", out var disabled) && disabled);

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

            if (targetType == typeof(DateTimeOffset))
                return dt.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(dt, TimeSpan.Zero) : new DateTimeOffset(dt);
        }

        if (value is TimeSpan time && targetType == typeof(TimeOnly))
            return TimeOnly.FromTimeSpan(time);

        return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    /// <summary>Adds a value to the command and returns the placeholder ($1, $2, ...) that refers to it.</summary>
    public static string AddParameter(NpgsqlParameterCollection parameters, object value)
    {
        parameters.Add(CreateParameter(value));
        return $"${parameters.Count}";
    }

    /// <summary>Adds a list of values as a single array parameter and returns its placeholder.</summary>
    public static string AddArrayParameter(NpgsqlParameterCollection parameters, IEnumerable<object> values)
    {
        parameters.Add(CreateArrayParameter(values));
        return $"${parameters.Count}";
    }

    /// <summary>
    /// Adds the parameters of a raw SQL statement: one for each property of an object, or for each entry of a dictionary.
    /// </summary>
    public static void AddNamedParameters(NpgsqlParameterCollection parameters, object values)
    {
        if (values == null)
            return;

        if (values is IDictionary<string, object> dictionary)
        {
            foreach (var (name, value) in dictionary)
                parameters.Add(CreateNamedParameter(name, value, typeof(object)));

            return;
        }

        var props = GetProperties(values.GetType()).Where(p => p.CanRead).ToList();

        if (values is IEnumerable || props.Count == 0)
            throw new ArgumentException("Pass parameters as an object with named properties, e.g. new { id = 5 }, " +
                                        "or as a Dictionary<string, object>.", nameof(parameters));

        foreach (var prop in props)
            parameters.Add(CreateNamedParameter(prop.Name, prop.GetValue(values), prop.PropertyType));
    }

    /// <summary>
    /// Converts a value to what a binary COPY expects for the given column type. Unlike a normal parameter,
    /// binary COPY gets no conversion from the server, so the value has to match the column exactly.
    /// </summary>
    public static object ToColumnValue(object value, string columnType)
    {
        value = Normalize(value);

        switch (columnType)
        {
            case "timestamp with time zone":
                return value switch
                {
                    DateTime { Kind: DateTimeKind.Local } dt => dt.ToUniversalTime(),
                    DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                    DateTimeOffset dto => dto.ToUniversalTime(),
                    _ => value
                };

            case "timestamp without time zone":
            case "date":
                return value switch
                {
                    DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),
                    DateTimeOffset dto => dto.DateTime,
                    DateOnly d when columnType != "date" => d.ToDateTime(TimeOnly.MinValue),
                    _ => value
                };

            case "smallint": return ToNumber(value, typeof(short));
            case "integer": return ToNumber(value, typeof(int));
            case "bigint": return ToNumber(value, typeof(long));
            case "numeric": return ToNumber(value, typeof(decimal));
            case "real": return ToNumber(value, typeof(float));
            case "double precision": return ToNumber(value, typeof(double));

            case "text":
            case "character varying":
            case "character":
                return ToText(value);

            default:
                return value;
        }
    }

    /// <summary>Returns the type name to use when writing to a column with binary COPY.</summary>
    public static string GetCopyTypeName(PostgresType type)
    {
        // Enum labels have the same binary format as text. An enum created after Npgsql loaded its types is reported as unknown.
        if (type is PostgresEnumType || type is UnknownBackendType)
            return "text";

        return type.Namespace == "pg_catalog" ? type.Name : type.FullName;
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

    private static NpgsqlParameter CreateParameter(object value)
    {
        value = Normalize(value);

        if (value == null || value == DBNull.Value)
            return new NpgsqlParameter { Value = DBNull.Value };

        return IsSentAsText(value) ? TextParameter(ToText(value)) : new NpgsqlParameter { Value = value };
    }

    private static NpgsqlParameter CreateArrayParameter(IEnumerable<object> values)
    {
        var items = values.Select(Normalize).ToArray();
        var type = items.FirstOrDefault()?.GetType();

        if (type != null && !IsSentAsText(items[0]) && items.All(v => v?.GetType() == type))
        {
            var array = Array.CreateInstance(type, items.Length);
            Array.Copy(items, array, items.Length);
            return new NpgsqlParameter { Value = array };
        }

        var elements = items.Select(v => v == null
            ? "NULL"
            : "\"" + ToText(v).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");

        return TextParameter("{" + string.Join(",", elements) + "}");
    }

    // In raw SQL a parameter may stand where PostgreSQL cannot tell its type, e.g. @name IS NULL. Strings and nulls
    // therefore keep their own type here. Dates are still sent without one, so the date rule below holds everywhere.
    private static NpgsqlParameter CreateNamedParameter(string name, object value, Type type)
    {
        value = Normalize(value);

        NpgsqlParameter parameter;

        if (value == null || value == DBNull.Value)
        {
            parameter = new NpgsqlParameter { Value = DBNull.Value };

            if (GetDbType(type) is NpgsqlDbType dbType)
                parameter.NpgsqlDbType = dbType;
        }
        else if (value is string)
            parameter = new NpgsqlParameter { Value = value };
        else if (value is IList list && value is not byte[] && NeedsConversion(GetElementType(list)))
            parameter = CreateArrayParameter(list.Cast<object>());
        else
            parameter = CreateParameter(value);

        parameter.ParameterName = name;

        return parameter;
    }

    private static Type GetElementType(IList list)
    {
        var type = list.GetType();
        var elementType = type.IsArray ? type.GetElementType() : type.GetGenericArguments().FirstOrDefault() ?? typeof(object);

        return Nullable.GetUnderlyingType(elementType) ?? elementType;
    }

    // Element types that Npgsql cannot send in a list, or not in the way described at IsSentAsText.
    private static bool NeedsConversion(Type elementType)
    {
        return elementType.IsEnum
            || elementType == typeof(object)
            || elementType == typeof(DateTimeOffset)
            || Type.GetTypeCode(elementType) is TypeCode.DateTime or TypeCode.Char
                or TypeCode.Byte or TypeCode.SByte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64;
    }

    // The type for a null value, or null when PostgreSQL has to work it out, as it does for dates.
    private static NpgsqlDbType? GetDbType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        // For an enum this is the type code of its underlying number.
        switch (Type.GetTypeCode(type))
        {
            case TypeCode.String:
            case TypeCode.Char:
                return NpgsqlDbType.Text;
            case TypeCode.Boolean:
                return NpgsqlDbType.Boolean;
            case TypeCode.Byte:
            case TypeCode.SByte:
            case TypeCode.Int16:
                return NpgsqlDbType.Smallint;
            case TypeCode.UInt16:
            case TypeCode.Int32:
                return NpgsqlDbType.Integer;
            case TypeCode.UInt32:
            case TypeCode.Int64:
                return NpgsqlDbType.Bigint;
            case TypeCode.UInt64:
            case TypeCode.Decimal:
                return NpgsqlDbType.Numeric;
            case TypeCode.Single:
                return NpgsqlDbType.Real;
            case TypeCode.Double:
                return NpgsqlDbType.Double;
        }

        if (type == typeof(Guid)) return NpgsqlDbType.Uuid;
        if (type == typeof(DateOnly)) return NpgsqlDbType.Date;
        if (type == typeof(TimeOnly)) return NpgsqlDbType.Time;
        if (type == typeof(TimeSpan)) return NpgsqlDbType.Interval;
        if (type == typeof(byte[])) return NpgsqlDbType.Bytea;

        return null;
    }

    // Replaces CLR types PostgreSQL has no counterpart for with the closest type it does have.
    private static object Normalize(object value)
    {
        if (value is Enum)
            value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);

        return value switch
        {
            char c => c.ToString(),
            byte b => (short)b,
            sbyte sb => (short)sb,
            ushort us => (int)us,
            uint ui => (long)ui,
            ulong ul => (decimal)ul,
            _ => value
        };
    }

    private static object ToNumber(object value, Type type)
    {
        if (value.GetType() == type || value is bool || value is not IConvertible)
            return value;

        return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }

    // Strings and dates are sent without a type, so PostgreSQL reads them as the type of the column they meet.
    // For dates this gives one rule: a timestamp column keeps the clock value as it is, and a timestamptz column
    // keeps the moment in time. The session time zone never matters.
    private static bool IsSentAsText(object value)
    {
        return value is string || value is DateTime || value is DateTimeOffset;
    }

    private static NpgsqlParameter TextParameter(string text)
    {
        return new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlDbType.Unknown };
    }

    private static string ToText(object value)
    {
        const string dateFormat = "yyyy-MM-dd HH:mm:ss.ffffff";
        var culture = CultureInfo.InvariantCulture;

        switch (value)
        {
            case string s:
                return s;
            case bool b:
                return b ? "true" : "false";
            case DateTime dt when UseDateInfinity && dt == DateTime.MinValue:
            case DateTimeOffset dto when UseDateInfinity && dto == DateTimeOffset.MinValue:
                return "-infinity";
            case DateTime dt when UseDateInfinity && dt == DateTime.MaxValue:
            case DateTimeOffset dto when UseDateInfinity && dto == DateTimeOffset.MaxValue:
                return "infinity";
            case DateTime { Kind: DateTimeKind.Local } dt:
                return dt.ToString(dateFormat + "zzz", culture);
            case DateTime dt:
                // A DateTime without a Kind counts as UTC.
                return dt.ToString(dateFormat, culture) + "+00:00";
            case DateTimeOffset dto:
                return dto.ToString(dateFormat + "zzz", culture);
            case DateOnly d:
                return d.ToString("O", culture);
            case TimeOnly t:
                return t.ToString("O", culture);
            case IFormattable formattable:
                return formattable.ToString(null, culture);
            default:
                throw new NotSupportedException($"A value of type {value.GetType().Name} cannot be sent as text.");
        }
    }
}
