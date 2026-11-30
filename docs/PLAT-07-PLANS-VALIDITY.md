# PLAT-07 — Planes, vigencias y cierre funcional de Platform

- **Dictamen:** `PLAT07_IMPLEMENTATION_PASS_WITH_CONDITIONS`
- **Rama:** `feature/plat-07-plans-validity`
- **Base (`origin/develop`):** `f23d383c8a9d9a24db7a8fbe3387851d6bf51f39` (CI `46332635845` `completed/success`)
- **Contrato gRPC Platform–Clinical (`docs/contracts/proto/platform_clinical/v1/platform_clinical.proto`):** sin modificaciones (`git hash-object`: `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`)
- **Contrato gRPC Platform–Identity (`docs/contracts/proto/platform_identity/v1/platform_identity.proto`):** sin modificaciones estructurales
- **Migración EF Core:** `20261130010000_AddPlansAndTenantCommercialConditions` (`HasPendingModelChanges() == false`; migraciones previas intactas)

---

## 1. Modelo comercial, semántica temporal GMT-6 y acceso efectivo

### 1.1 Catálogo mínimo (`Plan`)

- Entidad `Plan` (`platform.plans`): `id` (`uuid`), `code` (`varchar(64)`, único `ux_plans_code`, inmutable), `name` (`varchar(150)`), `max_active_accounts` (`int >= 1`, inmutable) y `created_at_utc`.
- No incluye precios, monedas, promociones, facturación ni eliminación de planes asignados.

### 1.2 Condiciones comerciales en `Tenant` y migración

- Columnas opcionales en `platform.tenants`: `plan_id` (`uuid`, FK `fk_tenants_plans_plan_id` con `DeleteBehavior.Restrict`), `valid_from` (`date`) y `valid_until` (`date`).
- Restricción CHECK `ck_tenants_commercial_conditions_coherent`: exige los tres valores nulos o los tres presentes con `valid_until > valid_from`.
- `Tenant.MaxActiveAccounts` permanece como cuota efectiva de la clínica:
  - No se reduce automáticamente al asignar un plan de menor capacidad (`409 QUOTA_EXCEEDS_PLAN_LIMIT`).
  - `PUT /v1/tenants/{tenantId}/quota` rechaza incrementos por encima de `plan.MaxActiveAccounts` (`409 QUOTA_EXCEEDS_PLAN_LIMIT`) y conserva la prohibición de reducir cuota (`422 QUOTA_REDUCTION_NOT_SUPPORTED`).
  - Los cambios comerciales comparten `Tenant.ConcurrencyStamp`, exigiendo `X-Expected-Tenant-Version` y devolviendo `X-Tenant-Version` sin mutar `UpdatedAtUtc` ni `ConcurrencyStamp` en operaciones no-op.

### 1.3 Semántica temporal GMT-6 y distinción `OperationalState` vs `MayAuthenticate`

- Evaluación centralizada en `TenantCommercialValidityEvaluator` usando `TimeProvider` convertido a **GMT-6 fijo** (`TimeSpan.FromHours(-6)`), con inicio inclusivo y fin exclusivo (`[ValidFrom, ValidUntil)`):
  - `NOT_ASSIGNED`: sin plan o fechas asignadas.
  - `NOT_STARTED`: fecha GMT-6 actual `< ValidFrom`.
  - `VALID`: `ValidFrom <= fecha GMT-6 < ValidUntil`.
  - `EXPIRED`: fecha GMT-6 actual `>= ValidUntil`.
- **Regla unificada de acceso efectivo (`MayAuthenticate`):**
  - `MayAuthenticate = OperationalState == ACTIVA && CommercialValidityStatus == VALID`.
  - Evaluada de forma consistente en `GET /v1/tenants/{tenantId}`, `GET /v1/tenants`, `GET/PUT /v1/tenants/{tenantId}/subscription`, respuestas de ciclo de vida y gRPC `GetTenantAccessState`.
  - Una clínica técnicamente activada por `PLAT-05D` (`OperationalState == ACTIVA`) permanece con `MayAuthenticate = false` hasta contar con plan y vigencia `VALID`. El vencimiento comercial no muta automáticamente `OperationalState` ni existe worker/scheduler de expiraciones.
  - `POST /v1/tenants/{tenantId}/reactivate` (`SUSPENDIDA -> ACTIVA`) exige vigencia `VALID`, además de cuota positiva, cuatro etapas `CONFIRMED` y operación `COMPLETED`. Ampliar vigencia sobre una clínica `SUSPENDIDA` no la reactiva automáticamente.
