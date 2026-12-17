using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenAI_API_Endpoint.Models;

namespace OpenAI_API_Endpoint.Services;

public sealed class OpenAiProxyService(HttpClient httpClient, DashboardStore dashboardStore)
{
    private const string OpenAiBaseUrl = "https://api.openai.com/v1";
    private const int StreamUsageTailBytes = 65536;

    public async Task<IReadOnlyList<ModelOption>> GetModelsAsync(CancellationToken cancellationToken)
    {
        var configuration = await dashboardStore.GetConfigurationAsync(cancellationToken);
        var apiKey = RequireApiKey(configuration);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{OpenAiBaseUrl}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var models = new List<ModelOption>();
        if (json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in data.EnumerateArray())
            {
                if (model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    var ownedBy = model.TryGetProperty("owned_by", out var owner)
                        && owner.ValueKind == JsonValueKind.String
                            ? owner.GetString()
                            : null;
                    models.Add(new ModelOption(id.GetString()!, ownedBy, new ModelPricing(0, 0, false)));
                }
            }
        }

        var dashboard = await dashboardStore.GetDashboardStateAsync(cancellationToken);
        return models
            .Select(model => new ModelOption(
                model.Id,
                model.OwnedBy,
                ModelPricingCatalog.Resolve(model.Id, dashboard.PricingByModel)))
            .Where(model => model.Pricing.InputUsdPerMillionTokens > 0
                || model.Pricing.OutputUsdPerMillionTokens > 0)
            .OrderBy(model => model.Pricing.InputUsdPerMillionTokens + model.Pricing.OutputUsdPerMillionTokens)
            .ThenBy(model => model.Pricing.InputUsdPerMillionTokens)
            .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task HandleModelsAsync(HttpContext context)
    {
        var configuration = await dashboardStore.GetConfigurationAsync(context.RequestAborted);
        var model = configuration.Model;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new
        {
            @object = "list",
            data = new[] { new { id = model, @object = "model", created = 0, owned_by = "openai" } }
        }, context.RequestAborted);
    }

    public async Task HandleChatCompletionAsync(HttpContext context)
    {
        JsonNode? parsedBody;
        try
        {
            parsedBody = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Request body must be valid JSON.");
            return;
        }

        if (parsedBody is not JsonObject requestBody)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Request body must be a JSON object.");
            return;
        }

        var configuration = await dashboardStore.GetConfigurationAsync(context.RequestAborted);
        if (string.IsNullOrEmpty(configuration.ProtectedApiKey))
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Configure OpenAI:ApiKey in appsettings.Local.json first.");
            return;
        }

        var apiKey = configuration.ProtectedApiKey;
        var streaming = requestBody["stream"] is JsonValue streamValue
            && streamValue.TryGetValue<bool>(out var streamEnabled)
            && streamEnabled;
        if (streaming)
        {
            if (requestBody["stream_options"] is not JsonObject streamOptions)
            {
                streamOptions = new JsonObject();
                requestBody["stream_options"] = streamOptions;
            }

            streamOptions["include_usage"] = true;
        }

        ApplyConfiguration(requestBody, configuration);

        HttpResponseMessage upstreamResponse;
        byte[]? bufferedErrorBody = null;
        try
        {
            upstreamResponse = await SendChatCompletionAsync(requestBody, apiKey, context.RequestAborted);
            for (var retry = 0;
                 retry < 2 && upstreamResponse.StatusCode == System.Net.HttpStatusCode.BadRequest;
                 retry++)
            {
                bufferedErrorBody = await upstreamResponse.Content.ReadAsByteArrayAsync(context.RequestAborted);
                if (!TryApplyCompatibilityFallback(requestBody, bufferedErrorBody))
                {
                    break;
                }

                upstreamResponse.Dispose();
                bufferedErrorBody = null;
                upstreamResponse = await SendChatCompletionAsync(requestBody, apiKey, context.RequestAborted);
            }
        }
        catch (HttpRequestException exception)
        {
            await RecordFailureAsync(configuration, exception.GetType().Name, context.RequestAborted);
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "Could not reach the OpenAI API.");
            return;
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await RecordFailureAsync(configuration, "Upstream request timed out.", CancellationToken.None);
            await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "The OpenAI API request timed out.");
            return;
        }

        using (upstreamResponse)
        {
            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            context.Response.ContentType = upstreamResponse.Content.Headers.ContentType?.ToString() ?? "application/json";
            context.Response.Headers.CacheControl = "no-store";

            long promptTokens = 0;
            long completionTokens = 0;
            if (streaming && upstreamResponse.IsSuccessStatusCode
                && upstreamResponse.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                var usageTail = await StreamResponseAndCaptureTailAsync(upstreamResponse, context.Response, context.RequestAborted);
                (promptTokens, completionTokens) = ParseStreamUsage(usageTail);
            }
            else
            {
                var body = bufferedErrorBody
                    ?? await upstreamResponse.Content.ReadAsByteArrayAsync(context.RequestAborted);
                if (upstreamResponse.IsSuccessStatusCode)
                {
                    (promptTokens, completionTokens) = ParseUsage(body);
                }

                context.Response.ContentLength = body.Length;
                await context.Response.Body.WriteAsync(body, context.RequestAborted);
            }

            var succeeded = upstreamResponse.IsSuccessStatusCode;
            var error = succeeded ? null : $"OpenAI returned HTTP {(int)upstreamResponse.StatusCode}.";
            await RecordUsageAsync(configuration, promptTokens, completionTokens, succeeded, error, context.RequestAborted);
        }
    }

    private async Task<HttpResponseMessage> SendChatCompletionAsync(
        JsonObject requestBody,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{OpenAiBaseUrl}/chat/completions")
        {
            Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static bool TryApplyCompatibilityFallback(JsonObject requestBody, byte[] responseBody)
    {
        try
        {
            using var json = JsonDocument.Parse(responseBody);
            if (!json.RootElement.TryGetProperty("error", out var error)
                || !error.TryGetProperty("message", out var messageElement)
                || messageElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var message = messageElement.GetString()!;
            var parameter = error.TryGetProperty("param", out var parameterElement)
                ? parameterElement.GetString()
                : null;
            if (message.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
                && message.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
                && (parameter == "max_tokens"
                    || message.Contains("Unsupported parameter", StringComparison.OrdinalIgnoreCase))
                && requestBody.TryGetPropertyValue("max_tokens", out var maxTokens))
            {
                requestBody.Remove("max_tokens");
                if (!requestBody.ContainsKey("max_completion_tokens"))
                {
                    requestBody["max_completion_tokens"] = maxTokens?.DeepClone();
                }

                return true;
            }

            if (message.Contains("Function tools with reasoning_effort are not supported", StringComparison.OrdinalIgnoreCase))
            {
                if (requestBody["reasoning_effort"] is JsonValue reasoningValue
                    && reasoningValue.TryGetValue<string>(out var reasoningEffort)
                    && reasoningEffort.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                requestBody["reasoning_effort"] = "none";
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ApplyConfiguration(JsonObject requestBody, ProviderConfiguration configuration)
    {
        requestBody["model"] = configuration.Model;
        if (requestBody["messages"] is not JsonArray messages)
        {
            return;
        }

        var instruction = configuration.Mode switch
        {
            "Ask" => "Operating mode: Ask. Answer questions and explain; do not make changes unless the caller explicitly requests them.",
            "Edit" => "Operating mode: Edit. Focus on the requested code changes and use only tools supplied and authorized by the caller.",
            "Agent" => "Operating mode: Agent. Work through the requested task in steps and use only tools supplied and authorized by the caller.",
            "Autopilot" => "Operating mode: Autopilot. Complete the requested task end-to-end without avoidable clarification; use only tools supplied and authorized by the caller.",
            _ => throw new InvalidOperationException("The configured operating mode is not supported.")
        };
        messages.Insert(0, new JsonObject
        {
            ["role"] = "system",
            ["content"] = instruction + " This endpoint does not access workspace files or execute tools itself; Visual Studio controls tool access and applies edits."
        });
    }

    private async Task RecordFailureAsync(
        ProviderConfiguration configuration,
        string error,
        CancellationToken cancellationToken)
    {
        await RecordUsageAsync(configuration, 0, 0, false, error, cancellationToken);
    }

    private Task RecordUsageAsync(
        ProviderConfiguration configuration,
        long promptTokens,
        long completionTokens,
        bool succeeded,
        string? error,
        CancellationToken cancellationToken)
    {
        var cost = (promptTokens * configuration.InputUsdPerMillionTokens
            + completionTokens * configuration.OutputUsdPerMillionTokens) / 1_000_000m;
        return dashboardStore.RecordUsageAsync(new UsageEntry(
            DateTimeOffset.UtcNow,
            configuration.Model,
            configuration.Mode,
            promptTokens,
            completionTokens,
            cost,
            succeeded,
            error), cancellationToken);
    }

    private static string RequireApiKey(ProviderConfiguration configuration)
    {
        return configuration.ProtectedApiKey
            ?? throw new InvalidOperationException("Configure OpenAI:ApiKey in appsettings.Local.json first.");
    }

    private static async Task<byte[]> StreamResponseAndCaptureTailAsync(
        HttpResponseMessage upstreamResponse,
        HttpResponse downstreamResponse,
        CancellationToken cancellationToken)
    {
        await using var source = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[8192];
        var tail = new byte[StreamUsageTailBytes];
        var tailLength = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            await downstreamResponse.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            if (read >= tail.Length)
            {
                Buffer.BlockCopy(buffer, read - tail.Length, tail, 0, tail.Length);
                tailLength = tail.Length;
            }
            else
            {
                var overflow = Math.Max(0, tailLength + read - tail.Length);
                if (overflow > 0)
                {
                    Buffer.BlockCopy(tail, overflow, tail, 0, tailLength - overflow);
                    tailLength -= overflow;
                }

                Buffer.BlockCopy(buffer, 0, tail, tailLength, read);
                tailLength += read;
            }
        }

        return tail.AsSpan(0, tailLength).ToArray();
    }

    private static (long PromptTokens, long CompletionTokens) ParseUsage(byte[] responseBody)
    {
        try
        {
            using var json = JsonDocument.Parse(responseBody);
            if (json.RootElement.TryGetProperty("usage", out var usage))
            {
                return ReadTokenCounts(usage);
            }
        }
        catch (JsonException)
        {
            return (0, 0);
        }

        return (0, 0);
    }

    private static (long PromptTokens, long CompletionTokens) ParseStreamUsage(byte[] tail)
    {
        var text = Encoding.UTF8.GetString(tail);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            var data = line.Trim();
            if (!data.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var jsonText = data[5..].Trim();
            if (jsonText == "[DONE]")
            {
                continue;
            }

            try
            {
                using var json = JsonDocument.Parse(jsonText);
                if (json.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    return ReadTokenCounts(usage);
                }
            }
            catch (JsonException)
            {
                continue;
            }
        }

        return (0, 0);
    }

    private static (long PromptTokens, long CompletionTokens) ReadTokenCounts(JsonElement usage)
    {
        var promptTokens = usage.TryGetProperty("prompt_tokens", out var prompt)
            && prompt.TryGetInt64(out var promptCount) ? promptCount : 0;
        var completionTokens = usage.TryGetProperty("completion_tokens", out var completion)
            && completion.TryGetInt64(out var completionCount) ? completionCount : 0;
        return (promptTokens, completionTokens);
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new
        {
            error = new { message, type = "endpoint_error" }
        }, context.RequestAborted);
    }
}
