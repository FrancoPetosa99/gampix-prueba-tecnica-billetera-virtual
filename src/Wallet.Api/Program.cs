using Wallet.Api.Data;
using Wallet.Api.Services;
using Wallet.Api.Webhooks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<IAntiFraudClient, AntiFraudClient>();
builder.Services.AddOptions<AntiFraudOptions>()
    .Bind(builder.Configuration.GetSection("AntiFraud"))
    .Validate(o => o.TimeoutMs > 0, "AntiFraud:TimeoutMs tiene que ser mayor a 0.")
    .ValidateOnStart();
builder.Services.AddScoped<WalletService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<PaymentEventService>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().InitializeAsync();

app.MapGet("/players/{playerId:long}/balance", async (long playerId, WalletService wallet) =>
{
    var balance = await wallet.GetBalanceAsync(playerId);

    return balance is null
        ? Results.NotFound()
        : Results.Ok(new { playerId, balanceCents = balance });
});

app.MapPost("/players/{playerId:long}/withdrawals", async (long playerId, WithdrawRequest request, WalletService wallet) =>
{
    if (request.AmountCents <= 0)
        return Results.BadRequest(new { error = "El monto debe ser mayor a 0." });

    var result = await wallet.WithdrawAsync(playerId, request.AmountCents);

    return result.Status switch
    {
        WithdrawStatus.Ok => Results.Ok(new { playerId, balanceCents = result.NewBalanceCents }),
        WithdrawStatus.PlayerNotFound => Results.NotFound(),
        WithdrawStatus.InsufficientFunds => Results.UnprocessableEntity(new { error = "Saldo insuficiente." }),
        WithdrawStatus.RejectedByAntiFraud => Results.Json(
            new { error = "Retiro rechazado por el control antifraude." }, statusCode: StatusCodes.Status403Forbidden),
        WithdrawStatus.AntiFraudUnavailable => Results.Json(
            new { error = "No se pudo validar el retiro con el control antifraude. Reintentá más tarde." },
            statusCode: StatusCodes.Status503ServiceUnavailable),
        _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
    };
});

app.MapGet("/players/{playerId:long}/movements", async (long playerId, DateTime from, DateTime to, ReportService reports) =>
    Results.Ok(await reports.GetMovementsAsync(playerId, from, to)));

app.MapPaymentsWebhook();

app.Run();

public sealed record WithdrawRequest(long AmountCents);

// Expone Program para los tests de integración (WebApplicationFactory<Program>).
public partial class Program;
