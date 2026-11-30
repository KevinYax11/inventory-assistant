using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InventoryAssistant;

public sealed partial class WhatsApp
{
    private readonly bool enabled;
    private readonly byte[] signingKey;
    private readonly string verificationToken;
    private readonly string accessToken;
    private readonly string phoneNumberId;
    private readonly string graphVersion;
    private readonly Dictionary<string, SemaphoreSlim> permittedSenders;
    private readonly bool allowExternalModel;
    private readonly int responseLimit;
    private readonly Inventory inventory;
    private readonly Conversation conversation;
    private readonly IHttpClientFactory clients;
    private readonly TimeProvider clock;
    private readonly ILogger<WhatsApp> logger;

    public WhatsApp(IConfiguration config, Inventory inventory, Conversation conversation, IHttpClientFactory clients,
        TimeProvider clock, ILogger<WhatsApp> logger)
    {
        this.inventory = inventory;
        this.conversation = conversation;
        this.clients = clients;
        this.clock = clock;
        this.logger = logger;
        enabled = config.GetValue<bool>("WhatsApp:Enabled");
        signingKey = Encoding.UTF8.GetBytes(config["WhatsApp:AppSecret"] ?? "");
        verificationToken = config["WhatsApp:VerifyToken"] ?? "";
        accessToken = config["WhatsApp:AccessToken"] ?? "";
        phoneNumberId = config["WhatsApp:PhoneNumberId"] ?? "";
        graphVersion = config["WhatsApp:GraphVersion"] ?? "v27.0";
        allowExternalModel = config.GetValue<bool>("WhatsApp:AllowExternalModel");
        responseLimit = config.GetValue("WhatsApp:ResponseLimit", 800);
        permittedSenders = (config["WhatsApp:AllowedSenders"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToDictionary(sender => sender, _ => new SemaphoreSlim(1, 1), StringComparer.Ordinal);

        if (enabled && (signingKey.Length < 16 || verificationToken.Length < 24 || string.IsNullOrWhiteSpace(accessToken) ||
            !Digits().IsMatch(phoneNumberId) || !Version().IsMatch(graphVersion) || permittedSenders.Count == 0 ||
            permittedSenders.Keys.Any(sender => !Digits().IsMatch(sender)) || responseLimit is < 1 or > 900))
            throw new InvalidOperationException("WhatsApp settings are incomplete or invalid. See the README.");
    }

    public IResult Verify(HttpRequest request)
    {
        if (!enabled) return Results.NotFound();
        var query = request.Query;
        var challenge = query["hub.challenge"].ToString();
        return query["hub.mode"] == "subscribe" && challenge.Length is > 0 and <= 128 &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(query["hub.verify_token"].ToString()), Encoding.UTF8.GetBytes(verificationToken))
            ? Results.Text(challenge, "text/plain") : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    public async Task<IResult> Receive(HttpRequest request, CancellationToken ct)
    {
        if (!enabled) return Results.NotFound();
        const int maxBody = 64 * 1024;
        if (request.ContentLength > maxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var buffer = new MemoryStream();
        var segment = new byte[4096];
        int read;
        while ((read = await request.Body.ReadAsync(segment, ct)) > 0)
        {
            if (buffer.Length + read > maxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            buffer.Write(segment, 0, read);
        }
        var payload = buffer.ToArray();
        if (!ValidSignature(request.Headers["X-Hub-Signature-256"].ToString(), payload))
            return Results.StatusCode(StatusCodes.Status401Unauthorized);

        Notification? notification;
        try { notification = JsonSerializer.Deserialize<Notification>(payload, JsonSerializerOptions.Web); }
        catch (JsonException) { return Results.BadRequest(); }

        var retryNeeded = false;
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        foreach (var change in (notification?.Entry ?? []).SelectMany(entry => entry.Changes ?? []))
        {
            if (change.Field != "messages" || change.Value?.Metadata?.PhoneNumberId != phoneNumberId) continue;
            foreach (var message in change.Value.Messages ?? [])
            {
                if (message.Type != "text" || message.From is null || !permittedSenders.TryGetValue(message.From, out var senderGate) ||
                    string.IsNullOrWhiteSpace(message.Id) || message.Id.Length > 256 ||
                    string.IsNullOrWhiteSpace(message.Text?.Body) || message.Text.Body.Length > Conversation.MaxMessageLength ||
                    !long.TryParse(message.Timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var received) ||
                    received < now - 23 * 3600 || received > now + 300) continue;

                await senderGate.WaitAsync(ct);
                try
                {
                    if (!await inventory.Claim(message.Id, ct)) continue;
                    var sessionId = Convert.ToHexString(HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(message.From)));
                    var outboundAttempted = false;
                    try
                    {
                        var context = await inventory.Context(sessionId, ct);
                        var reply = await conversation.Reply(new(message.Text.Body, context), allowExternalModel, ct);
                        if (!await inventory.ReserveResponse(responseLimit, ct))
                        {
                            await inventory.Finish(message.Id, sessionId, context ?? new(null, null), ct);
                            continue;
                        }
                        outboundAttempted = true;
                        var delivery = await Send(message.From, reply.Answer, ct);
                        if (delivery == Delivery.Retry)
                        {
                            await inventory.Release(message.Id, ct);
                            retryNeeded = true;
                        }
                        else
                            await inventory.Finish(message.Id, sessionId,
                                delivery == Delivery.Accepted ? reply.Context : context ?? new(null, null), ct);
                    }
                    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
                    {
                        if (!outboundAttempted)
                        {
                            await inventory.Release(message.Id, CancellationToken.None);
                            if (ct.IsCancellationRequested) throw;
                            retryNeeded = true;
                            continue;
                        }
                        // An interrupted send has an unknown delivery outcome. Suppress automatic resends.
                        await inventory.Finish(message.Id, sessionId, new(null, null), CancellationToken.None);
                        logger.LogWarning("WhatsApp response outcome was unknown after an interrupted request.");
                    }
                }
                finally
                {
                    senderGate.Release();
                }
            }
        }
        return retryNeeded ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok();
    }

    private bool ValidSignature(string signature, byte[] payload)
    {
        if (!signature.StartsWith("sha256=", StringComparison.Ordinal) || signature.Length != 71) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature[7..]), HMACSHA256.HashData(signingKey, payload));
        }
        catch (FormatException) { return false; }
    }

