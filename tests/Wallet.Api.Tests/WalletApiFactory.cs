using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Wallet.Api.Tests;

/// <summary>
/// Levanta la API real en memoria (TestServer, sin puerto) contra un archivo SQLite temporal.
/// La API recrea la base y el seed al arrancar, igual que en producción.
/// Dos factories con el mismo archivo simulan dos instancias de la API contra la misma base.
/// </summary>
public sealed class WalletApiFactory : WebApplicationFactory<Program>
{
    private readonly bool _ownsDbFile;

    public WalletApiFactory()
        : this(Path.Combine(Path.GetTempPath(), $"wallet-tests-{Guid.NewGuid():N}.db"), ownsDbFile: true) { }

    private WalletApiFactory(string dbPath, bool ownsDbFile)
    {
        DbPath = dbPath;
        _ownsDbFile = ownsDbFile;
    }

    /// <summary>Otra instancia de la API contra la misma base que <paramref name="other"/>. No borra el archivo al terminar.</summary>
    public static WalletApiFactory SharingDatabaseWith(WalletApiFactory other) => new(other.DbPath, ownsDbFile: false);

    public string DbPath { get; }

    public string ConnectionString => $"Data Source={DbPath};Default Timeout=10";

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting("ConnectionStrings:Wallet", ConnectionString);

    public async Task<SqliteConnection> OpenDbAsync()
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || !_ownsDbFile)
            return;

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(DbPath + suffix);
    }
}

/// <summary>Respuesta del webhook.</summary>
public sealed record WebhookResponse(string EventId, string Result);

/// <summary>Helpers para enviar eventos y leer el estado de la base en los tests.</summary>
public static class WebhookTestHelpers
{
    public static object NewEvent(string eventId, long playerId, long amountCents, string status = "approved") => new
    {
        eventId,
        playerId,
        amountCents,
        status,
        occurredAt = DateTimeOffset.UtcNow
    };

    public static string NewEventId() => $"evt_test_{Guid.NewGuid():N}";

    /// <summary>
    /// Envía todos los requests a la vez: arrancan detrás de una misma "largada" para maximizar
    /// la concurrencia real y forzar la carrera entre reenvíos del mismo evento.
    /// </summary>
    public static async Task<HttpResponseMessage[]> SendAllAtOnceAsync(IReadOnlyList<(HttpClient Client, object Event)> sends)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = sends.Select(async s =>
        {
            await start.Task;
            return await s.Client.PostAsJsonAsync("/webhooks/payments", s.Event);
        }).ToArray();

        start.SetResult();
        return await Task.WhenAll(tasks);
    }

    public static Task<HttpResponseMessage[]> SendAllAtOnceAsync(HttpClient client, object paymentEvent, int copies) =>
        SendAllAtOnceAsync(Enumerable.Repeat((client, paymentEvent), copies).ToList());

    public static async Task<WebhookResponse[]> ReadBodiesAsync(IEnumerable<HttpResponseMessage> responses) =>
        await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<WebhookResponse>())!));

    public static async Task<long> GetBalanceAsync(this WalletApiFactory factory, long playerId)
    {
        await using var db = await factory.OpenDbAsync();
        return await db.ExecuteScalarAsync<long>("SELECT BalanceCents FROM Players WHERE Id = @playerId;", new { playerId });
    }

    public static async Task<int> CountPaymentEventsAsync(this WalletApiFactory factory, string eventId)
    {
        await using var db = await factory.OpenDbAsync();
        return await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PaymentEvents WHERE EventId = @eventId;", new { eventId });
    }

    public static async Task<int> CountMovementsAsync(this WalletApiFactory factory, string eventId)
    {
        await using var db = await factory.OpenDbAsync();
        return await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Movements WHERE ExternalReference = @eventId;", new { eventId });
    }

    /// <summary>Jugadores cuyo saldo desnormalizado no coincide con la suma de sus movimientos.</summary>
    public static async Task<List<long>> PlayersWithBalanceMismatchAsync(this WalletApiFactory factory)
    {
        await using var db = await factory.OpenDbAsync();
        var ids = await db.QueryAsync<long>("""
            SELECT p.Id
            FROM Players p
            WHERE p.BalanceCents <> (
                SELECT COALESCE(SUM(CASE WHEN m.Type IN ('DEPOSIT', 'WIN') THEN m.AmountCents ELSE -m.AmountCents END), 0)
                FROM Movements m
                WHERE m.PlayerId = p.Id);
            """);
        return ids.ToList();
    }
}
