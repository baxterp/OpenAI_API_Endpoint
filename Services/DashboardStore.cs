using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using OpenAI_API_Endpoint.Models;

namespace OpenAI_API_Endpoint.Services;

public sealed class DashboardStore
{
    private const int ActivityLimit = 250;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _protector;
    private readonly string? _configuredApiKey;
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StoreDocument? _document;

    public DashboardStore(IDataProtectionProvider dataProtectionProvider, IConfiguration configuration)
    {
        _protector = dataProtectionProvider.CreateProtector("OpenAI_API_Endpoint.ApiKey.v1");
        _configuredApiKey = configuration["OpenAI:ApiKey"];
        var configuredDataDirectory = Environment.GetEnvironmentVariable("OPENAI_ENDPOINT_DATA_DIR");
        var dataDirectory = !string.IsNullOrWhiteSpace(configuredDataDirectory)
            ? configuredDataDirectory.Trim()
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenAI API Endpoint");
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new InvalidOperationException("No dashboard data directory is available. Configure OPENAI_ENDPOINT_DATA_DIR for the application.");
        }

        _filePath = Path.Combine(dataDirectory, "dashboard-data.json");
    }

    public async Task<ProviderConfiguration> GetConfigurationAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await GetDocumentAsync(cancellationToken);
            var configuration = document.Configuration;
            EnsureLegacyPricing(document, configuration);
            var pricing = ModelPricingCatalog.Resolve(configuration.Model, document.PricingByModel);
            var apiKey = !string.IsNullOrEmpty(_configuredApiKey)
                ? _configuredApiKey
                : string.IsNullOrEmpty(configuration.ProtectedApiKey)
                    ? null
                    : _protector.Unprotect(configuration.ProtectedApiKey);

            return configuration with
            {
                InputUsdPerMillionTokens = pricing.InputUsdPerMillionTokens,
                OutputUsdPerMillionTokens = pricing.OutputUsdPerMillionTokens,
                ProtectedApiKey = apiKey
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DashboardState> GetDashboardStateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await GetDocumentAsync(cancellationToken);
            var configuration = document.Configuration;
            document.PricingByModel ??= new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase);
            EnsureLegacyPricing(document, configuration);

            var pricingByModel = ModelPricingCatalog.StandardRates.ToDictionary(
                entry => entry.Key,
                entry => entry.Value,
                StringComparer.OrdinalIgnoreCase);
            foreach (var model in document.PricingByModel.Keys)
            {
                pricingByModel[model] = ModelPricingCatalog.Resolve(model, document.PricingByModel);
            }

            var activePricing = ModelPricingCatalog.Resolve(configuration.Model, document.PricingByModel);
            pricingByModel[configuration.Model] = activePricing;

            return new DashboardState(
                configuration.Model,
                configuration.Mode,
                !string.IsNullOrEmpty(configuration.ProtectedApiKey) || !string.IsNullOrEmpty(_configuredApiKey),
                activePricing.InputUsdPerMillionTokens,
                activePricing.OutputUsdPerMillionTokens,
                pricingByModel,
                document.Totals,
                document.Activity);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveConfigurationAsync(
        UpdateConfigurationRequest request,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await GetDocumentAsync(cancellationToken);
            var protectedApiKey = document.Configuration.ProtectedApiKey;
            if (request.ClearApiKey)
            {
                protectedApiKey = null;
            }
            else if (!string.IsNullOrWhiteSpace(request.ApiKey))
            {
                protectedApiKey = _protector.Protect(request.ApiKey.Trim());
            }

            document.Configuration = new ProviderConfiguration(
                request.Model.Trim(),
                request.Mode,
                request.InputUsdPerMillionTokens,
                request.OutputUsdPerMillionTokens,
                protectedApiKey);
            document.PricingByModel ??= new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase);
            document.PricingByModel[request.Model.Trim()] = new ModelPricing(
                request.InputUsdPerMillionTokens,
                request.OutputUsdPerMillionTokens,
                !ModelPricingCatalog.MatchesStandardRate(
                    request.Model.Trim(),
                    request.InputUsdPerMillionTokens,
                    request.OutputUsdPerMillionTokens));
            await SaveDocumentAsync(document, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordUsageAsync(UsageEntry entry, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await GetDocumentAsync(cancellationToken);
            document.Totals = new UsageTotals(
                document.Totals.Requests + 1,
                document.Totals.PromptTokens + entry.PromptTokens,
                document.Totals.CompletionTokens + entry.CompletionTokens,
                document.Totals.EstimatedCostUsd + entry.EstimatedCostUsd);
            document.Activity.Insert(0, entry);
            if (document.Activity.Count > ActivityLimit)
            {
                document.Activity.RemoveRange(ActivityLimit, document.Activity.Count - ActivityLimit);
            }

            await SaveDocumentAsync(document, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoreDocument> GetDocumentAsync(CancellationToken cancellationToken)
    {
        if (_document is not null)
        {
            return _document;
        }

        if (!File.Exists(_filePath))
        {
            _document = new StoreDocument();
            return _document;
        }

        var json = await File.ReadAllTextAsync(_filePath, cancellationToken);
        _document = JsonSerializer.Deserialize<StoreDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("The endpoint dashboard data file is empty or invalid.");
        return _document;
    }

    private static void EnsureLegacyPricing(StoreDocument document, ProviderConfiguration configuration)
    {
        document.PricingByModel ??= new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase);
        if (!document.PricingByModel.ContainsKey(configuration.Model)
            && (configuration.InputUsdPerMillionTokens != 0 || configuration.OutputUsdPerMillionTokens != 0))
        {
            document.PricingByModel[configuration.Model] = new ModelPricing(
                configuration.InputUsdPerMillionTokens,
                configuration.OutputUsdPerMillionTokens,
                true);
        }
    }

    private async Task SaveDocumentAsync(StoreDocument document, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath)
            ?? throw new InvalidOperationException("The endpoint data directory could not be determined.");
        try
        {
            Directory.CreateDirectory(directory);
            var temporaryPath = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(document, JsonOptions);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
            File.Move(temporaryPath, _filePath, overwrite: true);
            _document = document;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new UnauthorizedAccessException(
                $"The endpoint cannot write its dashboard data directory '{directory}'. Configure OPENAI_ENDPOINT_DATA_DIR for the IIS application and grant its application-pool identity Modify permission on that directory.",
                exception);
        }
    }

    private sealed class StoreDocument
    {
        public ProviderConfiguration Configuration { get; set; } = new(
            "gpt-4.1-mini", "Agent", 0, 0, null);

        public Dictionary<string, ModelPricing> PricingByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public UsageTotals Totals { get; set; } = new(0, 0, 0, 0);

        public List<UsageEntry> Activity { get; set; } = [];
    }
}
