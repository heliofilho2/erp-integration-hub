using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FakeErp;
using Microsoft.AspNetCore.Builder;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace ErpHub.Tests;

[CollectionDefinition(nameof(Containers))]
public sealed class ContainersCollection : ICollectionFixture<Containers>;

/// <summary>One real Postgres and one real RabbitMQ for all tests. Each test gets its own database and queues.</summary>
public sealed class Containers : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:18-alpine").Build();
    public RabbitMqContainer Rabbit { get; } = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();

    public async ValueTask InitializeAsync() => await Task.WhenAll(Postgres.StartAsync(), Rabbit.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await Postgres.DisposeAsync();
        await Rabbit.DisposeAsync();
    }

    public async Task RabbitCtlAsync(string command)
    {
        var result = await Rabbit.ExecAsync(["rabbitmqctl", command]);
        Assert.True(result.ExitCode == 0, result.Stderr);
    }
}

/// <summary>A hub and a fake ERP listening on real ports.</summary>
public sealed class Stage : IAsyncDisposable
{
    public const string ApiKey = "an-api-key-for-the-tests", Secret = "a-secret-for-the-tests";
    private readonly string[] _settings;
    private readonly WebApplication _erpApp;
    private WebApplication? _hubApp;

    public HttpClient Erp { get; }
    public HttpClient Hub { get; private set; } = new();
    public NpgsqlDataSource Db { get; }

    private Stage(string[] settings, WebApplication erpApp, NpgsqlDataSource db)
    {
        (_settings, _erpApp, Db) = (settings, erpApp, db);
        Erp = new() { BaseAddress = new(erpApp.Urls.Single()) };
    }

    public static async Task<Stage> StartAsync(Containers containers, params string[] extra)
    {
        var name = "t" + Guid.NewGuid().ToString("N");
        await using (var admin = NpgsqlDataSource.Create(containers.Postgres.GetConnectionString()))
        await using (var create = admin.CreateCommand($"CREATE DATABASE {name}"))
            await create.ExecuteNonQueryAsync();
        var postgres = new NpgsqlConnectionStringBuilder(containers.Postgres.GetConnectionString()) { Database = name }.ToString();

        var erp = FakeErpApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"]);
        await erp.StartAsync();
        var stage = new Stage(
        [
            "--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning",
            $"--Hub:Postgres={postgres}", $"--Hub:RabbitMq={containers.Rabbit.GetConnectionString()}", $"--Hub:Queue={name}",
            $"--Hub:ErpUrl={erp.Urls.Single()}/b1s/v2/", $"--Hub:ApiKey={ApiKey}", $"--Hub:Stores:shop={Secret}",
            "--Hub:Attempts=3", "--Hub:RetryMin=00:00:00.200", "--Hub:RetryMax=00:00:01", .. extra,
        ], erp, NpgsqlDataSource.Create(postgres));
        await stage.StartHubAsync();
        return stage;
    }

    public async Task StartHubAsync()
    {
        _hubApp = HubApp.Build(_settings);
        await _hubApp.StartAsync();
        Hub.Dispose();
        Hub = new() { BaseAddress = new(_hubApp.Urls.Single()) };
        Hub.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    public async Task StopHubAsync()
    {
        if (_hubApp is null) return;
        await _hubApp.StopAsync();
        await _hubApp.DisposeAsync();
        _hubApp = null;
    }

    public static string Json(string id, string price = "10.50") =>
        $$"""{"id":"{{id}}","customerCode":"C20000","deliveryDate":"2027-01-15","lines":[{"sku":"A1","quantity":2,"unitPrice":{{price}}}]}""";

    public async Task<HttpResponseMessage> PostAsync(string json, string store = "shop", string secret = Secret)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{store}/orders") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-Timestamp", timestamp.ToString());
        request.Headers.Add("X-Signature", WebhookSignature.Sign(secret, timestamp, body));
        return await Hub.SendAsync(request);
    }

    public async Task<Guid> SendAsync(string id)
    {
        using var response = await PostAsync(Json(id));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await IdAsync(response);
    }

    public static async Task<Guid> IdAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

    public async Task BreakErpAsync(string mode, int times = 1_000_000) =>
        (await Erp.PostAsJsonAsync("/faults", new Fault(mode, times))).EnsureSuccessStatusCode();

    public async Task<OrderDetails> WaitForAsync(Guid id, string status)
    {
        OrderDetails? details = null;
        for (var i = 0; i < 300; i++)
        {
            details = await Hub.GetFromJsonAsync<OrderDetails>($"/orders/{id}");
            if (details!.Order.Status == status) return details;
            await Task.Delay(100);
        }
        Assert.Fail($"Still {details!.Order.Status}, not {status}: {string.Join(", ", Kinds(details))}");
        return details;
    }

    public static string[] Kinds(OrderDetails details) => [.. details.Events.Select(e => e.Kind)];

    public async Task<Order[]> ErpOrdersAsync() =>
        [.. (await Erp.GetFromJsonAsync<JsonElement>("/b1s/v2/Orders")).GetProperty("value").EnumerateArray().Select(o => o.Deserialize<Order>()!)];

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Db.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopHubAsync();
        await _erpApp.DisposeAsync();
        await Db.DisposeAsync();
        Hub.Dispose();
        Erp.Dispose();
    }
}
