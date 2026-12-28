using System.Net;
using System.Net.Http.Json;

namespace ErpHub.Tests;

[Collection(nameof(Containers))]
public class DeliveryTests(Containers containers)
{
    [Fact]
    public async Task An_order_reaches_the_ERP_with_its_data()
    {
        await using var stage = await Stage.StartAsync(containers);
        var details = await stage.WaitForAsync(await stage.SendAsync("O'Neil-1"), "delivered");

        Assert.Equal(["received", "queued", "delivered"], Stage.Kinds(details));
        var order = Assert.Single(await stage.ErpOrdersAsync());
        Assert.Equal(details.Order.ErpDocEntry, order.DocEntry);
        Assert.Equal(("C20000", "shop:O'Neil-1", new DateOnly(2027, 1, 15)), (order.CardCode, order.NumAtCard, order.DocDueDate));
        Assert.Equal(new("A1", 2, 10.50m), Assert.Single(order.DocumentLines));
    }

    [Fact]
    public async Task The_same_order_sent_30_times_at_once_becomes_one()
    {
        await using var stage = await Stage.StartAsync(containers);
        var responses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => stage.PostAsync(Stage.Json("1"))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.Equal(29, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var id = Assert.Single((await Task.WhenAll(responses.Select(Stage.IdAsync))).Distinct());
        await stage.WaitForAsync(id, "delivered");
        Assert.Single(await stage.ErpOrdersAsync());
    }

    [Fact]
    public async Task The_same_id_with_other_content_is_refused()
    {
        await using var stage = await Stage.StartAsync(containers);
        var id = await stage.SendAsync("1");

        Assert.Equal(HttpStatusCode.OK, (await stage.PostAsync(Stage.Json("1", price: "10.5"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await stage.PostAsync(Stage.Json("1", price: "99"))).StatusCode);
        await stage.WaitForAsync(id, "delivered");
        Assert.Equal(10.50m, Assert.Single(await stage.ErpOrdersAsync()).DocumentLines[0].UnitPrice);
    }

    [Fact]
    public async Task A_lost_answer_does_not_duplicate_the_order()
    {
        await using var stage = await Stage.StartAsync(containers);
        await stage.BreakErpAsync("lose-reply", 1);
        var details = await stage.WaitForAsync(await stage.SendAsync("1"), "delivered");

        Assert.Equal(["received", "queued", "attempt_failed", "already_in_erp"], Stage.Kinds(details));
        Assert.Equal(details.Order.ErpDocEntry, Assert.Single(await stage.ErpOrdersAsync()).DocEntry);
    }

    [Fact]
    public async Task Many_copies_of_the_message_deliver_once()
    {
        await using var stage = await Stage.StartAsync(containers);
        // Slow enough for the copies to overlap: each one looks before any of them has saved.
        await stage.BreakErpAsync("slow");
        var id = await stage.SendAsync("1");
        // What a crash between publishing and committing would leave behind, many times over.
        await stage.ExecuteAsync($"INSERT INTO outbox (order_id) SELECT '{id}' FROM generate_series(1, 40)");
        await stage.WaitForAsync(id, "delivered");
        for (var i = 0; i < 100 && await CountAsync(stage, "outbox") > 0; i++) await Task.Delay(100);
        await Task.Delay(2_000);

        Assert.Single(await stage.ErpOrdersAsync());
    }

    [Fact]
    public async Task After_the_last_attempt_the_order_waits_and_can_be_replayed()
    {
        await using var stage = await Stage.StartAsync(containers);
        await stage.BreakErpAsync("down");
        var id = await stage.SendAsync("1");
        var dead = await stage.WaitForAsync(id, "dead");

        Assert.Equal(["received", "queued", "attempt_failed", "attempt_failed", "attempt_failed", "dead"], Stage.Kinds(dead));
        Assert.Equal(id, Assert.Single((await stage.Hub.GetFromJsonAsync<OrderSummary[]>("/orders?status=dead"))!).Id);

        await stage.BreakErpAsync("none");
        Assert.Equal(HttpStatusCode.Accepted, (await stage.Hub.PostAsync($"/orders/{id}/replay", null)).StatusCode);
        await stage.WaitForAsync(id, "delivered");
        Assert.Equal(HttpStatusCode.Conflict, (await stage.Hub.PostAsync($"/orders/{id}/replay", null)).StatusCode);
        Assert.Single(await stage.ErpOrdersAsync());
    }

    [Fact]
    public async Task An_order_the_ERP_refuses_is_not_tried_again()
    {
        await using var stage = await Stage.StartAsync(containers);
        await stage.BreakErpAsync("reject", 1);
        var details = await stage.WaitForAsync(await stage.SendAsync("1"), "dead");

        Assert.Equal(["received", "queued", "rejected_by_erp", "dead"], Stage.Kinds(details));
        Assert.Equal("Invalid BP code 'C20000'", details.Events[2].Detail);
        Assert.Empty(await stage.ErpOrdersAsync());
    }

    [Fact]
    public async Task Orders_received_while_RabbitMQ_is_down_are_delivered_later()
    {
        await using var stage = await Stage.StartAsync(containers);
        await stage.WaitForAsync(await stage.SendAsync("before"), "delivered");
        Guid[] ids;
        await containers.RabbitCtlAsync("stop_app");
        try
        {
            ids = await Task.WhenAll(Enumerable.Range(1, 5).Select(i => stage.SendAsync($"during-{i}")));
        }
        finally
        {
            await containers.RabbitCtlAsync("start_app");
        }

        foreach (var id in ids) await stage.WaitForAsync(id, "delivered");
        Assert.Equal(6, (await stage.ErpOrdersAsync()).Select(o => o.NumAtCard).Distinct().Count());
        Assert.Equal(6, (await stage.ErpOrdersAsync()).Length);
    }

    [Fact]
    public async Task Orders_survive_a_restart_of_the_hub()
    {
        await using var stage = await Stage.StartAsync(containers, "--Hub:Attempts=50");
        await stage.BreakErpAsync("down");
        var ids = await Task.WhenAll(Enumerable.Range(1, 5).Select(i => stage.SendAsync($"{i}")));
        await stage.StopHubAsync();
        await stage.BreakErpAsync("none");
        await stage.StartHubAsync();

        foreach (var id in ids) await stage.WaitForAsync(id, "delivered");
        Assert.Equal(5, (await stage.ErpOrdersAsync()).Length);
    }

    [Fact]
    public async Task Only_who_has_the_key_gets_in()
    {
        await using var stage = await Stage.StartAsync(containers);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stage.PostAsync(Stage.Json("1"), secret: "not-the-right-secret")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stage.PostAsync(Stage.Json("1"), store: "other")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await stage.PostAsync("{")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await stage.PostAsync("null")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await stage.PostAsync("""{"id":"1"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await stage.PostAsync(new string(' ', 300_000))).StatusCode);
        Assert.Equal(0, await CountAsync(stage, "orders"));

        stage.Hub.DefaultRequestHeaders.Remove("X-Api-Key");
        foreach (var path in new[] { "/orders", $"/orders/{Guid.NewGuid()}" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await stage.Hub.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stage.Hub.PostAsync($"/orders/{Guid.NewGuid()}/replay", null)).StatusCode);
    }

    private static async Task<long> CountAsync(Stage stage, string table)
    {
        await using var command = stage.Db.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
