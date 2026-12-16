using OpenAI_API_Endpoint.Models;

namespace OpenAI_API_Endpoint.Services;

public static class ModelPricingCatalog
{
    public static IReadOnlyDictionary<string, ModelPricing> StandardRates { get; } =
        new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-6.3-astra"] = new(8m, 40m, false),
            ["gpt-6.2-astra"] = new(8m, 40m, false),
            ["gpt-6.2-sol"] = new(2m, 10m, false),
            ["gpt-6.1-terra"] = new(1m, 5m, false),
            ["gpt-6-luna"] = new(0.10m, 0.50m, false),
            ["gpt-6-astra"] = new(10m, 50m, false),
            ["gpt-6.1-sol"] = new(2m, 10m, false),
            ["gpt-6-sol"] = new(2m, 10m, false),
            ["gpt-5.6-sol"] = new(5m, 30m, false),
            ["gpt-5.6-terra"] = new(2m, 12m, false),
            ["gpt-5.6-luna"] = new(0.20m, 1.20m, false),
            ["gpt-5.5-pro"] = new(30m, 180m, false),
            ["gpt-5.5"] = new(5m, 30m, false),
            ["gpt-5.4-pro"] = new(30m, 180m, false),
            ["gpt-5.4-mini"] = new(0.75m, 4.50m, false),
            ["gpt-5.4-nano"] = new(0.20m, 1.25m, false),
            ["gpt-5.4"] = new(2.50m, 15m, false),
            ["gpt-5.2-pro"] = new(21m, 168m, false),
            ["gpt-5.2"] = new(1.75m, 14m, false),
            ["gpt-5.1"] = new(1.25m, 10m, false),
            ["gpt-4.1-mini"] = new(0.40m, 1.60m, false),
            ["gpt-4.1"] = new(2m, 8m, false),
            ["gpt-4o-mini"] = new(0.15m, 0.60m, false),
            ["gpt-4o"] = new(2.50m, 10m, false)
        };

    public static ModelPricing Resolve(string model, IReadOnlyDictionary<string, ModelPricing> configuredRates)
    {
        if (configuredRates.TryGetValue(model, out var exactRate) && IsCustom(exactRate))
        {
            return exactRate with { IsCustom = true };
        }

        var customBaseRate = configuredRates
            .Where(entry => model.StartsWith(entry.Key + "-", StringComparison.OrdinalIgnoreCase)
                && IsCustom(entry.Value))
            .OrderByDescending(entry => entry.Key.Length)
            .Select(entry => entry.Value)
            .FirstOrDefault();
        if (customBaseRate is not null)
        {
            return customBaseRate with { IsCustom = true };
        }

        var standardRate = FindStandardRate(model);
        if (standardRate is not null)
        {
            return standardRate;
        }

        if (configuredRates.TryGetValue(model, out exactRate))
        {
            return exactRate with { IsCustom = IsCustom(exactRate) };
        }

        return new ModelPricing(0, 0, false);
    }

    public static ModelPricing? FindStandardRate(string model)
    {
        if (StandardRates.TryGetValue(model, out var exactRate))
        {
            return exactRate;
        }

        return StandardRates
            .Where(entry => model.StartsWith(entry.Key + "-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.Key.Length)
            .Select(entry => entry.Value)
            .FirstOrDefault();
    }

    public static bool MatchesStandardRate(string model, decimal inputRate, decimal outputRate)
    {
        var standardRate = FindStandardRate(model);
        return standardRate is not null
            && standardRate.InputUsdPerMillionTokens == inputRate
            && standardRate.OutputUsdPerMillionTokens == outputRate;
    }

    private static bool IsCustom(ModelPricing pricing)
    {
        return pricing.IsCustom
            ?? (pricing.InputUsdPerMillionTokens != 0 || pricing.OutputUsdPerMillionTokens != 0);
    }
}
