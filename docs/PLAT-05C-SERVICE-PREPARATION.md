# PLAT-05C — Preparación efectiva de servicios y aprovisionamiento criptográfico

- **Dictamen:** `PLAT05C_FIX_LOCAL_PASS` *(ronda consolidada de correcciones H-01 a H-06 sobre PR #23 en `saas-platform`: `224/224` pruebas aprobadas en `.NET 10` y `docker build` validado; la integración en vivo con `Clinical`, `Identity`, `CloudNativePG` y `INFRA-PLAT-05C` permanece condicionada a una validación posterior y **no** se declara `INTEGRATION_PASS`)*
- **Repositorio:** `maverick0322/saas-platform`
- **Rama de trabajo (PR #23):** `feature/plat-05c-service-preparation`
- **Commit base (`origin/develop`):** `f7b8e5633e0b3ad34f18a9e8754c1e097fa3fb8b`
- **HEAD auditado previo a correcciones:** `87ad22b90c2c3717590d1cce908066d0f27c3af4`
- **Blob SHA de [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto):** `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202` *(sin modificar)*
- **Estado de infraestructura viva y Worker:** cero cambios en Kubernetes/K3s, cero despliegues, Worker detenido (`ProvisioningWorker:Enabled = false`), barrera `REAL_ACTIVATION_NOT_ENABLED` intacta (`Tenant = PENDIENTE_ADMIN`, `mayAuthenticate = false`).

---

## 1. Trazabilidad de decisiones ratificadas (`PC-D01` a `PC-D12`)

| Decisión | Implementación y alcance en `saas-platform` |
|---|---|
| **PC-D01** (Contrato gRPC v1) | [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto) (`vital.platform_clinical.v1.ClinicalProvisioningService/EnsureClinicalTenantReady`, blob SHA `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`) y cliente [`GrpcClinicalProvisioningClient.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcClinicalProvisioningClient.cs). |
| **PC-D02** (`OK` exclusivamente con `READY`) | [`ClinicalPreparationStageHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationStageHandler.cs) e [`IdentityPreparationStageHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/IdentityPreparationStageHandler.cs) únicamente emiten `StageVerified` cuando el RPC responde `OK` con estado `READY`, identificadores/evidencia coherentes y referencia técnica válida (`migration_version` / `initial_admin_account_id` UUID). |
| **PC-D03** (Claves generadas por Platform Worker) | [`ClinicalEncryptionKeyFingerprint.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyFingerprint.cs) y [`ClinicalEncryptionKeyProvisioner.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyProvisioner.cs) generan claves AES-256-GCM de 32 bytes con `RandomNumberGenerator.GetBytes(32)`, versión inicial `1`, Base64 canónico y huella SHA-256 canónica compartida con Clinical (`saas-vital/clinical/key-fingerprint/v1` + `0x00` + UUID 16B big-endian + `uint32` big-endian + clave AES 32B). |
| **PC-D04** (Secret criptográfico independiente) | Entrada `{tenantId:D}.v1.key` en un Secret `Opaque` exclusivo para claves clínicas, separado de `pg-auth-*` y de los Secrets consolidados de conexiones PostgreSQL (`IdentityDistributionSecret` y `ClinicalDistributionSecret`), con actualizaciones optimistas por `resourceVersion` y matriz estricta de 5 combinaciones. |
| **PC-D05** (Versión y huella durable) | Columnas `clinical_encryption_key_version` (`bigint`) y `clinical_encryption_key_fingerprint` (`bytea`, 32 bytes) añadidas a `platform.tenant_provisioning_operations` en [`20261129070000_AddClinicalEncryptionKeyEvidence.cs`](../src/Saas.Platform.Api/Persistence/Migrations/20261129070000_AddClinicalEncryptionKeyEvidence.cs), sin tabla adicional ni almacenar la clave AES. |
| **PC-D06** (Ampliación de `TenantMetadata`, responsabilidad de Clinical) | Platform no modifica tablas ni migraciones de `TenantMetadata` ni ejecuta migraciones de dominio de Clinical; delega la preparación del esquema clínico a `ClinicalProvisioningService.EnsureClinicalTenantReady` y solo persiste `clinical_migration_version` como evidencia técnica confirmada. |
| **PC-D07** (`VerifyFull` y primera vinculación confiable) | [`PostgreSqlTlsTrustResolver.cs`](../src/Saas.Platform.Api/Features/Provisioning/PostgreSqlTlsTrustResolver.cs), [`NpgsqlServiceDatabaseSqlVerifier.cs`](../src/Saas.Platform.Api/Features/Provisioning/NpgsqlServiceDatabaseSqlVerifier.cs) y [`ServiceDatabaseTarget.cs`](../src/Saas.Platform.Api/Features/Provisioning/ServiceDatabaseTarget.cs) exigen `SslMode=VerifyFull` con `RootCertificate` autorizado, prohíben fallback a `Require`/`Disable` y soportan actualización controlada `Require -> VerifyFull` preservando credenciales. |
| **PC-D08** (CA común PostgreSQL y excepción temporal del laboratorio) | [`CloudNativePgClusterSpec.cs`](../src/Saas.Platform.Api/Features/Provisioning/CloudNativePgClusterSpec.cs) emite `spec.certificates.serverCASecret: vital-postgres-server-ca` en nuevos Clusters sin SAN personalizados ni secretos arbitrarios; `/etc/saas/pki/postgresql/ca.crt` es la CA común y `legacy-lab-ca.crt` se admite únicamente mediante excepción explícita ligada al tenant y hostname exactos del tenant conservado sin mutar su Cluster. |
| **PC-D09** (TLS interno y clave de servicio exclusiva) | [`ClinicalPreparationOptions.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationOptions.cs), [`IdentityPreparationOptions.cs`](../src/Saas.Platform.Api/Features/Provisioning/IdentityPreparationOptions.cs) y [`GrpcTlsChannelFactory.cs`](../src/Saas.Platform.Api/Features/Provisioning/GrpcTlsChannelFactory.cs) exigen `https://` sin fallback a `h2c`/texto plano en ambos adaptadores, validan CA autorizada + hostname + EKU `Server Authentication` (`1.3.6.1.5.5.7.3.1`), autentican exclusivamente con `x-internal-service-key` y excluyen estos clientes del host API público. |
| **PC-D10** (Reutilización de *lease* y *fencing*) | [`ProvisioningLeaseStore.cs`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs) y [`ProvisioningOperationProcessor.cs`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningOperationProcessor.cs) reutilizan `lease_version` y `TryPersistClinicalEncryptionKeyEvidenceAsync` cercados para registrar evidencia y confirmar etapas (si bien el *fencing* de PostgreSQL no puede cancelar retroactivamente efectos Kubernetes ya enviados en tránsito). |
| **PC-D11** (Seis intentos totales únicamente en laboratorio) | Los valores predeterminados del código y de `appsettings.json` permanecen en `MaxAutomaticRetries = 3` (`MaxTotalAttempts = 4`). El presupuesto ampliado de `6` intentos totales (`MaxAutomaticRetries = 5`) aplica exclusivamente por configuración externa en el futuro despliegue de laboratorio. |
| **PC-D12** (Integración coordinada de preparación y activación) | Se conserva intacta la barrera `REAL_ACTIVATION_NOT_ENABLED`, la compatibilidad con `--mode=resume-operation` y quedan documentadas las condiciones de entrada para habilitar la activación efectiva en `PLAT-05D`. |

---

## 2. Documentación de configuración

### 2.1. `CloudNativePg` (confianza TLS PostgreSQL — PC-D07 / PC-D08)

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
- `ServerCaCertificatePath`: ruta PEM opcional para validar la CA del servidor gRPC TLS (con validación estricta de hostname y EKU `Server Authentication` `1.3.6.1.5.5.7.3.1`).
- `DeadlineSeconds`: `60` por defecto (rango `[1, 300]`).
- `EncryptionKeySecret`: `Namespace` y `Name` del Secret `Opaque` precreado para claves AES clínicas. Debe ser distinto de `pg-auth-*` y de los Secrets de conexiones PostgreSQL (`IdentityDistributionSecret` y `ClinicalDistributionSecret`).

### 2.3. `IdentityPreparation`

```json
"IdentityPreparation": {
  "Enabled": false,
  "GrpcAddress": "",
  "InternalServiceKey": "",
  "ServerCaCertificatePath": "",
  "DeadlineSeconds": 5
}
```

- `Enabled`: `false` por defecto.
- `GrpcAddress`: exige exclusivamente `https://...` cuando está habilitado; **no existe** soporte ni configuración de `h2c` o transporte en texto plano (`AllowCleartextHttp2` eliminado en H-01).
- `InternalServiceKey`: mínimo `16` bytes UTF-8 (`x-internal-service-key`).
- `ServerCaCertificatePath`: ruta PEM opcional para validar la CA del servidor gRPC TLS de Identity (junto con hostname y EKU `Server Authentication`).
- `DeadlineSeconds`: `5` por defecto (rango `[1, 120]`), alineado con [`INTEGRACION_PLATFORM_IDENTITY_v1.md`](contracts/INTEGRACION_PLATFORM_IDENTITY_v1.md).

---

## 3. Huella criptográfica canónica (`H-06`), matriz de conciliación y respaldo (`H-04`)

### 3.1. Fórmula canónica Platform–Clinical

Implementada en [`ClinicalEncryptionKeyFingerprint.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyFingerprint.cs) sin compatibilidad dual con formatos previos:

1. UTF-8 de `saas-vital/clinical/key-fingerprint/v1` (`38` bytes).
2. Un byte `0x00` (`1` byte).
3. UUID binario de `16` bytes en orden de red mediante `Guid.TryWriteBytes(..., bigEndian: true, out _)` de .NET 10 (sin separador adicional después del UUID).
4. Versión `uint32` de `4` bytes big-endian (`BinaryPrimitives.WriteUInt32BigEndian`).
5. Clave AES original de `32` bytes (no su representación Base64).

Resultado: SHA-256 de `32` bytes comparado mediante `CryptographicOperations.FixedTimeEquals`.

Vectores de verificación independientes incorporados en [`ClinicalEncryptionKeyTests.cs`](../tests/Saas.Platform.Tests/ClinicalEncryptionKeyTests.cs) con clave sintética `0x00..0x1F`:
- **V1:** `10000000-0000-7000-8000-000000000001`, v`1` → `ae5c31a063aeeea57c537cced8ff3479387b4ec4b3d5817de98eb824302801ca`.
- **V2:** `20000000-0000-7000-8000-000000000002`, v`1` → `6130745332d72ddec5298c8e52226061296418c5f2bdc5d49fa7367f6bbf4aaa`.
- **V3:** `10000000-0000-7000-8000-000000000001`, v`2` → `5da82a091326621ec743a4d86340abe32cf430b0045b999cf292c841f3855293`.

### 3.2. Matriz estricta de claves AES-256-GCM y ventana de fallo PostgreSQL ↔ Kubernetes

| Evidencia durable (PostgreSQL) | Clave en Kubernetes Secret | Resultado implementado | Código de estado |
|---|---|---|---|
| Ausente | Ausente | Genera `RandomNumberGenerator.GetBytes(32)` **solo** si `ClinicalMigrationVersion` está vacío, no existe ninguna entrada `{tenantId:D}.v*.key` y hay `KeyEvidenceWriter` con lease vigente. Persiste primero `version=1` + huella SHA-256 en PostgreSQL y luego escribe `{tenantId:D}.v1.key` con `resourceVersion`. | `StageVerified` (si gRPC también confirma) |
| Presente | Compatible (Base64 canónico 32B y huella `FixedTimeEquals` coincidente) | Reutiliza clave y huella existentes sin mutar el Secret. | Continúa hacia gRPC |
| Presente | Ausente | Detiene terminalmente y exige recuperación de la clave original (nunca regenera ni borra evidencia durable). | `CLINICAL_KEY_RECOVERY_REQUIRED` (`TerminalFailure`) |
| Presente | Diferente o corrupta | Rechaza terminalmente sin sobrescribir la entrada en Kubernetes ni borrar la huella. | `CLINICAL_KEY_FINGERPRINT_MISMATCH` (`TerminalFailure`) |
| Ausente | Existente (`v1` o cualquier `v*.key`) | Detiene terminalmente para conciliación administrativa sin adoptar ni eliminar. | `CLINICAL_KEY_RECONCILIATION_REQUIRED` (`TerminalFailure`) |

**Reconocimiento explícito de ventana de fallo y límites de *fencing*:** no existe atomicidad entre PostgreSQL y Kubernetes (`ADR-0003`).
- Si el Worker persiste `(ClinicalEncryptionKeyVersion, ClinicalEncryptionKeyFingerprint)` en PostgreSQL y falla o expira antes de confirmar la escritura en el Secret `Opaque`, ante timeout o conflicto conserva la evidencia durable, marca `VERIFICATION_REQUIRED` (`CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN`) y reintenta de forma idempotente (reutiliza si la clave llegó a Kubernetes, o detiene en `CLINICAL_KEY_RECOVERY_REQUIRED` si falta sin regenerarla ni borrar la huella).
- La pérdida del *lease* impide confirmar resultados o iniciar nuevas escrituras desde el trabajador obsoleto, pero **los efectos Kubernetes ya enviados en tránsito no pueden cancelarse retroactivamente mediante *fencing* de PostgreSQL**; por ello las escrituras en Secrets se protegen además con `resourceVersion` y prohibición de sobrescribir entradas existentes.

### 3.3. Bloqueo expreso de respaldo criptográfico (`H-04`)

> [!IMPORTANT]
> **Condición bloqueante de integración real (`H-04`):** la implementación actual de `PLAT-05C` invoca `ClinicalProvisioningService.EnsureClinicalTenantReady` inmediatamente después de acreditar la distribución de la clave AES-256-GCM en el Secret `Opaque` de Kubernetes (`ClinicalEncryptionKeyProvisioner`), pero **todavía no acredita el respaldo criptográfico de dicha clave** fuera del Secret activo del clúster. Este respaldo **no** ha sido implementado ni probado en `PLAT-05C`, y constituye una **condición bloqueante explícita antes de habilitar la integración real con clientes/clínicas vivas** (manteniendo fuera de alcance Vault, almacenamiento propio de claves en Platform o mecanismos de respaldo no ratificados).

### 3.4. Clasificación de errores gRPC, TLS y PostgreSQL (`H-02` / `H-03`)

| Origen / Condición | `ProvisioningStageOutcomeKind` | Código(s) | Acción / Reintento |
|---|---|---|---|
| `OK` + `READY` + evidencia coherente | `StageVerified` | — | Confirma etapa bajo *fencing* (`lease_version`). |
| Error TLS encapsulado (incluyendo `Unavailable`, `Internal`, `Unknown`, `AuthenticationException`, `CryptographicException`) | `TerminalFailure` | `*_TLS_VALIDATION_FAILED`, `PG_TLS_VERIFICATION_FAILED`, `PG_TLS_CONFIGURATION_INVALID` | Evaluado **antes** del código gRPC; nunca se clasifica como transitorio ni como aislamiento SQL. |
| `DeadlineExceeded`, cancelación remota, `Internal`, `Unknown` o desconexión indeterminada (`Unavailable` con `ResponseEnded`/`IOException`/`SocketException`, o `HttpRequestException` indeterminada) | `UncertainTimeout` | `*_TIMEOUT_UNCERTAIN`, `*_CALL_CANCELLED_UNCERTAIN`, `*_INTERNAL_UNCERTAIN`, `*_UNKNOWN_UNCERTAIN`, `*_DISCONNECT_UNCERTAIN`, `*_TRANSPORT_UNCERTAIN` | Marca `VERIFICATION_REQUIRED` y reintenta idempotente dentro del presupuesto existente. |
| `Unavailable` (sin TLS ni desconexión indeterminada), `Aborted`, `ResourceExhausted` | `TransientFailure` | `*_UNAVAILABLE`, `*_ABORTED`, `*_RESOURCE_EXHAUSTED` | Backoff exponencial controlado. |
| Cancelación por pérdida de *lease* | Propagación `OperationCanceledException` | `LeaseLost` | Aborta ciclo sin confirmar resultados. |
| `InvalidArgument`, `Unauthenticated`, `PermissionDenied`, `FailedPrecondition`, `AlreadyExists`, `Unimplemented`, `NotFound`, `OutOfRange`, `DataLoss`, `InvalidOperationException` de cliente | `TerminalFailure` | `*_INVALID_ARGUMENT`, `*_UNAUTHENTICATED`, `*_PERMISSION_DENIED`, `CLINICAL_FAILED_PRECONDITION`, `IDENTITY_PROVISIONING_CONFLICT`, `CLINICAL_ALREADY_EXISTS`, `INITIAL_ADMIN_ALREADY_EXISTS`, `*_CLIENT_CONFIGURATION_ERROR`, `*_GRPC_REJECTED` | Intervención administrativa requerida; no reintenta automáticamente. |
| `OK` con estado/IDs/huella/migración incompatibles | `TerminalFailure` | `*_INCOMPATIBLE_RESPONSE` | No confirma `StageVerified`. |

---

## 4. Handoff técnico para `INFRA-PLAT-05C`

1. **Secret Opaque precreado para claves AES de Clinical (`ClinicalPreparation:EncryptionKeySecret`):**
   - Crear declarativamente un Secret `type: Opaque` con etiquetas exactas:
     - `app.kubernetes.io/managed-by: saas-platform`
     - `vital.saas/purpose: tenant-encryption-keys`
     - `vital.saas/service: clinical`
     - **Sin** etiquetas `cnpg.io/cluster` ni `cnpg.io/reload`.
   - RBAC mínimo para el `ServiceAccount` del Worker de Platform: `Role` + `RoleBinding` limitado al namespace del Secret con verbos `["get", "update"]` restringidos por `resourceNames` al nombre exacto del Secret.
   - Montar dicho Secret en `saas-clinical` en **solo lectura** (sin `subPath`, permitiendo actualización atómica de kubelet para leer `{tenantId:D}.v1.key`).
2. **Respaldo criptográfico previo a integración real (`H-04`):**
   - Definir y validar en `saas-infra` / `CLINICAL-03` el procedimiento ratificado de respaldo criptográfico acreditado antes de permitir integración real sobre datos clínicos vivos.
3. **PKI pública PostgreSQL (`PC-D07` / `PC-D08`):**
   - Aprovisionar el Secret `vital-postgres-server-ca` en `saas-tenant-databases` (`spec.certificates.serverCASecret: vital-postgres-server-ca`), manteniendo independientes CA de clientes y certificados de replicación.
   - Montar en **solo lectura** `/etc/saas/pki/postgresql/` (`ca.crt` y `legacy-lab-ca.crt`) en Platform Worker, `saas-clinical` y `saas-identity`, sin ampliar RBAC para leer Secrets de CA.
4. **Manejo del tenant conservado (`01a214af-fddc-713e-a908-c1f690486d90`, operación `01a214af-fddc-75c8-9c5e-7f2317a4e6c2`):**
   - **No** modificar su `Cluster`, **no** regenerar certificados/contraseñas y **no** repetir etapas confirmadas (`InfrastructureInstance`, `ServiceDatabases`).
   - Actualizar controladamente las conexiones `SslMode=Require` previas hacia `SslMode=VerifyFull;Root Certificate=/etc/saas/pki/postgresql/legacy-lab-ca.crt` preservando credenciales y entradas ajenas, y configurar `LegacyLabException` exactamente para ese `TenantId` y host.
5. **Red interna gRPC TLS y presupuesto de intentos en laboratorio:**
   - Habilitar TLS en los endpoints gRPC internos de `Clinical` (puerto candidato `8093`) e `Identity` (puerto `8082` o endpoint TLS equivalente), verificar `x-internal-service-key` y `NetworkPolicy` (sin exposición en Gateway).
   - Para reanudar la operación conservada (`AttemptCount = 3`), configurar en laboratorio `ProvisioningWorker__MaxAutomaticRetries=5` (`6` intentos totales, `PC-D11`).

---

## 5. Handoff de dependencias para `Clinical` e `Identity`

### 5.1. `saas-clinical`
- `saas-clinical` ya implementó el servidor gRPC TLS según [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto) (`EnsureClinicalTenantReady`, conciliación `CLINICAL-03-FIX`, PR #5) con coincidencia verificada de contrato (`f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`) y fórmula canónica de huella criptográfica `H-06`.
- Pendiente para integración en vivo: despliegue coordinado con TLS (`Server Authentication` EKU y SAN válidos), `x-internal-service-key` constante (`>= 16` bytes), montaje del Secret `Opaque` de claves AES en solo lectura, PKI `/etc/saas/pki/postgresql/` para `VerifyFull` y acreditación previa del respaldo criptográfico (`H-04`).

### 5.2. `saas-identity`
- El servidor `IdentityProvisioningService.ProvisionInitialClinicAdmin` (`platform_identity.proto` v1) ya existe en `saas-identity`, pero su despliegue actual escucha en `h2c` (puerto `8082` sin TLS) y aún no monta `/etc/saas/pki/postgresql/`.
- **Requisito bloqueante para `IdentityPreparation` real (`H-01`):** `saas-identity` debe exponer gRPC sobre **TLS (`https://`)** con certificado de servidor válido (`Server Authentication` EKU y SAN correspondiente) y montar `/etc/saas/pki/postgresql/` en solo lectura para `VerifyFull`; Platform rechaza incondicionalmente `http://` / `h2c`.

---

## 6. Condiciones de entrada de `PLAT-05D`

1. Con las 4 etapas en `CONFIRMED`, `ProvisioningOperationProcessor` estaciona la operación en `FAILED_RETRYABLE` con `last_error_code = REAL_ACTIVATION_NOT_ENABLED`, `manual_intervention_required = true`, `next_attempt_at_utc = null` y `Tenant = PENDIENTE_ADMIN` (`mayAuthenticate = false`).
2. `ResumeProvisioningOperationHandler` rechaza `REAL_ACTIVATION_NOT_ENABLED` cuando no hay etapas pendientes (`AlreadyResumedOrNoPendingStage`).
3. `PLAT-05D` deberá evaluar `Tenant.CanActivate(...)`, ejecutar en transacción ACID bajo `lease_version` la transición `ACTIVA` + `COMPLETED` + `completed_at_utc` y contemplar la finalización controlada de operaciones ya estacionadas en `REAL_ACTIVATION_NOT_ENABLED`, además de exigir el cumplimiento de la condición bloqueante de respaldo criptográfico (`H-04`).

---

## 7. Reporte de cambios, evidencias y distinción real vs simulado

### 7.1. Evidencias ejecutadas tras H-01 a H-06
- **Build + Tests (`.NET 10 SDK`, contenedor `mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):**
  - `dotnet build Saas.Platform.sln --configuration Release --no-restore`: `Build succeeded. 0 Warning(s), 0 Error(s)`.
  - `dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal`: **`Passed! - Failed: 0, Passed: 224, Skipped: 0, Total: 224`** (`184` base + `40` pruebas de `PLAT-05C` incluyendo vectores H-06, rechazo absoluto de `h2c` en `IdentityPreparation`, clasificación `UncertainTimeout` para `Internal`/`Unknown`/desconexiones, detección de TLS encapsulado en `Unavailable`, EKU `Server Authentication` y no disposición de certificados del runtime TLS).
- **Integridad del contrato Protobuf:** `git hash-object docs/contracts/proto/platform_clinical/v1/platform_clinical.proto` = `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`.
- **Docker build y salud:** verificado en esta ronda (`Dockerfile` + `/health/live` y `/health/ready`).

### 7.2. Pruebas reales frente a dobles controlados (`H-05`)
- **Ejecutado contra componentes reales en pruebas:**
  - PostgreSQL `17` real (Testcontainers): migración EF Core (`HasPendingModelChanges() == false`), check constraint `ck_tenant_provisioning_operations_clinical_key_evidence`, *lease + fencing*, reanudación controlada (`--mode=resume-operation`), barrera `REAL_ACTIVATION_NOT_ENABLED` y flujo multi-ciclo.
  - PostgreSQL `17` (`postgres:17-alpine`) con TLS real (`VerifyFull`, CA autorizada, hostname incorrecto, CA incorrecta, certificado autofirmado).
  - Servidores HTTP/2 TLS reales sobre Kestrel y `TcpListener` + `SslStream` validando handshakes X.509 (`Server Authentication` EKU, hostname, CA y `RpcException`).
  - Cálculo SHA-256 real contra los 3 vectores independientes de `H-06`.
- **Ejecutado mediante dobles controlados (no integración viva):**
  - **`Identity` (`IdentityProvisioningService`) y `Clinical` (`ClinicalProvisioningService`):** todas las pruebas de contrato y flujo de `IdentityPreparation` y `ClinicalPreparation` utilizaron servidores Kestrel TLS de prueba en memoria y clientes gRPC simulados (`ScriptedIdentityGrpcClient` / `ScriptedClinicalGrpcClient`), **no** instancias reales de `saas-identity` ni `saas-clinical`.
  - **Kubernetes / CloudNativePG:** las llamadas a Kubernetes API (`ICloudNativePgClusterClient` e `ICloudNativePgServiceDatabaseResourcesClient`) utilizaron dobles en memoria sin clúster K3s real.

### 7.3. Riesgos residuales y bloqueos
- **Bloqueo crítico (`H-04`):** respaldo criptográfico de la clave AES distribuida aún sin acreditar antes de integración real.
- **Bloqueos interservicios y de integración:** `saas-clinical` ya implementó `ClinicalProvisioningService.EnsureClinicalTenantReady` (`CLINICAL-03-FIX`, PR #5), pero permanece pendiente la integración real extremo a extremo; `saas-identity` requiere exponer su endpoint gRPC en TLS (`https://`) y montar PKI `/etc/saas/pki/postgresql/` para `VerifyFull`; infraestructura `INFRA-PLAT-05C` pendiente.
- **Entorno host:** compilación y pruebas `.NET 10` ejecutadas en contenedor oficial `mcr.microsoft.com/dotnet/sdk:10.0.402-noble` porque el host Windows local dispone de SDK `.NET 9.0.306`.
