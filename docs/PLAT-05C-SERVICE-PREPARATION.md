# PLAT-05C — Preparación efectiva de servicios y aprovisionamiento criptográfico

**Dictamen:** `PLAT05C_IMPLEMENTATION_PASS_WITH_CONDITIONS` *(implementación en `saas-platform` completa y verificada con `220/220` pruebas y `docker build`; la integración en vivo con `Clinical`, `Identity`, `CloudNativePG` y `INFRA-PLAT-05C` corresponde a una fase posterior — nunca se declara `INTEGRATION_PASS`)*  
**Repositorio:** `maverick0322/saas-platform`  
**Rama de trabajo:** `feature/plat-05c-service-preparation`  
**Commit base (`origin/develop`):** `f7b8e5633e0b3ad34f18a9e8754c1e097fa3fb8b`  
**Estado de infraestructura viva y Worker:** cero cambios en Kubernetes/K3s, cero despliegues, Worker detenido (`ProvisioningWorker:Enabled = false`), barrera `REAL_ACTIVATION_NOT_ENABLED` intacta (`Tenant = PENDIENTE_ADMIN`, `mayAuthenticate = false`).

---

## 1. Trazabilidad de decisiones ratificadas (`PC-D01` a `PC-D12`)

| Decisión | Implementación en `saas-platform` |
|---|---|
| **PC-D01** (Evidencia criptográfica durable en operación existente) | Columnas `clinical_encryption_key_version` (`bigint`) y `clinical_encryption_key_fingerprint` (`bytea`, 32 bytes) en `platform.tenant_provisioning_operations` mediante migración [`20261129070000_AddClinicalEncryptionKeyEvidence.cs`](../src/Saas.Platform.Api/Persistence/Migrations/20261129070000_AddClinicalEncryptionKeyEvidence.cs), sin tabla adicional ni almacenar la clave AES. |
| **PC-D02** (Generación AES-256-GCM y Secret Opaque independiente) | [`ClinicalEncryptionKeyFingerprint.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyFingerprint.cs) genera 32 bytes con `RandomNumberGenerator.GetBytes(32)`, versión inicial `1`, Base64 canónico y entrada `{tenantId:D}.v1.key` en Secret `Opaque` separado del Secret de conexiones PostgreSQL y de `pg-auth-*`. |
| **PC-D03** (Huella SHA-256 binaria y vectores) | Concatenación binaria exacta `vital:clinical:tenant-key:v1` + `0x00` + `{tenantId:D}` minúsculas + `0x00` + `UInt32` big-endian + 32 bytes crudos. Verificados los 3 vectores canónicos V1, V2 y V3 en [`ClinicalEncryptionKeyTests.cs`](../tests/Saas.Platform.Tests/ClinicalEncryptionKeyTests.cs). |
| **PC-D04** (Matriz de conciliación y ventana de fallo) | [`ClinicalEncryptionKeyProvisioner.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyProvisioner.cs) aplica estrictamente las 5 combinaciones, registra primero la huella bajo *lease + fencing*, aborta ante pérdida de lease y no regenera ni borra evidencia ante fallo de escritura en Kubernetes. |
| **PC-D05** (Contrato gRPC `Platform–Clinical` v1) | [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto) con `vital.platform_clinical.v1.ClinicalProvisioningService/EnsureClinicalTenantReady` y cliente [`GrpcClinicalProvisioningClient.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcClinicalProvisioningClient.cs). |
| **PC-D06** (Transporte TLS y autenticación exclusiva) | [`GrpcTlsChannelFactory.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcTlsChannelFactory.cs) exige `https://` sin fallback inseguro para Clinical, valida CA/cadena y hostname del servidor, autentica únicamente con `x-internal-service-key` y fija deadline candidato de `60s`. |
| **PC-D07** (Acreditación estricta de `ClinicalPreparation`) | [`ClinicalPreparationStageHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationStageHandler.cs) exige `READY`, coincidencia exacta de `tenant_id`, `operation_id`, `provisioning_request_id`, `infrastructure_resource_ref`, `encryption_key_version`, `encryption_key_fingerprint` y `migration_version` no vacía. |
| **PC-D08** (Confianza TLS `VerifyFull` de PostgreSQL) | [`CloudNativePgClusterSpec.cs`](../src/Saas.Platform.Api/Features/Provisioning/CloudNativePgClusterSpec.cs) emite `spec.certificates.serverCASecret: vital-postgres-server-ca`; [`PostgreSqlTlsTrustResolver.cs`](../src/Saas.Platform.Api/Features/Provisioning/PostgreSqlTlsTrustResolver.cs) y [`NpgsqlServiceDatabaseSqlVerifier.cs`](../src/Saas.Platform.Api/Features/Provisioning/NpgsqlServiceDatabaseSqlVerifier.cs) exigen `SslMode=VerifyFull` desde `/etc/saas/pki/postgresql/ca.crt`, con excepción estricta por tenant y hostname exactos hacia `legacy-lab-ca.crt` sin mutar el Cluster conservado ni permitir fallback a `Require`/`Disable`. |
| **PC-D09** (Adaptador real de `IdentityPreparation`) | [`GrpcIdentityProvisioningClient.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcIdentityProvisioningClient.cs) e [`IdentityPreparationStageHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/IdentityPreparationStageHandler.cs) reutilizan `platform_identity.proto` sin modificarlo y exigen `READY`, `temporary_password_email_sent=true` e `initial_admin_account_id` UUID válido. |
| **PC-D10** (Clasificación cerrada de errores gRPC/TLS/K8s) | [`GrpcProvisioningErrorClassifier.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcProvisioningErrorClassifier.cs) distingue `StageVerified`, `TransientFailure`, `UncertainTimeout`, `TerminalFailure` y cancelación por pérdida de lease, sin clasificar excepciones desconocidas como transitorias. |
| **PC-D11** (Separación API vs Worker y cero secretos en logs) | `PlatformHostFactory.CreateApiApplication` no registra adaptadores ni clientes de aprovisionamiento; los adaptadores nunca registran claves AES, credenciales ni mensajes crudos de excepción (`ex.Message`). |
| **PC-D12** (Continuidad con `PLAT-05D` y conservación de barrera) | Se conserva `REAL_ACTIVATION_NOT_ENABLED`, la compatibilidad con `--mode=resume-operation` y los valores predeterminados de reintentos (`MaxAutomaticRetries = 3`, `MaxTotalAttempts = 4`). |

