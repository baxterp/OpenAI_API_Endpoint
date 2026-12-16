namespace OpenAI_API_Endpoint.Models;

public sealed record ProviderConfiguration(
    string Model,
    string Mode,
    decimal InputUsdPerMillionTokens,
    decimal OutputUsdPerMillionTokens,
    string? ProtectedApiKey);

public sealed record UsageEntry(
    DateTimeOffset Timestamp,
    string Model,
    string Mode,
    long PromptTokens,
    long CompletionTokens,
    decimal EstimatedCostUsd,
    bool Succeeded,
    string? Error);

public sealed record UsageTotals(
    long Requests,
    long PromptTokens,
    long CompletionTokens,
    decimal EstimatedCostUsd);

public sealed record DashboardState(
    string Model,
    string Mode,
    bool ApiKeyConfigured,
    decimal InputUsdPerMillionTokens,
    decimal OutputUsdPerMillionTokens,
    IReadOnlyDictionary<string, ModelPricing> PricingByModel,
    UsageTotals Totals,
    IReadOnlyList<UsageEntry> Activity);

public sealed record ModelPricing(
    decimal InputUsdPerMillionTokens,
    decimal OutputUsdPerMillionTokens,
    bool? IsCustom = null);

public sealed record UpdateConfigurationRequest(
    string Model,
    string Mode,
    decimal InputUsdPerMillionTokens,
    decimal OutputUsdPerMillionTokens,
    string? ApiKey,
    bool ClearApiKey);

public sealed record ModelOption(string Id, string? OwnedBy, ModelPricing Pricing);
