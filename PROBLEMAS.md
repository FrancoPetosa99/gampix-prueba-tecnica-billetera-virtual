# Problemas encontrados

Ordenados por gravedad. Para cada uno: **dónde**, qué puede pasar en producción y cómo lo resolvería.
No están corregidos (salvo lo que corresponde al webhook, que es la parte 2).

## Crítica: pérdida de plata o de datos

1. **El webhook de pagos no autentica al emisor.** `Webhooks/PaymentsWebhook.cs`. Cualquiera que conozca la URL puede mandar un `approved` con el `playerId` y el monto que quiera y acreditarse plata. Lo resolvería verificando una firma HMAC del body con un secreto compartido con el proveedor (más un timestamp para frenar replays), y conciliando contra los depósitos que iniciamos nosotros (jugador y monto esperados).

2. **Carrera en el retiro: doble retiro y depósitos perdidos.** `Services/WalletService.cs:61-77`. Lee el saldo, espera 100-300 ms al antifraude y escribe un saldo **absoluto** (`SET BalanceCents = @newBalance`). Dos retiros en paralelo pasan los dos el control (saldo negativo), y un depósito del webhook que entra en esa ventana se pisa: queda el `DEPOSIT` en `Movements` pero el saldo no lo refleja. Lo resolvería con un `UPDATE ... SET BalanceCents = BalanceCents - @monto WHERE Id = @id AND BalanceCents >= @monto` atómico, chequeando las filas afectadas y devolviendo el saldo con `RETURNING`.

3. **El retiro no usa transacción.** `Services/WalletService.cs:75-83`. El `UPDATE` del saldo y el `INSERT` del movimiento son dos sentencias sueltas: si falla la segunda o se cae el proceso en el medio, el saldo queda descontado sin movimiento y se rompe la regla saldo = suma de movimientos. Lo resolvería con las dos sentencias en la misma transacción (junto con el punto 2).

4. **Ningún endpoint tiene autenticación ni autorización.** `Program.cs:17-43`. Cualquiera puede retirar del saldo de cualquier jugador o leer sus movimientos cambiando el `playerId` en la URL (IDOR). Lo resolvería con autenticación (por ejemplo JWT), validando que el `playerId` de la ruta sea el del token, y con un rol de backoffice para el reporte.

5. **La base se borra en cada arranque.** `Data/Database.cs:33-37` (`DROP TABLE`). En la prueba es intencional, pero en producción un deploy o un reinicio borra todos los saldos. Con dos instancias, la que arranca le borra la base a la que ya está atendiendo. Lo resolvería con migraciones versionadas (DbUp o FluentMigrator) y con el seed solo en el entorno de desarrollo.

## Alta

6. **El antifraude no puede rechazar nada.** `Services/AntiFraudClient.cs:8` y `Services/WalletService.cs:71`. `CheckWithdrawalAsync` devuelve un `Task` sin veredicto y el resultado no se usa, así que un retiro marcado como fraude se paga igual. Tampoco tiene timeout. Lo resolvería haciendo que devuelva una decisión que, si es negativa, rechace el retiro, con timeout y una política explícita si el servicio no responde (fail-closed). Lo llamaría antes de tocar el saldo.

7. **`CreditAsync` no usa transacción, se traga las excepciones y acepta cualquier `type`.** `Services/WalletService.cs:32-52`. Puede quedar un movimiento sin saldo o un saldo sin movimiento, y quien lo llama cree que acreditó (el `catch {}` oculta incluso un duplicado rechazado por el `UNIQUE`). Con `type = "BET"` suma saldo, cuando en la suma de movimientos un `BET` resta. Hoy nadie lo usa, pero es una trampa para el próximo que lo reutilice. Lo resolvería con una transacción, sin el `catch` (o logueando y relanzando), y restringiendo el tipo a `DEPOSIT`/`WIN`. Si no se va a usar, lo borraría.

8. **`.Result` bloqueante en el endpoint de saldo.** `Program.cs:19`. Bajo carga agota el thread pool y suben las latencias de **todos** los endpoints, incluido el webhook. Si el webhook pasa los 2 s, el proveedor reintenta en paralelo y empeora la situación. Lo resolvería con una lambda `async` y `await`.

9. **N+1 en el reporte del backoffice.** `Services/ReportService.cs:33-42`. Hace una consulta a `Providers` por cada movimiento: un año de un jugador son unas 30.000 consultas en un solo request, con timeouts y carga sobre la base. Lo resolvería con un `LEFT JOIN Providers` en la consulta principal.

