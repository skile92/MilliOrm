using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace MilliOrm;

internal static class SqlExpressionConverter
{
    public static string ToSqlWhere<T>(Expression<Func<T, bool>> expr)
    {
        return Visit(expr.Body);
    }

    private static string Visit(Expression expr)
    {
        if (expr is UnaryExpression unaryOp && expr.NodeType == ExpressionType.Convert)
            return Visit(unaryOp.Operand);

        switch (expr.NodeType)
        {
            case ExpressionType.AndAlso:
                var and = (BinaryExpression)expr;
                return $"({Visit(and.Left)} AND {Visit(and.Right)})";

            case ExpressionType.OrElse:
                var or = (BinaryExpression)expr;
                return $"({Visit(or.Left)} OR {Visit(or.Right)})";

            case ExpressionType.Equal:
                return BinaryToSql((BinaryExpression)expr, "=");

            case ExpressionType.NotEqual:
                return BinaryToSql((BinaryExpression)expr, "<>");

            case ExpressionType.GreaterThan:
                return BinaryToSql((BinaryExpression)expr, ">");

            case ExpressionType.GreaterThanOrEqual:
                return BinaryToSql((BinaryExpression)expr, ">=");

            case ExpressionType.LessThan:
                return BinaryToSql((BinaryExpression)expr, "<");

            case ExpressionType.LessThanOrEqual:
                return BinaryToSql((BinaryExpression)expr, "<=");

            case ExpressionType.Constant:
                return ConstantToSql((ConstantExpression)expr);

            case ExpressionType.MemberAccess:
                return MemberToSql((MemberExpression)expr);

            case ExpressionType.Call:
                return MethodCallToSql((MethodCallExpression)expr);

            case ExpressionType.Not:
                var unary = (UnaryExpression)expr;
                return $"NOT ({Visit(unary.Operand)})";

            default:
                throw new NotSupportedException($"Expression type {expr.NodeType} not supported");
        }
    }

    private static string BinaryToSql(BinaryExpression expr, string op)
    {
        var left = Visit(expr.Left);
        var right = Visit(expr.Right);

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

    private static string ConstantToSql(ConstantExpression expr)
    {
        if (expr == null || expr.Value == null)
            return "NULL";

        if (expr.Value is string || expr.Value is char)
            return $"'{expr.Value.ToString().Replace("'", "''")}'";

        if (expr.Value is bool b)
            return b ? "1" : "0";

        if (expr.Value is DateTime dt)
            return $"'{dt:yyyy-MM-dd HH:mm:ss.fff}'";

        return expr.Value.ToString();
    }

    private static string MemberToSql(MemberExpression expr)
    {        
        if (expr.Expression is ParameterExpression && expr.Type == typeof(bool))
        {
            return $"{expr.Member.Name} = 1";
        }

        if (expr.Expression is ParameterExpression)
            return expr.Member.Name;

        var value = Expression.Lambda(expr).Compile().DynamicInvoke();
        return ConstantToSql(Expression.Constant(value));
    }

    private static string MethodCallToSql(MethodCallExpression expr)
    {
        if (expr.Object != null && IsStringType(expr.Object.Type))
        {
            string colSql = Visit(expr.Object);
            string pattern = Visit(expr.Arguments[0]); // usually a constant string

            switch (expr.Method.Name)
            {
                case "Contains":
                    return $"{colSql} LIKE '%' + {pattern} + '%'";
                case "StartsWith":
                    return $"{colSql} LIKE {pattern} + '%'";
                case "EndsWith":
                    return $"{colSql} LIKE '%' + {pattern}";
                default:
                    throw new NotSupportedException($"String method '{expr.Method.Name}' not supported for SQL translation");
            }
        }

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

        string columnSql = Visit(itemExpr);

        var literals = values.Select(v => ConstantToSql(Expression.Constant(v))).ToArray();
        var inList = string.Join(", ", literals);

        return $"{columnSql} IN ({inList})";
    }

    private static object EvaluateExpression(Expression expr)
    {
        if (expr is ConstantExpression constExpr)
            return constExpr.Value;

        try
        {
            var lambda = Expression.Lambda(expr);
            var compiled = lambda.Compile();
            return compiled.DynamicInvoke();
        }
        catch (Exception ex)
        {
            throw new NotSupportedException($"Unable to evaluate expression for IN-clause. Details: {ex.Message}", ex);
        }
    }

    private static bool IsStringType(Type t)
    {
        return t == typeof(string);
    }
}
