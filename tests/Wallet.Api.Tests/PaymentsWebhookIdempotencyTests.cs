using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Xunit;
using static Wallet.Api.Tests.WebhookTestHelpers;

namespace Wallet.Api.Tests;

/// <summary>
/// Idempotencia de POST /webhooks/payments ante eventos duplicados (mismo eventId).
/// El proveedor reenvía el mismo evento si no recibe 2xx en 2 segundos, incluso en paralelo:
/// cada envío tiene que responder 200 (ACK) y el evento se procesa una sola vez.
/// Los tests de una misma clase corren en serie, así que comparten la base y miden variaciones de saldo.
/// </summary>
public sealed class PaymentsWebhookIdempotencyTests : IClassFixture<WalletApiFactory>
{
    private const long PlayerId = 1;

    private readonly WalletApiFactory _api;
    private readonly HttpClient _client;

    public PaymentsWebhookIdempotencyTests(WalletApiFactory api)
    {
        _api = api;
        _client = api.CreateClient();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task MismoEventoAprobado_EnviadoEnParalelo_AcreditaUnaSolaVez(int copies)
    {
        var eventId = NewEventId();
        var before = await _api.GetBalanceAsync(PlayerId);

        var responses = await SendAllAtOnceAsync(_client, NewEvent(eventId, PlayerId, 150_000), copies);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var results = (await ReadBodiesAsync(responses)).Select(b => b.Result).ToList();
        Assert.Single(results, "credited");
        Assert.Equal(copies - 1, results.Count(r => r == "already_processed"));

        Assert.Equal(before + 150_000, await _api.GetBalanceAsync(PlayerId));
        Assert.Equal(1, await _api.CountPaymentEventsAsync(eventId));
        Assert.Equal(1, await _api.CountMovementsAsync(eventId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }

    [Fact]
    public async Task ReintentosTardios_DeEventoYaProcesado_Responden200SinReacreditar()
    {
        var eventId = NewEventId();
        var paymentEvent = NewEvent(eventId, PlayerId, 80_000);

        var first = await _client.PostAsJsonAsync("/webhooks/payments", paymentEvent);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("credited", (await ReadBodiesAsync([first]))[0].Result);
        var afterFirst = await _api.GetBalanceAsync(PlayerId);

        for (var i = 0; i < 3; i++)
        {
            var retry = await _client.PostAsJsonAsync("/webhooks/payments", paymentEvent);
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.Equal("already_processed", (await ReadBodiesAsync([retry]))[0].Result);
        }

        Assert.Equal(afterFirst, await _api.GetBalanceAsync(PlayerId));
        Assert.Equal(1, await _api.CountMovementsAsync(eventId));
    }

    [Fact]
    public async Task MismoEventoRechazado_EnviadoEnParalelo_SeRegistraUnaVezYNoMueveSaldo()
    {
        var eventId = NewEventId();
        var before = await _api.GetBalanceAsync(PlayerId);

        var responses = await SendAllAtOnceAsync(_client, NewEvent(eventId, PlayerId, 999_999, "rejected"), 20);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var results = (await ReadBodiesAsync(responses)).Select(b => b.Result).ToList();
        Assert.Single(results, "rejected_recorded");
        Assert.Equal(19, results.Count(r => r == "already_processed"));

        Assert.Equal(before, await _api.GetBalanceAsync(PlayerId));
        Assert.Equal(1, await _api.CountPaymentEventsAsync(eventId));
        Assert.Equal(0, await _api.CountMovementsAsync(eventId));
    }

    [Fact]
    public async Task EventosDistintos_EnviadosEnParalelo_SeAcreditanTodos()
    {
        // La deduplicación no tiene que "comerse" eventos legítimos distintos.
        var before = await _api.GetBalanceAsync(PlayerId);
        var events = Enumerable.Range(1, 10).Select(i => NewEvent(NewEventId(), PlayerId, i * 1_000L)).ToList();

        var responses = await SendAllAtOnceAsync(events.Select(e => (_client, e)).ToList());

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.All(await ReadBodiesAsync(responses), b => Assert.Equal("credited", b.Result));
        Assert.Equal(before + 55_000, await _api.GetBalanceAsync(PlayerId)); // 1.000 + 2.000 + ... + 10.000
    }

    [Fact]
    public async Task VariosEventosConDuplicados_MezcladosEnParalelo_AcreditaCadaUnoUnaVez()
    {
        // 10 eventos distintos, cada uno reenviado 5 veces, todo mezclado y a la vez.
        var before = await _api.GetBalanceAsync(PlayerId);
        var events = Enumerable.Range(1, 10)
            .Select(i => (EventId: NewEventId(), AmountCents: i * 1_000L))
            .ToList();
        var sends = events
            .SelectMany(e => Enumerable.Repeat(NewEvent(e.EventId, PlayerId, e.AmountCents), 5))
            .OrderBy(_ => Random.Shared.Next())
            .Select(e => (_client, e))
            .ToList();

        var responses = await SendAllAtOnceAsync(sends);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var bodies = await ReadBodiesAsync(responses);
        foreach (var (eventId, _) in events)
        {
            Assert.Single(bodies, b => b.EventId == eventId && b.Result == "credited");
            Assert.Equal(1, await _api.CountPaymentEventsAsync(eventId));
            Assert.Equal(1, await _api.CountMovementsAsync(eventId));
        }

        Assert.Equal(before + 55_000, await _api.GetBalanceAsync(PlayerId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }

    [Fact]
    public async Task LaBase_RechazaEventosYMovimientosDuplicados()
    {
        // La idempotencia no depende del SELECT previo del servicio (que puede perder la carrera):
        // la garantía es el UNIQUE de la base. Se verifica insertando duplicados por fuera de la API.
        var eventId = NewEventId();
        await using var db = await _api.OpenDbAsync();

        const string insertEvent = """
            INSERT INTO PaymentEvents (ProviderId, EventId, PlayerId, AmountCents, Status, OccurredAt, ReceivedAt)
            VALUES (1, @eventId, 1, 100, 'approved', '2026-11-13T15:04:05Z', '2026-11-13T15:04:06Z');
            """;
        await db.ExecuteAsync(insertEvent, new { eventId });
        var eventError = await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(insertEvent, new { eventId }));
        Assert.Equal(19, eventError.SqliteErrorCode); // SQLITE_CONSTRAINT

        const string insertMovement = """
            INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt)
            VALUES (1, 1, 'DEPOSIT', 100, @eventId, '2026-11-13T15:04:06Z');
            """;
        await db.ExecuteAsync(insertMovement, new { eventId });
        var movementError = await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(insertMovement, new { eventId }));
        Assert.Equal(19, movementError.SqliteErrorCode);

        // Deshacer el movimiento suelto para no romper el invariante de saldo de los otros tests.
        await db.ExecuteAsync("DELETE FROM Movements WHERE ExternalReference = @eventId;", new { eventId });
    }
}

/// <summary>
/// Un lock en memoria no sobrevive a varias instancias de la API. Acá dos instancias distintas
/// (dos hosts, cada uno con su DI y sus conexiones) reciben reenvíos del mismo evento contra la misma base.
/// </summary>
public sealed class PaymentsWebhookMultiInstanceTests
{
    [Fact]
    public async Task MismoEvento_RepartidoEntreDosInstancias_AcreditaUnaSolaVez()
    {
        const long playerId = 2;
        using var instanceA = new WalletApiFactory();
        using var instanceB = WalletApiFactory.SharingDatabaseWith(instanceA);

        // Cada instancia recrea la base al arrancar: se arrancan las dos antes de enviar nada.
        var clientA = instanceA.CreateClient();
        var clientB = instanceB.CreateClient();

        var eventId = NewEventId();
        var paymentEvent = NewEvent(eventId, playerId, 150_000);
        var before = await instanceA.GetBalanceAsync(playerId);

        var sends = Enumerable.Range(0, 20)
            .Select(i => (i % 2 == 0 ? clientA : clientB, paymentEvent))
            .ToList();
        var responses = await SendAllAtOnceAsync(sends);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(await ReadBodiesAsync(responses), b => b.Result == "credited");
        Assert.Equal(before + 150_000, await instanceA.GetBalanceAsync(playerId));
        Assert.Equal(1, await instanceA.CountPaymentEventsAsync(eventId));
        Assert.Equal(1, await instanceA.CountMovementsAsync(eventId));
        Assert.Empty(await instanceA.PlayersWithBalanceMismatchAsync());
    }
}
