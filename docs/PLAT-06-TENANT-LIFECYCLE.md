# PLAT-06 — Administración del ciclo de vida de clínicas

- **Dictamen:** `PLAT06_IMPLEMENTATION_PASS_WITH_CONDITIONS`
- **Rama:** `feature/plat-06-tenant-lifecycle`
- **Base (`origin/develop`):** `d8a803ff80e9a3a7141ab4637a859363a839533c` (CI `46326179286` `completed/success`)
- **Trazabilidad:** `CU-15` (suspender/reactivar clínica), `CU-17` parcial (administrar ciclo de vida del tenant) y preservación de compatibilidad con `CU-11` (registro y aprovisionamiento existente).
- **Contrato gRPC (`docs/contracts/proto/platform_clinical/v1/platform_clinical.proto`):** sin modificaciones (`git hash-object`: `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`).
- **Migraciones EF Core:** sin nuevas migraciones ni cambios de esquema (`HasPendingModelChanges() == false`).

---

## 1. Alcance implementado

Se completaron las capacidades administrativas posteriores al registro sin ampliar la maquinaria de aprovisionamiento (`PLAT-05A`–`PLAT-05D`, `PLAT-H04`) y conservando deshabilitados por defecto los interruptores operativos (`AdminApi:Enabled = false`, `ProvisioningWorker:Enabled = false`, `ProvisioningWorker:RealActivationEnabled = false`, `ProvisioningWorker:MaxAutomaticRetries = 3`).

### 1.1 Dominio (`src/Saas.Platform.Api/Domain/Tenant.cs`)

Se añadieron los métodos y resultados explícitos:

- `bool TryUpdateAdministrativeData(bool hasName, string? name, bool hasContactEmail, string? contactEmail, DateTimeOffset updatedAtUtc, out bool changed, out IReadOnlyList<TenantValidationError> errors)`:
  - Actualiza `Name` y `ContactEmail` validando invariantes de longitud/formato, manteniendo intactos `OperationalState`, `MaxActiveAccounts` y la operación de aprovisionamiento; evita mutaciones cuando no existen cambios reales (`changed == false`, sin rotar `ConcurrencyStamp`).
- `bool TryUpdateQuota(int? maxActiveAccounts, DateTimeOffset updatedAtUtc, out TenantQuotaUpdateStatus status, out IReadOnlyList<TenantValidationError> errors)`:
  - Exige valor válido (`>= 1` conforme a la restricción CHECK de PostgreSQL `max_active_accounts >= 1`).
  - Permite establecer cuota cuando es `null` o incrementarla, trata el mismo valor como no-op idempotente y rechaza cualquier reducción (`QUOTA_REDUCTION_NOT_SUPPORTED`).
- `bool TrySuspend(DateTimeOffset updatedAtUtc, out TenantStateTransitionStatus status)`:
  - Transiciona `ACTIVA -> SUSPENDIDA`, resulta idempotente si ya está en `SUSPENDIDA` y rechaza `PENDIENTE_ADMIN`.
- `bool TryReactivate(TenantProvisioningOperation? initialProvisioningOperation, DateTimeOffset updatedAtUtc, out TenantReactivationStatus status, out string? failureReason)`:
  - Transiciona `SUSPENDIDA -> ACTIVA`, resulta idempotente si ya está en `ACTIVA` y rechaza `PENDIENTE_ADMIN`, cuota inválida o ausencia de aprovisionamiento inicial completado y coherente (`HasCoherentCompletedInitialProvisioning`).
  - Se reutiliza `ValidateDurableProvisioningEvidence` como verificación compartida de evidencia durable de aprovisionamiento.
  - Incluye el punto de extensión documentado para la futura validación de vigencia comercial de `PLAT-07` sin adelantarse a dicho incremento.

`MayAuthenticate` se mantiene derivado del estado operativo confirmado (`ACTIVA`), por lo que al suspender una clínica (`SUSPENDIDA`) `GetTenantAccessState` pasa a devolver `mayAuthenticate = false`, y al reactivarla (`ACTIVA`) vuelve a `true`.

