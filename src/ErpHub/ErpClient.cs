using System.Net;
using System.Text.Json;

namespace ErpHub;

/// <summary>The ERP understood the order and refused it. Trying again will not help.</summary>
public sealed class ErpRejectedException(string message) : Exception(message);

/// <summary>Creates and finds orders using the format of the SAP Business One Service Layer.</summary>
public sealed class ErpClient(HttpClient http)
{
    private static readonly JsonSerializerOptions SapNames = new() { PropertyNamingPolicy = null };

    public async Task<int?> FindAsync(string reference, CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"NumAtCard eq '{reference.Replace("'", "''")}'");
        using var response = await http.GetAsync($"Orders?$filter={filter}&$select=DocEntry&$top=1", ct);
        response.EnsureSuccessStatusCode();
        var found = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("value");
        return found.GetArrayLength() == 0 ? null : found[0].GetProperty("DocEntry").GetInt32();
    }

    public async Task<int> CreateAsync(string reference, OrderRequest order, CancellationToken ct)
    {
        var document = new
        {
            CardCode = order.CustomerCode,
            NumAtCard = reference,
            DocDueDate = order.DeliveryDate,
            DocumentLines = order.Lines.Select(l => new { ItemCode = l.Sku, l.Quantity, l.UnitPrice }),
        };
        using var response = await http.PostAsJsonAsync("Orders", document, SapNames, ct);
        if (response.StatusCode == HttpStatusCode.BadRequest)
            throw new ErpRejectedException(await ReadErrorAsync(response, ct));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("DocEntry").GetInt32();
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            // Service Layer v2 sends {"error":{"message":"..."}}; v1 wraps the message in {"value":"..."}.
            var message = JsonDocument.Parse(text).RootElement.GetProperty("error").GetProperty("message");
            text = message.ValueKind == JsonValueKind.Object ? message.GetProperty("value").GetString()! : message.GetString()!;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return text.Length <= 300 ? text : text[..300];
    }
}
