using Fulow.Application.Features.Ai.Usage;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fulow.Application.Features.Ai.Connections;

/// <summary>
/// Prices of one model of a connection, per million tokens. They replace the connection's own prices for that model.
/// </summary>
public record AiModelPrice
{
    /// <summary>Name of the model.</summary>
    public string Model { get; set; }

    /// <summary>Price of a million input tokens.</summary>
    public decimal? InputPricePerMillion { get; set; }

    /// <summary>Price of a million output tokens.</summary>
    public decimal? OutputPricePerMillion { get; set; }

    /// <summary>Price of a million input tokens read from the prompt cache; a default applies when empty.</summary>
    public decimal? CachedInputPricePerMillion { get; set; }

    /// <summary>Price of a million input tokens written to the prompt cache; a default applies when empty.</summary>
    public decimal? CacheWritePricePerMillion { get; set; }
}

/// <summary>
/// The prices a call is computed with, cache defaults included. Null is unknown.
/// </summary>
public readonly record struct AiCallPrices(decimal? Input, decimal? Output, decimal? CacheRead, decimal? CacheWrite)
{
    /// <summary>Whether a cost can be computed.</summary>
    public bool Known => Input != null && Output != null;
}

/// <summary>
/// Reads and writes <see cref="AiConnection.ModelPrices"/> and finds the prices of a model.
/// </summary>
public static partial class AiModelPrices
{
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The stored prices; empty when there are none.</summary>
    public static List<AiModelPrice> Parse(string json) => string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<AiModelPrice>>(json, _jsonOptions) ?? [];

    /// <summary>What is stored for <paramref name="prices"/>; null when there are none.</summary>
    public static string Format(IEnumerable<AiModelPrice> prices)
    {
        var list = (prices ?? []).Select(p => p with { Model = p.Model.Trim() }).ToList();

        return list.Count == 0 ? null : JsonSerializer.Serialize(list, _jsonOptions);
    }

    /// <summary>
    /// The prices of the first of <paramref name="models"/> that has its own, otherwise the connection's. Name the model
    /// that was asked for first and the one the provider reported after it. Without a name the default model is meant.
    /// </summary>
    public static AiCallPrices PricesFor(this AiConnection connection, params ReadOnlySpan<string> models)
    {
        if (connection == null)
            return default;

        var own = Parse(connection.ModelPrices);

        if (own.Count > 0)
        {
            var named = false;

            foreach (var model in models)
            {
                if (string.IsNullOrWhiteSpace(model))
                    continue;

                named = true;

                if (Find(own, model.Trim()) is { } price)
                    return Prices(connection.Provider, price.InputPricePerMillion, price.OutputPricePerMillion, price.CachedInputPricePerMillion, price.CacheWritePricePerMillion);
            }

            if (!named && Find(own, connection.DefaultModel) is { } fallback)
                return Prices(connection.Provider, fallback.InputPricePerMillion, fallback.OutputPricePerMillion, fallback.CachedInputPricePerMillion, fallback.CacheWritePricePerMillion);
        }

        return Prices(connection.Provider, connection.InputPricePerMillion, connection.OutputPricePerMillion, connection.CachedInputPricePerMillion, connection.CacheWritePricePerMillion);
    }

    private static AiCallPrices Prices(AiConnectionProvider provider, decimal? input, decimal? output, decimal? cachedInput, decimal? cacheWrite)
    {
        var (read, write) = AiCost.CachePrices(provider, input, cachedInput, cacheWrite);

        return new AiCallPrices(input, output, read, write);
    }

    // Providers answer with the dated name of a model ("gpt-5-2026-03-01" for "gpt-5"), which has the same price.
    private static AiModelPrice Find(List<AiModelPrice> prices, string model)
        => prices.Find(p => string.Equals(p.Model, model, StringComparison.OrdinalIgnoreCase))
           ?? prices.Find(p => model?.Length > p.Model.Length && model.StartsWith(p.Model, StringComparison.OrdinalIgnoreCase) && DatePattern().IsMatch(model[p.Model.Length..]));

    [GeneratedRegex(@"^[-@]\d{4}-?\d{2}-?\d{2}$")]
    private static partial Regex DatePattern();
}
