using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Wallet.Api.Services;
using Xunit;

namespace Wallet.Api.Tests;

/// <summary>
/// El retiro solo se paga si el antifraude lo aprueba explícitamente y a tiempo (fail-closed).
/// Cada test levanta su propia API con un antifraude falso y verifica que, si no aprueba,
/// no se toca el saldo ni se registra el movimiento.
/// </summary>
public sealed class WithdrawalsAntiFraudTests
{
    private const long PlayerId = 1;
    private const long Amount = 10_000;

    [Fact]
    public async Task SiElAntifraudeAprueba_SePagaElRetiro()
    {
        await using var api = await AntiFraudScenario.CreateAsync(_ => Task.FromResult(AntiFraudDecision.Approved));

        var response = await api.WithdrawAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(api.BalanceBefore - Amount, await api.Db.GetBalanceAsync(PlayerId));
        Assert.Equal(api.WithdrawalsBefore + 1, await api.CountWithdrawalsAsync());
    }

    [Fact]
    public async Task SiElAntifraudeRechaza_NoSePagaElRetiro()
    {
        await using var api = await AntiFraudScenario.CreateAsync(_ => Task.FromResult(AntiFraudDecision.Rejected));

        var response = await api.WithdrawAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await api.AssertNothingChangedAsync();
    }

    [Fact]
    public async Task SiElAntifraudeNoResponde_SeRechazaAlVencerElTimeout()
    {
        // Nunca termina y además ignora el token de cancelación: el timeout lo tiene que cortar igual.
        await using var api = await AntiFraudScenario.CreateAsync(_ => new TaskCompletionSource<AntiFraudDecision>().Task, timeoutMs: 200);

        var stopwatch = Stopwatch.StartNew();
        var response = await api.WithdrawAsync();
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Tardó {stopwatch.Elapsed}: el timeout no cortó la espera.");
        await api.AssertNothingChangedAsync();
    }

    [Fact]
    public async Task SiElAntifraudeFalla_NoSePagaElRetiro()
    {
        await using var api = await AntiFraudScenario.CreateAsync(_ => throw new HttpRequestException("antifraude caído"));

        var response = await api.WithdrawAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await api.AssertNothingChangedAsync();
    }

    /// <summary>API en memoria con su propia base y un antifraude que responde con <c>behavior</c>.</summary>
    private sealed class AntiFraudScenario : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _app;
        private readonly HttpClient _client;

        private AntiFraudScenario(Func<CancellationToken, Task<AntiFraudDecision>> behavior, int timeoutMs)
        {
            Db = new WalletApiFactory();
            _app = Db.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("AntiFraud:TimeoutMs", timeoutMs.ToString());
                builder.ConfigureTestServices(services =>
                    services.AddSingleton<IAntiFraudClient>(new FakeAntiFraudClient(behavior)));
            });
            _client = _app.CreateClient(); // arranca la API: recrea la base con el seed
        }

        public static async Task<AntiFraudScenario> CreateAsync(
            Func<CancellationToken, Task<AntiFraudDecision>> behavior, int timeoutMs = 1000)
        {
            var scenario = new AntiFraudScenario(behavior, timeoutMs);
            scenario.BalanceBefore = await scenario.Db.GetBalanceAsync(PlayerId);
            scenario.WithdrawalsBefore = await scenario.CountWithdrawalsAsync();
            return scenario;
        }

        /// <summary>Acceso directo a la base de esta API (misma ruta de archivo).</summary>
        public WalletApiFactory Db { get; }
        public long BalanceBefore { get; private set; }
        public int WithdrawalsBefore { get; private set; }

        public Task<HttpResponseMessage> WithdrawAsync() =>
            _client.PostAsJsonAsync($"/players/{PlayerId}/withdrawals", new { amountCents = Amount });

        public async Task<int> CountWithdrawalsAsync()
        {
            await using var db = await Db.OpenDbAsync();
            return await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM Movements WHERE PlayerId = @PlayerId AND Type = 'WITHDRAWAL';",
                new { PlayerId });
        }

        public async Task AssertNothingChangedAsync()
        {
            Assert.Equal(BalanceBefore, await Db.GetBalanceAsync(PlayerId));
            Assert.Equal(WithdrawalsBefore, await CountWithdrawalsAsync());
            Assert.Empty(await Db.PlayersWithBalanceMismatchAsync());
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    private sealed class FakeAntiFraudClient(Func<CancellationToken, Task<AntiFraudDecision>> behavior) : IAntiFraudClient
    {
        public Task<AntiFraudDecision> CheckWithdrawalAsync(long playerId, long amountCents, CancellationToken cancellationToken) =>
            behavior(cancellationToken);
    }
}
