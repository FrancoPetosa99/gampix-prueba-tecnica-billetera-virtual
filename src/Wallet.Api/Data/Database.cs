using Dapper;
using Microsoft.Data.Sqlite;

namespace Wallet.Api.Data;

/// <summary>
/// Acceso a la base SQLite. La base se recrea completa cada vez que se levanta la API.
/// Todos los montos (columnas *Cents) se guardan en centavos, como enteros: 150000 = $1.500,00.
/// </summary>
public sealed class Database
{
    private readonly string _connectionString;

    public Database(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Wallet")
            ?? "Data Source=wallet.db;Default Timeout=10";
    }

    public async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task InitializeAsync()
    {
        await using var connection = await OpenAsync();

        await connection.ExecuteAsync("PRAGMA journal_mode = WAL;");

        await connection.ExecuteAsync("""
            DROP TABLE IF EXISTS PaymentEvents;
            DROP TABLE IF EXISTS Movements;
            DROP TABLE IF EXISTS Providers;
            DROP TABLE IF EXISTS Players;

            CREATE TABLE Players (
                Id            INTEGER PRIMARY KEY,
                Name          TEXT    NOT NULL,
                BalanceCents  INTEGER NOT NULL
            );

            CREATE TABLE Providers (
                Id    INTEGER PRIMARY KEY,
                Name  TEXT NOT NULL
            );

            -- Type: DEPOSIT, WITHDRAWAL, BET, WIN
            -- ExternalReference: identificador del movimiento en el sistema del proveedor (si aplica)
            -- CreatedAt: cuándo lo registramos nosotros (para webhooks, cuándo recibimos el evento). UTC, ISO 8601.
            -- OccurredAt: cuándo ocurrió según el proveedor (si aplica). UTC, ISO 8601.
            CREATE TABLE Movements (
                Id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                PlayerId           INTEGER NOT NULL,
                ProviderId         INTEGER NULL,
                Type               TEXT    NOT NULL,
                AmountCents        INTEGER NOT NULL,
                ExternalReference  TEXT    NULL,
                CreatedAt          TEXT    NOT NULL,
                OccurredAt         TEXT    NULL
            );

            -- Un mismo movimiento externo de un proveedor solo puede registrarse una vez.
            -- En SQLite los NULL son distintos entre sí, así que los movimientos sin
            -- referencia externa no chocan.
            CREATE UNIQUE INDEX UX_Movements_Provider_ExternalReference
                ON Movements (ProviderId, ExternalReference);

            -- Historial de eventos recibidos por webhook de proveedores de pagos, aprobados o
            -- rechazados. No mueve saldo (eso es Movements): registra qué nos notificaron y cuándo.
            -- El UNIQUE (ProviderId, EventId) es la clave de idempotencia del webhook.
            -- Status: approved, rejected
            -- OccurredAt: cuándo ocurrió según el proveedor. ReceivedAt: cuándo lo recibimos. UTC, ISO 8601.
            CREATE TABLE PaymentEvents (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                ProviderId   INTEGER NOT NULL,
                EventId      TEXT    NOT NULL,
                PlayerId     INTEGER NOT NULL,
                AmountCents  INTEGER NOT NULL,
                Status       TEXT    NOT NULL,
                OccurredAt   TEXT    NOT NULL,
                ReceivedAt   TEXT    NOT NULL,
                UNIQUE (ProviderId, EventId)
            );
            """);

        await SeedAsync(connection);
    }

    private static async Task SeedAsync(SqliteConnection connection)
    {
        await using var tx = await connection.BeginTransactionAsync();

        await connection.ExecuteAsync("""
            INSERT INTO Players (Id, Name, BalanceCents) VALUES
                (1, 'Jugador Uno',  0),
                (2, 'Jugador Dos',  0),
                (3, 'Jugador Tres', 0);

            INSERT INTO Providers (Id, Name) VALUES
                (1, 'PagoRapido'),
                (2, 'CasinoProvider'),
                (3, 'SportsProvider');
            """, transaction: tx);

        // Historial de movimientos para que el reporte tenga volumen.
        var random = new Random(42);
        var start = DateTime.UtcNow.AddDays(-365);
        var rows = new List<object>();

        foreach (var playerId in new[] { 1, 2, 3 })
        {
            rows.Add(new { PlayerId = playerId, ProviderId = (int?)1, Type = "DEPOSIT", AmountCents = 20_000_000L, ExternalReference = (string?)$"seed-{playerId}", CreatedAt = start.ToString("o") });

            for (var i = 0; i < 20_000; i++)
            {
                var createdAt = start.AddMinutes(i * 26 + random.Next(0, 20)).ToString("o");
                var bet = random.Next(1, 50) * 100L;
                var providerId = random.Next(2, 4);
                rows.Add(new { PlayerId = playerId, ProviderId = (int?)providerId, Type = "BET", AmountCents = bet, ExternalReference = (string?)null, CreatedAt = createdAt });

                if (random.NextDouble() < 0.45)
                {
                    rows.Add(new { PlayerId = playerId, ProviderId = (int?)providerId, Type = "WIN", AmountCents = bet * random.Next(1, 4), ExternalReference = (string?)null, CreatedAt = createdAt });
                }
            }
        }

        await connection.ExecuteAsync("""
            INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt)
            VALUES (@PlayerId, @ProviderId, @Type, @AmountCents, @ExternalReference, @CreatedAt);
            """, rows, transaction: tx);

        await connection.ExecuteAsync("""
            UPDATE Players
            SET BalanceCents = (
                SELECT COALESCE(SUM(CASE WHEN m.Type IN ('DEPOSIT', 'WIN') THEN m.AmountCents ELSE -m.AmountCents END), 0)
                FROM Movements m
                WHERE m.PlayerId = Players.Id
            );
            """, transaction: tx);

        await tx.CommitAsync();
    }
}