### 1.2 Vertical Slices y persistencia

- `src/Saas.Platform.Api/Features/Tenants/TenantLifecyclePersistence.cs`: helper compartido de carga transaccional/lectura (`FindTenantForUpdateAsync`, `FindReadOnlyOperationAsync`, `TryBindExpectedStamp`, `TrySaveChangesWithConcurrencyAsync`, `LoadDetailsAsync`).
- `src/Saas.Platform.Api/Features/Tenants/GetTenantById/TenantDetails.cs`: extiende `TenantDetails` con `Guid ConcurrencyStamp = default` y su mapeo en `TenantDetailsMapper.Map`.
- Casos de uso registrados como `Scoped` en `src/Saas.Platform.Api/PlatformHostFactory.cs`:
  - `src/Saas.Platform.Api/Features/Tenants/UpdateTenantAdminData/UpdateTenantAdminDataHandler.cs`
  - `src/Saas.Platform.Api/Features/Tenants/UpdateTenantQuota/UpdateTenantQuotaHandler.cs`
  - `src/Saas.Platform.Api/Features/Tenants/SuspendTenant/SuspendTenantHandler.cs`
  - `src/Saas.Platform.Api/Features/Tenants/ReactivateTenant/ReactivateTenantHandler.cs`

---

## 2. Contrato HTTP, concurrencia optimista y seguridad

Contrato actualizado en `docs/contracts/openapi/platform-admin.v1.yaml` e implementado en `src/Saas.Platform.Api/Features/Tenants/AdminHttp/TenantAdminEndpoints.cs`, `TenantAdminHttpModels.cs` y `AdminProblemDetailsWriter.cs`:

| Operación | Ruta | Semántica principal |
| --- | --- | --- |
| Actualizar datos administrativos | `PATCH /v1/tenants/{tenantId}` | Parser estricto `Utf8JsonReader`: acepta `name` y/o `contactEmail` (cadenas no nulas); rechaza campos desconocidos, duplicados, valores `null` u objeto vacío `{}` con `400`. |
| Actualizar cuota | `PUT /v1/tenants/{tenantId}/quota` | DTO con `JsonUnmappedMemberHandling.Disallow`; permite asignar desde `null` o incrementar (`>= 1`), idempotente ante valor igual, rechaza reducciones con `422 QUOTA_REDUCTION_NOT_SUPPORTED`. |
| Suspender clínica | `POST /v1/tenants/{tenantId}/suspend` | `ACTIVA -> SUSPENDIDA`; idempotente en `SUSPENDIDA`; `409` en `PENDIENTE_ADMIN`. |
| Reactivar clínica | `POST /v1/tenants/{tenantId}/reactivate` | `SUSPENDIDA -> ACTIVA`; idempotente en `ACTIVA`; `409` en `PENDIENTE_ADMIN` o si falta aprovisionamiento inicial completado/cuota válida. |

### Concurrencia optimista administrativa (`X-Tenant-Version` / `X-Expected-Tenant-Version`)

- Las respuestas de `POST /v1/tenants`, `GET /v1/tenants/{tenantId}` y los cuatro endpoints de ciclo de vida emiten el encabezado HTTP `X-Tenant-Version` con el UUID canónico de `Tenant.ConcurrencyStamp` (`Guid` en formato `D`).
- Se eligió `X-Tenant-Version` / `X-Expected-Tenant-Version` en lugar de `ETag` / `If-Match` porque la respuesta de detalle incluye `initialProvisioning` (operación que puede evolucionar independientemente), mientras que la versión administrativa representa exclusivamente `Tenant.ConcurrencyStamp`. No se mantienen dos mecanismos paralelos.
- `concurrencyStamp` **no** se expone en el cuerpo JSON para respetar la política vigente de prohibición de campos internos en las respuestas administrativas.
- Las cuatro mutaciones de ciclo de vida (`PATCH /v1/tenants/{tenantId}`, `PUT /v1/tenants/{tenantId}/quota`, `POST /v1/tenants/{tenantId}/suspend`, `POST /v1/tenants/{tenantId}/reactivate`) **exigen** el encabezado `X-Expected-Tenant-Version` (no se exige al registrar una clínica nueva en `POST /v1/tenants`):
  - Ausente o vacío → `400 MISSING_TENANT_VERSION`.
  - Formato distinto de UUID canónico, múltiple o `Guid.Empty` → `400 INVALID_TENANT_VERSION`.
  - Token obsoleto o conflicto concurrente de escritura (respaldado por el token de concurrencia de EF Core en PostgreSQL) → `409 CONCURRENCY_CONFLICT`.

