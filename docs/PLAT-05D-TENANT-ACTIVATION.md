# PLAT-05D — Activación efectiva y atómica de clínicas

- **Dictamen:** `PLAT05D_IMPLEMENTATION_PASS_WITH_CONDITIONS` *(implementación y validación completa en `saas-platform` con PostgreSQL 17 real, `248/248` pruebas aprobadas en `.NET 10` y `docker build` + `/health/live` + `/health/ready` verificados; permanecen pendientes la acreditación del respaldo criptográfico `H-04` y la integración real extremo a extremo con `Clinical`, `Identity`, `CloudNativePG` y `INFRA-PLAT-05C`, por lo que **no** se declara `INTEGRATION_PASS`)*
- **Repositorio:** `maverick0322/saas-platform`
- **Rama de trabajo:** `feature/plat-05d-tenant-activation`
- **Commit base (`origin/develop`):** `23517fb325b3303a83b33a4052c61043a4ee009e` *(CI `46310500135`, SUCCESS, `224/224` pruebas)*
- **Blob SHA de [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto):** `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202` *(sin modificar)*
- **Migraciones EF Core:** sin nueva migración ni alteración de migraciones existentes (`HasPendingModelChanges() == false`).
- **Estado de infraestructura viva y Worker:** cero despliegues Kubernetes, Worker detenido (`ProvisioningWorker:Enabled = false`), modo `Unconfigured`, `RealActivationEnabled = false`.

---

## 1. Decisiones de diseño

1. **Sin nueva migración EF Core:** el esquema vigente en PostgreSQL (`platform.tenants` y `platform.tenant_provisioning_operations`) ya contiene `operational_state`, `max_active_accounts`, `status`, `completed_at_utc`, `updated_at_utc`, `concurrency_stamp`, `lease_owner`, `lease_until_utc`, `lease_version`, `next_attempt_at_utc`, `manual_intervention_required`, `last_error_code`, `last_error_summary` y las columnas de evidencia técnica y criptográfica, además de los `CHECK` constraints `ck_tenant_provisioning_operations_completed_at_consistency`, `ck_tenant_provisioning_operations_non_in_progress_no_lease`, `ck_tenant_provisioning_operations_next_attempt_status` y `ck_tenant_provisioning_operations_clinical_key_evidence`.
2. **Única fuente de verdad para `MayAuthenticate`:** `Tenant.MayAuthenticate` y `GetTenantAccessStateHandler` derivan `mayAuthenticate` exclusivamente de `tenants.operational_state == 'ACTIVA'`, evitando una bandera persistida paralela propensa a desincronización.
3. **Configuración segura por defecto (`RealActivationEnabled = false`):** se incorpora `ProvisioningWorker:RealActivationEnabled` en [`ProvisioningWorkerOptions.cs`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningWorkerOptions.cs) y [`appsettings.json`](../src/Saas.Platform.Api/appsettings.json) deshabilitado por defecto. Si se configura `RealActivationEnabled = true` con `Mode = Unconfigured`, la validación falla de inmediato (*fail-fast*).
4. **Orden determinístico de bloqueos en PostgreSQL (`operation -> tenant`):** la transacción final bloquea primero `platform.tenant_provisioning_operations` (`FOR UPDATE`) y después `platform.tenants` (`FOR UPDATE`) dentro de `IsolationLevel.ReadCommitted`, previniendo *deadlocks* con el ciclo ordinario de adquisición.
5. **Reconciliación acotada de operaciones estacionadas (`INFRA-PLAT-05C`):** la herramienta `--mode=resume-operation` acepta, únicamente bajo condiciones estrictas y cuando `RealActivationEnabled = true`, re-encolar operaciones estacionadas en `REAL_ACTIVATION_NOT_ENABLED` sin activar directamente desde el CLI ni reiniciar `AttemptCount`.

---

## 2. Transición efectiva de estados y campos actualizados

Cuando todos los prerrequisitos quedan acreditados bajo *fencing*, una sola transacción PostgreSQL ejecuta atómicamente:

