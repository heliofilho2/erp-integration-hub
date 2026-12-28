using System.Text;

namespace ErpHub.Tests;

public class InputTests
{
    private const string Secret = "a-secret-for-the-tests";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"id":"1"}""");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void Signature_matches_a_value_computed_outside_this_code()
    {
        // printf '1800000000.{"id":"1"}' | openssl dgst -sha256 -hmac a-secret-for-the-tests
        Assert.Equal("bfc19d075653391c0b10e03dd15873b23e860bc5a3baff88278857cb1375f82f", WebhookSignature.Sign(Secret, 1_800_000_000, Body));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-300, true)]
    [InlineData(300, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    public void Signature_is_only_good_for_five_minutes(int age, bool valid)
    {
        var sentAt = Now.ToUnixTimeSeconds() + age;
        Assert.Equal(valid, WebhookSignature.IsValid(Secret, sentAt.ToString(), WebhookSignature.Sign(Secret, sentAt, Body), Body, Now));
    }

    [Fact]
    public void Signature_covers_the_secret_the_body_and_the_time()
    {
        var sentAt = Now.ToUnixTimeSeconds();
        var good = WebhookSignature.Sign(Secret, sentAt, Body);
        Assert.True(WebhookSignature.IsValid(Secret, $"{sentAt}", good.ToUpperInvariant(), Body, Now));
        Assert.False(WebhookSignature.IsValid("another-secret-for-tests", $"{sentAt}", good, Body, Now));
        Assert.False(WebhookSignature.IsValid(Secret, $"{sentAt}", good, "{}"u8, Now));
        Assert.False(WebhookSignature.IsValid(Secret, $"{sentAt + 1}", good, Body, Now));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("1800000000", null)]
    [InlineData("1800000000", "zz")]
    [InlineData("9223372036854775807", "00")]
    [InlineData("-9223372036854775808", "00")]
    [InlineData("1800000000", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Broken_headers_are_refused_without_an_error(string? timestamp, string? signature) =>
        Assert.False(WebhookSignature.IsValid(Secret, timestamp, signature, Body, Now));

    [Fact]
    public void Orders_that_the_ERP_could_not_store_are_refused()
    {
        var good = new OrderRequest("1", "C1", new(2027, 1, 15), [new("A1", 1, 0)]);
        Assert.Null(good.FindProblem());
        Assert.NotNull((good with { Id = " " }).FindProblem());
        Assert.NotNull((good with { Id = new string('x', 61) }).FindProblem());
        Assert.NotNull((good with { Id = "a\0b" }).FindProblem());
        Assert.NotNull((good with { CustomerCode = new string('x', 16) }).FindProblem());
        Assert.NotNull((good with { Lines = [] }).FindProblem());
        Assert.NotNull((good with { Lines = [null!] }).FindProblem());
        Assert.NotNull((good with { Lines = [new("A1", 0, 1)] }).FindProblem());
        Assert.NotNull((good with { Lines = [new("A1", 1, -1)] }).FindProblem());
    }

    [Fact]
    public void Settings_with_a_gap_are_refused()
    {
        HubOptions Good() => new()
        {
            Postgres = "x", RabbitMq = "x", ErpUrl = "http://erp/b1s/v2/", ApiKey = new string('k', 16),
            Stores = new() { ["shop"] = new string('s', 16) },
        };
        Assert.Null(Good().FindProblem());
        Action<HubOptions>[] mistakes =
        [
            o => o.Postgres = "", o => o.ErpUrl = "http://erp/b1s/v2", o => o.ApiKey = "short", o => o.Stores = [],
            o => o.Stores["shop"] = "short", o => o.Stores["a:b"] = new string('s', 16), o => o.Attempts = 0, o => o.RetryMax = TimeSpan.Zero,
        ];
        foreach (var mistake in mistakes)
        {
            var options = Good();
            mistake(options);
            Assert.NotNull(options.FindProblem());
        }
    }
}
