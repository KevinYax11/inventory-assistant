using System.Threading.RateLimiting;
using InventoryAssistant;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024);
builder.Configuration.AddEnvironmentVariables(prefix: "INVENTORY_");
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(service => new Inventory(
    builder.Configuration["Database:Path"] ?? Path.Combine(builder.Environment.ContentRootPath, ".local", "inventory.db"),
    service.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<Conversation>();
builder.Services.AddSingleton<FreeInterpreter>();
builder.Services.AddSingleton<WhatsApp>();
builder.Services.AddHttpClient("external", client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);
    client.MaxResponseContentBufferSize = 128 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("chat", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var app = builder.Build();
_ = app.Services.GetRequiredService<WhatsApp>();
await app.Services.GetRequiredService<Inventory>().Initialize();

app.UseExceptionHandler(error => error.Run(async context =>
    await Results.Problem("The request could not be completed.").ExecuteAsync(context)));
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
app.MapGet("/api/inventory", async (Inventory database, CancellationToken ct) => Results.Ok(await database.Snapshot(ct)));
app.MapPost("/api/chat", async (ChatRequest input, Conversation conversation, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(input.Message) || input.Message.Length > Conversation.MaxMessageLength ||
        input.Context?.Sku?.Length > 32 || input.Context?.Branch?.Length > 64)
        return Results.BadRequest(new { error = "Escribe un mensaje de 1 a 500 caracteres." });
    return Results.Ok(await conversation.Reply(input, allowExternalModel: true, ct));
}).RequireRateLimiting("chat");

app.MapGet("/webhooks/whatsapp", (HttpRequest request, WhatsApp whatsapp) =>
{
    request.HttpContext.Response.Headers.CacheControl = "no-store";
    return whatsapp.Verify(request);
});
app.MapPost("/webhooks/whatsapp", (HttpRequest request, WhatsApp whatsapp, CancellationToken ct) =>
    whatsapp.Receive(request, ct));

app.Run();

public partial class Program;
