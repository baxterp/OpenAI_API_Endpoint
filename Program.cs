using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using System.Net;
using OpenAI_API_Endpoint.Models;
using OpenAI_API_Endpoint.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddDataProtection().SetApplicationName("OpenAI_API_Endpoint");
builder.Services.AddSingleton<DashboardStore>(services => new DashboardStore(
    services.GetRequiredService<IDataProtectionProvider>(),
    services.GetRequiredService<IConfiguration>()));
builder.Services.AddHttpClient<OpenAiProxyService>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        app.Logger.LogError(exception, "Unhandled request error for {Path}.", context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await context.Response.WriteAsJsonAsync(new { error = "The server could not save or load dashboard data. Check the application logs for the request error." });
            return;
        }

        context.Response.Redirect("/Error");
    }));
}

app.Use(async (context, next) =>
{
    var remoteAddress = context.Connection.RemoteIpAddress;
    if (remoteAddress?.IsIPv4MappedToIPv6 == true)
    {
        remoteAddress = remoteAddress.MapToIPv4();
    }

    var host = context.Request.Host.Host;
    var localHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var hostAddress) && IPAddress.IsLoopback(hostAddress);
    if (remoteAddress is null || !IPAddress.IsLoopback(remoteAddress) || !localHost)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "This endpoint accepts localhost connections only." });
        return;
    }

    await next();
});

app.UseRouting();
app.UseAuthorization();
app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

app.MapGet("/api/dashboard", (DashboardStore store, CancellationToken cancellationToken) =>
    store.GetDashboardStateAsync(cancellationToken));

app.MapPost("/api/settings", async (
    UpdateConfigurationRequest request,
    DashboardStore store,
    CancellationToken cancellationToken) =>
{
    var validModes = new[] { "Ask", "Edit", "Agent", "Autopilot" };
    if (string.IsNullOrWhiteSpace(request.Model)
        || request.Model.Length > 200
        || !validModes.Contains(request.Mode, StringComparer.Ordinal)
        || request.InputUsdPerMillionTokens < 0
        || request.OutputUsdPerMillionTokens < 0
        || request.InputUsdPerMillionTokens > 100_000
        || request.OutputUsdPerMillionTokens > 100_000
        || request.ApiKey?.Length > 500)
    {
        return Results.BadRequest(new { error = "Check the model, mode, API key, and non-negative pricing values." });
    }

    await store.SaveConfigurationAsync(request, cancellationToken);
    return Results.Ok(await store.GetDashboardStateAsync(cancellationToken));
});

app.MapGet("/api/models", async (OpenAiProxyService proxy, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await proxy.GetModelsAsync(cancellationToken));
    }
    catch (InvalidOperationException)
    {
        return Results.BadRequest(new { error = "Configure OpenAI:ApiKey in appsettings.Local.json before loading models." });
    }
    catch (HttpRequestException)
    {
        return Results.Problem("OpenAI could not return the model list. Check the API key and network connection.", statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapGet("/v1/models", (OpenAiProxyService proxy, HttpContext context) => proxy.HandleModelsAsync(context));
app.MapGet("/models", (OpenAiProxyService proxy, HttpContext context) => proxy.HandleModelsAsync(context));
app.MapPost("/v1/chat/completions", (OpenAiProxyService proxy, HttpContext context) => proxy.HandleChatCompletionAsync(context));
app.MapPost("/chat/completions", (OpenAiProxyService proxy, HttpContext context) => proxy.HandleChatCompletionAsync(context));

app.Run();
