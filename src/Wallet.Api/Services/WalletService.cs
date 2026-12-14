using Dapper;
using Microsoft.Extensions.Options;
using Wallet.Api.Data;

namespace Wallet.Api.Services;

public enum WithdrawStatus { Ok, PlayerNotFound, InsufficientFunds, RejectedByAntiFraud, AntiFraudUnavailable }

public sealed record WithdrawResult(WithdrawStatus Status, long? NewBalanceCents = null);

public sealed class WalletService
{
    private readonly Database _db;
    private readonly IAntiFraudClient _antiFraud;
    private readonly TimeSpan _antiFraudTimeout;
    private readonly ILogger<WalletService> _logger;

    public WalletService(Database db, IAntiFraudClient antiFraud, IOptions<AntiFraudOptions> antiFraudOptions, ILogger<WalletService> logger)
    {
        _db = db;
        _antiFraud = antiFraud;
        _antiFraudTimeout = TimeSpan.FromMilliseconds(antiFraudOptions.Value.TimeoutMs);
        _logger = logger;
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

        // Se consulta antes de tocar el saldo: si no aprueba explícitamente, no se mueve nada.
        var antiFraud = await CheckAntiFraudAsync(playerId, amountCents);
        if (antiFraud != WithdrawStatus.Ok)
            return new WithdrawResult(antiFraud);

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

    /// <summary>
    /// Consulta al antifraude con política fail-closed: el retiro solo sigue si el servicio
    /// responde <see cref="AntiFraudDecision.Approved"/> dentro del timeout. Si rechaza, tarda
    /// demasiado o falla, el retiro no se paga.
    /// </summary>
    private async Task<WithdrawStatus> CheckAntiFraudAsync(long playerId, long amountCents)
    {
        using var timeout = new CancellationTokenSource(_antiFraudTimeout);
        try
        {
            // WaitAsync corta la espera aunque el cliente ignore el token y no termine nunca.
            var decision = await _antiFraud
                .CheckWithdrawalAsync(playerId, amountCents, timeout.Token)
                .WaitAsync(timeout.Token);

            if (decision == AntiFraudDecision.Approved)
                return WithdrawStatus.Ok;

            _logger.LogWarning("Retiro rechazado por el antifraude: jugador {PlayerId}, {AmountCents} centavos.", playerId, amountCents);
            return WithdrawStatus.RejectedByAntiFraud;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _logger.LogError("El antifraude no respondió en {TimeoutMs} ms: se rechaza el retiro del jugador {PlayerId}.",
                _antiFraudTimeout.TotalMilliseconds, playerId);
            return WithdrawStatus.AntiFraudUnavailable;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falló la consulta al antifraude: se rechaza el retiro del jugador {PlayerId}.", playerId);
            return WithdrawStatus.AntiFraudUnavailable;
        }
    }
}
