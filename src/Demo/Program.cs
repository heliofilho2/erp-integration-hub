using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Plays the store: sends signed orders, breaks the ERP on purpose and checks that each order ends up there exactly once.
// Exits with 1 if any check fails, so CI runs it too.

using var hub = new HttpClient { BaseAddress = new Uri(Setting("HUB_URL")) };
using var erp = new HttpClient { BaseAddress = new Uri(Setting("ERP_URL")) };
hub.DefaultRequestHeaders.Add("X-Api-Key", Setting("HUB_API_KEY"));
var secret = Setting("STORE_SECRET");
var run = DateTime.UtcNow.ToString("HHmmss");
var failed = false;

await WaitForHubAsync();

Title("1. A normal order");
var (_, first) = await SendAsync("A");
await ShowAsync(first, "delivered", "A");

Title("2. The store sends the same order 10 times at once");
var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SendAsync("B")));
Check(answers.Select(a => a.Id).Distinct().Count() == 1, "all 10 answers have the same id");
await ShowAsync(answers[0].Id, "delivered", "B");

Title("3. The ERP saves the order, but its answer gets lost");
await BreakErpAsync("lose-reply", 1);
var (_, third) = await SendAsync("C");
await ShowAsync(third, "delivered", "C");

Title("4. The ERP stays down until the hub gives up, then someone replays the order");
await BreakErpAsync("down", 1_000);
var (_, fourth) = await SendAsync("D");
await ShowAsync(fourth, "dead", null);
await BreakErpAsync("none", 0);
(await hub.PostAsync($"orders/{fourth}/replay", null)).EnsureSuccessStatusCode();
Console.WriteLine("   replayed");
await ShowAsync(fourth, "delivered", "D");

Console.WriteLine(failed ? "\nSomething went wrong." : "\nEvery order is in the ERP exactly once.");
return failed ? 1 : 0;

async Task<(HttpStatusCode Status, Guid Id)> SendAsync(string name)
{
    var body = JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = $"{run}-{name}",
        customerCode = "C20000",
        deliveryDate = "2027-01-15",
        lines = new[] { new { sku = "A00001", quantity = 2, unitPrice = 149.90m } },
    });
    var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
    byte[] signed = [.. Encoding.ASCII.GetBytes(timestamp + "."), .. body];
    using var request = new HttpRequestMessage(HttpMethod.Post, "webhooks/demo-shop/orders") { Content = new ByteArrayContent(body) };
    request.Headers.Add("X-Timestamp", timestamp);
    request.Headers.Add("X-Signature", Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed)));
    using var response = await hub.SendAsync(request);
    response.EnsureSuccessStatusCode();
    return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
}

async Task ShowAsync(Guid id, string expected, string? nameInErp)
{
    JsonElement details = default;
    for (var i = 0; i < 240; i++)
    {
        details = await hub.GetFromJsonAsync<JsonElement>($"orders/{id}");
        if (details.GetProperty("order").GetProperty("status").GetString() == expected) break;
        await Task.Delay(250);
    }
    foreach (var e in details.GetProperty("events").EnumerateArray())
        Console.WriteLine($"   {e.GetProperty("at").GetDateTime():HH:mm:ss.fff}  {e.GetProperty("kind").GetString(),-18} {e.GetProperty("detail").GetString()}");
    Check(details.GetProperty("order").GetProperty("status").GetString() == expected, $"the order is {expected}");
    if (nameInErp is null) return;
    var filter = Uri.EscapeDataString($"NumAtCard eq 'demo-shop:{run}-{nameInErp}'");
    var copies = (await erp.GetFromJsonAsync<JsonElement>($"b1s/v2/Orders?$filter={filter}")).GetProperty("value").GetArrayLength();
    Check(copies == 1, $"the ERP has {copies} copy of it");
}

async Task BreakErpAsync(string mode, int times) =>
    (await erp.PostAsJsonAsync("faults", new { Mode = mode, Times = times })).EnsureSuccessStatusCode();

async Task WaitForHubAsync()
{
    for (var i = 0; ; i++)
    {
        try
        {
            (await hub.GetAsync("health")).EnsureSuccessStatusCode();
            return;
        }
        catch (HttpRequestException) when (i < 60) { await Task.Delay(1_000); }
    }
}

void Check(bool ok, string what)
{
    Console.WriteLine($"   {(ok ? "OK  " : "FAIL")} {what}");
    failed |= !ok;
}

static void Title(string text) => Console.WriteLine($"\n{text}");

static string Setting(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name}.");