### Autenticación, autorización fail-closed y auditoría estructurada

- Todos los endpoints de mutación exigen JWT válido emitido bajo las reglas estrictas de `AdminIdentityClaimsValidator` con rol `SUPER_ADMIN` (`401` ante token/claims inválidos o rol desconocido; `403` ante roles cerrados de clínica `ADMIN_CLINICA`, `ESPECIALISTA`, `AUXILIAR`) y verificación síncrona fail-closed contra Identity mediante `IIdentityAccountVerifier.VerifySuperAdminAsync` antes de tocar PostgreSQL (`503` si Identity falla/no responde o devuelve datos inconsistentes, `403` si `active = false` o el rol confirmado no es `SUPER_ADMIN`).
- Cada mutación emite registro de auditoría estructurado con `OperationType`, `Outcome`, `ActorSubjectId`, `TenantId`, cambios aplicados, `TimestampUtc` y `TraceId`, sin registrar JWT, secretos ni cuerpos crudos.
- **Distinción explícita de auditoría:** la auditoría mediante **logs estructurados** no equivale a una pista durable y transaccional en base de datos; PLAT-06 no añade tablas ni migraciones de auditoría. Si en el futuro se requiere pista durable y transaccional en PostgreSQL, deberá abordarse en un incremento dedicado con su propia migración.

---

## 3. Dependencias de integración y condiciones abiertas (`PASS_WITH_CONDITIONS`)

1. **Consumo de estado por Identity y servicios consumidores:** `saas-platform` actualiza el estado en PostgreSQL y expone `mayAuthenticate` actualizado en tiempo real vía gRPC `GetTenantAccessState`, pero el bloqueo efectivo de autenticación y sesiones/JWT emitidos previamente depende de que `saas-identity` y los consumidores verifiquen el estado de acceso del tenant y ejecuten sus políticas de revocación/expiración al recibir `mayAuthenticate = false`; no debe afirmarse revocación inmediata extremo a extremo hasta integrarlo y validarlo con Identity activo.
2. **Endurecimiento TLS del canal gRPC:** pendiente de cierre en el frente de integración de infraestructura/servicios.
3. **Validación comercial (`PLAT-07`):** la reactivación comprueba estado operativo y aprovisionamiento completado/cuota válida; las reglas comerciales/suscripción se integrarán en `PLAT-07`.

---

## 4. Verificaciones observadas (`PLAT-06-FIX`)

- **Compilación Release (.NET 10 SDK `mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):**
  - `dotnet build Saas.Platform.sln --configuration Release --no-restore` → `Build succeeded. 0 Warning(s), 0 Error(s)`.
- **Suite automatizada (`dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal`):**
  - Resultado: **`Passed! - Failed: 0, Passed: 280, Skipped: 0, Total: 280, Duration: 20 s`** (271 pruebas heredadas + 9 pruebas de dominio e integración sobre PostgreSQL 17 real, HTTP y Kestrel gRPC en [TenantDomainValidationTests.cs](file:///c:/Users/meler/saas-vital/saas-platform/tests/Saas.Platform.Tests/TenantDomainValidationTests.cs) y [Plat06TenantLifecycleIntegrationTests.cs](file:///c:/Users/meler/saas-vital/saas-platform/tests/Saas.Platform.Tests/Plat06TenantLifecycleIntegrationTests.cs), incluyendo concurrencia simultánea con dos contextos `PlatformDbContext`).
- **Imagen Docker (`docker build -t saas-platform:plat-06-fix-check .`):**
  - Construcción satisfactoria (imagen temporal eliminada tras la comprobación).
