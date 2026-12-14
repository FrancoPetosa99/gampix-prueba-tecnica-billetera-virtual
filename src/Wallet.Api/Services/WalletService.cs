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

        var balance = await connection.ExecuteScalarAsync<long?>(
            "SELECT BalanceCents FROM Players WHERE Id = @playerId;",
            new { playerId });

        if (balance is null)
            return new WithdrawResult(WithdrawStatus.PlayerNotFound);

        if (balance < amountCents)
            return new WithdrawResult(WithdrawStatus.InsufficientFunds);

        await _antiFraud.CheckWithdrawalAsync(playerId, amountCents);

        var newBalance = balance.Value - amountCents;

        await connection.ExecuteAsync(
            "UPDATE Players SET BalanceCents = @newBalance WHERE Id = @playerId;",
            new { playerId, newBalance });

        await connection.ExecuteAsync("""
            INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt)
            VALUES (@playerId, NULL, 'WITHDRAWAL', @amountCents, NULL, @createdAt);
            """,
            new { playerId, amountCents, createdAt = DateTime.UtcNow.ToString("o") });

        return new WithdrawResult(WithdrawStatus.Ok, newBalance);
    }
}
