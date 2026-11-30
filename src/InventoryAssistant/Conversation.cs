using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InventoryAssistant;

public sealed partial class Conversation(Inventory inventory, FreeInterpreter ai)
{
    public const int MaxMessageLength = 500;

    public async Task<ChatReply> Reply(ChatRequest request, bool allowExternalModel, CancellationToken ct)
    {
        var catalog = (await inventory.Snapshot(ct)).Items;
        var products = catalog.DistinctBy(item => item.Sku).ToArray();
        var branches = catalog.Select(item => item.Branch).Distinct().ToArray();
        var priorKind = ParseKind(request.Context?.Kind);
        var context = new ChatContext(products.Any(item => item.Sku == request.Context?.Sku) ? request.Context!.Sku : null,
            branches.Contains(request.Context?.Branch) ? request.Context!.Branch : null, priorKind?.ToString(),
            request.Context?.Days is >= 1 and <= 90 ? request.Context.Days : null);
        var text = Normalize(request.Message ?? string.Empty);
        if (text.Length == 0) return Help(context);

        if (WriteIntent().IsMatch(text))
            return Say("Puedo consultar el inventario. Esta conversación solo tiene acceso de lectura.", context);
        var branch = text.Contains("totonicapan") || text.Contains("toto") ? "Totonicapán"
            : text.Contains("xela") || text.Contains("quetzaltenango") ? "Xela" : null;
        if (text.Contains("otra sucursal") && branch is null)
        {
            if (context.Branch is null) return Say("¿Quieres consultar Xela o Totonicapán?", context);
            branch = branches.Single(name => name != context.Branch);
        }
        var allBranches = text.Contains("ambas") || text.Contains("todas las sucursales");
        var duration = Window().Match(text);
        var followUp = text.StartsWith("y ", StringComparison.Ordinal) || text.Contains("otra sucursal") ||
            text.Contains("del mismo") || text.Contains("de ese") || allBranches ||
            text is "cuantos quedan" or "cuantas quedan" ||
            (branch is not null && text.StartsWith("en ", StringComparison.Ordinal)) ||
            (duration.Success && priorKind == QueryKind.Sales && text.StartsWith("en ", StringComparison.Ordinal));
        var sku = FindProducts(text, products);
        if (sku.Length > 1)
        {
            var choices = string.Join(" o ", sku.Select(item => $"{item.Product} ({item.Sku})"));
            return Say($"¿Te refieres a {choices}?", context with { Sku = null, Branch = branch ?? context.Branch });
        }
        var code = sku.FirstOrDefault()?.Sku ?? (followUp ? context.Sku : null);
        branch = allBranches ? null : branch ?? (followUp || code is not null ? context.Branch : null);
        var explicitKind = GetKind(text);
        var kind = explicitKind ?? (followUp ? priorKind : null) ?? QueryKind.Stock;
        var days = followUp ? context.Days ?? 7 : 7;
        if (duration.Success && (!int.TryParse(duration.Groups[1].Value, out days) || days is < 1 or > 90))
            return Say("Puedo consultar ventas de los últimos 1 a 90 días. ¿Qué período quieres revisar?", context);

        if (sku.Length == 0 && SkuPattern().IsMatch(text))
            return Say("No encontré ese SKU. Revisa el código y vuelve a enviarlo.", context);
        if (code is not null || kind is QueryKind.LowStock or QueryKind.Sales)
            return await Answer(new(kind, code, branch, days), "local", ct);

        // Both channels can opt in explicitly. The provider only selects a predefined read query.
        if (allowExternalModel && await ai.Interpret(request.Message!, context, products, branches, ct) is { } inferred)
            return await Answer(inferred, "openrouter", ct);

        return Help(context);
    }