10. **El filtro de fechas del reporte compara strings, no fechas.** `Services/ReportService.cs:26-29`. Solo funciona si `from`/`to` llegan en UTC y con el mismo formato que lo guardado: si el `DateTime` llega con `Kind = Local`, `ToString("o")` le agrega `-03:00` en vez de `Z` y la ventana se corre unas horas. Además, `to=2026-01-31` deja afuera todo el último día. Lo resolvería normalizando a UTC (`DateTimeOffset` y `ToUniversalTime()`), usando un intervalo semiabierto `[from, to)` y validando que `from <= to`.

11. **El reporte no tiene límite ni índice.** `Services/ReportService.cs:22-29` y el esquema de `Movements` en `Data/Database.cs`. No hay índice en `(PlayerId, CreatedAt)`, así que cada consulta recorre la tabla entera (que solo crece), y sin paginación carga todo el rango en memoria y en el JSON. Lo resolvería con ese índice, paginación por cursor o `LIMIT` y un rango máximo de fechas.

## Media

12. **La base no tiene constraints de integridad.** `Data/Database.cs:39-63`. No hay foreign keys (`PlayerId`, `ProviderId`; además, SQLite requiere `PRAGMA foreign_keys = ON` en cada conexión) ni checks `BalanceCents >= 0`, `AmountCents > 0` o `Type IN (...)`. Bugs como los de los puntos 2 y 7 corrompen datos en silencio en lugar de fallar. Lo resolvería agregando esas constraints, para que la base sea la última línea de defensa.

13. **El busy timeout de 10 s es mayor que el timeout de 2 s del proveedor.** `appsettings.json:4` y `Data/Database.cs:17`. SQLite admite un solo escritor: con escrituras concurrentes (por ejemplo, retiros lentos), un webhook puede esperar hasta 10 s, el proveedor reintenta en paralelo y suma más requests a la espera (tormenta de reintentos). Lo resolvería bajando el timeout por debajo de los 2 s, o recibiendo y encolando el evento (inbox) para responder 2xx enseguida. En producción usaría un motor con locks por fila (Postgres).

14. **Un `eventId` repetido con otro contenido se acepta en silencio.** `Services/PaymentEventService.cs:44-49` y `73`. Si llega el mismo `eventId` con otro monto, jugador o estado, se responde `already_processed` sin avisar. Así pasa inadvertido un bug del proveedor o una manipulación. Lo resolvería comparando contra lo guardado y, si difiere, logueando una alerta y respondiendo `409`.

15. **Un evento para un jugador inexistente no queda registrado.** `Services/PaymentEventService.cs:60-61`. Responde `404` sin guardar nada: el proveedor reintenta indefinidamente y, si se rinde, perdemos el rastro de un pago que quizá sí se cobró. Lo resolvería guardándolo en una tabla de cuarentena (dead-letter) con una alerta, y acordando con el proveedor qué código devolver.

16. **El monto no tiene tope.** `Webhooks/PaymentsWebhook.cs:80`. Un `amountCents` enorme puede desbordar `BalanceCents`: en SQLite, el desborde de una suma entera se convierte en `REAL`, y después falla la lectura como `long` o se pierde precisión. Lo resolvería con un monto máximo por depósito y un `CHECK` en la base.

17. **No hay manejo global de errores ni logging en los servicios.** `Program.cs` y `Services/WalletService.cs:50` (`// TODO: loguear`). Las excepciones terminan en un 500 genérico sin contexto ni id de correlación, y los errores de `CreditAsync` desaparecen. Lo resolvería con `UseExceptionHandler` y ProblemDetails, más logging estructurado con el `playerId`/`eventId`.

## Baja

18. **La ruta de la base es relativa.** `appsettings.json:4` (`Data Source=wallet.db`). Depende del directorio desde donde se corre: dos arranques desde carpetas distintas usan dos bases distintas sin que nadie lo note. Lo resolvería con una ruta absoluta configurada por entorno.

19. **El proveedor está fijo en el código.** `Webhooks/PaymentsWebhook.cs:21` (`PagoRapidoProviderId = 1`). Para sumar otro proveedor hay que tocar el código. Lo resolvería derivando el `ProviderId` de la credencial o la firma con la que se autentica el request (ver el punto 1).
