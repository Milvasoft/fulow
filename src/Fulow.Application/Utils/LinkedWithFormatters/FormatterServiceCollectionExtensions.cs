using Microsoft.Extensions.DependencyInjection;
using Milvasoft.Attributes.Annotations;
using System.Reflection;

namespace Fulow.Application.Utils.LinkedWithFormatters;

/// <summary>
/// Formatter service collection extensions.
/// </summary>
public static class FormatterServiceCollectionExtensions
{
    /// <summary>
    /// Add linked with formatters to service collection.
    /// </summary>
    /// <param name="services"></param>
    /// <param name="assemblies"></param>
    /// <returns></returns>
    public static IServiceCollection AddLinkedWithFormatters(this IServiceCollection services, params Assembly[] assemblies)
    {
        services.AddMilvaLinkedWithFormatters(assemblies);
        services.AddKeyedScoped<ILinkedWithFormatter, ByteArrayToBase64Formatter>(ByteArrayToBase64Formatter.FormatterName);
        services.AddKeyedScoped<ILinkedWithFormatter, ExistsNotFormatter>(ExistsNotFormatter.FormatterName);
        services.AddKeyedScoped<ILinkedWithFormatter, PageNameTranslateFormatter>(PageNameTranslateFormatter.FormatterName);
        services.AddKeyedScoped<ILinkedWithFormatter, LanguageIdNameFormatter>(LanguageIdNameFormatter.FormatterName);

        return services;
    }

    /// <summary>
    /// Add linked with formatters to service collection.
    /// </summary>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddFetchers(this IServiceCollection services)
    {
        services.AddMilvaOptionsDataFetchers();
        services.AddKeyedScoped<IOptionsDataFetcher, LookupFetcher>(LookupFetcher.FetcherName);

        return services;
    }
}
