using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace InventoryAssistant;

public sealed class FreeInterpreter(IHttpClientFactory clients, IConfiguration config, TimeProvider clock)
{
    private readonly object gate = new();
    private long day = -1;
    private long minute = -1;
    private int daily;
    private int perMinute;
    private DateTimeOffset retryAfter;

    internal async Task<Query?> Interpret(string message, ChatContext context, StockRow[] products, string[] branches, CancellationToken ct)
    {
        var key = config["OpenRouter:ApiKey"];
        if (string.IsNullOrWhiteSpace(key) || !ConsumeAllowance()) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model = "openrouter/free",
            max_tokens = 160,
            response_format = new { type = "json_object" },
            provider = new { data_collection = "deny", require_parameters = true, max_price = new { prompt = 0, completion = 0, request = 0 } },
            messages = new[]
            {
                new { role = "system", content = "Classify inventory questions as JSON only. Keys: kind (stock, lowStock, sales), sku (known SKU or null), branch (known name or null), days (integer 1 through 90, default 7). Use null for an unsupported request by returning kind: null. Ask for clarification by returning kind: null if product is ambiguous. You cannot execute operations." },
                new { role = "user", content = JsonSerializer.Serialize(new
                {
                    message, context, branches,
                    catalog = products.Select(item => new { item.Sku, item.Product }),
                }) },
            },
        });
        try
        {
            using var response = await clients.CreateClient("external").SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode == 429)
                {
                    var retry = response.Headers.RetryAfter;
                    var pause = retry?.Delta ?? (retry?.Date is { } date ? date - clock.GetUtcNow() : TimeSpan.FromMinutes(15));
                    Pause(pause > TimeSpan.Zero ? pause : TimeSpan.FromMinutes(1));
                }
                else if ((int)response.StatusCode >= 500) Pause(TimeSpan.FromSeconds(30));
                return null;
            }
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var content = envelope.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(content)) return null;
            using var result = JsonDocument.Parse(content);
            var fields = result.RootElement;
            var kind = fields.GetProperty("kind").GetString() switch
            {
                "stock" => QueryKind.Stock, "lowStock" => QueryKind.LowStock, "sales" => QueryKind.Sales, _ => (QueryKind?)null
            };
            var sku = fields.GetProperty("sku").GetString();
            var branch = fields.GetProperty("branch").GetString();
            var days = fields.GetProperty("days").GetInt32();
            if (kind is null || days is < 1 or > 90 || (kind == QueryKind.Stock && sku is null) ||
                (sku is not null && !products.Any(item => item.Sku == sku)) || (branch is not null && !branches.Contains(branch))) return null;
            return new(kind.Value, sku, branch, days);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && (error is HttpRequestException or OperationCanceledException))
        {
            Pause(TimeSpan.FromSeconds(30));
            return null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
            or FormatException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private void Pause(TimeSpan duration)
    {
        lock (gate)
        {
            var next = clock.GetUtcNow() + (duration > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : duration);
            if (next > retryAfter) retryAfter = next;
        }
    }

    private bool ConsumeAllowance()
    {
        lock (gate)
        {
            var current = clock.GetUtcNow();
            if (current < retryAfter) return false;
            var now = current.ToUnixTimeSeconds();
            if (day != now / 86400) { day = now / 86400; daily = 0; }
            if (minute != now / 60) { minute = now / 60; perMinute = 0; }
            if (daily >= 40 || perMinute >= 15) return false;
            daily++;
            perMinute++;
            return true;
        }
    }
}