| Entidad / Tabla | Campo | Valor previo | Valor tras commit |
|---|---|---|---|
| `platform.tenants` | `operational_state` | `PENDIENTE_ADMIN` | `ACTIVA` |
| `platform.tenants` | `updated_at_utc` | Marca previa | `utcNow` |
| `platform.tenants` | `concurrency_stamp` | GUID previo | Nuevo GUID |
| `platform.tenant_provisioning_operations` | `status` | `IN_PROGRESS` | `COMPLETED` |
| `platform.tenant_provisioning_operations` | `completed_at_utc` | `NULL` | `utcNow` |
| `platform.tenant_provisioning_operations` | `updated_at_utc` | Marca previa | `utcNow` |
| `platform.tenant_provisioning_operations` | `concurrency_stamp` | GUID previo | Nuevo GUID |
| `platform.tenant_provisioning_operations` | `lease_owner` | ID del Worker | `NULL` |
| `platform.tenant_provisioning_operations` | `lease_until_utc` | Expiración vigente | `NULL` |
| `platform.tenant_provisioning_operations` | `next_attempt_at_utc` | `NULL` o fecha previa | `NULL` |
| `platform.tenant_provisioning_operations` | `last_error_code` | Error previo o `NULL` | `NULL` |
| `platform.tenant_provisioning_operations` | `last_error_summary` | Resumen previo o `NULL` | `NULL` |
| `platform.tenant_provisioning_operations` | `manual_intervention_required` | `FALSE` o `TRUE` previo | `FALSE` |

---

## 3. Prerrequisitos obligatorios de activación (`14` condiciones)

Implementados de forma compartida y sin duplicación en [`TenantActivationPrerequisites.cs`](../src/Saas.Platform.Api/Domain/TenantActivationPrerequisites.cs) y [`Tenant.ValidateActivationPrerequisites`](../src/Saas.Platform.Api/Domain/Tenant.cs), reutilizados tanto por `Tenant.CanActivate(...)` como por [`ProvisioningLeaseStore.cs`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs):

1. Tenant en estado `PENDIENTE_ADMIN` (`TENANT_NOT_PENDING_ADMIN`).
2. Cuota positiva `MaxActiveAccounts >= 1` (`INVALID_TENANT_QUOTA`).
3. Correspondencia exacta `operation.tenant_id == expectedTenantId` (`TENANT_OPERATION_MISMATCH`).
4. Operación en `IN_PROGRESS` con *lease* vigente y `lease_version` coincidente (`LeaseLost`).
5. `InfrastructureInstance` en `CONFIRMED` (`INFRASTRUCTURE_STAGE_NOT_CONFIRMED`).
6. `InfrastructureResourceRef` válida no vacía con estructura `namespace/cluster@uid` sanitizada (`INVALID_INFRASTRUCTURE_REF`).
7. `ServiceDatabases` en `CONFIRMED` (`SERVICE_DATABASES_STAGE_NOT_CONFIRMED`).
8. `ClinicalPreparation` en `CONFIRMED` (`CLINICAL_STAGE_NOT_CONFIRMED`).
9. `ClinicalMigrationVersion` válida y sanitizada (`INVALID_CLINICAL_MIGRATION_VERSION`).
10. Evidencia criptográfica durable: `ClinicalEncryptionKeyVersion >= 1` y `ClinicalEncryptionKeyFingerprint` de `32` bytes exactos (`MISSING_CLINICAL_KEY_EVIDENCE`).
11. `IdentityPreparation` en `CONFIRMED` (`IDENTITY_STAGE_NOT_CONFIRMED`).
12. `InitialAdminAccountId` UUID válido no vacío (`INVALID_INITIAL_ADMIN_ACCOUNT_ID`).
13. Bandera explícita `RealActivationEnabled == true` (`REAL_ACTIVATION_NOT_ENABLED`).
14. Ejecutor real de etapas (`SupportsRealProvisioning == true`, nunca ejecutor simulado) (`SIMULATED_EVIDENCE_REJECTED`).

---

## 4. Frontera transaccional, *fencing* e incertidumbre de commit

