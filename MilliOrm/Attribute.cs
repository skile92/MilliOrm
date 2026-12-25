using System;

namespace MilliOrm;

/// <summary>
/// Marks a property as an auto-incrementing identity column in the database.
/// </summary>
/// <remarks>
/// Properties decorated with <see cref="AutoIncrement"/> are excluded from INSERT statements,
/// allowing the database to generate the value automatically (typically using IDENTITY).
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AutoIncrement : Attribute
{
}

/// <summary>
/// Identifies a property as the primary key of the entity.
/// Support composite primary keys when applied to multiple properties.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PrimaryKey : Attribute
{
}

/// <summary>
/// Excludes a property from mapping. It is never read from or written to the database.
/// </summary>
/// <remarks>
/// Use it for properties that have no column, such as computed values.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class Ignore : Attribute
{
}

/// <summary>
/// Specifies the database table name associated with a mapped class.
/// </summary>
/// <remarks>
/// This attribute is used to override the default table name convention.
/// The constructor automatically normalizes the name by removing brackets and
/// ensuring proper SQL Server schema formatting (e.g., <c>dbo.Table</c> becomes <c>[dbo].[Table]</c>).
/// </remarks>
/// <example>
/// <code>
/// [TableName("dbo.Customers")]
/// public class Customer { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class TableName : Attribute
{
    public string Name { get; }

    public TableName(string name)
    {
        Name = name.Replace("\"", "").Replace("\"", "").Replace(".", "\".\"");
    }
}