- **Auditoría:** las mutaciones administrativas conservan logs estructurados (`OperationType`, `Outcome`, `ActorSubjectId`, `TenantId`/`PlanId`, `TraceId`, `TimestampUtc`), sin secretos ni JWT; estos logs no equivalen a una pista durable y transaccional en base de datos.

---

## 2. Inventario final de operaciones de Platform

### 2.1 Operaciones HTTP públicas administrativas (`AdminApi:Enabled = true`, JWT RS256 `SUPER_ADMIN` + verificación síncrona `GET /v1/auth/me` en escrituras)

| Operación | Ruta | Control de versión | Observaciones |
| --- | --- | --- | --- |
| Alta de clínica | `POST /v1/tenants` | Emite `X-Tenant-Version` | No exige `X-Expected-Tenant-Version`. |
| Listado paginado de clínicas | `GET /v1/tenants` | — | `mayAuthenticate` refleja estado + vigencia GMT-6. |
| Detalle de clínica | `GET /v1/tenants/{tenantId}` | Emite `X-Tenant-Version` | Proyección segura sin campos internos. |
| Actualizar datos administrativos | `PATCH /v1/tenants/{tenantId}` | Exige `X-Expected-Tenant-Version`, emite `X-Tenant-Version` | Solo `name` y/o `contactEmail`. |
| Actualizar cuota efectiva | `PUT /v1/tenants/{tenantId}/quota` | Exige `X-Expected-Tenant-Version`, emite `X-Tenant-Version` | Respeta tope del plan (`409`) y no-reducción (`422`). |
| Suspender clínica | `POST /v1/tenants/{tenantId}/suspend` | Exige `X-Expected-Tenant-Version`, emite `X-Tenant-Version` | `ACTIVA -> SUSPENDIDA` (idempotente). |
| Reactivar clínica | `POST /v1/tenants/{tenantId}/reactivate` | Exige `X-Expected-Tenant-Version`, emite `X-Tenant-Version` | Exige aprovisionamiento `COMPLETED`, cuota y vigencia `VALID`. |
| Consultar condiciones comerciales | `GET /v1/tenants/{tenantId}/subscription` | Emite `X-Tenant-Version` | Devuelve plan, cuota efectiva, fechas, estado comercial y `mayAuthenticate`. |
| Asignar/renovar plan y vigencia | `PUT /v1/tenants/{tenantId}/subscription` | Exige `X-Expected-Tenant-Version`, emite `X-Tenant-Version` | Administrativo/simulado; sin cobros ni reactivación automática. |
| Crear plan comercial | `POST /v1/plans` | — | Catálogo global (`409 PLAN_CODE_CONFLICT`), devuelve `Location: /v1/plans/{planId}`. |
| Consultar plan comercial | `GET /v1/plans/{planId}` | — | Solo lectura `AsNoTracking` (`400 INVALID_PLAN_ID`, `404 PLAN_NOT_FOUND`). |
| Listar catálogo de planes | `GET /v1/plans` | — | Ordenado por nombre, código e id. |
| Agregado BI: clínicas por estado | `GET /v1/bi/aggregates/tenants-by-state` | — | `kpiKey = platform.tenants_by_operational_state`. |
| Agregado BI: capacidad contratada | `GET /v1/bi/aggregates/contracted-capacity` | — | `kpiKey = platform.contracted_capacity`. |

### 2.2 Operaciones técnicas e internas

- **Sondas anónimas de salud (API host):** `GET /health/live`, `GET /health/ready` (`scope: process-only`).
- **gRPC interno (`InternalGrpc`, `x-internal-service-key`):** `vital.platform_identity.v1.TenantAccessService/GetTenantAccessState` (devuelve `state`, `may_authenticate`, `max_active_accounts`, `evaluated_at_gmt6`).
- **Worker / CLI de aprovisionamiento (`ProvisioningWorker`, `ResumeOperation`):** ejecución asíncrona de etapas CNPG, bases por servicio, preparación clínica/respaldo H-04, `ProvisionInitialClinicAdmin` y activación atómica `PLAT-05D` (`AdminApi:Enabled=false`, `ProvisioningWorker:Enabled=false`, `RealActivationEnabled=false` por defecto).

---

## 3. Handoff breve para BI (CU-16)

