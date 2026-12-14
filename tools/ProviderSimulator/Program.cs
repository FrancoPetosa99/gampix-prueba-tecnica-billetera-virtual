// Simula al proveedor de pagos "PagoRapido" enviando webhooks a la API.
// Uso: dotnet run --project tools/ProviderSimulator [baseUrl]
// Por defecto: http://localhost:5080

using System.Net.Http.Json;

var baseUrl = args.Length > 0 ? args[0] : "http://localhost:5080";
using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };

const long playerId = 2;
var allPassed = true;

Console.WriteLine($"Simulador PagoRapido -> {baseUrl}\n");

// Escenario 1: el mismo depósito aprobado llega 5 veces en paralelo (reintentos del proveedor).
allPassed &= await RunScenario(
    "1. Depósito aprobado enviado 5 veces en paralelo",
    new { eventId = NewEventId(), playerId, amountCents = 150_000L, status = "approved", occurredAt = DateTime.UtcNow },
    parallelSends: 5,
    expectedDeltaCents: 150_000L);

// Escenario 2: un reintento tardío del mismo evento, después de haber sido procesado.
var lateEvent = new { eventId = NewEventId(), playerId, amountCents = 80_000L, status = "approved", occurredAt = DateTime.UtcNow };
await Send(lateEvent);
allPassed &= await RunScenario(
    "2. Reintento tardío de un evento ya procesado",
    lateEvent,
    parallelSends: 1,
    expectedDeltaCents: 0L);

// Escenario 3: un depósito rechazado no acredita nada.
allPassed &= await RunScenario(
    "3. Depósito rechazado enviado 2 veces",
    new { eventId = NewEventId(), playerId, amountCents = 999_999L, status = "rejected", occurredAt = DateTime.UtcNow },
    parallelSends: 2,
    expectedDeltaCents: 0L);

// Escenario 4: dos depósitos distintos en paralelo se acreditan los dos.
var before4 = await GetBalance();
var e1 = new { eventId = NewEventId(), playerId, amountCents = 10_000L, status = "approved", occurredAt = DateTime.UtcNow };
var e2 = new { eventId = NewEventId(), playerId, amountCents = 20_000L, status = "approved", occurredAt = DateTime.UtcNow };
var codes4 = await Task.WhenAll(Send(e1), Send(e2));
var after4 = await GetBalance();
allPassed &= Report("4. Dos depósitos distintos en paralelo", codes4, before4, after4, 30_000L);

Console.WriteLine(allPassed ? "\nRESULTADO: todos los escenarios OK" : "\nRESULTADO: hay escenarios con error");
return allPassed ? 0 : 1;

async Task<bool> RunScenario(string name, object paymentEvent, int parallelSends, long expectedDeltaCents)
{
    var before = await GetBalance();
    var codes = await Task.WhenAll(Enumerable.Range(0, parallelSends).Select(_ => Send(paymentEvent)));
    var after = await GetBalance();
    return Report(name, codes, before, after, expectedDeltaCents);
}

bool Report(string name, int[] statusCodes, long before, long after, long expectedDeltaCents)
{
    var delta = after - before;
    var allSuccess = statusCodes.All(c => c is >= 200 and < 300);
    var ok = delta == expectedDeltaCents && allSuccess;

    Console.WriteLine(name);
    Console.WriteLine($"   Respuestas HTTP: {string.Join(", ", statusCodes)} {(allSuccess ? "" : "(el proveedor espera 2xx en todos los envíos)")}");
    Console.WriteLine($"   Variación de saldo: {delta} centavos (esperado: {expectedDeltaCents})");
    Console.WriteLine($"   {(ok ? "OK" : "ERROR")}\n");
    return ok;
}

async Task<int> Send(object paymentEvent)
{
    try
    {
        var response = await http.PostAsJsonAsync("/webhooks/payments", paymentEvent);
        return (int)response.StatusCode;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   Error de conexión: {ex.Message}");
        return 0;
    }
}

async Task<long> GetBalance()
{
    var body = await http.GetFromJsonAsync<BalanceResponse>($"/players/{playerId}/balance");
    return body?.BalanceCents ?? throw new InvalidOperationException("No se pudo leer el saldo.");
}

static string NewEventId() => $"evt_{Guid.NewGuid():N}";

sealed record BalanceResponse(long PlayerId, long BalanceCents);
