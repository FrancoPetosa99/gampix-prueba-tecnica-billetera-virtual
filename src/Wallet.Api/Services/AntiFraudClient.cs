namespace Wallet.Api.Services;

/// <summary>
/// Simula la llamada a un servicio externo de prevención de fraude antes de aprobar un retiro.
/// </summary>
public sealed class AntiFraudClient
{
    public Task CheckWithdrawalAsync(long playerId, long amountCents)
        => Task.Delay(Random.Shared.Next(100, 300));
}
