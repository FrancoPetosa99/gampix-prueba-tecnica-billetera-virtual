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

        var movements = await connection.QueryAsync<MovementRow>("""
            SELECT Id, ProviderId, Type, AmountCents, CreatedAt
            FROM Movements
            WHERE PlayerId = @playerId
              AND CreatedAt BETWEEN @from AND @to
            ORDER BY CreatedAt DESC;
            """,
            new { playerId, from = from.ToString("o"), to = to.ToString("o") });

        var result = new List<MovementDto>();

        foreach (var movement in movements)
        {
            string? providerName = null;

            if (movement.ProviderId is not null)
            {
                providerName = await connection.ExecuteScalarAsync<string>(
                    "SELECT Name FROM Providers WHERE Id = @id;",
                    new { id = movement.ProviderId });
            }

            result.Add(new MovementDto(movement.Id, movement.Type, movement.AmountCents, providerName, movement.CreatedAt));
        }

        return result;
    }

    private sealed class MovementRow
    {
        public long Id { get; init; }
        public long? ProviderId { get; init; }
        public string Type { get; init; } = "";
        public long AmountCents { get; init; }
        public string CreatedAt { get; init; } = "";
    }
}