    private async Task<ChatReply> Answer(Query query, string method, CancellationToken ct)
    {
        var rows = await inventory.Execute(query, ct);
        var context = new ChatContext(query.Sku, query.Branch, query.Kind.ToString(), query.Kind == QueryKind.Sales ? query.Days : null);
        var location = query.Branch is null ? "las dos sucursales" : query.Branch;
        if (rows.Count == 0)
            return new(query.Kind == QueryKind.LowStock ? $"No hay productos por debajo del mínimo en {location}." :
                $"No encontré registros para esa consulta en {location}.", context, [], null, method);

        if (query.Kind == QueryKind.LowStock)
        {
            var lines = rows.Select(row => $"{row.Branch}: {row.Product} ({row.Sku}), {row.Available} disponibles, mínimo {row.Minimum}.");
            return new($"Productos por debajo del mínimo en {location}:\n" + string.Join('\n', lines), context, rows, null, method);
        }
        if (query.Kind == QueryKind.Sales)
        {
            var ranking = rows.GroupBy(row => new { row.Sku, row.Product })
                .Select(group => (group.Key, Units: group.Sum(row => row.Sold)))
                .Where(item => item.Units > 0).OrderByDescending(item => item.Units).ThenBy(item => item.Key.Sku).Take(3).ToArray();
            var answer = ranking.Length == 0 ? $"No hay ventas registradas en {location} en los últimos {query.Days} días."
                : $"Ventas en {location} en los últimos {query.Days} días:\n" +
                  string.Join('\n', ranking.Select(item => $"{item.Key.Product} ({item.Key.Sku}): {item.Units} unidades."));
            var resultRows = ranking.Length == 0 ? rows : rows.Where(row => ranking.Any(item => item.Key.Sku == row.Sku)).ToArray();
            return new(answer, context, resultRows, query.Days, method);
        }

        var stock = rows.Select(row => $"{row.Branch}: {row.Available} unidades de {row.Product} ({row.Sku})." +
            (row.Available < row.Minimum ? $" Está por debajo del mínimo de {row.Minimum}." : ""));
        return new(string.Join('\n', stock), context, rows, null, method);
    }

    private static ChatReply Help(ChatContext context) => Say(
        "Puedo consultar existencias por producto o SKU, detectar inventario bajo y comparar ventas. " +
        "Por ejemplo: «¿Cuántos FO-120 quedan en Xela?» o «¿Qué se vendió más en los últimos 7 días?»", context);
    private static ChatReply Say(string message, ChatContext context) => new(message, context, [], null, "local");

    private static QueryKind? ParseKind(string? value) => value?.ToLowerInvariant() switch
    {
        "stock" => QueryKind.Stock, "lowstock" => QueryKind.LowStock, "sales" => QueryKind.Sales, _ => null,
    };

    private static QueryKind? GetKind(string text)
    {
        if (text.Contains("bajo") || text.Contains("minimo") || text.Contains("reponer") || text.Contains("agotado"))
            return QueryKind.LowStock;
        if (text.Contains("vend") || text.Contains("venta") || text.Contains("rotacion")) return QueryKind.Sales;
        if (text.Contains("queda") || text.Contains("existencia") || text.Contains("stock")) return QueryKind.Stock;
        return null;
    }

    private static StockRow[] FindProducts(string text, StockRow[] products)
    {
        text = text.Replace("filtros", "filtro", StringComparison.Ordinal);
        var compact = text.Replace("-", "");
        var exact = products.Where(item => Regex.IsMatch(compact, $@"\b{Regex.Escape(item.Sku.ToLowerInvariant().Replace("-", ""))}\b")).ToArray();
        if (exact.Length > 0) return exact;
        var names = products.Select(item => (Row: item, Name: Normalize(item.Product))).ToArray();
        var best = names.Where(item => text.Contains(item.Name)).OrderByDescending(item => item.Name.Length).FirstOrDefault();
        if (best.Row is not null)
            return names.Where(item => item.Name.StartsWith(best.Name, StringComparison.Ordinal)).Select(item => item.Row).ToArray();
        string[] aliases = ["filtro", "bujia", "frenos", "10w-40", "10w40"];
        var keyword = aliases.FirstOrDefault(text.Contains);
        return keyword is null ? [] : names.Where(item => item.Name.Contains(keyword is "10w40" ? "10w-40" : keyword)).Select(item => item.Row).ToArray();
    }

    private static string Normalize(string text)
        => string.Concat(text.Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark))
            .ToLowerInvariant().Trim().Trim('¿', '¡', '?', '!');

    [GeneratedRegex(@"\b(\d+)\s*dias?\b", RegexOptions.CultureInvariant)]
    private static partial Regex Window();
    [GeneratedRegex(@"\b[a-z]{2}-?\d{3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SkuPattern();
    [GeneratedRegex(@"^(?:por favor\s+)?(?:actualiza|modifica|elimina|borra|registra|agrega|descuenta)\b", RegexOptions.CultureInvariant)]
    private static partial Regex WriteIntent();
}
