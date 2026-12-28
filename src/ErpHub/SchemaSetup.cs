using Npgsql;

namespace ErpHub;

/// <summary>Creates the tables before the hub accepts requests. Waits up to a minute for Postgres.</summary>
public sealed class SchemaSetup(NpgsqlDataSource db, ILogger<SchemaSetup> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        using var reader = new StreamReader(typeof(SchemaSetup).Assembly.GetManifestResourceStream("schema.sql")!);
        // The lock keeps two hubs that start together from creating the same table twice.
        var sql = "SELECT pg_advisory_xact_lock(7283101);\n" + await reader.ReadToEndAsync(ct);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await db.OpenConnectionAsync(ct);
                await using var tx = await connection.BeginTransactionAsync(ct);
                await using var command = new NpgsqlCommand(sql, connection, tx);
                await command.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return;
            }
            catch (NpgsqlException e) when (attempt < 30)
            {
                log.LogWarning("Postgres is not ready: {Message}", e.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