---

## 2. Documentación de configuración

### 2.1. `CloudNativePg` (confianza TLS PostgreSQL — PC-D08)

En [`appsettings.json`](../src/Saas.Platform.Api/appsettings.json):

```json
"CloudNativePg": {
  "ServerCaSecretName": "vital-postgres-server-ca",
  "ServiceDatabases": {
    "TlsTrust": {
      "TrustDirectory": "/etc/saas/pki/postgresql",
      "CommonCaFileName": "ca.crt",
      "LegacyLabException": {
        "Enabled": false,
        "TenantId": null,
        "ExpectedHost": "",
        "CaFileName": "legacy-lab-ca.crt"
      }
    }
  }
}
```

- `ServerCaSecretName`: obligatorio, subdominio DNS-1123 válido; por defecto `vital-postgres-server-ca`. No configura `serverTLSSecret`, `clientCASecret`, `replicationTLSSecret` ni SANs personalizados.
- `TlsTrust:TrustDirectory`: directorio público read-only montado en el pod del Worker (`/etc/saas/pki/postgresql`). Rechaza traversal (`..`).
- `TlsTrust:CommonCaFileName`: archivo PEM de la CA común (`ca.crt`).
- `TlsTrust:LegacyLabException`: deshabilitada por defecto. Cuando se habilita puntualmente para el tenant conservado, exige `TenantId` UUID no vacío, `ExpectedHost` exacto (`pg-01a214affddc713ea908c1f690486d90-rw.saas-tenant-databases.svc`) y `CaFileName` distinto de `CommonCaFileName` (`legacy-lab-ca.crt`). Cualquier otro tenant o host usa `ca.crt`.

