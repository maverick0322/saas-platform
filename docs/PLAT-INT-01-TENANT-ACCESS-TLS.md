# PLAT-INT-01 — TLS obligatorio y autenticación segregada de consumidores internos

- **Dictamen:** `PLAT_INT_01_IMPLEMENTATION_PASS_WITH_CONDITIONS`
- **Rama:** `feature/plat-int-01-tenant-access-tls`
- **Base (`origin/develop`):** `c325af82f29233bd96c816e2e85da0e72c71b0ca` (CI `46343483805` `SUCCESS`)
- **Contratos Protobuf:**
  - `docs/contracts/proto/platform_clinical/v1/platform_clinical.proto`: sin cambios (`git hash-object`: `f6f9c4b5acc71dc15a6a60d089a5dd401b9e9202`)
  - `docs/contracts/proto/platform_identity/v1/platform_identity.proto`: sin cambios respecto de `develop`
- **Migraciones EF Core:** sin nuevas migraciones ni modificaciones (`HasPendingModelChanges() == false`)

---

## 1. Cambios implementados

### 1.1 TLS obligatorio en Kestrel (`InternalGrpc`)

- [InternalGrpcOptions.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/InternalGrpcOptions.cs) exige `ServerCertificatePath` y `ServerPrivateKeyPath` (PEM externos) cuando `InternalGrpc:Enabled=true`.
- [InternalGrpcServerCertificateLoader.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/InternalGrpcServerCertificateLoader.cs) valida al arranque:
  - existencia y legibilidad de ambos archivos;
  - carga conjunta PEM de certificado + clave privada coincidente;
  - ventana de vigencia (`NotBefore <= utcNow <= NotAfter`);
  - certificado end-entity (`BasicConstraints.CertificateAuthority == false`), uso de clave compatible, EKU `Server Authentication` (`1.3.6.1.5.5.7.3.1`) y presencia de SAN (DNS o IP).
- [PlatformHostFactory.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/PlatformHostFactory.cs) configura Kestrel en `InternalGrpc:Port` (por defecto `8092`) exclusivamente con `HttpProtocols.Http2` + `listen.UseHttps(serverCertificate)`, sin fallback `h2c` y liberando el certificado ante fallos o detención (`ApplicationStopped`).
- Cuando `InternalGrpc:Enabled=false` (valor por defecto), no exige archivos TLS ni credenciales consumidoras.

### 1.2 Autenticación segregada por consumidor y separación direccional

