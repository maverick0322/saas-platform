using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Constructor determinístico del recurso <c>postgresql.cnpg.io/v1 Cluster</c> para un tenant (PLAT-05A).
/// No incluye credenciales, roles SQL ni bases por servicio (diferidos a PLAT-05B).
/// </summary>
internal static class CloudNativePgClusterSpec
{
    public const string CrdGroup = "postgresql.cnpg.io";
    public const string CrdVersion = "v1";
    public const string CrdPlural = "clusters";
    public const string CrdKind = "Cluster";
    public const string ApiVersion = $"{CrdGroup}/{CrdVersion}";

    public const string ManagedByLabelKey = "app.kubernetes.io/managed-by";
    public const string ManagedByLabelValue = "saas-platform";
    public const string ComponentLabelKey = "app.kubernetes.io/component";
    public const string ComponentLabelValue = "tenant-postgres";
    public const string TenantIdLabelKey = "vital.saas/tenant-id";
    public const string OperationIdLabelKey = "vital.saas/provisioning-operation-id";

    public static readonly IReadOnlyList<string> RequiredServicePgHbaRules =
    [
        "hostssl identity identity_owner all scram-sha-256",
        "hostssl clinical clinical_owner all scram-sha-256",
        "host all identity_owner,clinical_owner all reject"
    ];

    public static string BuildClusterName(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        // 3 + 32 = 35 chars, cumpliendo el límite <= 50 chars del webhook de CloudNativePG v1.30.2.
        return $"pg-{tenantId:N}";
    }

    public static bool TryBuildTechnicalReference(
        string? @namespace,
        string? clusterName,
        string? uid,
        out string technicalReference) =>
        InfrastructureResourceReference.TryBuild(@namespace, clusterName, uid, out technicalReference);

    public static bool TryParseTechnicalReference(
        string? technicalReference,
        out string @namespace,
        out string clusterName,
        out string uid) =>
        InfrastructureResourceReference.TryParse(technicalReference, out @namespace, out clusterName, out uid);

    public static IReadOnlyList<string> ResolveServicePgHbaRules(CloudNativePgServiceDatabasesOptions options)
    {
        if (options.PreparationProviders.Count == 0)
        {
            return RequiredServicePgHbaRules;
        }

        var targets = ServiceDatabaseTarget.ResolveTargets(options);
        var roles = string.Join(',', targets.Select(target => target.RoleName));
        return [.. targets.Select(target => $"hostssl {target.DatabaseName} {target.RoleName} all scram-sha-256"),
            $"host all {roles} all reject"];
    }

    public static IReadOnlyDictionary<string, object?> BuildClusterManifest(
        ProvisioningStageContext context,
        CloudNativePgOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        var clusterName = BuildClusterName(context.TenantId);
        var spec = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["instances"] = options.Instances,
            ["imageName"] = options.ImageName,
            ["certificates"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["serverCASecret"] = options.ServerCaSecretName
            },
            ["storage"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["storageClass"] = options.StorageClass,
                ["size"] = options.StorageSize
            },
            ["resources"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["requests"] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cpu"] = options.CpuRequest,
                    ["memory"] = options.MemoryRequest
                },
                ["limits"] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cpu"] = options.CpuLimit,
                    ["memory"] = options.MemoryLimit
                }
            }
        };

        if (options.ServiceDatabases.Enabled)
        {
            spec["postgresql"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["pg_hba"] = ResolveServicePgHbaRules(options.ServiceDatabases)
            };
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["apiVersion"] = ApiVersion,
            ["kind"] = CrdKind,
            ["metadata"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = clusterName,
                ["namespace"] = options.Namespace,
                ["labels"] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ManagedByLabelKey] = ManagedByLabelValue,
                    [ComponentLabelKey] = ComponentLabelValue,
                    [TenantIdLabelKey] = context.TenantId.ToString("D"),
                    [OperationIdLabelKey] = context.OperationId.ToString("D")
                }
            },
            ["spec"] = spec
        };
    }
}