- Los endpoints `GET /v1/bi/aggregates/tenants-by-state` y `GET /v1/bi/aggregates/contracted-capacity` devuelven el sobre `{ kpiKey, status, data, evaluatedAt }` (`evaluatedAt` en GMT-6) protegido con autorización `SUPER_ADMIN`.
- **Clínicas por estado (`platform.tenants_by_operational_state`):** contabiliza `PENDIENTE_ADMIN`, `ACTIVA` y `SUSPENDIDA` según `TenantOperationalState` sin reclasificar clínicas `ACTIVA` vencidas como `SUSPENDIDA`.
- **Capacidad contratada (`platform.contracted_capacity`):** expone totales, desglose `byPlan` y detalle por tenant con `effectiveMaxActiveAccounts`, `hasPlan`, `hasApplicableQuota`, `commercialValidityStatus` y `mayAuthenticate`.
  - `TotalEffectiveMaxActiveAccounts` incluye las cuotas positivas de todos los tenants.
  - `ByPlan` incluye únicamente tenants con plan asignado.
  - El consumidor (BI) debe utilizar el universo de tenants correspondiente al indicador de ocupación comercial.
  - Una cuota existente sin plan asignado no equivale a una suscripción vigente.
  - Un HTTP `503` del origen debe interpretarse como fuente no disponible y **no** como cero.
- Platform **no** consulta Identity ni atribuye `0` cuentas activas ante fallos de Identity; el microservicio BI es responsable de consultar las cuentas activas en Identity y calcular la ocupación final por tenant y plan.

---

## 4. Handoff breve para Identity (incompatibilidad semántica documentada)

- **Cambio semántico relevante respecto de `docs/contracts/INTEGRACION_PLATFORM_IDENTITY_v1.md` (línea 73):** el documento previo indicaba devolver `may_authenticate = true` únicamente cuando `state == ACTIVA`. Con `PLAT-07`, `GetTenantAccessStateResponse` mantiene su esquema Protobuf intacto, pero `may_authenticate` pasa a ser `true` **únicamente** cuando `state == ACTIVA` **y** la vigencia comercial en GMT-6 es `VALID`.
- `saas-identity` y los servicios consumidores deben tomar `may_authenticate` como decisión efectiva de acceso sin inferirla únicamente de `state == ACTIVA`, evitando cachés de acceso prolongados.
- La propagación de vencimientos y suspensiones sobre sesiones/JWT ya emitidos sigue sujeta a la integración activa con `saas-identity`.

---

## 5. Instrucciones de migración y despliegue

1. Aplicar la migración `20261130010000_AddPlansAndTenantCommercialConditions` sobre la base de Platform antes de habilitar el tráfico actualizado.
2. **Impacto en tenants preexistentes:** la migración conserva intactos los registros y operaciones existentes dejando `plan_id`, `valid_from` y `valid_until` en `NULL` (no inventa planes ni vigencias). En consecuencia, cualquier clínica preexistente en estado `ACTIVA` (incluido el tenant conservado del laboratorio) pasará a evaluar `mayAuthenticate = false` hasta que un `SUPER_ADMIN` cree un plan (`POST /v1/plans`) y le asigne condiciones comerciales vigentes (`PUT /v1/tenants/{tenantId}/subscription`).
3. Mantener deshabilitados por defecto los interruptores operativos (`AdminApi:Enabled=false`, `ProvisioningWorker:Enabled=false`, `ProvisioningWorker:RealActivationEnabled=false`) hasta completar la coordinación de despliegue.

---

## 6. Validaciones observadas y condiciones pendientes

- **Build Release (.NET 10 SDK `mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):** `0 Warning(s), 0 Error(s)`.
- **Suite completa (`dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal -- xUnit.ParallelizeTestCollections=false`):** **`Passed! - Failed: 0, Passed: 289, Skipped: 0, Total: 289, Duration: 1 m 35 s`** (incluye `GET /v1/plans/{planId}` vía `Location`, fallo cerrado `503`/`403` en `PUT /v1/tenants/{tenantId}/subscription` y pruebas de migración desde `PLAT-06` a `PLAT-07` sobre PostgreSQL 17 real con `HasPendingModelChanges() == false`).
- **Docker build y health checks:** imagen construida satisfactoriamente y sondas `/health/live` y `/health/ready` en `200 OK` bajo opciones seguras por defecto.
- **Condiciones de integración pendientes (`PASS_WITH_CONDITIONS`):**
  1. Coordinación con `saas-identity` para consumir `may_authenticate` actualizado y gestionar sesiones/JWT ante vencimientos o suspensiones.
  2. Asignación de plan y vigencia al tenant conservado del laboratorio tras aplicar la migración.
  3. Endurecimiento TLS del canal gRPC interno e integración viva con el servicio BI (`CU-16`).
