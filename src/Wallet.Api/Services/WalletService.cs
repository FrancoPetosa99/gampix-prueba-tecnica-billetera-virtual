using Dapper;
using Wallet.Api.Data;

namespace Wallet.Api.Services;

public enum WithdrawStatus { Ok, PlayerNotFound, InsufficientFunds }

public sealed record WithdrawResult(WithdrawStatus Status, long? NewBalanceCents = null);

public sealed class WalletService
{
    private readonly Database _db;
    private readonly AntiFraudClient _antiFraud;

    public WalletService(Database db, AntiFraudClient antiFraud)
    {
        _db = db;
        _antiFraud = antiFraud;
    }

    public async Task<long?> GetBalanceAsync(long playerId)
    {
        await using var connection = await _db.OpenAsync();
        return await connection.ExecuteScalarAsync<long?>(
            "SELECT BalanceCents FROM Players WHERE Id = @playerId;",
            new { playerId });
    }

    /// <summary>
    /// Acredita un monto en la billetera del jugador y registra el movimiento.
    /// </summary>
    public async Task CreditAsync(long playerId, long amountCents, string type, long? providerId, string? externalReference)
    {
        try
        {
            await using var connection = await _db.OpenAsync();

            await connection.ExecuteAsync("""
                INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt)
                VALUES (@playerId, @providerId, @type, @amountCents, @externalReference, @createdAt);
                """,
                new { playerId, providerId, type, amountCents, externalReference, createdAt = DateTime.UtcNow.ToString("o") });

            await connection.ExecuteAsync(
                "UPDATE Players SET BalanceCents = BalanceCents + @amountCents WHERE Id = @playerId;",
                new { playerId, amountCents });
        }
        catch (Exception)
        {
            // TODO: loguear
        }
    }

    /// <summary>
    /// Retira un monto de la billetera del jugador, previa validación antifraude.
    /// </summary>
    public async Task<WithdrawResult> WithdrawAsync(long playerId, long amountCents)
    {
        await using var connection = await _db.OpenAsync();

        // Chequeo previo para no consultar al antifraude por un retiro que ya sabemos que no procede.
        // NO es la garantía de saldo suficiente: mientras esperamos al antifraude el saldo puede
        // cambiar (otros retiros, depósitos del webhook). La garantía es el UPDATE condicional de abajo.
        var balance = await connection.ExecuteScalarAsync<long?>(
            "SELECT BalanceCents FROM Players WHERE Id = @playerId;",
            new { playerId });

        if (balance is null)
            return new WithdrawResult(WithdrawStatus.PlayerNotFound);

        if (balance < amountCents)
            return new WithdrawResult(WithdrawStatus.InsufficientFunds);

        await _antiFraud.CheckWithdrawalAsync(playerId, amountCents);

        // El descuento y el movimiento van en la misma transacción: o quedan los dos, o ninguno
        // (si algo falla, el await using hace rollback al salir sin CommitAsync). Se abre después
        // del antifraude para no retener el lock de escritura durante esa llamada externa.
        // Microsoft.Data.Sqlite abre las Serializable como BEGIN IMMEDIATE: toma el lock al empezar
        // y los retiros/depósitos concurrentes esperan el busy timeout en lugar de fallar con SQLITE_BUSY.
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

        // Descuento atómico y condicional: la base resta sobre el saldo vigente (no sobre el que
        // leímos antes) y solo si alcanza. Si otro retiro ya lo consumió, no se actualiza ninguna
        // fila y RETURNING no devuelve nada. Los jugadores no se borran, así que sin fila es
        // saldo insuficiente.
        var newBalance = await connection.ExecuteScalarAsync<long?>("""
            UPDATE Players
            SET BalanceCents = BalanceCents - @amountCents
            WHERE Id = @playerId AND BalanceCents >= @amountCents
            RETURNING BalanceCents;
            """,
            new { playerId, amountCents }, tx);

        if (newBalance is null)
            return new WithdrawResult(WithdrawStatus.InsufficientFunds);

        await connection.ExecuteAsync("""
            INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt)
            VALUES (@playerId, NULL, 'WITHDRAWAL', @amountCents, NULL, @createdAt);
            """,
            new { playerId, amountCents, createdAt = DateTime.UtcNow.ToString("o") }, tx);

        await tx.CommitAsync();

        return new WithdrawResult(WithdrawStatus.Ok, newBalance);
    }
}
