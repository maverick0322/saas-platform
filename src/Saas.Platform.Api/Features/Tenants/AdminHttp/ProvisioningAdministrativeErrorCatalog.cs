using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Tenants.AdminHttp;

/// <summary>
/// Mensajes administrativos controlados para exposición HTTP en <c>lastErrorSummary</c>.
/// Nunca copia diagnósticos internos crudos ni mensajes arbitrarios persistidos por el trabajador.
/// </summary>
internal static class ProvisioningAdministrativeErrorCatalog
{
    public static string? ResolveControlledSummary(
        string? lastErrorCode,
        ProvisioningOperationStatus status,
        bool manualInterventionRequired)
    {
        if (string.IsNullOrWhiteSpace(lastErrorCode))
        {
            return null;
        }

        return lastErrorCode switch
        {
            "IDENTITY_PROVISIONING_CONFLICT" =>
                "Identity reported a payload conflict for the provisioning request and requires administrative review.",
            "INITIAL_ADMIN_ALREADY_EXISTS" or "DUPLICATE_STAFF_EMAIL" =>
                "Identity reported an existing clinic administrator conflict and requires administrative review.",
            "EMAIL_DELIVERY_FAILED" =>
                "Identity could not deliver the initial administrator credentials and will require retry or verification.",
            "IDENTITY_TIMEOUT" or "IDENTITY_TIMEOUT_UNCERTAIN" or "IDENTITY_CALL_CANCELLED_UNCERTAIN"
                or "IDENTITY_INTERNAL_UNCERTAIN" or "IDENTITY_UNKNOWN_UNCERTAIN"
                or "IDENTITY_DISCONNECT_UNCERTAIN" or "IDENTITY_TRANSPORT_UNCERTAIN" =>
                "Identity provisioning timed out or ended with an indeterminate outcome and requires verification.",
            "IDENTITY_UNAVAILABLE" or "IDENTITY_ABORTED" or "IDENTITY_RESOURCE_EXHAUSTED" =>
                "Identity is temporarily unavailable to complete initial administrator provisioning.",
            "IDENTITY_INVALID_ARGUMENT" or "IDENTITY_UNAUTHENTICATED" or "IDENTITY_PERMISSION_DENIED"
                or "IDENTITY_PRECONDITION_FAILED" or "IDENTITY_INCOMPATIBLE_RESPONSE"
                or "IDENTITY_TLS_VALIDATION_FAILED" or "IDENTITY_CLIENT_CONFIGURATION_ERROR"
                or "IDENTITY_GRPC_REJECTED" or "IDENTITY_UNEXPECTED_ERROR" =>
                "Identity initial administrator provisioning stopped due to a validation, security, or contract error and requires administrative review.",
            "INFRASTRUCTURE_UNAVAILABLE" or "CNPG_WAIT" or "CNPG_API_UNAVAILABLE" =>
                "Dedicated tenant database infrastructure is not ready yet.",
            "CNPG_API_TIMEOUT_UNCERTAIN" or "CNPG_CREATE_TIMEOUT_UNCERTAIN" or "CNPG_CLUSTER_DISAPPEARED" =>
                "Dedicated database provisioning timed out and requires state verification before retrying.",
            "CNPG_PGHBA_NOT_APPLIED" or "CNPG_ROLE_WAIT" or "CNPG_DATABASE_WAIT"
                or "CNPG_DISTRIBUTION_CONCURRENCY_EXHAUSTED" or "PG_INFRASTRUCTURE_UNREACHABLE" =>
                "Service database preparation is waiting for PostgreSQL isolation or reconciliation rules to take effect.",
            "CNPG_RBAC_FORBIDDEN" or "CNPG_INVALID_MANIFEST" or "CNPG_CLUSTER_MISSING"
                or "CNPG_CLUSTER_OWNERSHIP_CONFLICT" or "CNPG_CLUSTER_IDENTITY_MISMATCH"
                or "CNPG_CLUSTER_DELETING" or "CNPG_CLUSTER_SPEC_MISMATCH"
                or "CNPG_CLUSTER_UNRECOVERABLE" or "CNPG_INVALID_CLUSTER_PAYLOAD" or "CNPG_API_REJECTED"
                or "CNPG_PGHBA_NOT_CONFIGURED" or "CNPG_ROLE_CONFLICT" or "CNPG_DATABASE_CONFLICT"
                or "CNPG_AUTH_SECRET_CONFLICT" or "CNPG_DISTRIBUTION_SECRET_MISSING"
                or "CNPG_DISTRIBUTION_SECRET_CONFLICT"
                or "PG_ACL_VERIFICATION_FAILED" or "PG_ISOLATION_VERIFICATION_FAILED"
                or "PG_TLS_CONFIGURATION_INVALID" or "PG_TLS_VERIFICATION_FAILED"
                or "PG_UNEXPECTED_VERIFICATION_ERROR" =>
                "Dedicated database provisioning stopped due to a Kubernetes, TLS, or PostgreSQL validation error and requires administrative review.",
            "CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN" or "CLINICAL_KEY_K8S_TIMEOUT_UNCERTAIN"
                or "CLINICAL_TIMEOUT_UNCERTAIN" or "CLINICAL_CALL_CANCELLED_UNCERTAIN"
                or "CLINICAL_INTERNAL_UNCERTAIN" or "CLINICAL_UNKNOWN_UNCERTAIN"
                or "CLINICAL_DISCONNECT_UNCERTAIN" or "CLINICAL_TRANSPORT_UNCERTAIN" =>
                "Clinical preparation timed out or ended with an indeterminate outcome and requires state verification on retry.",
            "CLINICAL_KEY_K8S_UNAVAILABLE" or "CLINICAL_KEY_CONCURRENCY_EXHAUSTED"
                or "CLINICAL_UNAVAILABLE" or "CLINICAL_ABORTED" or "CLINICAL_RESOURCE_EXHAUSTED" =>
                "Clinical preparation is temporarily unavailable and is scheduled for retry.",
            "CLINICAL_KEY_RECOVERY_REQUIRED" =>
                "Durable Clinical encryption key fingerprint exists, but the key is missing from Kubernetes and requires original key recovery.",
            "CLINICAL_KEY_BACKUP_REQUIRED" =>
                "Accredited Clinical encryption key backup evidence is required before Clinical preparation can invoke the Clinical service and requires administrative verification.",
            "CLINICAL_KEY_RECONCILIATION_REQUIRED" =>
                "Clinical encryption key state between Platform and Kubernetes requires manual reconciliation.",
            "CLINICAL_KEY_FINGERPRINT_MISMATCH" or "CLINICAL_KEY_SECRET_MISSING"
                or "CLINICAL_KEY_SECRET_CONFLICT" or "CLINICAL_KEY_EVIDENCE_CORRUPT"
                or "CLINICAL_KEY_EVIDENCE_WRITER_MISSING" or "CLINICAL_KEY_DISTRIBUTION_FAILED"
                or "CLINICAL_MISSING_INFRASTRUCTURE_REF" or "CLINICAL_INVALID_ARGUMENT"
                or "CLINICAL_UNAUTHENTICATED" or "CLINICAL_PERMISSION_DENIED"
                or "CLINICAL_FAILED_PRECONDITION" or "CLINICAL_ALREADY_EXISTS"
                or "CLINICAL_INCOMPATIBLE_RESPONSE" or "CLINICAL_TLS_VALIDATION_FAILED"
                or "CLINICAL_CLIENT_CONFIGURATION_ERROR" or "CLINICAL_GRPC_REJECTED"
                or "CLINICAL_UNEXPECTED_ERROR" =>
                "Clinical service preparation stopped due to a cryptographic, security, or contract validation error and requires administrative review.",
            "INVALID_TECHNICAL_REFERENCE" =>
                "A provisioning stage returned an invalid technical reference and requires administrative verification.",
            "ADAPTER_NOT_CONFIGURED" =>
                "Initial provisioning progressed as far as currently configured adapters and is waiting for subsequent provisioning stages.",
            "REAL_ACTIVATION_NOT_ENABLED" =>
                "All configured provisioning stages succeeded; effective clinic activation remains deferred pending PLAT-05D.",
            "SERVICE_DATABASES_ERROR" =>
                "Required per-service database preparation failed and needs controlled recovery.",
            "CLINICAL_PREPARATION_ERROR" =>
                "Clinical schema preparation could not be confirmed for the tenant.",
            "LEASE_EXPIRED_VERIFICATION_REQUIRED" =>
                "A previous provisioning attempt timed out; stage state must be verified before continuing.",
            _ when manualInterventionRequired || status == ProvisioningOperationStatus.FailedTerminal =>
                "Initial provisioning stopped with a terminal error and requires administrative review.",
            _ =>
                "Initial provisioning encountered a recoverable error and is pending controlled retry."
        };
    }
}
