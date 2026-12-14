# Prueba técnica: Billetera Gampix

Ejercicio práctico con IA para la búsqueda de **Desarrollador/a Semi-Senior**. Dura **45 minutos** y lo hacés compartiendo pantalla con el entrevistador.

Podés usar la IA que quieras, integrada a tu IDE (Claude Code, Cursor, Copilot o similar). No evaluamos si escribís el código a mano: evaluamos **cómo dirigís a la IA, qué revisás y qué corregís**.

---

## Al empezar (unos 5 minutos, antes de arrancar el reloj)

Necesitás el **SDK de .NET 8 o superior**, git y tu IDE con la IA configurada. No hace falta Docker ni ninguna base de datos: la API usa SQLite en un archivo local.

Cloná el repositorio. Es de solo lectura: al final vas a subir tu solución a un repositorio tuyo (ver [Cómo entregar](#cómo-entregar)).

Levantá el proyecto y verificá que funcione:

```bash
dotnet run --project src/Wallet.Api
```

En otra terminal:

```bash
curl http://localhost:5080/players/1/balance
```

Si ves un JSON con el saldo, estás listo/a y arrancan los 45 minutos.

---

## Contexto

Es una versión muy simplificada de una billetera de jugadores de una plataforma de apuestas online.

> **Importante: todos los montos están expresados en centavos, como números enteros.**
> Todos los campos que terminan en `Cents` (`amountCents`, `balanceCents`, `AmountCents`, `BalanceCents`) cuentan centavos, no pesos.
>
> | Monto en pesos | Valor en el sistema |
> |---|---|
> | $1.500,00 | `150000` |
> | $25,50 | `2550` |
> | $0,99 | `99` |
>
> Es decir: para pasar de centavos a pesos se divide por 100. Un saldo de `15585200` son **$155.852,00**.

| Endpoint | Qué hace |
|---|---|
| `GET /players/{id}/balance` | Saldo del jugador |
| `POST /players/{id}/withdrawals` | Retiro de saldo. Body: `{ "amountCents": 10000 }` (retira $100,00) |
| `GET /players/{id}/movements?from=...&to=...` | Movimientos entre dos fechas, con el nombre del proveedor. Lo usa el backoffice de Operaciones |
| `POST /webhooks/payments` | **Sin implementar.** Es tu tarea |

Hay tres jugadores (ids 1, 2 y 3), cada uno con unos 30.000 movimientos de historial. La base se recrea cada vez que levantás la API.

```
src/Wallet.Api/
  Program.cs                  endpoints
  Data/Database.cs            esquema y datos iniciales
  Services/WalletService.cs   saldo, acreditación y retiro
  Services/ReportService.cs   reporte de movimientos
  Webhooks/PaymentsWebhook.cs webhook del proveedor de pagos (a implementar)
tools/ProviderSimulator/      simula al proveedor de pagos
```

---

## Consigna (45 minutos)

### Parte 1: reglas para la IA (5 min)

Antes de pedirle código a la IA, escribí un archivo de instrucciones para ella (`CLAUDE.md`, `.cursorrules`, `AGENTS.md` o el que use tu herramienta). Poné ahí lo que consideres importante para trabajar en **este** proyecto.

### Parte 2: webhook del proveedor de pagos (25 min)

Implementá `POST /webhooks/payments`. El proveedor de pagos **PagoRapido** (`ProviderId = 1`) lo llama cuando un depósito del jugador cambia de estado.

**Contrato del evento:**

```json
{
  "eventId": "evt_8f2c1a...",
  "playerId": 2,
  "amountCents": 150000,
  "status": "approved",
  "occurredAt": "2026-11-13T15:04:05Z"
}
```

- `amountCents` es el monto del depósito **en centavos**: `150000` = $1.500,00.
- `status` puede ser `approved` o `rejected`. Solo los `approved` acreditan saldo.
- `eventId` identifica el evento de forma única en el sistema del proveedor.
- El proveedor espera una respuesta **2xx**. Si no la recibe en 2 segundos, **reenvía el mismo evento**, y puede reenviarlo varias veces, incluso en paralelo.
- Un evento que ya fue procesado tiene que responder 2xx sin volver a acreditar.

Para probar, con la API levantada:

```bash
dotnet run --project tools/ProviderSimulator
```

El simulador corre cuatro escenarios y te dice si el saldo quedó como corresponde.

### Parte 3: revisión del código existente (10 min)

Usá la IA para revisar el resto del proyecto. Creá un archivo `PROBLEMAS.md` con los problemas que encuentres, **ordenados por gravedad**. Para cada uno, en una o dos líneas: dónde está, qué puede pasar en producción y cómo lo resolverías.

**No hace falta que los corrijas.** Queremos ver qué detectás y cómo priorizás.

### Parte 4: cierre (5 min)

Charlamos sobre lo que hiciste. Te vamos a preguntar, entre otras cosas, qué te propuso la IA que estuviera mal y cómo te diste cuenta.

---

## Qué tenés que entregar

- El código del webhook.
- El archivo de reglas para la IA.
- `PROBLEMAS.md`.
- Si tu herramienta lo permite, la conversación o el log de la sesión con la IA (podés guardarla como archivo dentro del repo).

Te sugerimos hacer **un commit al terminar cada parte**. Nos ayuda a ver cómo fuiste trabajando.

## Cómo entregar

Este repositorio es de solo lectura: lo podés clonar, pero no podés subir cambios acá. Tu solución va en **un repositorio tuyo**:

1. Creá un repositorio **privado** en tu cuenta de GitHub, vacío (sin README ni `.gitignore`). Por ejemplo, `prueba-billetera`.
2. Apuntá tu copia local a ese repositorio y subí tu trabajo:

   ```bash
   git remote set-url origin https://github.com/TU_USUARIO/prueba-billetera.git
   git add -A
   git commit -m "Prueba técnica: solución"
   git push -u origin main
   ```

3. En tu repositorio, entrá a *Settings → Collaborators → Add people* e invitá a **`Gampix-GerardoPiemontese`**.

Mantenelo privado: la misma prueba la hacen otros candidatos.