### 2.2. `ClinicalPreparation`

```json
"ClinicalPreparation": {
  "Enabled": false,
  "GrpcAddress": "",
  "InternalServiceKey": "",
  "ServerCaCertificatePath": "",
  "DeadlineSeconds": 60,
  "KeyDistributionMaxConcurrencyRetries": 5,
  "EncryptionKeySecret": {
    "Namespace": "",
    "Name": ""
  }
}
```

- `Enabled`: `false` por defecto.
- `GrpcAddress`: obligatorio `https://...` cuando está habilitado (rechaza `http://` de forma cerrada). Puerto candidato pendiente de infraestructura: `8093`.
- `InternalServiceKey`: mínimo `16` bytes UTF-8; enviado únicamente en metadata `x-internal-service-key`.
- `ServerCaCertificatePath`: ruta PEM opcional para validar la CA del servidor gRPC TLS (junto con validación estricta de hostname).
- `DeadlineSeconds`: `60` por defecto (rango `[1, 300]`).
- `EncryptionKeySecret`: `Namespace` y `Name` del Secret `Opaque` precreado para claves AES clínicas. Debe ser distinto de `pg-auth-*` y de los Secrets de conexiones PostgreSQL (`IdentityDistributionSecret` y `ClinicalDistributionSecret`).

### 2.3. `IdentityPreparation`

```json
"IdentityPreparation": {
  "Enabled": false,
  "GrpcAddress": "",
  "InternalServiceKey": "",
  "ServerCaCertificatePath": "",
  "AllowCleartextHttp2": false,
  "DeadlineSeconds": 5
}
```

- `Enabled`: `false` por defecto.
- `GrpcAddress`: exige `https://...` por defecto; solo permite `http://` (`h2c`) cuando `AllowCleartextHttp2 = true` se configura explícitamente para el perfil de red interna vigente de `saas-identity`.
- `InternalServiceKey`: mínimo `16` bytes UTF-8 (`x-internal-service-key`).
- `DeadlineSeconds`: `5` por defecto (rango `[1, 120]`), alineado con [`INTEGRACION_PLATFORM_IDENTITY_v1.md`](contracts/INTEGRACION_PLATFORM_IDENTITY_v1.md).

---

## 3. Matriz de fallos, reintentos y conciliación

### 3.1. Matriz estricta de claves AES-256-GCM y ventana de fallo PostgreSQL ↔ Kubernetes

| Evidencia durable (PostgreSQL) | Clave en Kubernetes Secret | Resultado implementado | Código de estado |
|---|---|---|---|
| Ausente | Ausente | Genera `RandomNumberGenerator.GetBytes(32)` **solo** si `ClinicalMigrationVersion` está vacío, no existe ninguna entrada `{tenantId:D}.v*.key` y hay `KeyEvidenceWriter` con lease vigente. Persiste primero `version=1` + huella SHA-256 en PostgreSQL y luego escribe `{tenantId:D}.v1.key` con `resourceVersion`. | `StageVerified` (si gRPC también confirma) |
| Presente | Compatible (Base64 canónico 32B y huella `FixedTimeEquals` coincidente) | Reutiliza clave y huella existentes sin mutar el Secret. | Continúa hacia gRPC |
| Presente | Ausente | Detiene terminalmente y exige recuperación de la clave original (nunca regenera ni borra evidencia durable). | `CLINICAL_KEY_RECOVERY_REQUIRED` (`TerminalFailure`) |
| Presente | Diferente o corrupta | Rechaza terminalmente sin sobrescribir la entrada en Kubernetes ni borrar la huella. | `CLINICAL_KEY_FINGERPRINT_MISMATCH` (`TerminalFailure`) |
| Ausente | Existente (`v1` o cualquier `v*.key`) | Detiene terminalmente para conciliación administrativa sin adoptar ni eliminar. | `CLINICAL_KEY_RECONCILIATION_REQUIRED` (`TerminalFailure`) |

