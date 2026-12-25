using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace MilliOrm;

/// <summary>
/// Represents a lightweight database context for performing CRUD operations and executing raw SQL.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="IDatabase"/> interface provides methods for querying, inserting, updating, and deleting
/// entities in a SQL Server database. It supports both single and bulk operations, as well as raw SQL execution.
/// </para>
/// <para>
/// This interface is intended to be registered in the dependency injection container, typically via
/// <see cref="Registrator.AddMilliOrm(IServiceCollection, string, bool)"/>.
/// </para>
/// </remarks>
public interface IDatabase
{
    /// <summary>
    /// Retrieves a list of entities of type <typeparamref name="T"/> from the database,
    /// optionally filtered, ordered, and limited.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="where">Optional LINQ expression used to generate the WHERE clause.</param>
    /// <param name="top">Optional limit on the number of returned rows.</param>
    /// <param name="orderBy">Optional expression specifying the column used for ordering.</param>
    /// <param name="ascending">Indicates whether the results should be sorted in ascending order.</param>
    /// <returns>A list of mapped <typeparamref name="T"/> entities.</returns>
    public Task<List<T>> GetAsync<T>(Expression<Func<T, bool>> where = null, int? top = null, 
        Expression<Func<T, object>> orderBy = null, bool ascending = true, int? skip = null) where T : new();

    /// <summary>
    /// Retrieves the first entity of type <typeparamref name="T"/> that matches the optional filter.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="where">Optional LINQ expression used to generate the WHERE clause.</param>
    /// <returns>The first matching <typeparamref name="T"/> entity, or <c>null</c> if none are found.</returns>
    public Task<T> GetFirstAsync<T>(Expression<Func<T, bool>> where = null) where T : new();

    /// <summary>
    /// Inserts a list of entities into the database. For large datasets, consider using <see cref="BulkAddAsync{T}"/>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="items">The collection of entities to insert.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task AddAsync<T>(List<T> items);

    /// <summary>
    /// Inserts a single entity into the database and returns the generated identity value, if any.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="item">The entity to insert.</param>
    /// <returns>
    /// The generated primary key value as <see cref="long"/> if the table uses identity keys;
    /// otherwise <c>null</c>.
    /// </returns>
    public Task<long?> AddAsync<T>(T item);

    /// <summary>
    /// Deletes records of type <typeparamref name="T"/> that match the optional filter.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="where">Optional LINQ expression used to generate the WHERE clause.</param>
    /// <returns>The number of affected rows.</returns>
    public Task<int> DeleteAsync<T>(Expression<Func<T, bool>> where = null);

    /// <summary>
    /// Updates a collection of entities in the database based on their primary keys. For large datasets, consider using <see cref="BulkUpdateAsync{T}"/>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="items">The list of entities to update.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task UpdateAsync<T>(List<T> items);

    /// <summary>
    /// Updates a single entity in the database based on its primary key.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="item">The entity to update.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task UpdateAsync<T>(T item);

    /// <summary>
    /// Executes an update on a specific column for all entities of type <typeparamref name="T"/>
    /// that match the optional filter.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="column">Expression identifying the column to update.</param>
    /// <param name="value">The new value for the column.</param>
    /// <param name="where">Optional LINQ expression used to generate the WHERE clause.</param>
    /// <returns>The number of affected rows.</returns>
    public Task<int> UpdateAsync<T>(Expression<Func<T, object>> column, object value, Expression<Func<T, bool>> where = null);

    /// <summary>
    /// Performs a high-performance bulk insert for a collection of entities.
    /// Intended for large datasets where standard INSERT operations are inefficient.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="items">The list of entities to insert.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task BulkAddAsync<T>(List<T> items);

    /// <summary>
    /// Performs a high-performance bulk update for a collection of entities
    /// using their primary keys.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="items">The list of entities to update.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task BulkUpdateAsync<T>(List<T> items);

    /// <summary>
    /// Executes a raw SQL command such as INSERT, UPDATE, or DELETE.
    /// </summary>
    /// <param name="sql">The raw SQL command to execute.</param>
    /// <param name="parameters">
    /// Optional values for the <c>@name</c> parameters in the SQL, as an object with matching properties,
    /// e.g. <c>new { id = 5 }</c>, or as a dictionary of names and values.
    /// </param>
    /// <returns>The number of affected rows.</returns>
    public Task<int> ExecuteRawCommandAsync(string sql, object parameters = null);

    /// <summary>
    /// Executes a raw SQL query and maps the result to a list of <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The target mapping type.</typeparam>
    /// <param name="sql">The raw SQL query to execute.</param>
    /// <param name="parameters">
    /// Optional values for the <c>@name</c> parameters in the SQL, as an object with matching properties,
    /// e.g. <c>new { id = 5 }</c>, or as a dictionary of names and values.
    /// </param>
    /// <returns>A list of mapped <typeparamref name="T"/> instances.</returns
    public Task<List<T>> ExecuteRawQueryAsync<T>(string sql, object parameters = null) where T : new();

    /// <summary>
    /// Executes a raw SQL query and returns the result as a list of scalar values.
    /// </summary>
    /// <typeparam name="T">The scalar result type.</typeparam>
    /// <param name="sql">The raw SQL query to execute.</param>
    /// <param name="parameters">
    /// Optional values for the <c>@name</c> parameters in the SQL, as an object with matching properties,
    /// e.g. <c>new { id = 5 }</c>, or as a dictionary of names and values.
    /// </param>
    /// <returns>A list of scalar values of type <typeparamref name="T"/>.</returns>
    public Task<List<T>> ExecuteRawQueryScalarAsync<T>(string sql, object parameters = null);
}
