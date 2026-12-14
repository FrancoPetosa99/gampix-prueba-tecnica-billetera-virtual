using System.Net;
using System.Net.Http.Json;
using Dapper;
using Xunit;
using static Wallet.Api.Tests.WebhookTestHelpers;

namespace Wallet.Api.Tests;

/// <summary>
/// Concurrencia de POST /players/{id}/withdrawals. El retiro espera 100-300 ms al antifraude entre
/// que valida el saldo y lo descuenta: en esa ventana pueden entrar otros retiros o depósitos.
/// Cada test usa un jugador distinto, así no dependen del orden en que corren.
/// </summary>
public sealed class WithdrawalsConcurrencyTests : IClassFixture<WalletApiFactory>
{
    private readonly WalletApiFactory _api;
    private readonly HttpClient _client;

    public WithdrawalsConcurrencyTests(WalletApiFactory api)
    {
        _api = api;
        _client = api.CreateClient();
    }

    [Fact]
    public async Task RetirosEnParalelo_PorTodoElSaldo_SeApruebaUnoSolo()
    {
        const long playerId = 1;
        var balance = await _api.GetBalanceAsync(playerId);
        var withdrawalsBefore = await CountWithdrawalsAsync(playerId);

        var responses = await WithdrawAllAtOnceAsync(playerId, balance, copies: 10);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));
        Assert.Equal(0, await _api.GetBalanceAsync(playerId));
        Assert.Equal(withdrawalsBefore + 1, await CountWithdrawalsAsync(playerId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }

    [Fact]
    public async Task RetirosEnParalelo_NoDejanElSaldoNegativo()
    {
        // Cada retiro es el 40% del saldo: alcanza para dos, no para tres.
        const long playerId = 2;
        var balance = await _api.GetBalanceAsync(playerId);
        var amount = balance * 40 / 100;

        var responses = await WithdrawAllAtOnceAsync(playerId, amount, copies: 5);

        Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));
        Assert.Equal(balance - 2 * amount, await _api.GetBalanceAsync(playerId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }

    [Fact]
    public async Task DepositoQueEntraDuranteUnRetiro_NoSePierde()
    {
        const long playerId = 3;
        const long withdrawal = 10_000;
        const long deposit = 150_000;
        var balance = await _api.GetBalanceAsync(playerId);

        // El retiro valida el saldo y se queda esperando al antifraude (>= 100 ms);
        // el depósito entra y se confirma dentro de esa ventana.
        var withdrawTask = _client.PostAsJsonAsync($"/players/{playerId}/withdrawals", new { amountCents = withdrawal });
        await Task.Delay(30);
        var depositResponse = await _client.PostAsJsonAsync("/webhooks/payments", NewEvent(NewEventId(), playerId, deposit));
        var withdrawResponse = await withdrawTask;

        Assert.Equal(HttpStatusCode.OK, depositResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withdrawResponse.StatusCode);
        Assert.Equal(balance - withdrawal + deposit, await _api.GetBalanceAsync(playerId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }

    private async Task<HttpResponseMessage[]> WithdrawAllAtOnceAsync(long playerId, long amountCents, int copies)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, copies).Select(async _ =>
        {
            await start.Task;
            return await _client.PostAsJsonAsync($"/players/{playerId}/withdrawals", new { amountCents });
        }).ToArray();

        start.SetResult();
        return await Task.WhenAll(tasks);
    }

    private async Task<int> CountWithdrawalsAsync(long playerId)
    {
        await using var db = await _api.OpenDbAsync();
        return await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Movements WHERE PlayerId = @playerId AND Type = 'WITHDRAWAL';",
            new { playerId });
    }
}

/// <summary>
/// El retiro descuenta el saldo e inserta el movimiento: si falla cualquiera de los dos pasos, no
/// tiene que quedar ninguno. La falla se simula con un trigger que rechaza el INSERT del movimiento.
/// Clase aparte (con su propia base) para que el trigger no afecte a otros tests.
/// </summary>
public sealed class WithdrawalsAtomicityTests : IClassFixture<WalletApiFactory>
{
    private readonly WalletApiFactory _api;
    private readonly HttpClient _client;

    public WithdrawalsAtomicityTests(WalletApiFactory api)
    {
        _api = api;
        _client = api.CreateClient();
    }

    [Fact]
    public async Task SiFallaElInsertDelMovimiento_NoSeDescuentaElSaldo()
    {
        const long playerId = 1;
        var balance = await _api.GetBalanceAsync(playerId);

        await using (var db = await _api.OpenDbAsync())
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER FallaInsertRetiro BEFORE INSERT ON Movements
                WHEN NEW.Type = 'WITHDRAWAL'
                BEGIN SELECT RAISE(ABORT, 'falla simulada al registrar el movimiento'); END;
                """);
        }

        var response = await _client.PostAsJsonAsync($"/players/{playerId}/withdrawals", new { amountCents = 10_000 });

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(balance, await _api.GetBalanceAsync(playerId));
        Assert.Empty(await _api.PlayersWithBalanceMismatchAsync());
    }
}