**Reconocimiento explícito de ventana de fallo:** no existe atomicidad entre PostgreSQL y Kubernetes (`ADR-0003`). Si el Worker persiste `(ClinicalEncryptionKeyVersion, ClinicalEncryptionKeyFingerprint)` en PostgreSQL y falla o expira antes de confirmar la escritura en el Secret `Opaque`:
- Ante timeout o conflicto transitorio de escritura, conserva la evidencia durable, marca `VERIFICATION_REQUIRED` (`CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN`) y reintenta de forma idempotente: si Kubernetes sí alcanzó a persistir la clave, la matriz (`Presente + Compatible`) la reutiliza; si Kubernetes no la recibió, la matriz (`Presente + Ausente`) detiene con `CLINICAL_KEY_RECOVERY_REQUIRED` sin regenerar una nueva clave ni borrar la huella.
- La pérdida del *lease* (`LeaseLost` en `TryPersistClinicalEncryptionKeyEvidenceAsync` o cancelación de `stageCts`) aborta inmediatamente antes de escribir en Kubernetes o confirmar resultados.

### 3.2. Clasificación de errores gRPC, TLS y PostgreSQL

| Origen / Condición | `ProvisioningStageOutcomeKind` | Código(s) | Acción / Reintento |
|---|---|---|---|
| `OK` + `READY` + evidencia coherente | `StageVerified` | — | Confirma etapa bajo *fencing* (`lease_version`). |
| `Unavailable` | `TransientFailure` | `CLINICAL_UNAVAILABLE`, `IDENTITY_UNAVAILABLE` | Backoff exponencial controlado. |
| `Aborted` | `TransientFailure` | `CLINICAL_ABORTED`, `IDENTITY_ABORTED` | Backoff exponencial controlado. |
| `ResourceExhausted` | `TransientFailure` | `CLINICAL_RESOURCE_EXHAUSTED`, `IDENTITY_RESOURCE_EXHAUSTED` | Backoff exponencial controlado. |
| `DeadlineExceeded` / cancelación remota | `UncertainTimeout` | `*_TIMEOUT_UNCERTAIN`, `*_CALL_CANCELLED_UNCERTAIN` | Marca `VERIFICATION_REQUIRED` y reintenta idempotente. |
| Cancelación por pérdida de *lease* | Propagación `OperationCanceledException` | `LeaseLost` | Aborta ciclo sin confirmar ni sobrescribir. |
| `InvalidArgument` | `TerminalFailure` | `*_INVALID_ARGUMENT` | Intervención administrativa requerida. |
| `Unauthenticated` | `TerminalFailure` | `*_UNAUTHENTICATED` | Revisar `x-internal-service-key`. |
| `PermissionDenied` | `TerminalFailure` | `*_PERMISSION_DENIED` | Revisar permisos internos. |
| `FailedPrecondition` | `TerminalFailure` | `CLINICAL_FAILED_PRECONDITION`, `IDENTITY_PROVISIONING_CONFLICT` | Conflicto de payload o precondición. |
| `AlreadyExists` | `TerminalFailure` | `CLINICAL_ALREADY_EXISTS`, `INITIAL_ADMIN_ALREADY_EXISTS` | Conciliar cuenta/recurso preexistente. |
| `OK` con estado/IDs/huella/migración incompatibles | `TerminalFailure` | `*_INCOMPATIBLE_RESPONSE` | No confirma `StageVerified`. |
| Error de validación TLS (`AuthenticationException` / `CryptographicException`) | `TerminalFailure` | `*_TLS_VALIDATION_FAILED`, `PG_TLS_VERIFICATION_FAILED`, `PG_TLS_CONFIGURATION_INVALID` | Nunca se acepta error TLS como aislamiento SQL ni fallback. |
| Otros `RpcException` / excepciones desconocidas | `TerminalFailure` | `*_GRPC_REJECTED`, `*_UNEXPECTED_ERROR`, `PG_UNEXPECTED_VERIFICATION_ERROR` | Sin reintento automático especulativo. |

---

## 4. Handoff técnico para `INFRA-PLAT-05C`

