using System.Text.RegularExpressions;

namespace ErpHub;

public sealed partial class HubOptions
{
    public string Postgres { get; set; } = "";
    public string RabbitMq { get; set; } = "";
    public string ErpUrl { get; set; } = "";

    /// <summary>Protects the /orders endpoints, which show and replay orders.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Store name and the secret it signs its webhooks with.</summary>
    public Dictionary<string, string> Stores { get; set; } = [];

    public string Queue { get; set; } = "orders.deliver";
    public string DeadQueue => Queue + ".dead";

    public int Attempts { get; set; } = 20;
    public TimeSpan RetryMin { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RetryMax { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan ErpTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public ushort Parallel { get; set; } = 8;

    public string? FindProblem()
    {
        if (Postgres == "" || RabbitMq == "") return "Hub:Postgres and Hub:RabbitMq are required.";
        if (!Uri.TryCreate(ErpUrl, UriKind.Absolute, out _) || !ErpUrl.EndsWith('/')) return "Hub:ErpUrl must be an absolute address ending in '/'.";
        if (ApiKey.Length < 16) return "Hub:ApiKey needs at least 16 characters.";
        if (Stores.Count == 0) return "Hub:Stores needs at least one store.";
        // The name becomes part of the reference in the ERP, "store:order", so it cannot hold a ':'.
        if (Stores.Keys.FirstOrDefault(s => !StoreName().IsMatch(s)) is { } name) return $"Store name '{name}' is not valid.";
        if (Stores.Values.Any(s => s.Length < 16)) return "Each store secret needs at least 16 characters.";
        if (Attempts < 1 || Parallel < 1) return "Hub:Attempts and Hub:Parallel must be positive.";
        if (RetryMin <= TimeSpan.Zero || RetryMax < RetryMin) return "Hub:RetryMin must be positive and not above Hub:RetryMax.";
        return null;
    }

    [GeneratedRegex("^[a-z0-9-]{1,30}$")]
    private static partial Regex StoreName();
}
