using Wallet.Api.Services;

namespace Wallet.Api.Webhooks;

/// <summary>
/// Evento que envía el proveedor de pagos "PagoRapido" (ProviderId = 1)
/// cuando un depósito del jugador cambia de estado. Ver el contrato completo en el README.
/// AmountCents: monto en centavos (150000 = $1.500,00).
/// OccurredAt: cuándo lo procesó el proveedor. Es DateTimeOffset para no perder el offset
/// si el proveedor no manda UTC; se guarda normalizado a UTC.
/// </summary>
public sealed record PaymentEvent(
    string EventId,
    long PlayerId,
    long AmountCents,
    string Status,
    DateTimeOffset OccurredAt);

public static class PaymentsWebhook
{
    private const long PagoRapidoProviderId = 1;
    private const string StatusApproved = "approved";
    private const string StatusRejected = "rejected";

    public static void MapPaymentsWebhook(this WebApplication app)
    {
        app.MapPost("/webhooks/payments", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        PaymentEvent paymentEvent, PaymentEventService paymentEvents, ILogger<PaymentEvent> logger)
    {
        // Se toma al entrar, antes de validar o esperar el lock de la base: es cuándo recibimos el evento.
        var receivedAt = DateTimeOffset.UtcNow;

        var error = Validate(paymentEvent);
        if (error is not null)
        {
            logger.LogWarning("Webhook de pagos inválido ({EventId}): {Error}", paymentEvent.EventId, error);
            return Results.BadRequest(new { error });
        }

        var status = paymentEvent.Status == StatusApproved ? PaymentEventStatus.Approved : PaymentEventStatus.Rejected;

        var result = await paymentEvents.ProcessAsync(new IncomingPaymentEvent(
            PagoRapidoProviderId, paymentEvent.EventId, paymentEvent.PlayerId, paymentEvent.AmountCents,
            status, paymentEvent.OccurredAt, receivedAt));

        switch (result)
        {
            case PaymentEventResult.Credited:
                logger.LogInformation("Depósito {EventId} acreditado: {AmountCents} centavos al jugador {PlayerId}.",
                    paymentEvent.EventId, paymentEvent.AmountCents, paymentEvent.PlayerId);
                return Results.Ok(new { eventId = paymentEvent.EventId, result = "credited" });

            // Un rechazado queda registrado pero no mueve saldo. Respondemos 2xx para que el proveedor no reintente.
            case PaymentEventResult.RejectedRecorded:
                logger.LogInformation("Depósito {EventId} rechazado: registrado, no se acredita.", paymentEvent.EventId);
                return Results.Ok(new { eventId = paymentEvent.EventId, result = "rejected_recorded" });

            case PaymentEventResult.AlreadyProcessed:
                logger.LogInformation("Evento {EventId} ya procesado: no se vuelve a procesar.", paymentEvent.EventId);
                return Results.Ok(new { eventId = paymentEvent.EventId, result = "already_processed" });

            case PaymentEventResult.PlayerNotFound:
                logger.LogWarning("Depósito {EventId} para jugador inexistente {PlayerId}.", paymentEvent.EventId, paymentEvent.PlayerId);
                return Results.NotFound(new { error = $"El jugador {paymentEvent.PlayerId} no existe." });

            default:
                throw new InvalidOperationException($"Resultado de evento de pago inesperado: {result}");
        }
    }

    private static string? Validate(PaymentEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.EventId))
            return "eventId es obligatorio.";
        if (e.PlayerId <= 0)
            return "playerId es obligatorio y debe ser mayor a 0.";
        if (e.AmountCents <= 0)
            return "amountCents debe ser mayor a 0.";
        if (e.OccurredAt == default)
            return "occurredAt es obligatorio.";
        if (e.Status != StatusApproved && e.Status != StatusRejected)
            return $"status desconocido: '{e.Status}'. Valores válidos: '{StatusApproved}', '{StatusRejected}'.";
        return null;
    }
}