1. **Secret Opaque precreado para claves AES de Clinical (`ClinicalPreparation:EncryptionKeySecret`):**
   - Crear declarativamente (fuera de Argo CD / con `ignoreDifferences` de `.data` equivalente al patrón de distribución de conexiones) un Secret `type: Opaque` con etiquetas exactas:
     - `app.kubernetes.io/managed-by: saas-platform`
     - `vital.saas/purpose: tenant-encryption-keys`
     - `vital.saas/service: clinical`
     - **Sin** etiquetas `cnpg.io/cluster` ni `cnpg.io/reload`.
   - RBAC mínimo para el `ServiceAccount` del Worker de Platform: `Role` + `RoleBinding` limitado al namespace del Secret con verbos `["get", "update"]` restringidos por `resourceNames` al nombre exacto del Secret (sin `list`, `watch`, `create`, `delete`).
   - Montar dicho Secret en `saas-clinical` en **solo lectura** (sin `subPath`, permitiendo actualización atómica de kubelet para leer `{tenantId:D}.v1.key`).
2. **PKI pública PostgreSQL (`PC-D08`):**
   - Aprovisionar el Secret `vital-postgres-server-ca` en `saas-tenant-databases` para CloudNativePG (`spec.certificates.serverCASecret: vital-postgres-server-ca`) y mantener independientes las CA de clientes y certificados de replicación.
   - Montar en **solo lectura** la parte pública de confianza en `/etc/saas/pki/postgresql/` en Platform Worker, `saas-clinical` y `saas-identity`:
     - `/etc/saas/pki/postgresql/ca.crt` (CA común para nuevos Clusters).
     - `/etc/saas/pki/postgresql/legacy-lab-ca.crt` (CA pública original del Cluster conservado `pg-01a214affddc713ea908c1f690486d90`).
   - **No ampliar RBAC** del Worker ni de los microservicios para leer Secrets de CA en `saas-tenant-databases`.
3. **Manejo del tenant conservado (`01a214af-fddc-713e-a908-c1f690486d90`, operación `01a214af-fddc-75c8-9c5e-7f2317a4e6c2`):**
   - **No** modificar su `Cluster` (`pg-01a214affddc713ea908c1f690486d90`), **no** regenerar certificados/contraseñas y **no** repetir etapas ya confirmadas (`InfrastructureInstance` y `ServiceDatabases`).
   - Las cadenas previamente distribuidas con `SslMode=Require` en los Secrets consolidados de `Identity` y `Clinical` para ese tenant deben actualizarse de forma controlada (fuera de Platform o mediante reconciliación explícita de infraestructura preservando credenciales y entradas ajenas) a `SslMode=VerifyFull;Root Certificate=/etc/saas/pki/postgresql/legacy-lab-ca.crt`. El método `ServiceDatabaseTarget.CanUpgradeDistributedConnectionFromRequireToVerifyFull` deja además implementada la validación controlada cuando corresponda actualizar de `Require` a `VerifyFull` preservando exactamente host, puerto, base, rol y contraseña.
   - Configurar en el entorno del Worker la excepción estricta:
     - `CloudNativePg__ServiceDatabases__TlsTrust__LegacyLabException__Enabled=true`
     - `CloudNativePg__ServiceDatabases__TlsTrust__LegacyLabException__TenantId=01a214af-fddc-713e-a908-c1f690486d90`
     - `CloudNativePg__ServiceDatabases__TlsTrust__LegacyLabException__ExpectedHost=pg-01a214affddc713ea908c1f690486d90-rw.saas-tenant-databases.svc`
     - `CloudNativePg__ServiceDatabases__TlsTrust__LegacyLabException__CaFileName=legacy-lab-ca.crt`
4. **Red interna gRPC y puerto candidato `8093`:**
   - Verificar en `saas-infra` el puerto interno TLS candidato `8093` para `ClinicalProvisioningService`, el secreto interno compartido (`x-internal-service-key`), la CA/certificado TLS interno del servidor Clinical y la política `NetworkPolicy` correspondiente (sin exponer este RPC en el Gateway público).
