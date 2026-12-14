using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Wallet.Api.Tests;

/// <summary>Contrato de GET /players/{id}/balance.</summary>
public sealed class BalanceEndpointTests : IClassFixture<WalletApiFactory>
{
    private readonly WalletApiFactory _api;
    private readonly HttpClient _client;

    public BalanceEndpointTests(WalletApiFactory api)
    {
        _api = api;
        _client = api.CreateClient();
    }

    [Fact]
    public async Task JugadorExistente_DevuelveSuSaldo()
    {
        var response = await _client.GetAsync("/players/2/balance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<BalanceResponse>();
        Assert.Equal(new BalanceResponse(2, await _api.GetBalanceAsync(2)), body);
    }

    [Fact]
    public async Task JugadorInexistente_Devuelve404()
    {
        var response = await _client.GetAsync("/players/999/balance");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MuchasConsultasEnParalelo_RespondenTodas()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => _client.GetAsync("/players/1/balance")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }

    private sealed record BalanceResponse(long PlayerId, long BalanceCents);
}
