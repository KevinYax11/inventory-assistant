using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryAssistant;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

public sealed class ConsultationTests : IDisposable
{
    private const string Sender = "50255550101";
    private const string NumberId = "160000000001";
    private const string AppSecret = "temporary-test-app-secret-only";
    private const string VerifyToken = "temporary-test-verification-token";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 16, 30, 0, TimeSpan.Zero);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inventory-test-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> replies = new();
    private readonly ConcurrentQueue<string> modelRequests = new();
    private readonly ConcurrentQueue<HttpStatusCode> status = new();
    private WebApplicationFactory<Program>? factory;

    [Fact]
    public async Task ContextCarriesProductIntoTheNextBranch()
    {
        using var client = Start();
        var first = await Chat(client, "¿Cuántos FO-120 quedan en Xela?");
        var next = await Chat(client, "¿Y en la otra sucursal?", first.Context);
        Assert.Equal(8, Assert.Single(first.Rows).Available);
        Assert.Equal(21, Assert.Single(next.Rows).Available);
        Assert.Equal("Totonicapán", next.Context.Branch);
        Assert.Equal("FO-120", next.Context.Sku);
        var ambiguous = await Chat(client, "¿Cuántos filtros de aceite quedan?");
        Assert.Contains("FO-120", ambiguous.Answer);
        Assert.Contains("FO-180", ambiguous.Answer);
        Assert.Empty(ambiguous.Rows);
    }

    [Fact]
    public async Task LedgerProvidesLowStockAndSalesAcrossBranches()
    {
        using var client = Start();
        var low = await Chat(client, "¿Qué debo reponer?");
        Assert.Equal(4, low.Rows.Count);
        Assert.All(low.Rows, row => Assert.True(row.Available < row.Minimum));
        var sales = await Chat(client, "¿Qué se vendió más en los últimos 7 días?");
        Assert.Contains("BU-420): 40", sales.Answer);
        Assert.Equal(7, sales.Days);
        var recent = await Chat(client, "Ventas de los últimos 1 días");
        Assert.Contains("No hay ventas", recent.Answer);
    }

    [Fact]
    public async Task UnknownSkuAndWriteRequestsDoNotChangeInventory()
    {
        using var client = Start();
        var request = await Chat(client, "Actualiza FO-120 a cien.");
        Assert.Contains("lectura", request.Answer);
        Assert.Empty((await Chat(client, "¿Hay FO-999?")).Rows);
        Assert.Equal(8, Assert.Single((await Chat(client, "FO-120 en Xela")).Rows).Available);
        using var invalid = await client.PostAsJsonAsync("/api/chat", new { message = new string('a', 501) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task DisabledWhatsAppHasNoPublicCallback()
    {
        using var client = Start(whatsapp: false);
        using var response = await client.GetAsync($"/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token={VerifyToken}&hub.challenge=123");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MetaHandshakeRequiresTheCorrectVerificationToken()
    {
        using var client = Start();
        using var invalid = await client.GetAsync("/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=123");
        using var accepted = await client.GetAsync($"/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token={VerifyToken}&hub.challenge=123");
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
        Assert.Equal("123", await accepted.Content.ReadAsStringAsync());
        Assert.True(accepted.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task WebhookRejectsInvalidSignaturesAndSkipsUnlistedSenders()
    {
        using var client = Start();
        using var invalid = await Event(client, "message-1", "FO-120 en Xela", signingSecret: "wrong");
        using var skipped = await Event(client, "message-2", "FO-120 en Xela", sender: "50255550102");
        using var stale = await Event(client, "message-3", "FO-120 en Xela", time: Now.AddHours(-24));
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Empty(replies);
    }

    [Fact]
    public async Task SignedWebhookRepliesOnceAndUsesThePreviousContext()
    {
        using var client = Start();
        using var first = await Event(client, "message-1", "FO-120 en Xela");
        using var duplicate = await Event(client, "message-1", "FO-120 en Xela");
        using var followUp = await Event(client, "message-2", "¿Y en la otra sucursal?");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        Assert.Collection(replies,
            answer => Assert.Contains("Xela: 8 unidades", answer),
            answer => Assert.Contains("Totonicapán: 21 unidades", answer));
    }

    [Fact]
    public async Task TransientGraphRejectionCanBeRetriedAndCountsAgainstTheBudget()
    {
        using var client = Start(responseLimit: 2);
        status.Enqueue(HttpStatusCode.TooManyRequests);
        using var first = await Event(client, "message-1", "FO-120 en Xela");
        using var repeat = await Event(client, "message-1", "FO-120 en Xela");
        using var exhausted = await Event(client, "message-2", "FO-120 en Xela");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(HttpStatusCode.OK, exhausted.StatusCode);
        Assert.Equal(2, replies.Count);
    }

    [Fact]
    public async Task FreeModelCanInterpretAQueryButCannotChooseTheStockCount()
    {
        using var client = Start(modelReply: """
            {"kind":"stock","sku":"FO-120","branch":"Xela","days":7,"available":999}
            """);
        var answer = await Chat(client, "Necesito verificar si puedo entregar el pedido del taller.");
        Assert.Equal("openrouter", answer.Method);
        Assert.Equal(8, Assert.Single(answer.Rows).Available);
        Assert.DoesNotContain("999", answer.Answer);
        Assert.Single(modelRequests);
    }

    [Fact]
    public async Task InvalidModelSelectionFallsBackToLocalHelp()
    {
        using var client = Start(modelReply: """
            {"kind":"stock","sku":"ZZ-999","branch":"unknown","days":7}
            """);
        var answer = await Chat(client, "Necesito verificar si puedo entregar el pedido del taller.");
        Assert.Equal("local", answer.Method);
        Assert.Empty(answer.Rows);
        Assert.Single(modelRequests);
    }

    [Fact]
    public async Task WhatsAppCanOptInToTheSameFreeInterpreter()
    {
        using var client = Start(modelReply: """
            {"kind":"stock","sku":"FO-120","branch":"Xela","days":7}
            """, allowExternalOnWhatsApp: true);
        using var response = await Event(client, "message-1", "Necesito verificar si puedo entregar el pedido del taller.");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Xela: 8 unidades", Assert.Single(replies));
        Assert.DoesNotContain(Sender, Assert.Single(modelRequests));
    }

    [Fact]
    public async Task FollowUpsPreserveQueryKindAndAllowChangingThePeriod()
    {
        using var client = Start();
        var initial = await Chat(client, "¿Cuánto se vendió de FO-120 en Xela en los últimos 7 días?");
        var delta = await Chat(client, "¿Y en los últimos 30 días?", initial.Context);
        Assert.Equal(30, delta.Days);
        Assert.Equal("FO-120", delta.Context.Sku);
        Assert.Equal("Xela", delta.Context.Branch);
        Assert.Equal(12, Assert.Single(delta.Rows).Sold);
        var moved = await Chat(client, "¿Y en la otra sucursal?", delta.Context);
        Assert.Equal(30, moved.Days);
        Assert.Equal(9, Assert.Single(moved.Rows).Sold);
    }

    [Fact]
    public async Task WhatsAppKeepsTheSalesPeriodInItsStoredContext()
    {
        using var client = Start();
        using var first = await Event(client, "message-1", "¿Cuánto se vendió de FO-120 en Xela en los últimos 30 días?");
        using var followUp = await Event(client, "message-2", "¿Y en la otra sucursal?");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        Assert.Collection(replies,
            answer => Assert.Contains("Xela en los últimos 30 días", answer),
            answer => Assert.Contains("Totonicapán en los últimos 30 días", answer));
    }

    [Fact]
    public async Task RateLimitedModelPausesWhileLocalQueriesContinue()
    {
        using var client = Start(modelReply: "unused", providerRateLimited: true);
        var first = await Chat(client, "Necesito verificar si puedo entregar el pedido del taller.");
        var second = await Chat(client, "Describe las posibilidades para ese pedido.");
        var supported = await Chat(client, "FO-120 en Xela");
        Assert.Equal("local", first.Method);
        Assert.Equal("local", second.Method);
        Assert.Single(modelRequests);
        Assert.Equal(8, Assert.Single(supported.Rows).Available);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyChatMessagesAreRejected(string message)
    {
        using var client = Start();
        using var response = await client.PostAsJsonAsync("/api/chat", new ChatRequest(message, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("1 a 500", problem.GetProperty("error").GetString());
        Assert.Empty(modelRequests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    public async Task SalesQueriesRejectOutOfRangeWindows(int days)
    {
        using var client = Start();
        var answer = await Chat(client, $"¿Qué se vendió en los últimos {days} días?");

        Assert.Contains("1 a 90 días", answer.Answer);
        Assert.Empty(answer.Rows);
    }

    [Fact]
    public async Task PublicInventoryReturnsBothBranchesAndStockThresholds()
    {
        using var client = Start();
        using var response = await client.GetAsync("/api/inventory");
        response.EnsureSuccessStatusCode();
        var inventory = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = inventory.GetProperty("items").EnumerateArray().ToArray();

        Assert.Equal(12, rows.Length);
        var xelaFilter = Assert.Single(rows, row =>
            row.GetProperty("sku").GetString() == "FO-120" && row.GetProperty("branch").GetString() == "Xela");
        Assert.Equal(8, xelaFilter.GetProperty("available").GetInt32());
        Assert.Equal(10, xelaFilter.GetProperty("minimum").GetInt32());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task InventoryStaysAvailableAfterTheChatQuotaIsReached()
    {
        using var client = Start();
        for (var index = 0; index < 20; index++)
        {
            using var accepted = await client.PostAsJsonAsync("/api/chat", new ChatRequest("FO-120 en Xela", null));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync("/api/chat", new ChatRequest("FO-120 en Xela", null));
        using var inventory = await client.GetAsync("/api/inventory");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inventory.StatusCode);
    }

    [Fact]
    public async Task ConcurrentWebhookRetriesSendOneReply()
    {
        using var client = Start();
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Event(client, "simultaneous-retry", "FO-120 en Xela")));

        foreach (var response in results)
        {
            using (response)
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Contains("Xela: 8 unidades", Assert.Single(replies));
    }

    [Fact]
    public async Task PermanentGraphRejectionDoesNotResendOrSaveFailedContext()
    {
        using var client = Start();
        status.Enqueue(HttpStatusCode.Forbidden);

        using var rejected = await Event(client, "message-1", "FO-120 en Xela");
        using var duplicate = await Event(client, "message-1", "FO-120 en Xela");
        using var followUp = await Event(client, "message-2", "¿Y en la otra sucursal?");

        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        Assert.Collection(replies,
            answer => Assert.Contains("Xela: 8 unidades", answer),
            answer => Assert.Contains("¿Quieres consultar Xela o Totonicapán?", answer));
    }

    [Fact]
    public async Task WhatsAppUsesLocalInterpretationUnlessExplicitlyEnabled()
    {
        using var client = Start(modelReply: """
            {"kind":"stock","sku":"FO-120","branch":"Xela","days":7}
            """);
        using var accepted = await Event(client, "message-1", "Necesito verificar si puedo entregar el pedido del taller.");

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Single(replies);
        Assert.Empty(modelRequests);
    }

    private HttpClient Start(bool whatsapp = true, int responseLimit = 800, string? modelReply = null,
        bool allowExternalOnWhatsApp = false, bool providerRateLimited = false)
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = Path.Combine(directory, "inventory.db"),
                ["OpenRouter:ApiKey"] = modelReply is null ? "" : "temporary-test-model-key",
                ["WhatsApp:AllowExternalModel"] = allowExternalOnWhatsApp.ToString(),
                ["WhatsApp:Enabled"] = whatsapp.ToString(),
                ["WhatsApp:AppSecret"] = AppSecret,
                ["WhatsApp:VerifyToken"] = VerifyToken,
                ["WhatsApp:AccessToken"] = "temporary-test-token",
                ["WhatsApp:PhoneNumberId"] = NumberId,
                ["WhatsApp:AllowedSenders"] = Sender,
                ["WhatsApp:ResponseLimit"] = responseLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
            host.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FrozenTime());
                services.AddHttpClient("external").ConfigurePrimaryHttpMessageHandler(() => new ExternalStub(replies, status, modelRequests, modelReply, providerRateLimited));
            });
        });
        return factory.CreateClient();
    }

    private static async Task<ChatReply> Chat(HttpClient client, string message, ChatContext? context = null)
    {
        using var response = await client.PostAsJsonAsync("/api/chat", new ChatRequest(message, context));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ChatReply>())!;
    }

    private static async Task<HttpResponseMessage> Event(HttpClient client, string id, string body,
        string sender = Sender, string signingSecret = AppSecret, DateTimeOffset? time = null)
    {
        var payload = JsonSerializer.Serialize(new { entry = new[] { new { changes = new[] { new
        {
            field = "messages",
            value = new
            {
                metadata = new { phone_number_id = NumberId },
                messages = new[] { new { id, from = sender, type = "text", timestamp = (time ?? Now).ToUnixTimeSeconds().ToString(), text = new { body } } },
            }
        } } } } });
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), Encoding.UTF8.GetBytes(payload)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/whatsapp") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + signature);
        return await client.SendAsync(request);
    }

    public void Dispose()
    {
        factory?.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class FrozenTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ExternalStub(ConcurrentQueue<string> output, ConcurrentQueue<HttpStatusCode> status,
        ConcurrentQueue<string> modelRequests, string? modelReply, bool providerRateLimited) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "openrouter.ai")
            {
                Assert.Equal("temporary-test-model-key", request.Headers.Authorization?.Parameter);
                var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
                modelRequests.Enqueue(raw);
                using var json = JsonDocument.Parse(raw);
                Assert.Equal("openrouter/free", json.RootElement.GetProperty("model").GetString());
                var provider = json.RootElement.GetProperty("provider");
                Assert.Equal("deny", provider.GetProperty("data_collection").GetString());
                Assert.All(provider.GetProperty("max_price").EnumerateObject(), item => Assert.Equal(0, item.Value.GetInt32()));
                if (providerRateLimited)
                {
                    var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    rateLimited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(20));
                    return rateLimited;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { choices = new[] { new { message = new { content = modelReply } } } })
                };
            }
            Assert.Equal($"https://graph.facebook.com/v27.0/{NumberId}/messages", request.RequestUri.AbsoluteUri);
            Assert.Equal("temporary-test-token", request.Headers.Authorization?.Parameter);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.Equal(Sender, body.GetProperty("to").GetString());
            Assert.Equal("text", body.GetProperty("type").GetString());
            output.Enqueue(body.GetProperty("text").GetProperty("body").GetString()!);
            return new HttpResponseMessage(status.TryDequeue(out var code) ? code : HttpStatusCode.OK);
        }
    }
}
