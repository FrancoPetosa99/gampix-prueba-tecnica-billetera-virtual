namespace Wallet.Api.Services;

/// <summary>Veredicto del servicio de prevención de fraude sobre un retiro.</summary>
public enum AntiFraudDecision { Approved, Rejected }

/// <summary>
/// Servicio externo de prevención de fraude que se consulta antes de aprobar un retiro.
/// Quien lo llama decide qué hacer si no responde a tiempo o falla (ver <see cref="WalletService"/>).
/// </summary>
public interface IAntiFraudClient
{
    Task<AntiFraudDecision> CheckWithdrawalAsync(long playerId, long amountCents, CancellationToken cancellationToken);
}

/// <summary>
/// Simula la llamada al servicio externo: tarda 100-300 ms y aprueba todos los retiros.
/// </summary>
public sealed class AntiFraudClient : IAntiFraudClient
{
    public async Task<AntiFraudDecision> CheckWithdrawalAsync(long playerId, long amountCents, CancellationToken cancellationToken)
    {
        await Task.Delay(Random.Shared.Next(100, 300), cancellationToken);
        return AntiFraudDecision.Approved;
    }
}

/// <summary>Configuración de la consulta al antifraude (sección "AntiFraud" de appsettings).</summary>
public sealed class AntiFraudOptions
{
    /// <summary>
    /// Tiempo máximo de espera de la respuesta. Pasado ese tiempo el retiro se rechaza (fail-closed).
    /// </summary>
    public int TimeoutMs { get; set; } = 1000;
}