- [InternalGrpcOptions.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/InternalGrpcOptions.cs) sustituye `InternalGrpc:InternalServiceKey` por la colección explícita `InternalGrpc:Consumers` con consumidores permitidos `Identity` y `Clinical`.
- [InternalGrpcCredentialFormat.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/InternalGrpcCredentialFormat.cs) exige el formato canónico de `32` bytes criptográficamente aleatorios codificados en base64url sin relleno (`43` caracteres ASCII compatibles con metadata gRPC y con la validación `UTF-8 >= 16 bytes` de Identity/Clinical), sin normalización silenciosa y rechazando valores vacíos o patrón trivial.
- [InternalGrpcConsumerAuthenticator.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/InternalGrpcConsumerAuthenticator.cs) compara mediante huellas SHA-256 y `CryptographicOperations.FixedTimeEquals` recorriendo siempre todos los consumidores sin retorno anticipado, determinando el consumidor por la credencial reconocida (encabezado único `x-internal-service-key`).
- [TenantAccessGrpcService.cs](file:///c:/Users/meler/saas-vital/saas-platform/src/Saas.Platform.Api/Features/Tenants/GetTenantAccessState/TenantAccessGrpcService.cs) autentica antes de validar la consulta o consultar PostgreSQL (`StatusCode.Unauthenticated`), conservando sin cambios la lógica de negocio de `PLAT-07` y los canales salientes de aprovisionamiento (`ClinicalPreparation` / `IdentityPreparation`).

---

## 2. Inventario de transición de configuración

| Configuración anterior | Configuración nueva (`PLAT-INT-01`) | Estado |
| --- | --- | --- |
| `InternalGrpc:Enabled` (`false`) | `InternalGrpc:Enabled` (`false`) | Conservado (seguro por defecto) |
| `InternalGrpc:Port` (`8092`) | `InternalGrpc:Port` (`8092`) | Conservado (ahora siempre HTTPS/HTTP2) |
| *(no existía — `h2c`)* | `InternalGrpc:ServerCertificatePath` | Obligatorio si `Enabled=true` |
| *(no existía — `h2c`)* | `InternalGrpc:ServerPrivateKeyPath` | Obligatorio si `Enabled=true` |
| `InternalGrpc:InternalServiceKey` | `InternalGrpc:Consumers:Identity:ServiceKey` / `InternalGrpc:Consumers:Clinical:ServiceKey` | **Retirado**; presencia de `InternalServiceKey` falla el arranque |

### Separación direccional de credenciales (4 relaciones independientes)

1. `Identity -> Platform` (`TenantAccessService`): `InternalGrpc:Consumers:Identity:ServiceKey` ↔ `Platform:InternalServiceKey` (Identity).
2. `Clinical -> Platform` (`TenantAccessService`): `InternalGrpc:Consumers:Clinical:ServiceKey` ↔ credencial del cliente Clinical.
3. `Platform -> Identity` (`IdentityProvisioningService`): `IdentityPreparation:InternalServiceKey` (sin cambios).
4. `Platform -> Clinical` (`ClinicalProvisioningService`): `ClinicalPreparation:InternalServiceKey` (sin cambios).

---

## 3. Documentación por componente y handoffs

### A. Servidor Platform (`saas-platform`)

- `InternalGrpc__Enabled=true`, `InternalGrpc__Port=8092`
- `InternalGrpc__ServerCertificatePath=<ruta PEM tls.crt>`
- `InternalGrpc__ServerPrivateKeyPath=<ruta PEM tls.key>`
- `InternalGrpc__Consumers__Identity__ServiceKey=<43 chars base64url de 32 bytes aleatorios>`
- `InternalGrpc__Consumers__Clinical__ServiceKey=<43 chars base64url distinto de 32 bytes aleatorios>`

### B. Cliente Identity (`saas-identity` — opciones verificadas en repositorio hermano)

- `Platform__Mode=Grpc`
- `Platform__GrpcAddress=https://<host-platform>:8092`
- `Platform__ServerCaCertificatePath=<ruta PEM CA pública>`
- `Platform__InternalServiceKey=<credencial exclusiva de Identity>`
- `Platform__TimeoutSeconds=3`
- **Handoff para Identity:** [`GrpcTlsChannelFactory.cs`](file:///c:/Users/meler/saas-vital/saas-identity/src/Saas.Identity.Infrastructure/Platform/GrpcTlsChannelFactory.cs) ya soporta `https://` y CA personalizada. Debe usar `https://<host-platform>:8092`, montar la CA pública, inyectar su credencial exclusiva (nunca compartida con Clinical) y aplicar la semántica vigente de `may_authenticate` (`ACTIVA` + vigencia `VALID` GMT-6).

### C. Cliente Clinical (`saas-clinical` — pendiente de implementación en Clinical)

- Inspeccionado `saas-clinical`: actualmente solo existe el servidor gRPC entrante de preparación (`Clinical.Api/Grpc`) y la referencia de diseño `TenantAccessService.GetTenantAccessState`, sin cliente consumidor implementado todavía.
- **Handoff para Clinical:** implementar el cliente gRPC TLS hacia `https://<host-platform>:8092` validando CA pública, SAN/hostname, EKU `Server Authentication` (`1.3.6.1.5.5.7.3.1`), sin fallback `h2c`, enviando su credencial exclusiva en `x-internal-service-key` y evaluando `may_authenticate` en fallo cerrado. Los nombres definitivos de variables del cliente en `saas-clinical` permanecen **pendientes** de definición en dicho repositorio.

### D. Requisitos para Infraestructura (`saas-infra`)

- Emitir y montar externamente (fuera de Git e imágenes Docker) en `saas-platform`: certificado de servidor (`tls.crt`) y clave privada (`tls.key`) en PEM con EKU `Server Authentication` (`1.3.6.1.5.5.7.3.1`), vigencia activa y SAN DNS coincidente con el nombre del Service interno de Kubernetes usado por Identity y Clinical.
- Montar la CA pública (`ca.crt`) en solo lectura para los clientes Identity y Clinical.
- Generar desde `32` bytes aleatorios (base64url de `43` caracteres sin `=`) dos Secrets independientes para `InternalGrpc__Consumers__Identity__ServiceKey` y `InternalGrpc__Consumers__Clinical__ServiceKey`, separados de `IdentityPreparation` y `ClinicalPreparation`.

---

## 4. Validaciones de la implementación original y condiciones de integración

- **Build Release (.NET 10 SDK `mcr.microsoft.com/dotnet/sdk:10.0.402-noble`):** `0 Warning(s), 0 Error(s)`.
- **Suite completa (`dotnet test Saas.Platform.sln --configuration Release --no-build --verbosity minimal -- xUnit.ParallelizeTestCollections=false`):** **`Passed! - Failed: 0, Passed: 293, Skipped: 0, Total: 293, Duration: 1 m 47 s`** (incluye [PlatInt01TenantAccessTlsTests.cs](file:///c:/Users/meler/saas-vital/saas-platform/tests/Saas.Platform.Tests/PlatInt01TenantAccessTlsTests.cs) sobre Kestrel HTTPS/HTTP2 real y PostgreSQL 17).
- **Condiciones de integración pendientes (`PASS_WITH_CONDITIONS`):**
  1. Emisión y montaje de certificados/Secrets en Infraestructura.
  2. Prueba coordinada en vivo con `saas-identity` sobre TLS con credencial exclusiva y semántica `may_authenticate` de `PLAT-07`.
  3. Implementación y prueba coordinada del cliente consumidor en `saas-clinical`.
  4. Conciliación en integración del endpoint HTTPS, SAN y CA del canal saliente `Platform -> Identity` (`IdentityPreparation`). La acreditación de TLS de PLAT-INT-01 se limita al listener de `TenantAccessService` en Platform.

## 5. Precisión de la prueba TLS (PLAT-INT-01-FIX)

- El certificado sintético tiene SAN DNS `localhost`. La prueba completa la llamada gRPC por HTTPS con ese nombre y usa la misma CA para consultar el mismo listener mediante `127.0.0.1`, dirección ausente del SAN. La excepción de autenticación TLS permite distinguir este rechazo de un fallo de DNS o de conexión TCP.
- Se conservan las comprobaciones independientes de CA no confiable y rechazo de h2c. La interoperabilidad en vivo con Identity y Clinical sigue pendiente, al igual que la implementación del cliente en Clinical.
- El [contrato Platform–Identity](contracts/INTEGRACION_PLATFORM_IDENTITY_v1.md) recoge el estado de los canales y sus requisitos de transporte.

## Consumidores de PLAT-INT-02

La lista actual acepta Identity, Clinical, Billing, Agenda, Documents y Prescription. Configure una clave base64url independiente por consumidor en `InternalGrpc__Consumers__<consumidor>__ServiceKey`. Cada consumidor mantiene su conexión HTTPS al puerto 8092. El contrato `vital.platform_identity.v1` conserva el campo opcional `uses_billing` con tag 8 y la decisión de vigencia mediante `may_authenticate`.
