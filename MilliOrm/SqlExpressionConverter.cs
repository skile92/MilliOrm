using Npgsql;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace MilliOrm;

internal static class SqlExpressionConverter
{
    public static string ToSqlWhere<T>(Expression<Func<T, bool>> expr, NpgsqlParameterCollection parameters)
    {
        return Visit(expr.Body, parameters);
    }

    private static string Visit(Expression expr, NpgsqlParameterCollection parameters)
    {
        // Anything that does not depend on the row is computed here and sent as a value.
        if (!RowFinder.UsesRow(expr))
            return ValueToSql(EvaluateExpression(expr), parameters);

        if (expr is UnaryExpression unaryOp && expr.NodeType == ExpressionType.Convert)
            return Visit(unaryOp.Operand, parameters);

        switch (expr.NodeType)
        {
            case ExpressionType.AndAlso:
                return LogicalToSql((BinaryExpression)expr, "AND", parameters);

            case ExpressionType.OrElse:
                return LogicalToSql((BinaryExpression)expr, "OR", parameters);

            case ExpressionType.Equal:
                return BinaryToSql((BinaryExpression)expr, "=", parameters);

            case ExpressionType.NotEqual:
                return BinaryToSql((BinaryExpression)expr, "<>", parameters);

            case ExpressionType.GreaterThan:
                return BinaryToSql((BinaryExpression)expr, ">", parameters);

            case ExpressionType.GreaterThanOrEqual:
                return BinaryToSql((BinaryExpression)expr, ">=", parameters);

            case ExpressionType.LessThan:
                return BinaryToSql((BinaryExpression)expr, "<", parameters);

            case ExpressionType.LessThanOrEqual:
                return BinaryToSql((BinaryExpression)expr, "<=", parameters);

            case ExpressionType.MemberAccess:
                return MemberToSql((MemberExpression)expr);

            case ExpressionType.Call:
                return MethodCallToSql((MethodCallExpression)expr, parameters);

            case ExpressionType.Not:
                var unary = (UnaryExpression)expr;
                return $"NOT ({Visit(unary.Operand, parameters)})";

            default:
                throw new NotSupportedException($"Expression type {expr.NodeType} not supported");
        }
    }

    private static string LogicalToSql(BinaryExpression expr, string op, NpgsqlParameterCollection parameters)
    {
        // As in C#, the right side is skipped when the left side already decides the result,
        // e.g. name == null || x.Name == name.
        if (!RowFinder.UsesRow(expr.Left))
        {
            var left = (bool)EvaluateExpression(expr.Left);
            var isDecided = left == (expr.NodeType == ExpressionType.OrElse);

            return isDecided ? ValueToSql(left, parameters) : Visit(expr.Right, parameters);
        }

        return $"({Visit(expr.Left, parameters)} {op} {Visit(expr.Right, parameters)})";
    }

    // Inside a comparison a column is just its name. Only a bool column that stands alone becomes "Column" = TRUE.
    private static string VisitOperand(Expression expr, NpgsqlParameterCollection parameters)
    {
        var column = GetColumn(expr);
        if (column != null)
            return column;

        var sql = Visit(expr, parameters);

        // A condition that is itself compared needs parentheses, e.g. ("Name" = $1) = $2.
        var isCondition = expr.Type == typeof(bool) && RowFinder.UsesRow(expr) && expr is BinaryExpression or MethodCallExpression;
        return isCondition ? $"({sql})" : sql;
    }

    // Returns the quoted column name for x.Column and, when the column is nullable, x.Column.Value. Otherwise null.
    private static string GetColumn(Expression expr)
    {
        if (StripConvert(expr) is not MemberExpression member)
            return null;

        if (member.Expression is ParameterExpression)
            return $"\"{member.Member.Name}\"";

        return IsNullableMember(member, "Value") ? GetColumn(member.Expression) : null;
    }

    private static bool IsNullableMember(MemberExpression expr, string name)
    {
        return expr.Member.Name == name && expr.Expression != null && Nullable.GetUnderlyingType(expr.Expression.Type) != null;
    }