5. **Presupuesto de intentos en laboratorio:**
   - El código mantiene por defecto `ProvisioningWorker:MaxAutomaticRetries = 3` (`MaxTotalAttempts = 4`). Dado que la operación conservada `01a214af-fddc-75c8-9c5e-7f2317a4e6c2` ya consumió `AttemptCount = 3`, en el despliegue de laboratorio futuro (`INFRA-PLAT-05C` / `PLAT-05D`) se deberá configurar explícitamente `ProvisioningWorker__MaxAutomaticRetries=5` (`MaxTotalAttempts = 6`) antes de reanudar.

---

## 5. Handoff de dependencias para `Clinical` e `Identity`

### 5.1. `saas-clinical`
- Implementar el servidor gRPC TLS según [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto) (`vital.platform_clinical.v1.ClinicalProvisioningService/EnsureClinicalTenantReady`, puerto candidato `8093`).
- Validar `x-internal-service-key` en tiempo constante (`>= 16` bytes) y rechazar con `Unauthenticated` si falta o no coincide.
- Resolver conexión (`{tenantId:D}.connection`, con soporte `VerifyFull` + `/etc/saas/pki/postgresql/`) y clave AES (`{tenantId:D}.v{encryption_key_version}.key`), calcular la huella SHA-256 con la especificación binaria de `PC-D03`, rechazar con `FailedPrecondition`/`InvalidArgument` si no coincide, ejecutar idempotente la migración EF Core de la base clínica del tenant y responder `CLINICAL_PROVISIONING_STATUS_READY` con `migration_version`, `encryption_key_version` y `encryption_key_fingerprint`.

### 5.2. `saas-identity`
- El servidor `IdentityProvisioningService.ProvisionInitialClinicAdmin` (`platform_identity.proto` v1) ya está implementado en `saas-identity` con validación de `x-internal-service-key` y respuesta `READY` + `initial_admin_account_id`.
- **Pendiente de alineación operativa:** actualmente `saas-identity` expone gRPC en `h2c` (puerto `8082` sin TLS) y requiere que su despliegue monte `/etc/saas/pki/postgresql/` en solo lectura para validar certificados `Root Certificate=/etc/saas/pki/postgresql/ca.crt` (o `legacy-lab-ca.crt`) con `SslMode=VerifyFull`. Mientras `saas-identity` mantenga `h2c` en red interna privada, el Worker requiere `IdentityPreparation:AllowCleartextHttp2=true` explícito; cuando `saas-identity` habilite TLS en gRPC, cambiar a `https://` con `AllowCleartextHttp2=false`.

---

## 6. Condiciones de entrada de `PLAT-05D`

1. En `PLAT-05C`, cuando las 4 etapas (`InfrastructureInstance`, `ServiceDatabases`, `ClinicalPreparation`, `IdentityPreparation`) alcanzan `CONFIRMED`, `ProvisioningOperationProcessor` estaciona la operación en `FAILED_RETRYABLE` con `last_error_code = REAL_ACTIVATION_NOT_ENABLED`, `manual_intervention_required = true`, `next_attempt_at_utc = null`, manteniendo el tenant en `PENDIENTE_ADMIN` (`mayAuthenticate = false`).
2. `ResumeProvisioningOperationHandler` (`--mode=resume-operation`) rechaza operaciones donde las 4 etapas ya están en `CONFIRMED` (`AlreadyResumedOrNoPendingStage`) y solo acepta `ADAPTER_NOT_CONFIGURED`. Esto es intencional: evita omitir o reabrir manualmente la barrera de activación antes de `PLAT-05D`.
3. `PLAT-05D` deberá incorporar de forma explícita:
   - Evaluación de `Tenant.CanActivate(prerequisites, ...)` exigiendo los 4 prerrequisitos confirmados (`InfrastructureResourceRef`, `ServiceDatabases`, `ClinicalMigrationVersion` + evidencia criptográfica, `InitialAdminAccountId`).
   - Transición ACID única bajo *fencing* (`lease_version`) que actualice `tenants.operational_state = 'ACTIVA'` y `tenant_provisioning_operations.status = 'COMPLETED'`, `completed_at_utc`, liberando el *lease* sin perder consistencia.
   - Mecanismo controlado para finalizar operaciones ya estacionadas en `REAL_ACTIVATION_NOT_ENABLED` (incluyendo consideración del presupuesto de intentos si el operador conservado alcanzó `AttemptCount >= 4` bajo configuración de laboratorio `MaxTotalAttempts = 6`).