    private enum Delivery { Accepted, Reject, Retry }

    private async Task<Delivery> Send(string sender, string answer, CancellationToken ct)
    {
        using var outbound = new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/{graphVersion}/{phoneNumberId}/messages");
        outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        outbound.Content = JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            to = sender,
            type = "text",
            text = new { body = answer, preview_url = false }
        });
        using var response = await clients.CreateClient("external").SendAsync(outbound, ct);
        if (response.IsSuccessStatusCode) return Delivery.Accepted;
        logger.LogWarning("WhatsApp Graph API rejected a response with status {Status}.", (int)response.StatusCode);
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) return Delivery.Retry;
        // Permanent authorization and request errors require operator action.
        return Delivery.Reject;
    }

    private sealed record Notification(Entry[]? Entry);
    private sealed record Entry(Change[]? Changes);
    private sealed record Change(string? Field, Value? Value);
    private sealed record Value(Metadata? Metadata, InboundMessage[]? Messages);
    private sealed record Metadata([property: System.Text.Json.Serialization.JsonPropertyName("phone_number_id")] string? PhoneNumberId);
    private sealed record InboundMessage(string? Id, string? From, string? Type, string? Timestamp, MessageBody? Text);
    private sealed record MessageBody(string? Body);

    [GeneratedRegex(@"^\d{6,20}$", RegexOptions.CultureInvariant | RegexOptions.ECMAScript)]
    private static partial Regex Digits();
    [GeneratedRegex(@"^v[1-9]\d{0,2}\.0$", RegexOptions.CultureInvariant)]
    private static partial Regex Version();
}