    private static Expression StripConvert(Expression expr)
    {
        while (expr is UnaryExpression unary && expr.NodeType == ExpressionType.Convert)
            expr = unary.Operand;

        return expr;
    }

    private static string BinaryToSql(BinaryExpression expr, string op, NpgsqlParameterCollection parameters)
    {
        var left = ComparedToSql(expr.Left, expr.Right, parameters);
        var right = ComparedToSql(expr.Right, expr.Left, parameters);

        return CompareToSql(left, op, right);
    }

    private static string ComparedToSql(Expression expr, Expression other, NpgsqlParameterCollection parameters)
    {
        // C# compares a char as a number, so x.Code == 'a' arrives here as x.Code == 97. Turn the number back into a char.
        if (IsCharColumn(other) && !RowFinder.UsesRow(expr))
        {
            var value = EvaluateExpression(expr);
            return ValueToSql(value == null ? null : Convert.ToChar(value), parameters);
        }

        return VisitOperand(expr, parameters);
    }

    private static bool IsCharColumn(Expression expr)
    {
        var type = StripConvert(expr).Type;
        return (Nullable.GetUnderlyingType(type) ?? type) == typeof(char) && GetColumn(expr) != null;
    }

    private static string CompareToSql(string left, string op, string right)
    {
        if (left == "NULL")
            (left, right) = (right, left);

        var rightIsNull = right == "NULL";

        if (rightIsNull)
        {
            return op switch
            {
                "=" => $"{left} IS NULL",
                "<>" => $"{left} IS NOT NULL",
                _ => throw new NotSupportedException(
                            $"Operator '{op}' cannot be used with NULL")
            };
        }

        return $"{left} {op} {right}";
    }

    private static string ValueToSql(object value, NpgsqlParameterCollection parameters)
    {
        return value == null ? "NULL" : SqlHelper.AddParameter(parameters, value);
    }

    private static string MemberToSql(MemberExpression expr)
    {
        var column = GetColumn(expr);
        if (column != null)
            return $"{column} = TRUE";

        if (IsNullableMember(expr, "HasValue"))
        {
            column = GetColumn(expr.Expression);
            if (column != null)
                return $"({column} IS NOT NULL)";
        }

        throw new NotSupportedException($"'{expr}' cannot be translated to SQL");
    }

    private static string MethodCallToSql(MethodCallExpression expr, NpgsqlParameterCollection parameters)
    {
        if (IsStringType(expr.Method.DeclaringType))
            return StringMethodToSql(expr, parameters);

        Expression collectionExpr = null;
        Expression itemExpr = null;

        if (expr.Object != null && expr.Method.Name == "Contains" && expr.Arguments.Count == 1)
        {
            collectionExpr = expr.Object;
            itemExpr = expr.Arguments[0];
        }
        else if (expr.Object == null && expr.Method.Name == "Contains" && expr.Arguments.Count == 2)
        {
            collectionExpr = expr.Arguments[0];
            itemExpr = expr.Arguments[1];
        }
        else
        {
            throw new NotSupportedException($"Method call '{expr.Method.Name}' not supported");
        }

        if (IsStringType(collectionExpr.Type))
            throw new NotSupportedException("String.Contains(...) is not translated to IN. Use LIKE or explicit SQL.");

        var collectionObj = EvaluateExpression(collectionExpr);
        if (collectionObj == null)
        {
            return "1=0";
        }

        if (!(collectionObj is IEnumerable rawEnumerable))
            throw new NotSupportedException("Contains(...) collection must be IEnumerable");

        var values = new List<object>();
        foreach (var v in rawEnumerable)
            values.Add(v);

        if (values.Count == 0)
        {
            return "1=0";
        }

        string columnSql = VisitOperand(itemExpr, parameters);

        return $"{columnSql} = ANY({SqlHelper.AddArrayParameter(parameters, values)})";
    }