- **Aislamiento de llamadas externas:** ninguna llamada Kubernetes API, PostgreSQL de tenant/servicio ni gRPC (`Clinical` / `Identity`) se ejecuta dentro de la transacción de activación.
- **Orden y atomicidad:** tras bloquear `op -> t`, validar estado, *fence* y prerrequisitos, se ejecuta `UPDATE platform.tenants` (exigiendo `rows == 1`) y luego `UPDATE platform.tenant_provisioning_operations` con predicado cercado completo (`id`, `tenant_id`, `status = 'IN_PROGRESS'`, `lease_owner`, `lease_version`, `lease_until_utc > @utcNow`, exigiendo `rows == 1`). Ante cualquier desajuste o fallo previo al commit se realiza rollback inmediato preservando `PENDIENTE_ADMIN` e `IN_PROGRESS`.
- **Idempotencia coherente:** si la pareja ya figura en `ACTIVA` + `COMPLETED` con `completed_at_utc` poblado, devuelve `AlreadyCompleted` conservando intactos `completed_at_utc` y los sellos de concurrencia. Si existe divergencia (`ACTIVA` sin `COMPLETED` o `COMPLETED` sin `ACTIVA`), falla de forma cerrada (`INCONSISTENT_ACTIVATION_STATE`).
- **Commit incierto (`NpgsqlException` / `TimeoutException` / `IOException` / `PostgresException` transitorio durante `CommitAsync`):** [`InspectActivationOutcomeAfterUncertainCommitAsync`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs) abre una **conexión nueva** para inspeccionar el estado durable:
  - Si `ACTIVA` + `COMPLETED`: concluye `AlreadyCompleted` sin alterar `completed_at_utc` ni re-ejecutar etapas externas.
  - Si `PENDIENTE_ADMIN` + no `COMPLETED`: devuelve `TransientFailure` (`ACTIVATION_COMMIT_NOT_PERSISTED`) y `ProvisioningOperationProcessor` libera el *lease* en `FAILED_RETRYABLE` manteniendo todas las etapas `CONFIRMED`, por lo que el siguiente reintento ejecuta únicamente la transición final sin duplicar llamadas externas.
  - Si la inspección falla: devuelve `UncertainCommit` (`ACTIVATION_UNCERTAIN_COMMIT`) y programa reintento acotado dentro de `MaxTotalAttempts` manteniendo las etapas confirmadas.

---

## 5. Continuidad de operaciones estacionadas en `REAL_ACTIVATION_NOT_ENABLED`

