using Dapper;
using Wallet.Api.Data;

namespace Wallet.Api.Services;

public sealed record MovementDto(long Id, string Type, long AmountCents, string? Provider, string CreatedAt);

public sealed class ReportService
{
    private readonly Database _db;

    public ReportService(Database db) => _db = db;

    /// <summary>
    /// Movimientos de un jugador entre dos fechas, con el nombre del proveedor.
    /// Lo usa el backoffice de Operaciones.
    /// </summary>
    public async Task<IReadOnlyList<MovementDto>> GetMovementsAsync(long playerId, DateTime from, DateTime to)
    {
        await using var connection = await _db.OpenAsync();

        // Una sola consulta: el nombre del proveedor sale del LEFT JOIN (NULL si el movimiento no
        // tiene proveedor, por ejemplo un retiro), en lugar de una consulta a Providers por movimiento.
        var movements = await connection.QueryAsync<MovementRow>("""
            SELECT m.Id, m.Type, m.AmountCents, p.Name AS Provider, m.CreatedAt
            FROM Movements m
            LEFT JOIN Providers p ON p.Id = m.ProviderId
            WHERE m.PlayerId = @playerId
              AND m.CreatedAt BETWEEN @from AND @to
            ORDER BY m.CreatedAt DESC;
            """,
            new { playerId, from = from.ToString("o"), to = to.ToString("o") });

        return movements
            .Select(m => new MovementDto(m.Id, m.Type, m.AmountCents, m.Provider, m.CreatedAt))
            .ToList();
    }

    private sealed class MovementRow
    {
        public long Id { get; init; }
        public string Type { get; init; } = "";
        public long AmountCents { get; init; }
        public string? Provider { get; init; }
        public string CreatedAt { get; init; } = "";
    }
}