---

## 7. Reporte de cambios y evidencias

### 7.1. Identificación Git y archivos modificados
- **Commit base:** `f7b8e5633e0b3ad34f18a9e8754c1e097fa3fb8b` (`origin/develop`).
- **Rama:** `feature/plat-05c-service-preparation`.
- **Contratos / configuración modificados o creados:**
  - `docs/contracts/proto/platform_clinical/v1/platform_clinical.proto` *(nuevo)*
  - `GEMINI.md`
  - `Dockerfile`
  - `src/Saas.Platform.Api/Saas.Platform.Api.csproj`
  - `src/Saas.Platform.Api/appsettings.json`
- **Dominio, persistencia y migración:**
  - `src/Saas.Platform.Api/Domain/TenantProvisioningOperation.cs`
  - `src/Saas.Platform.Api/Persistence/Configurations/TenantProvisioningOperationConfiguration.cs`
  - `src/Saas.Platform.Api/Persistence/Migrations/20261129070000_AddClinicalEncryptionKeyEvidence.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Persistence/Migrations/20261129070000_AddClinicalEncryptionKeyEvidence.Designer.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Persistence/Migrations/PlatformDbContextModelSnapshot.cs`
- **Aprovisionamiento, TLS, gRPC y catálogo de errores:**
  - `src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyFingerprint.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyProvisioner.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationOptions.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationStageHandler.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/GrpcClinicalProvisioningClient.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/GrpcIdentityProvisioningClient.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/GrpcProvisioningErrorClassifier.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/GrpcTlsChannelFactory.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/IClinicalProvisioningGrpcClient.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/IIdentityProvisioningGrpcClient.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/IdentityPreparationOptions.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/IdentityPreparationStageHandler.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/PostgreSqlTlsTrustOptions.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/PostgreSqlTlsTrustResolver.cs` *(nuevo)*
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgClusterEvaluator.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgClusterSnapshot.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgClusterSpec.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgOptions.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgProvisioningStageExecutor.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/CloudNativePgServiceDatabasesStageHandler.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/IProvisioningStageExecutor.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/IServiceDatabaseSqlVerifier.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/NpgsqlServiceDatabaseSqlVerifier.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/ProvisioningOperationProcessor.cs`
  - `src/Saas.Platform.Api/Features/Provisioning/ServiceDatabaseTarget.cs`
  - `src/Saas.Platform.Api/Features/Tenants/AdminHttp/ProvisioningAdministrativeErrorCatalog.cs`
  - `src/Saas.Platform.Api/PlatformHostFactory.cs`
- **Pruebas:**
  - `tests/Saas.Platform.Tests/ClinicalEncryptionKeyTests.cs` *(nuevo)*
  - `tests/Saas.Platform.Tests/ServicePreparationContractTests.cs` *(nuevo)*
  - `tests/Saas.Platform.Tests/PostgreSqlTlsTrustTests.cs` *(nuevo)*
  - `tests/Saas.Platform.Tests/Plat05cProvisioningIntegrationTests.cs` *(nuevo)*
  - `tests/Saas.Platform.Tests/CloudNativePgAdapterTests.cs`
  - `tests/Saas.Platform.Tests/CloudNativePgServiceDatabasesIntegrationTests.cs`
  - `tests/Saas.Platform.Tests/CloudNativePgServiceDatabasesTests.cs`
  - `tests/Saas.Platform.Tests/CloudNativePgWorkerIntegrationTests.cs`

### 7.2. Resultados de build, pruebas y Docker build
- **Build + Test en contenedor `.NET 10 SDK` (`mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):**
  - `dotnet build Saas.Platform.sln --configuration Release --no-restore`: `Build succeeded. 0 Warning(s), 0 Error(s)`.
  - `dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal`: **`Passed! - Failed: 0, Passed: 220, Skipped: 0, Total: 220`** (`184` pruebas previas conservadas + `36` pruebas nuevas de PLAT-05C).
