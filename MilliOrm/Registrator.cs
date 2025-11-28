using Microsoft.Extensions.DependencyInjection;

namespace MilliOrm;

public static class Registrator
{
    /// <summary>
    /// Registers the MilliOrm <see cref="IDatabase"/> implementation in the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection to register services into.</param>
    /// <param name="conString">The SQL Server connection string used by the ORM.</param>
    /// <param name="pluralizeTableNames">
    /// Indicates whether table names should be automatically pluralized when resolving entity mappings.
    /// </param>
    /// <returns>The same <see cref="IServiceCollection"/> instance for chaining further registrations.</returns>
    /// <remarks>
    /// This method registers <see cref="IDatabase"/> with a scoped lifetime, meaning a new instance is
    /// created per request or per dependency injection scope.
    /// </remarks>
    /// <example>
    /// <code>
    /// var builder = WebApplication.CreateBuilder(args);
    /// builder.Services.AddMilliOrm(builder.Configuration.GetConnectionString("Default"));
    /// </code>
    /// </example>
    public static IServiceCollection AddMilliOrm(this IServiceCollection services, string conString, bool pluralizeTableNames = false)
    {
        services.AddScoped<IDatabase, Database>(x => new Database(conString, pluralizeTableNames));

        return services;
    }
}