El comando existente `--mode=resume-operation --operation-id=<uuid>` ([`ResumeProvisioningOperationHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/ResumeProvisioningOperationHandler.cs) y [`ProvisioningLeaseStore.TryResumeAdapterStoppedOperationAsync`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs)) ahora soporta de manera acotada operaciones estacionadas en `REAL_ACTIVATION_NOT_ENABLED`:

- Exige `ProvisioningExecutionMode.CloudNativePg`, `SupportsRealProvisioning == true` y `RealActivationEnabled == true`.
- Si `RealActivationEnabled == false`, rechaza con `Resumed = false` (`AlreadyResumedOrNoPendingStage` e indicación explícita de `RealActivationEnabled=false`).
- Exige `status = 'FAILED_RETRYABLE'`, `manual_intervention_required = TRUE`, `last_error_code = 'REAL_ACTIVATION_NOT_ENABLED'`, sin *lease* activo, `attempt_count < MaxTotalAttempts`, `tenant.operational_state = 'PENDIENTE_ADMIN'` y validación íntegra de las 4 etapas `CONFIRMED` + todas las evidencias mediante `Tenant.ValidateActivationPrerequisites`.
- Nunca reabre `FAILED_TERMINAL`, nunca reinicia `AttemptCount` y **nunca activa la clínica desde el CLI**: únicamente limpia `manual_intervention_required` y asigna `next_attempt_at_utc = @utcNow` bajo bloqueo `FOR UPDATE OF op` para que el Worker ordinario adquiera el *lease* y ejecute la activación atómica bajo *fencing*.

---

## 6. Bloqueo expreso de respaldo criptográfico (`H-04`)

> [!IMPORTANT]
> **Condición bloqueante `H-04`:** `PLAT-05D` **no** implementa ni simula respaldo criptográfico externo de claves AES clínicas, **no** incorpora HashiCorp Vault, almacenamiento propio de claves en Platform ni banderas booleanas falsas de respaldo. Mientras el procedimiento ratificado de respaldo criptográfico acreditado no quede integrado y verificado en `saas-infra` / `Clinical`, `ProvisioningWorker:RealActivationEnabled` **debe permanecer en `false`** antes de habilitar clientes o clínicas reales en integración/producción.
>
> **Punto exacto de inserción futura:** [`TenantActivationPrerequisites`](../src/Saas.Platform.Api/Domain/TenantActivationPrerequisites.cs) + [`Tenant.ValidateActivationPrerequisites`](../src/Saas.Platform.Api/Domain/Tenant.cs) y su llamada desde `ProvisioningLeaseStore.EvaluateActivationLockState` (justo junto a la verificación de `ClinicalEncryptionKeyVersion` y `ClinicalEncryptionKeyFingerprint`).

---

## 7. Pruebas ejecutadas y distinción real vs simulado

### 7.1. Evidencias ejecutadas en `.NET 10` y Docker

- **Compilación `.NET 10` (`mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):**
  - `dotnet build Saas.Platform.sln --configuration Release --no-restore`: **`Build succeeded. 0 Warning(s), 0 Error(s)`**.
- **Suite completa de pruebas:**
  - `dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal`: **`Passed! - Failed: 0, Passed: 248, Skipped: 0, Total: 248`** (`224` previas + `24` pruebas nuevas de `PLAT-05D` en [`TenantDomainValidationTests.cs`](../tests/Saas.Platform.Tests/TenantDomainValidationTests.cs) y [`Plat05dTenantActivationIntegrationTests.cs`](../tests/Saas.Platform.Tests/Plat05dTenantActivationIntegrationTests.cs)).
- **Imagen Docker y salud de arranque en modo `Api` (`ProvisioningWorker:Enabled=false`, `RealActivationEnabled=false`):**
  - `docker build -t saas-platform:plat-05d-check .`: exitoso.
  - `GET /health/live`: HTTP `200` (`{"status":"Healthy","service":"saas-platform","probe":"live","scope":"process-only"}`).
  - `GET /health/ready`: HTTP `200` (`{"status":"Healthy","service":"saas-platform","probe":"ready","scope":"process-only"}`).
  - Contenedor e imagen temporal eliminados tras la comprobación.
- **Integridad del contrato Protobuf:** `git hash-object docs/contracts/proto/platform_clinical/v1/platform_clinical.proto` = `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`.

### 7.2. Matriz de cobertura y frontera real vs simulado

| Escenario | Entorno de prueba | Resultado |
|---|---|---|
| 14 prerrequisitos individuales y reglas de `Tenant.CanActivate` / `ProvisioningWorkerOptions.Validate` | Unitaria en memoria | Probado (`Passed`) |
| Activación atómica `PENDIENTE_ADMIN -> ACTIVA` + `IN_PROGRESS -> COMPLETED` + limpieza de errores/lease | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Rollback conjunto al inyectar fallo entre `UPDATE` y `CommitAsync` | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Exclusión por *lease* expirado y `lease_version` obsoleta | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Idempotencia en pareja coherente `ACTIVA` + `COMPLETED` preservando `completed_at_utc` | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Reconciliación de commit incierto (persistido vs abortado con reintento sin duplicar etapas) | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Rechazo de ejecutor simulado (`SupportsRealProvisioning = false`) y preservación de `RealActivationEnabled = false` | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Continuidad acotada `--mode=resume-operation` para `REAL_ACTIVATION_NOT_ENABLED`, guardas (`FAILED_TERMINAL`, `RealActivationDisabled`) y cero re-ejecución de etapas externas | PostgreSQL 17 real (Testcontainers) | Probado (`Passed`) |
| Visibilidad `MayAuthenticate` en `GetTenantAccessStateHandler`, `GetTenantByIdHandler` y `TenantAccessGrpcService` sobre Kestrel HTTP/2 antes y después del commit | PostgreSQL 17 real + Kestrel real | Probado (`Passed`) |
| Integración viva multi-servicio (`saas-clinical` real, `saas-identity` TLS real, CloudNativePG real, `INFRA-PLAT-05C`) y respaldo criptográfico `H-04` | No ejecutado en `PLAT-05D` | Pendiente (`CONDITIONAL`) |

---

## 8. Riesgos residuales y handoff posterior

- **Riesgo bloqueante (`H-04`):** habilitar `RealActivationEnabled = true` sin haber acreditado respaldo externo de la clave AES de Clinical deja sin respaldo independiente los datos clínicos cifrados; la configuración segura permanece `false` por defecto.
- **Dependencias interservicios en laboratorio:** `saas-clinical` ya implementó `EnsureClinicalTenantReady` (`CLINICAL-03-FIX`, PR #5), pero resta completar `INFRA-PLAT-05C` (Secrets PKI, RBAC y Secret `Opaque` de claves AES), actualizar `saas-identity` a gRPC TLS (`https://`) con montaje `/etc/saas/pki/postgresql/` y ejecutar la integración real extremo a extremo antes de habilitar la activación efectiva en laboratorio o producción.
