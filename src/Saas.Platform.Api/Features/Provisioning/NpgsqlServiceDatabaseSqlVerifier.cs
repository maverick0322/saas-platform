using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Npgsql;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Implementación Npgsql TLS (<c>SslMode=VerifyFull</c> con CA autorizada) para aplicar
/// <c>REVOKE CONNECT ... FROM PUBLIC</c> como propietario y validar aislamiento de <c>pg_hba</c> y ACLs (PLAT-05B / PC-D08).
/// </summary>
internal sealed class NpgsqlServiceDatabaseSqlVerifier(
    CloudNativePgOptions options,
    ILogger<NpgsqlServiceDatabaseSqlVerifier> logger) : IServiceDatabaseSqlVerifier
{
    public async Task<ServiceDatabaseSqlVerificationResult> VerifyPreLoginPgHbaEnforcementAsync(
        Guid tenantId,
        string writeHost,
        int port,
        CancellationToken cancellationToken)
    {
        var trust = PostgreSqlTlsTrustResolver.ResolveForTenant(tenantId, writeHost, options.ServiceDatabases.TlsTrust);
        if (!trust.IsValid)
        {
            return ServiceDatabaseSqlVerificationResult.Terminal(trust.ErrorCode!, trust.ErrorSummary!);
        }

        var probes = new (string Role, string Database, SslMode SslMode)[]
        {
            (ServiceDatabaseTarget.Identity.RoleName, ServiceDatabaseTarget.Clinical.DatabaseName, SslMode.VerifyFull),
            (ServiceDatabaseTarget.Identity.RoleName, ServiceDatabaseTarget.Identity.DatabaseName, SslMode.Disable),
            (ServiceDatabaseTarget.Identity.RoleName, "app", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Identity.RoleName, "postgres", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, ServiceDatabaseTarget.Identity.DatabaseName, SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, ServiceDatabaseTarget.Clinical.DatabaseName, SslMode.Disable),
            (ServiceDatabaseTarget.Clinical.RoleName, "app", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, "postgres", SslMode.VerifyFull)
        };

        foreach (var probe in probes)
        {
            var probeResult = await ProbeDeniedConnectionAsync(
                writeHost,
                port,
                probe.Database,
                probe.Role,
                "__plat05b_nologin_probe__",
                probe.SslMode,
                probe.SslMode == SslMode.VerifyFull ? trust.CaCertificatePath : null,
                requireExplicitPgHbaReject: true,
                cancellationToken);

            if (probeResult.Outcome != ServiceDatabaseSqlVerificationOutcome.Passed)
            {
                return probeResult;
            }
        }

        return ServiceDatabaseSqlVerificationResult.Passed();
    }

    public async Task<ServiceDatabaseSqlVerificationResult> RevokePublicConnectAndVerifyOwnerSessionAsync(
        Guid tenantId,
        string writeHost,
        int port,
        ServiceDatabaseTarget target,
        ServiceDatabaseTarget otherTarget,
        string password,
        CancellationToken cancellationToken)
    {
        var trust = PostgreSqlTlsTrustResolver.ResolveForTenant(tenantId, writeHost, options.ServiceDatabases.TlsTrust);
        if (!trust.IsValid)
        {
            return ServiceDatabaseSqlVerificationResult.Terminal(trust.ErrorCode!, trust.ErrorSummary!);
        }

        var databaseIdentifier = ResolveAllowedDatabaseIdentifier(target);
        var connectionString = BuildConnectionString(
            writeHost,
            port,
            target.DatabaseName,
            target.RoleName,
            password,
            SslMode.VerifyFull,
            trust.CaCertificatePath);

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await ExecuteRevokePublicConnectAsync(connection, databaseIdentifier, cancellationToken);
            return await VerifyOwnerCatalogMetadataAsync(connection, writeHost, port, target, otherTarget, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("PostgreSQL owner session for service {ServiceKey} was cancelled.", target.ServiceKey);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                $"Tenant PostgreSQL instance was unreachable while hardening service '{target.ServiceKey}'.");
        }
        catch (PostgresException ex)
        {
            logger.LogWarning(
                "PostgreSQL owner session failed for service {ServiceKey} with SQLSTATE {SqlState}.",
                target.ServiceKey,
                ex.SqlState);

            return ex.SqlState is "28000" or "28P01" or "3D000" or "57P03"
                ? ServiceDatabaseSqlVerificationResult.Transient(
                    "PG_INFRASTRUCTURE_UNREACHABLE",
                    $"PostgreSQL owner session for '{target.ServiceKey}' is not ready yet (SQLSTATE {ex.SqlState}).")
                : ServiceDatabaseSqlVerificationResult.Terminal(
                    "PG_ACL_VERIFICATION_FAILED",
                    $"PostgreSQL rejected owner ACL hardening for service '{target.ServiceKey}' (SQLSTATE {ex.SqlState}).");
        }
        catch (AuthenticationException ex)
        {
            logger.LogError(
                "PostgreSQL TLS authentication failed for service {ServiceKey} ({ExceptionType}).",
                target.ServiceKey,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_TLS_VERIFICATION_FAILED",
                $"PostgreSQL TLS server identity or CA validation failed for service '{target.ServiceKey}'.");
        }
        catch (NpgsqlException ex) when (IsTlsAuthenticationFailure(ex))
        {
            logger.LogError(
                "PostgreSQL TLS validation failed for service {ServiceKey} ({ExceptionType}).",
                target.ServiceKey,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_TLS_VERIFICATION_FAILED",
                $"PostgreSQL TLS server identity or CA validation failed for service '{target.ServiceKey}'.");
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(
                "PostgreSQL owner connection for service {ServiceKey} timed out ({ExceptionType}).",
                target.ServiceKey,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                $"Tenant PostgreSQL instance timed out while hardening service '{target.ServiceKey}'.");
        }
        catch (SocketException ex)
        {
            logger.LogWarning(
                "PostgreSQL owner connection for service {ServiceKey} encountered socket error ({SocketErrorCode}).",
                target.ServiceKey,
                ex.SocketErrorCode);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                $"Tenant PostgreSQL instance was unreachable while hardening service '{target.ServiceKey}'.");
        }
        catch (NpgsqlException ex)
        {
            logger.LogWarning(
                "PostgreSQL owner connection for service {ServiceKey} encountered transport error ({ExceptionType}).",
                target.ServiceKey,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                $"Tenant PostgreSQL instance was unreachable while hardening service '{target.ServiceKey}'.");
        }
        catch (Exception ex)
        {
            logger.LogError(
                "PostgreSQL owner verification for service {ServiceKey} failed unexpectedly ({ExceptionType}).",
                target.ServiceKey,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_UNEXPECTED_VERIFICATION_ERROR",
                $"Unexpected error verifying PostgreSQL service '{target.ServiceKey}'.");
        }
    }

    public async Task<ServiceDatabaseSqlVerificationResult> VerifyPostLoginNegativeMatrixAsync(
        Guid tenantId,
        string writeHost,
        int port,
        IReadOnlyDictionary<string, string> servicePasswords,
        CancellationToken cancellationToken)
    {
        var trust = PostgreSqlTlsTrustResolver.ResolveForTenant(tenantId, writeHost, options.ServiceDatabases.TlsTrust);
        if (!trust.IsValid)
        {
            return ServiceDatabaseSqlVerificationResult.Terminal(trust.ErrorCode!, trust.ErrorSummary!);
        }

        var identityPassword = servicePasswords[ServiceDatabaseTarget.Identity.ServiceKey];
        var clinicalPassword = servicePasswords[ServiceDatabaseTarget.Clinical.ServiceKey];

        var matrix = new (string Role, string Password, string Database, SslMode SslMode)[]
        {
            (ServiceDatabaseTarget.Identity.RoleName, identityPassword, ServiceDatabaseTarget.Identity.DatabaseName, SslMode.Disable),
            (ServiceDatabaseTarget.Clinical.RoleName, clinicalPassword, ServiceDatabaseTarget.Clinical.DatabaseName, SslMode.Disable),
            (ServiceDatabaseTarget.Identity.RoleName, identityPassword, ServiceDatabaseTarget.Clinical.DatabaseName, SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, clinicalPassword, ServiceDatabaseTarget.Identity.DatabaseName, SslMode.VerifyFull),
            (ServiceDatabaseTarget.Identity.RoleName, identityPassword, "app", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, clinicalPassword, "app", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Identity.RoleName, identityPassword, "postgres", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, clinicalPassword, "postgres", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Identity.RoleName, identityPassword, "template1", SslMode.VerifyFull),
            (ServiceDatabaseTarget.Clinical.RoleName, clinicalPassword, "template1", SslMode.VerifyFull)
        };

        foreach (var testCase in matrix)
        {
            var probeResult = await ProbeDeniedConnectionAsync(
                writeHost,
                port,
                testCase.Database,
                testCase.Role,
                testCase.Password,
                testCase.SslMode,
                testCase.SslMode == SslMode.VerifyFull ? trust.CaCertificatePath : null,
                requireExplicitPgHbaReject: testCase.SslMode == SslMode.Disable,
                cancellationToken);

            if (probeResult.Outcome != ServiceDatabaseSqlVerificationOutcome.Passed)
            {
                return probeResult;
            }
        }

        return ServiceDatabaseSqlVerificationResult.Passed();
    }

    private async Task ExecuteRevokePublicConnectAsync(
        NpgsqlConnection connection,
        string databaseIdentifier,
        CancellationToken cancellationToken)
    {
        await using var revokeCommand = new NpgsqlCommand(
            $"REVOKE CONNECT ON DATABASE \"{databaseIdentifier}\" FROM PUBLIC;",
            connection);
        revokeCommand.CommandTimeout = options.ServiceDatabases.SqlCommandTimeoutSeconds;
        await revokeCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<ServiceDatabaseSqlVerificationResult> VerifyOwnerCatalogMetadataAsync(
        NpgsqlConnection connection,
        string writeHost,
        int port,
        ServiceDatabaseTarget target,
        ServiceDatabaseTarget otherTarget,
        CancellationToken cancellationToken)
    {
        const string verifySql = """
            SELECT current_database()::text,
                   current_user::text,
                   pg_is_in_recovery(),
                   r.rolcanlogin,
                   r.rolsuper,
                   r.rolcreatedb,
                   r.rolcreaterole,
                   r.rolreplication,
                   r.rolbypassrls,
                   pg_get_userbyid(d.datdba)::text,
                   has_database_privilege('public', @dbName, 'CONNECT'),
                   has_database_privilege(@ownerRole, @dbName, 'CONNECT'),
                   has_database_privilege(@otherRole, @dbName, 'CONNECT')
            FROM pg_database AS d
            JOIN pg_roles AS r ON r.rolname = @ownerRole
            WHERE d.datname = @dbName;
            """;

        await using var verifyCommand = new NpgsqlCommand(verifySql, connection);
        verifyCommand.CommandTimeout = options.ServiceDatabases.SqlCommandTimeoutSeconds;
        verifyCommand.Parameters.AddWithValue("dbName", target.DatabaseName);
        verifyCommand.Parameters.AddWithValue("ownerRole", target.RoleName);
        verifyCommand.Parameters.AddWithValue("otherRole", otherTarget.RoleName);

        await using var reader = await verifyCommand.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_ACL_VERIFICATION_FAILED",
                $"Could not verify PostgreSQL catalog metadata for service '{target.ServiceKey}'.");
        }

        var isCompliant = string.Equals(reader.GetString(0), target.DatabaseName, StringComparison.Ordinal)
            && string.Equals(reader.GetString(1), target.RoleName, StringComparison.Ordinal)
            && !reader.GetBoolean(2)
            && reader.GetBoolean(3)
            && !reader.GetBoolean(4)
            && !reader.GetBoolean(5)
            && !reader.GetBoolean(6)
            && !reader.GetBoolean(7)
            && !reader.GetBoolean(8)
            && string.Equals(reader.GetString(9), target.RoleName, StringComparison.Ordinal)
            && !reader.GetBoolean(10)
            && reader.GetBoolean(11)
            && !reader.GetBoolean(12);

        if (!isCompliant)
        {
            logger.LogWarning(
                "PostgreSQL ownership/ACL verification failed for service {ServiceKey} against {Host}:{Port}.",
                target.ServiceKey,
                writeHost,
                port);

            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_ACL_VERIFICATION_FAILED",
                $"PostgreSQL ownership, privileges, or CONNECT ACL invariants failed for service '{target.ServiceKey}'.");
        }

        return ServiceDatabaseSqlVerificationResult.Passed();
    }

    private async Task<ServiceDatabaseSqlVerificationResult> ProbeDeniedConnectionAsync(
        string writeHost,
        int port,
        string database,
        string username,
        string password,
        SslMode sslMode,
        string? rootCertificatePath,
        bool requireExplicitPgHbaReject,
        CancellationToken cancellationToken)
    {
        var connectionString = BuildConnectionString(
            writeHost,
            port,
            database,
            username,
            password,
            sslMode,
            rootCertificatePath);

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            logger.LogWarning(
                "Unauthorized PostgreSQL connection unexpectedly succeeded for role {Role} database {Database} SslMode {SslMode}.",
                username,
                database,
                sslMode);

            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_ISOLATION_VERIFICATION_FAILED",
                $"Unauthorized PostgreSQL connection succeeded for '{username}' on database '{database}'.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                "Tenant PostgreSQL instance was unreachable during isolation verification.");
        }
        catch (PostgresException ex)
        {
            return ClassifyNegativeProbePostgresException(ex, database, username, sslMode, requireExplicitPgHbaReject);
        }
        catch (AuthenticationException ex)
        {
            logger.LogError(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) failed TLS validation ({ExceptionType}).",
                username,
                database,
                sslMode,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_TLS_VERIFICATION_FAILED",
                "PostgreSQL TLS server validation failed during isolation verification; TLS errors are never accepted as SQL isolation.");
        }
        catch (NpgsqlException ex) when (IsTlsAuthenticationFailure(ex))
        {
            logger.LogError(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) failed TLS validation ({ExceptionType}).",
                username,
                database,
                sslMode,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_TLS_VERIFICATION_FAILED",
                "PostgreSQL TLS server validation failed during isolation verification; TLS errors are never accepted as SQL isolation.");
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) timed out ({ExceptionType}).",
                username,
                database,
                sslMode,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                "Tenant PostgreSQL instance timed out during isolation verification.");
        }
        catch (SocketException ex)
        {
            logger.LogWarning(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) encountered socket error ({SocketErrorCode}).",
                username,
                database,
                sslMode,
                ex.SocketErrorCode);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                "Tenant PostgreSQL instance was unreachable during isolation verification.");
        }
        catch (NpgsqlException ex)
        {
            logger.LogWarning(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) encountered transport error ({ExceptionType}).",
                username,
                database,
                sslMode,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                "Tenant PostgreSQL instance was unreachable during isolation verification.");
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) failed unexpectedly ({ExceptionType}).",
                username,
                database,
                sslMode,
                ex.GetType().Name);
            return ServiceDatabaseSqlVerificationResult.Terminal(
                "PG_UNEXPECTED_VERIFICATION_ERROR",
                "Unexpected error during PostgreSQL isolation verification.");
        }
    }

    private ServiceDatabaseSqlVerificationResult ClassifyNegativeProbePostgresException(
        PostgresException ex,
        string database,
        string username,
        SslMode sslMode,
        bool requireExplicitPgHbaReject)
    {
        var isPgHbaReject = string.Equals(ex.SqlState, "28000", StringComparison.Ordinal)
            && ex.MessageText.Contains("pg_hba.conf rejects connection", StringComparison.OrdinalIgnoreCase);

        if (isPgHbaReject)
        {
            return ServiceDatabaseSqlVerificationResult.Passed();
        }

        if (!requireExplicitPgHbaReject && string.Equals(ex.SqlState, "42501", StringComparison.Ordinal))
        {
            return ServiceDatabaseSqlVerificationResult.Passed();
        }

        logger.LogWarning(
            "Negative PostgreSQL probe ({Role}->{Database}, SslMode={SslMode}) did not fail with expected policy enforcement (SQLSTATE={SqlState}).",
            username,
            database,
            sslMode,
            ex.SqlState);

        return string.Equals(ex.SqlState, "57P03", StringComparison.Ordinal)
            ? ServiceDatabaseSqlVerificationResult.Transient(
                "PG_INFRASTRUCTURE_UNREACHABLE",
                "Tenant PostgreSQL instance is still starting up during isolation verification.")
            : ServiceDatabaseSqlVerificationResult.Transient(
                "CNPG_PGHBA_NOT_APPLIED",
                $"Expected pg_hba TLS/database restriction was not yet active for '{username}' on '{database}' (SQLSTATE {ex.SqlState}).");
    }

    private string BuildConnectionString(
        string writeHost,
        int port,
        string database,
        string username,
        string password,
        SslMode sslMode,
        string? rootCertificatePath)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = writeHost,
            Port = port,
            Database = database,
            Username = username,
            Password = password,
            SslMode = sslMode,
            Pooling = false,
            Timeout = options.ServiceDatabases.SqlConnectTimeoutSeconds,
            CommandTimeout = options.ServiceDatabases.SqlCommandTimeoutSeconds
        };

        if (sslMode == SslMode.VerifyFull)
        {
            if (string.IsNullOrWhiteSpace(rootCertificatePath))
            {
                throw new InvalidOperationException("RootCertificate path is required when SslMode is VerifyFull.");
            }

            builder.RootCertificate = rootCertificatePath;
        }

        return builder.ConnectionString;
    }

    private static string ResolveAllowedDatabaseIdentifier(ServiceDatabaseTarget target)
        => target.DatabaseName switch
        {
            "identity" => "identity",
            "clinical" => "clinical",
            _ => throw new InvalidOperationException($"Unsupported target database identifier '{target.DatabaseName}'.")
        };

    private static bool IsTlsAuthenticationFailure(Exception? exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is AuthenticationException or CryptographicException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (IsTlsAuthenticationFailure(inner))
                    {
                        return true;
                    }
                }

                return false;
            }

            current = current.InnerException;
        }

        return false;
    }
}
