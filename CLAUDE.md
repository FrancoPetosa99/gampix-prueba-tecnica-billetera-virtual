# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Contexto

Billetera de jugadores de una plataforma de apuestas online, muy simplificada. Es una prueba técnica: ver `README.md` para la consigna completa y el contrato del webhook. El código, los comentarios y los mensajes de la API están en español; mantené ese idioma.

Stack: .NET 8 (minimal API de ASP.NET Core), Dapper, SQLite (`Microsoft.Data.Sqlite`). No hay ORM, ni Docker, ni linter configurado. Tests de integración con xUnit en `tests/Wallet.Api.Tests`.

## Comandos

```bash
dotnet build BilleteraGampix.sln                 # compila la API y el simulador
dotnet run --project src/Wallet.Api              # levanta la API en http://localhost:5080
dotnet run --project tools/ProviderSimulator     # con la API levantada: prueba el webhook (exit code 0 = todo OK)
dotnet test BilleteraGampix.sln                  # tests de integración (no necesitan la API levantada)
curl http://localhost:5080/players/1/balance     # verificación rápida
```

- La base (`wallet.db`, en el directorio desde donde se corre) se **borra y se recrea con datos de prueba en cada arranque** (`Database.InitializeAsync`). Cualquier cambio de esquema (tablas, índices, constraints) va en ese método; no hay migraciones.
- Si el puerto 5080 está ocupado es porque ya hay una instancia corriendo; no levantes otra.
- Hay dos verificaciones del webhook:
  - `tests/Wallet.Api.Tests`: levanta la API en memoria (`WebApplicationFactory`, sin puerto) contra un SQLite temporal propio. Cubre la idempotencia con reenvíos en paralelo, reintentos tardíos, rechazados, dos instancias de la API contra la misma base y los `UNIQUE` de la base. Cualquier cambio al webhook tiene que mantenerlos en verde.
  - El simulador. Corre 4 escenarios contra el jugador 2: el mismo evento 5 veces en paralelo, un reintento tardío, un evento `rejected` y dos eventos distintos en paralelo. Todos tienen que responder 2xx y dejar el saldo exacto.

## Arquitectura

- `Program.cs`: registro de DI y todos los endpoints, salvo el webhook. `Database` y `AntiFraudClient` son singletons; los servicios son scoped.
- `Data/Database.cs`: fábrica de conexiones (`OpenAsync` abre una `SqliteConnection` nueva por llamada) más el esquema y el seed (3 jugadores con unos 30.000 movimientos cada uno, y 3 proveedores; `ProviderId = 1` es **PagoRapido**). Usa WAL y `Default Timeout=10` (busy timeout) en el connection string.
- `Services/WalletService.cs`: saldo y retiro. No tiene un método genérico de acreditación: los depósitos se acreditan solo por `PaymentEventService`, que registra el evento y el movimiento y suma el saldo en una transacción idempotente.
- `Services/ReportService.cs`: movimientos por rango de fechas, que usa el backoffice.
- `Webhooks/PaymentsWebhook.cs`: el `PaymentEvent` y `MapPaymentsWebhook()`, una extensión de `WebApplication` que se llama desde `Program.cs`. Valida la entrada y delega en `Services/PaymentEventService.cs`, que registra el evento en `PaymentEvents` y acredita los `approved` en una sola transacción.
- `tools/ProviderSimulator`: una app de consola independiente que habla con la API por HTTP.

### Modelo de datos

- `Players.BalanceCents` es un saldo **desnormalizado**: tiene que ser siempre igual a la suma de `Movements` (`DEPOSIT`/`WIN` suman; `BET`/`WITHDRAWAL` restan, aunque `AmountCents` se guarda positivo). Toda operación que mueve plata inserta el movimiento **y** actualiza el saldo en la **misma transacción**.
- `Movements.ExternalReference` es el id del movimiento en el sistema del proveedor. Para depósitos de PagoRapido corresponde al `eventId`. Hoy no tiene índice ni constraint `UNIQUE`.
- `CreatedAt` se guarda como TEXT en ISO 8601 (`ToString("o")`), en UTC.
- `PaymentEvents` es el historial de eventos recibidos por el webhook de pagos (`approved` y `rejected`), con `UNIQUE (ProviderId, EventId)` como clave de idempotencia. No mueve saldo: los rechazados van **solo** ahí, nunca a `Movements` (romperían la suma del saldo y el reporte). Un `approved` nuevo genera además un `DEPOSIT` en `Movements` en la misma transacción.
- `CreatedAt` es cuándo registramos nosotros el movimiento (en un webhook, cuándo recibimos el evento). `OccurredAt` (nullable) es cuándo ocurrió según el proveedor, normalizado a UTC. No mezclarlas: son relojes distintos.

## Reglas para trabajar en este proyecto

- **Montos siempre en centavos, como `long`.** Nunca `double`/`decimal` ni conversiones a pesos dentro del dominio. `150000` = $1.500,00.
- **El webhook tiene que ser idempotente y seguro ante concurrencia.** El proveedor reenvía el mismo `eventId` varias veces, incluso en paralelo, si no recibe 2xx en menos de 2 segundos. La deduplicación tiene que garantizarla la base (constraint `UNIQUE` más inserción atómica en la misma transacción que el crédito). Un `SELECT` previo "¿ya existe?" o un lock en memoria no alcanzan: hay una condición de carrera, o no sobrevive a varias instancias. Un evento duplicado o `rejected` responde 2xx sin acreditar.
- Validar la entrada del webhook: `status` desconocido, monto <= 0, jugador inexistente. Un error de validación no se debe "tragar" con un 2xx que oculte el problema, salvo que el contrato lo indique.
- El código existente **no es una referencia de buenas prácticas** y tiene problemas conocidos. No lo copies ni lo reutilices sin revisarlo. En particular:
  - `WithdrawAsync` hace leer-modificar-escribir sin atomicidad.
  - Hay un `.Result` bloqueante en el endpoint de saldo.
  - Hay un N+1 en `ReportService`.
- Todo async de punta a punta (`await`, sin `.Result`/`.Wait()`). SQL siempre parametrizado con Dapper.
- No toques los datos del seed ni el contrato público de los endpoints existentes, salvo que se pida explícitamente.
- Después de cambiar el webhook: `dotnet build`, reiniciar la API (la base se recrea) y correr el simulador.
