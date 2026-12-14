using System.Net;
using System.Net.Http.Json;
using Dapper;
using Xunit;
using static Wallet.Api.Tests.WebhookTestHelpers;

namespace Wallet.Api.Tests;

/// <summary>
/// Reporte GET /players/{id}/movements del backoffice: cada movimiento con el nombre de su proveedor.
/// </summary>
public sealed class MovementsReportTests : IClassFixture<WalletApiFactory>
{
    private const long PlayerId = 1;

    private readonly WalletApiFactory _api;
    private readonly HttpClient _client;

    public MovementsReportTests(WalletApiFactory api)
    {
        _api = api;
        _client = api.CreateClient();
    }

    [Fact]
    public async Task CadaMovimiento_TraeElNombreDeSuProveedor()
    {
        // Además del seed (apuestas y premios de los proveedores 2 y 3, y un depósito de PagoRapido),
        // un depósito por webhook (PagoRapido) y un retiro (sin proveedor).
        var eventId = NewEventId();
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync("/webhooks/payments", NewEvent(eventId, PlayerId, 150_000))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/players/{PlayerId}/withdrawals", new { amountCents = 10_000 })).StatusCode);

        var report = await GetReportAsync();

        // Lo esperado se arma por fuera del SQL del servicio: proveedores y movimientos por separado.
        await using var db = await _api.OpenDbAsync();
        var providers = (await db.QueryAsync<(long Id, string Name)>("SELECT Id, Name FROM Providers;"))
            .ToDictionary(p => p.Id, p => p.Name);
        var expected = (await db.QueryAsync<(long Id, long? ProviderId)>(
                "SELECT Id, ProviderId FROM Movements WHERE PlayerId = @PlayerId;", new { PlayerId }))
            .ToDictionary(m => m.Id, m => m.ProviderId is null ? null : providers[m.ProviderId.Value]);

        Assert.Equal(expected.Count, report.Count);
        Assert.All(report, m => Assert.Equal(expected[m.Id], m.Provider));

        Assert.Contains(report, m => m.Type == "DEPOSIT" && m.Provider == "PagoRapido");
        Assert.Contains(report, m => m.Type == "WITHDRAWAL" && m.Provider is null);
        Assert.Contains(report, m => m.Provider == "CasinoProvider");
        Assert.Contains(report, m => m.Provider == "SportsProvider");
    }

    [Fact]
    public async Task LosMovimientosVienenDelMasNuevoAlMasViejo()
    {
        var report = await GetReportAsync();

        Assert.NotEmpty(report);
        var createdAt = report.Select(m => m.CreatedAt).ToList();
        Assert.Equal(createdAt.OrderByDescending(c => c, StringComparer.Ordinal), createdAt);
    }

    private async Task<List<MovementResponse>> GetReportAsync()
    {
        var from = "2000-01-01T00:00:00Z";
        var to = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ssZ");

        var response = await _client.GetAsync($"/players/{PlayerId}/movements?from={from}&to={to}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<MovementResponse>>())!;
    }

    private sealed record MovementResponse(long Id, string Type, long AmountCents, string? Provider, string CreatedAt);
}
