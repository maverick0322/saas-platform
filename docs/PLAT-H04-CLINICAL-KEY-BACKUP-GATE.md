# PLAT-H04 — Barrera obligatoria de respaldo criptográfico previo a Clinical

- **Dictamen:** `PLAT_H04_IMPLEMENTATION_PASS_WITH_CONDITIONS` *(implementación y validación completa en `saas-platform` con PostgreSQL 17 real, `271/271` pruebas aprobadas en `.NET 10` y `docker build` + `/health/live` + `/health/ready` verificados; este dictamen **no** acredita todavía la existencia de respaldos operativos reales en infraestructura ni autoriza la integración viva)*
- **Repositorio:** `maverick0322/saas-platform`
- **Rama de trabajo:** `feature/plat-h04-clinical-key-backup-gate`
- **Commit base (`origin/develop`):** `82ad29e0ca288d4186b074aee562b26a29f438e9` *(PR #24, CI `46320211502`, SUCCESS, `266/266` pruebas)*
- **Blob SHA de [`platform_clinical.proto`](contracts/proto/platform_clinical/v1/platform_clinical.proto):** `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202` *(sin modificar)*
- **Migraciones EF Core:** sin nueva migración ni alteración de migraciones existentes.
- **Estado de configuración por defecto:** `ProvisioningWorker:Enabled = false`, `Mode = Unconfigured`, `RealActivationEnabled = false`, `MaxAutomaticRetries = 3`, `ClinicalPreparation:BackupEvidenceDirectory = ""`.

---

## 1. Flujo de la barrera obligatoria

En [`ClinicalPreparationStageHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalPreparationStageHandler.cs), la ejecución real de `ClinicalPreparation` sigue estrictamente esta secuencia:

1. [`ClinicalEncryptionKeyProvisioner.EnsureKeyProvisionedAsync`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalEncryptionKeyProvisioner.cs) genera (si aún no existe) la clave AES-256-GCM, persiste `ClinicalEncryptionKeyVersion` y `ClinicalEncryptionKeyFingerprint` en PostgreSQL bajo *lease + fencing*, escribe la entrada `{tenantId:D}.v{keyVersion}.key` en el Secret `Opaque` de Kubernetes y acredita estado `Ready` (o reutiliza la clave existente validando en tiempo constante). Si la clave desapareció existiendo huella durable, detiene de forma cerrada (`CLINICAL_KEY_RECOVERY_REQUIRED`) sin regenerarla ni invocar a Clinical.
2. Inmediatamente después de acreditar `Ready` y antes de construir o enviar `EnsureClinicalTenantReadyRequest`, verifica cancelación y valida el comprobante administrativo mediante [`ClinicalKeyBackupEvidenceValidator.Validate`](../src/Saas.Platform.Api/Features/Provisioning/ClinicalKeyBackupEvidenceValidator.cs). No existe ninguna bandera de configuración que permita omitir esta barrera.
3. Si el comprobante falta o es inválido:
   - Se registra advertencia estructurada con `TenantId`, `OperationId`, `KeyVersion` y `ReasonCode` (sin contenido del comprobante ni claves).
   - [`ProvisioningOperationProcessor`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningOperationProcessor.cs) estaciona la operación en PostgreSQL bajo *fencing*: `status = 'FAILED_RETRYABLE'`, `last_error_code = 'CLINICAL_KEY_BACKUP_REQUIRED'`, `manual_intervention_required = TRUE`, `next_attempt_at_utc = NULL`, liberando el *lease* (`lease_owner = NULL`, `lease_until_utc = NULL`).
   - Se conservan `InfrastructureInstance` y `ServiceDatabases` en `CONFIRMED`, `ClinicalPreparation` sin confirmar, `AttemptCount`, `LeaseVersion`, `InfrastructureResourceRef`, la clave AES en Kubernetes y la versión/huella durables.
   - No hay reintentos automáticos hasta que exista evidencia administrativa y reanudación explícita.
4. Mediante `--mode=resume-operation --operation-id=<uuid>` ([`ResumeProvisioningOperationHandler.cs`](../src/Saas.Platform.Api/Features/Provisioning/ResumeProvisioningOperationHandler.cs) y [`ProvisioningLeaseStore.cs`](../src/Saas.Platform.Api/Features/Provisioning/ProvisioningLeaseStore.cs)), la operación estacionada en `CLINICAL_KEY_BACKUP_REQUIRED` solo puede re-encolarse cuando:
   - `Tenant` está en `PENDIENTE_ADMIN`, operación en `FAILED_RETRYABLE`, `manual_intervention_required = TRUE`, sin *lease* activo, `AttemptCount < MaxTotalAttempts`.
   - `InfrastructureInstance` y `ServiceDatabases` están `CONFIRMED` y `ClinicalPreparation` es la siguiente etapa pendiente con adaptador real habilitado.
   - Existen `ClinicalEncryptionKeyVersion` y `ClinicalEncryptionKeyFingerprint` durables válidas y el comprobante administrativo pasa validación íntegra (no requiere `RealActivationEnabled = true`, dado que preparación y activación son garantías distintas).
   - Si la validación falla, no consume intentos ni modifica el contador.
5. Cuando el Worker ordinario adquiere el nuevo *lease*, re-ejecuta únicamente `ClinicalPreparation` (sin repetir etapas ya `CONFIRMED`): reutiliza la clave AES original mediante `EnsureKeyProvisionedAsync`, contrasta versión/huella, **vuelve a leer y validar** el comprobante administrativo desde disco antes del RPC y solo invoca `EnsureClinicalTenantReadyAsync` si ambas verificaciones son válidas. Si el archivo fue eliminado o alterado tras `--mode=resume-operation`, vuelve a estacionar de forma segura en `CLINICAL_KEY_BACKUP_REQUIRED`.

---

## 2. Especificación definitiva candidata del comprobante administrativo

- **Fuente propuesta en Kubernetes:** ConfigMap `clinical-key-backup-evidence-lab` (namespace candidato `saas-platform-lab`), gestionado exclusivamente por infraestructura y montado en **solo lectura** **sin `subPath`**.
- **Variable de configuración en Platform:** `ClinicalPreparation:BackupEvidenceDirectory` (`ClinicalPreparation__BackupEvidenceDirectory`).
- **Nombre del archivo por clave/versión:** `{tenantId:D}.v{keyVersion}.backup.json` *(ejemplo para v1: `{tenantId:D}.v1.backup.json`)*.
- **Límite de tamaño:** mayor que `0` bytes y máximo `8192` bytes.
- **Formato JSON estricto (`schemaVersion = 1`):** sin comentarios, sin comas finales, sin propiedades duplicadas ni propiedades adicionales no autorizadas.

| Campo | Tipo JSON | Regla obligatoria de validación |
|---|---|---|
| `schemaVersion` | Número entero | Exactamente `1`. |
| `tenantId` | Cadena | UUID canónico formato `"D"` no vacío igual al `TenantId` de la operación. |
| `operationId` | Cadena | UUID canónico formato `"D"` no vacío igual al `OperationId` vigente. |
| `keyVersion` | Número entero `uint32` | Exactamente igual a `ClinicalEncryptionKeyVersion` durable (`>= 1`). |
| `keyFingerprint` | Cadena hexadecimal (`64` chars) | Exactamente `32` bytes SHA-256 comparados en tiempo constante (`CryptographicOperations.FixedTimeEquals`) contra la huella canónica durable. |
| `backupId` | Cadena | Identificador administrativo no vacío (`1..128` chars), sanitizable, sin secretos ni caracteres de control. |
| `encryptedArtifactSha256` | Cadena hexadecimal (`64` chars) | `32` bytes válidos en hexadecimal correspondientes al SHA-256 del artefacto OpenPGP cifrado. |
| `restorationVerifiedAtUtc` | Cadena ISO-8601 UTC | Fecha/hora válida con sufijo UTC explícito (`Z` o `+00:00`/`-00:00`) y año `>= 2020`. |

```json
{
  "schemaVersion": 1,
  "tenantId": "10000000-0000-7000-8000-000000000001",
  "operationId": "20000000-0000-7000-8000-000000000002",
  "keyVersion": 1,
  "keyFingerprint": "ae5c31a063aeeea57c537cced8ff3479387b4ec4b3d5817de98eb824302801ca",
  "backupId": "lab-aes-bkp-20261129-001",
  "encryptedArtifactSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "restorationVerifiedAtUtc": "2026-11-29T18:00:00Z"
}
```

**Límites estrictos:** nunca incluir claves AES, contraseñas OpenPGP, cadenas de conexión ni rutas del respaldo dentro del JSON. La evidencia acredita confianza administrativa proporcionada por infraestructura, no una verificación autónoma de persistencia remota ejecutada por Platform.

---

## 3. Riesgo residual aceptado exclusivamente para laboratorio

- **Ventana no eliminada:** la alternativa B reduce el riesgo operativo al impedir el uso de la clave en Clinical antes de su respaldo acreditado, pero **no elimina la ventana temporal** entre el instante en que Platform persiste `(ClinicalEncryptionKeyVersion, ClinicalEncryptionKeyFingerprint)` y escribe la clave en el Secret de Kubernetes, y el instante en que infraestructura respalda el artefacto OpenPGP y emite el comprobante.
- **Comportamiento obligatorio si la clave se pierde durante esa ventana:**
  - Bloquear inmediatamente el aprovisionamiento (`CLINICAL_KEY_RECOVERY_REQUIRED`, `FAILED_TERMINAL`).
  - **No** generar una clave alternativa ni sobrescribir entradas existentes.
  - **No** eliminar la huella durable de PostgreSQL.
  - **No** invocar `ClinicalProvisioningService.EnsureClinicalTenantReady`.
- **Alcance de aceptación:** no se afirma recuperación automática completa. La aceptación de este riesgo residual queda limitada al laboratorio académico y sujeta a ratificación del responsable del proyecto antes de cualquier integración viva o uso productivo.

---

## 4. Handoff breve para infraestructura (`saas-infra`)

1. **ConfigMap y montaje en solo lectura:**
   - Crear el ConfigMap `clinical-key-backup-evidence-lab` en el namespace candidato `saas-platform-lab` (permisos de creación/actualización exclusivos del flujo operativo de infraestructura; **sin** permisos `create`/`update`/`patch` para el `ServiceAccount` del Worker de Platform).
   - Montarlo en el contenedor de Platform (`Worker` y job/CLI `--mode=resume-operation`) como volumen **`readOnly: true`**, **sin `subPath`**, por ejemplo en `/etc/saas/clinical-backup-evidence`.
2. **Configuración efectiva en Platform:**
   - `ClinicalPreparation__BackupEvidenceDirectory=/etc/saas/clinical-backup-evidence` (misma ruta en Worker y en `--mode=resume-operation`).
   - El Worker y el CLI **no** deben montar claves privadas de la PKI ni ejecutar `gpg` dentro del pod de Platform.
3. **Valores seguros iniciales:**
   - Mantener `ProvisioningWorker__Enabled=false`, `ProvisioningWorker__Mode=Unconfigured` (o explícitamente detenido), `ProvisioningWorker__RealActivationEnabled=false` y `ProvisioningWorker__MaxAutomaticRetries=3` (`6` intentos totales únicamente mediante configuración externa en el futuro despliegue de laboratorio).
4. **Conciliación previa al despliegue:**
   - Confirmar antes de fijar manifiestos de laboratorio que los `8` nombres de campo JSON y el nombre `{tenantId:D}.v1.backup.json` coinciden exactamente con el script de respaldo/restauración de infraestructura.

---

## 5. Evidencias de validación y frontera real vs simulado

- **Build Release (`.NET 10 SDK`, `mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):** `Build succeeded. 0 Warning(s), 0 Error(s)`.
- **Suite completa (`dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal`):** **`Passed! - Failed: 0, Passed: 271, Skipped: 0, Total: 271`** (`266` base + `5` pruebas integrales nuevas en [`PlatH04ClinicalKeyBackupGateTests.cs`](../tests/Saas.Platform.Tests/PlatH04ClinicalKeyBackupGateTests.cs), incluyendo `14` escenarios de validación en el validador estricto y pruebas con PostgreSQL 17 real).
- **Docker build y salud efímera en modo `Api` (`ProvisioningWorker__Enabled=false`, `RealActivationEnabled=false`):**
  - `docker build -t saas-platform:plat-h04-check .`: exitoso.
  - `GET /health/live`: HTTP `200` (`{"status":"Healthy","service":"saas-platform","probe":"live","scope":"process-only"}`).
  - `GET /health/ready`: HTTP `200` (`{"status":"Healthy","service":"saas-platform","probe":"ready","scope":"process-only"}`).
  - Contenedor e imagen temporal eliminados tras verificar.
- **Integridad de contrato y esquema:**
  - `git hash-object docs/contracts/proto/platform_clinical/v1/platform_clinical.proto` = `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`.
  - Cero migraciones EF Core creadas o modificadas.
- **Distinción real vs simulado:**
  - **Ejecutado con componentes reales:** PostgreSQL 17 real (Testcontainers: estacionamiento `CLINICAL_KEY_BACKUP_REQUIRED`, fencing de *lease*, conservación de contadores, huella/versión durables, `--mode=resume-operation`, eliminación de evidencia posterior y fallo cerrado de recuperación), lector de archivos/JSON real y SHA-256 en tiempo constante.
  - **Ejecutado con dobles y evidencia sintética (no integración viva):** clientes Kubernetes (`InMemoryClinicalKeySecretClient`), gRPC (`ScriptedClinicalGrpcClient` / `ScriptedIdentityGrpcClient`) y comprobantes JSON sintéticos en directorio temporal. No se ejecutaron respaldos OpenPGP reales ni servicios vivos de `saas-clinical`, `saas-identity` o `CloudNativePG`.
