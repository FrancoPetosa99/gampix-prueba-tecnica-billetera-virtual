using Dapper;
using Wallet.Api.Data;

namespace Wallet.Api.Services;

public enum PaymentEventStatus { Approved, Rejected }

public enum PaymentEventResult { Credited, RejectedRecorded, AlreadyProcessed, PlayerNotFound }

/// <summary>
/// Evento de un proveedor de pagos, ya validado. AmountCents en centavos (150000 = $1.500,00).
/// </summary>
public sealed record IncomingPaymentEvent(
    long ProviderId,
    string EventId,
    long PlayerId,
    long AmountCents,
    PaymentEventStatus Status,
    DateTimeOffset OccurredAt,
    DateTimeOffset ReceivedAt);

/// <summary>
/// Procesa de forma idempotente los eventos de depósito que notifican los proveedores de pagos.
/// </summary>
public sealed class PaymentEventService
{
    private readonly Database _db;

    public PaymentEventService(Database db) => _db = db;

    /// <summary>
    /// Registra el evento en PaymentEvents y, si está aprobado, acredita el depósito.
    /// Todo en una transacción: la deduplicación la garantiza el UNIQUE (ProviderId, EventId).
    /// Si el INSERT del evento no inserta nada, el evento ya se había procesado y no se toca nada más.
    /// </summary>
    public async Task<PaymentEventResult> ProcessAsync(IncomingPaymentEvent e)
    {
        await using var connection = await _db.OpenAsync();

        // Camino rápido para reenvíos: si el evento ya está registrado, se descarta sin tomar el lock
        // de escritura (en WAL las lecturas no esperan a los escritores), así el ACK sale enseguida.
        // NO es la garantía de idempotencia: dos reenvíos en paralelo pueden pasar este chequeo a la vez.
        // Lo que garantiza que se procese una sola vez es el INSERT ... ON CONFLICT de más abajo.
        var alreadyRecorded = await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM PaymentEvents WHERE ProviderId = @ProviderId AND EventId = @EventId);",
            new { e.ProviderId, e.EventId });

        if (alreadyRecorded)
            return PaymentEventResult.AlreadyProcessed;

        // Microsoft.Data.Sqlite abre las transacciones Serializable como BEGIN IMMEDIATE: toma el
        // lock de escritura al empezar, así dos requests concurrentes se serializan (esperando el
        // busy timeout) en lugar de fallar con SQLITE_BUSY al pasar de lectura a escritura.
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

        var playerExists = await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM Players WHERE Id = @PlayerId);",
            new { e.PlayerId }, tx);

        if (!playerExists)
            return PaymentEventResult.PlayerNotFound;

        var occurredAt = e.OccurredAt.UtcDateTime.ToString("o");
        var receivedAt = e.ReceivedAt.UtcDateTime.ToString("o");

        var recorded = await connection.ExecuteAsync("""
            INSERT INTO PaymentEvents (ProviderId, EventId, PlayerId, AmountCents, Status, OccurredAt, ReceivedAt)
            VALUES (@ProviderId, @EventId, @PlayerId, @AmountCents, @status, @occurredAt, @receivedAt)
            ON CONFLICT (ProviderId, EventId) DO NOTHING;
            """,
            new { e.ProviderId, e.EventId, e.PlayerId, e.AmountCents, status = ToDbStatus(e.Status), occurredAt, receivedAt },
            tx);

        if (recorded == 0)
            return PaymentEventResult.AlreadyProcessed;

        if (e.Status == PaymentEventStatus.Rejected)
        {
            await tx.CommitAsync();
            return PaymentEventResult.RejectedRecorded;
        }

        // Sin ON CONFLICT a propósito: si el evento era nuevo, no puede existir ya un movimiento
        // con esta referencia. Si existe, hay una inconsistencia y preferimos fallar (rollback + 500).
        await connection.ExecuteAsync("""
            INSERT INTO Movements (PlayerId, ProviderId, Type, AmountCents, ExternalReference, CreatedAt, OccurredAt)
            VALUES (@PlayerId, @ProviderId, 'DEPOSIT', @AmountCents, @EventId, @receivedAt, @occurredAt);
            """,
            new { e.PlayerId, e.ProviderId, e.AmountCents, e.EventId, receivedAt, occurredAt },
            tx);

        await connection.ExecuteAsync(
            "UPDATE Players SET BalanceCents = BalanceCents + @AmountCents WHERE Id = @PlayerId;",
            new { e.AmountCents, e.PlayerId }, tx);

        await tx.CommitAsync();
        return PaymentEventResult.Credited;
    }

    private static string ToDbStatus(PaymentEventStatus status) => status switch
    {
        PaymentEventStatus.Approved => "approved",
        PaymentEventStatus.Rejected => "rejected",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };
}
