using System.Text.Json;

namespace ErpHub;

public sealed record OrderRequest(string Id, string CustomerCode, DateOnly DeliveryDate, IReadOnlyList<OrderLine> Lines)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>The limits are the field sizes in SAP Business One.</summary>
    public string? FindProblem()
    {
        if (!IsText(Id, 60)) return "id must have 1 to 60 characters.";
        if (!IsText(CustomerCode, 15)) return "customerCode must have 1 to 15 characters.";
        if (Lines.Count is 0 or > 500) return "lines must have 1 to 500 items.";
        foreach (var line in Lines)
        {
            if (line is null || !IsText(line.Sku, 50)) return "sku must have 1 to 50 characters.";
            if (line.Quantity <= 0) return $"quantity of {line.Sku} must be positive.";
            if (line.UnitPrice < 0) return $"unitPrice of {line.Sku} cannot be negative.";
        }
        return null;
    }

    private static bool IsText(string value, int max) =>
        value.Length <= max && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

public sealed record OrderLine(string Sku, decimal Quantity, decimal UnitPrice);