    private static string StringMethodToSql(MethodCallExpression expr, NpgsqlParameterCollection parameters)
    {
        // Instance and static calls are handled alike: x.Name.Equals(y) and string.Equals(x.Name, y).
        var args = new List<Expression>(expr.Arguments);

        if (expr.Object != null)
            args.Insert(0, expr.Object);

        if (args.Count == 1)
        {
            switch (expr.Method.Name)
            {
                case "ToLower":
                case "ToLowerInvariant":
                    return $"LOWER({VisitOperand(args[0], parameters)})";
                case "ToUpper":
                case "ToUpperInvariant":
                    return $"UPPER({VisitOperand(args[0], parameters)})";
            }
        }

        var hasComparison = args.Count == 3 && args[2].Type == typeof(StringComparison);

        if (args.Count == 2 || hasComparison)
        {
            var ignoreCase = hasComparison && IgnoresCase((StringComparison)EvaluateExpression(args[2]));
            var like = ignoreCase ? "ILIKE" : "LIKE";

            switch (expr.Method.Name)
            {
                case "Equals":
                    var left = VisitOperand(args[0], parameters);
                    var right = VisitOperand(args[1], parameters);

                    return ignoreCase && left != "NULL" && right != "NULL"
                        ? $"LOWER({left}) = LOWER({right})"
                        : CompareToSql(left, "=", right);
                case "Contains":
                    return $"{VisitOperand(args[0], parameters)} {like} '%' || {PatternToSql(args[1], parameters)} || '%'";
                case "StartsWith":
                    return $"{VisitOperand(args[0], parameters)} {like} {PatternToSql(args[1], parameters)} || '%'";
                case "EndsWith":
                    return $"{VisitOperand(args[0], parameters)} {like} '%' || {PatternToSql(args[1], parameters)}";
            }
        }

        throw new NotSupportedException($"String method '{expr.Method.Name}' with these arguments is not supported for SQL translation");
    }

    // Returns the text to search for with the LIKE wildcards % and _ escaped, so they match literally.
    private static string PatternToSql(Expression expr, NpgsqlParameterCollection parameters)
    {
        if (!RowFinder.UsesRow(expr))
        {
            var text = EvaluateExpression(expr)?.ToString();
            return ValueToSql(text?.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_"), parameters);
        }

        // The text is only known to the database, e.g. another column.
        return $@"replace(replace(replace({VisitOperand(expr, parameters)}, '\', '\\'), '%', '\%'), '_', '\_')";
    }

    private static bool IgnoresCase(StringComparison comparison)
    {
        return comparison is StringComparison.OrdinalIgnoreCase
            or StringComparison.InvariantCultureIgnoreCase
            or StringComparison.CurrentCultureIgnoreCase;
    }

    private static object EvaluateExpression(Expression expr)
    {
        if (expr is ConstantExpression constExpr)
            return constExpr.Value;

        if (RowFinder.UsesRow(expr))
            throw new NotSupportedException($"'{expr}' cannot be translated to SQL");

        // The expression runs only once, so interpreting it is faster than compiling it.
        var lambda = Expression.Lambda<Func<object>>(Expression.Convert(expr, typeof(object)));
        return lambda.Compile(preferInterpretation: true)();
    }

    private static bool IsStringType(Type t)
    {
        return t == typeof(string);
    }

    /// <summary>
    /// Finds out whether an expression depends on the row being filtered, i.e. on the x in x => x.Id == 5.
    /// </summary>
    private sealed class RowFinder : ExpressionVisitor
    {
        // Parameters of lambdas inside the expression, e.g. the i in ids.First(i => i > 1), are not the row.
        private readonly HashSet<ParameterExpression> _innerParameters = new();
        private bool _found;

        public static bool UsesRow(Expression expr)
        {
            var finder = new RowFinder();
            finder.Visit(expr);
            return finder._found;
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            _innerParameters.UnionWith(node.Parameters);
            return base.VisitLambda(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= !_innerParameters.Contains(node);
            return node;
        }
    }
}