- **Docker build y verificación de salud:**
  - `docker build --file Dockerfile --tag saas-platform:plat05c-verify .`: completado con código `0` (`Saas.Platform.Api` compilado y publicado en `.NET 10`).
  - Contenedor temporal arrancado en `http://localhost:18080`:
    - `GET /health/live` -> `{"status":"Healthy","service":"saas-platform","probe":"live","scope":"process-only"}`
    - `GET /health/ready` -> `{"status":"Healthy","service":"saas-platform","probe":"ready","scope":"process-only"}`
  - Contenedor e imagen temporal eliminados tras la comprobación.

### 7.3. Pruebas reales frente a simuladas
- **Pruebas reales ejecutadas:**
  - PostgreSQL `17` real en Testcontainers (`PostgreSqlFixture`) para migración EF Core (`HasPendingModelChanges() == false`), check constraint `ck_tenant_provisioning_operations_clinical_key_evidence`, *lease + fencing*, reanudación controlada (`--mode=resume-operation`), barrera `REAL_ACTIVATION_NOT_ENABLED` y ciclo completo de aprovisionamiento.
  - PostgreSQL `17` (`postgres:17-alpine`) con TLS real (`ssl = on`, `scram-sha-256`, `pg_hba.conf`) validando `SslMode=VerifyFull` con CA autorizada, rechazo por hostname incorrecto (`PG_TLS_VERIFICATION_FAILED`), CA incorrecta, certificado autofirmado y falta de archivo CA.
  - Servidores gRPC reales sobre Kestrel HTTP/2 TLS con certificados X.509 CA/servidor probando `GrpcClinicalProvisioningClient` y `GrpcIdentityProvisioningClient`.
  - Vectores criptográficos SHA-256 reales (`V1`, `V2`, `V3`).
- **Infraestructura simulada (dobles controlados en pruebas unitarias/flujo):**
  - Clientes Kubernetes (`ICloudNativePgClusterClient`, `ICloudNativePgServiceDatabaseResourcesClient`) simulados en memoria para matriz de claves, conflictos `resourceVersion` (`409`) e interrupciones en la ventana PostgreSQL ↔ Kubernetes.
  - Respuestas gRPC controladas en memoria/Kestrel para simular `Clinical` (todavía sin servidor gRPC en `saas-clinical`) e `Identity` sin tocar el clúster K3s real.

### 7.4. Diferencias, bloqueos y estado operativo
- **Diferencias respecto del diseño ratificado:** ninguna en alcance de `saas-platform`. Como detalle operativo documentado, el host Windows local cuenta con SDK `.NET 9.0.306`, por lo que la compilación y pruebas `.NET 10` se ejecutaron en el contenedor oficial `mcr.microsoft.com/dotnet/sdk:10.0.402-noble` con Testcontainers sobre Docker Desktop.
- **Bloqueos / dependencias externas para integración real:**
  - `saas-clinical` aún no implementa `ClinicalProvisioningService.EnsureClinicalTenantReady`.
  - `saas-identity` expone gRPC en `h2c` (puerto `8082`) y aún requiere montaje `/etc/saas/pki/postgresql/` para `VerifyFull`.
  - Recursos de `INFRA-PLAT-05C` (`vital-postgres-server-ca`, Secret Opaque de claves clínicas, PKI montada, actualización `Require -> VerifyFull` del tenant conservado, puerto `8093` y presupuesto de 6 intentos) pendientes de aprovisionar en `saas-infra`.
- **Confirmación de integridad:** no se modificó `saas-clinical`, `saas-identity`, `saas-infra` ni `Vital`; no se realizaron despliegues, cambios en Kubernetes ni reactivación del Worker; la barrera `REAL_ACTIVATION_NOT_ENABLED` permanece activa.
