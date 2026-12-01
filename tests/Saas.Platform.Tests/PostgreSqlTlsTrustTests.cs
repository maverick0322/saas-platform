using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class PostgreSqlTlsTrustTests
{
    [Fact]
    public void ClusterManifest_IncludesOnlyCommonServerCaSecretAndRejectsMissingCaInEvaluator()
    {
        var options = new CloudNativePgOptions();
        var tenantId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var opId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var context = new ProvisioningStageContext(
            opId,
            tenantId,
            "clinica-tls-01",
            "Clinica TLS",
            "req-tls-01",
            "Admin TLS",
            "admin@tls.test",
            ProvisioningStage.InfrastructureInstance,
            false,
            1,
            null,
            null,
            null);

        var manifest = CloudNativePgClusterSpec.BuildClusterManifest(context, options);
        var json = JsonSerializer.Serialize(manifest);

        Assert.Contains("\"serverCASecret\":\"vital-postgres-server-ca\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("serverTLSSecret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("clientCASecret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("replicationTLSSecret", json, StringComparison.Ordinal);

        var missingServerCaSnapshot = new CloudNativePgClusterSnapshot(
            CloudNativePgClusterSpec.BuildClusterName(tenantId),
            options.Namespace,
            "99999999-8888-7777-6666-555555555555",
            1,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CloudNativePgClusterSpec.ManagedByLabelKey] = CloudNativePgClusterSpec.ManagedByLabelValue,
                [CloudNativePgClusterSpec.TenantIdLabelKey] = tenantId.ToString("D"),
                [CloudNativePgClusterSpec.OperationIdLabelKey] = opId.ToString("D")
            },
            options.Instances,
            options.ImageName,
            options.StorageClass,
            options.StorageSize,
            options.CpuRequest,
            options.CpuLimit,
            options.MemoryRequest,
            options.MemoryLimit,
            1,
            1,
            "pg-1",
            "pg-1",
            "Cluster in healthy state",
            "True",
            "ClusterIsReady",
            1,
            ServerCaSecret: null);

        var eval = CloudNativePgClusterEvaluator.Evaluate(missingServerCaSnapshot, context, options);
        Assert.Equal(CloudNativePgClusterEvaluationKind.TerminalConflict, eval.Kind);
        Assert.Equal("CNPG_CLUSTER_SPEC_MISMATCH", eval.ErrorCode);
    }

    [Fact]
    public void LegacyLabException_AppliesStrictlyToExactPreservedTenantAndHost()
    {
        var preservedTenant = Guid.Parse("01a214af-fddc-713e-a908-c1f690486d90");
        const string preservedHost = "pg-01a214affddc713ea908c1f690486d90-rw.saas-tenant-databases.svc";

        var tempDir = Path.Combine(Path.GetTempPath(), $"plat05c-legacy-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            WriteSelfSignedPem(Path.Combine(tempDir, "ca.crt"), "CN=common-ca");
            WriteSelfSignedPem(Path.Combine(tempDir, "legacy-lab-ca.crt"), "CN=legacy-ca");

            var trustOptions = new PostgreSqlTlsTrustOptions
            {
                TrustDirectory = tempDir,
                CommonCaFileName = "ca.crt",
                LegacyLabException = new PostgreSqlLegacyTlsExceptionOptions
                {
                    Enabled = true,
                    TenantId = preservedTenant,
                    ExpectedHost = preservedHost,
                    CaFileName = "legacy-lab-ca.crt"
                }
            };

            var exactMatch = PostgreSqlTlsTrustResolver.ResolveForTenant(preservedTenant, preservedHost, trustOptions);
            Assert.True(exactMatch.IsValid);
            Assert.True(exactMatch.UsedLegacyException);
            Assert.Equal(SslMode.VerifyFull, exactMatch.SslMode);
            Assert.Equal(Path.Combine(tempDir, "legacy-lab-ca.crt"), exactMatch.CaCertificatePath);

            var differentHost = PostgreSqlTlsTrustResolver.ResolveForTenant(preservedTenant, "other-host.svc", trustOptions);
            Assert.True(differentHost.IsValid);
            Assert.False(differentHost.UsedLegacyException);
            Assert.Equal(Path.Combine(tempDir, "ca.crt"), differentHost.CaCertificatePath);

            var differentTenant = PostgreSqlTlsTrustResolver.ResolveForTenant(Guid.NewGuid(), preservedHost, trustOptions);
            Assert.True(differentTenant.IsValid);
            Assert.False(differentTenant.UsedLegacyException);
            Assert.Equal(Path.Combine(tempDir, "ca.crt"), differentTenant.CaCertificatePath);

            // Missing CA file fails closed
            var missingOptions = new PostgreSqlTlsTrustOptions
            {
                TrustDirectory = Path.Combine(tempDir, "nonexistent"),
                CommonCaFileName = "ca.crt"
            };
            var missingResult = PostgreSqlTlsTrustResolver.ResolveForTenant(preservedTenant, preservedHost, missingOptions);
            Assert.False(missingResult.IsValid);
            Assert.Equal("PG_TLS_CONFIGURATION_INVALID", missingResult.ErrorCode);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConnectionStringGuards_EnforceVerifyFullAndControlledRequireUpgrade()
    {
        Assert.Throws<ArgumentException>(() => ServiceDatabaseTarget.BuildServiceConnectionString(
            "pg-test-rw.saas-tenant-databases.svc",
            5432,
            ServiceDatabaseTarget.Clinical,
            "SecretPass123",
            string.Empty));

        var verifyFull = ServiceDatabaseTarget.BuildServiceConnectionString(
            "pg-test-rw.saas-tenant-databases.svc",
            5432,
            ServiceDatabaseTarget.Clinical,
            "SecretPass123",
            "/etc/saas/pki/postgresql/ca.crt");

        var requireSameCreds = new NpgsqlConnectionStringBuilder
        {
            Host = "pg-test-rw.saas-tenant-databases.svc",
            Port = 5432,
            Database = "clinical",
            Username = "clinical_owner",
            Password = "SecretPass123",
            SslMode = SslMode.Require
        }.ConnectionString;

        var requireDifferentPassword = new NpgsqlConnectionStringBuilder(requireSameCreds)
        {
            Password = "OtherPassword"
        }.ConnectionString;

        var disableMode = new NpgsqlConnectionStringBuilder(requireSameCreds)
        {
            SslMode = SslMode.Disable
        }.ConnectionString;

        Assert.True(ServiceDatabaseTarget.CanUpgradeDistributedConnectionFromRequireToVerifyFull(requireSameCreds, verifyFull));
        Assert.False(ServiceDatabaseTarget.CanUpgradeDistributedConnectionFromRequireToVerifyFull(requireDifferentPassword, verifyFull));
        Assert.False(ServiceDatabaseTarget.CanUpgradeDistributedConnectionFromRequireToVerifyFull(disableMode, verifyFull));
    }

    [Fact]
    public async Task NpgsqlVerifier_RealPostgres17_VerifiesAuthorizedCaAndRejectsWrongHostWrongCaSelfSignedAndMissingConfig()
    {
        var ct = TestContext.Current.CancellationToken;
        const string startupScript = """
            set -euo pipefail
            apk add --no-cache openssl >/dev/null 2>&1
            mkdir -p /tmp/pgssl /tmp/pgdata
            cat > /tmp/pgssl/ext_valid.cnf <<EOF
            [v3_req]
            subjectAltName = DNS:localhost,DNS:host.docker.internal,IP:127.0.0.1
            extendedKeyUsage = serverAuth
            EOF
            cat > /tmp/pgssl/ext_wronghost.cnf <<EOF
            [v3_req]
            subjectAltName = DNS:wrong-postgres-host.internal
            extendedKeyUsage = serverAuth
            EOF

            openssl req -new -x509 -days 2 -nodes -subj "/CN=authorized-ca" \
              -out /tmp/pgssl/ca.crt -keyout /tmp/pgssl/ca.key >/dev/null 2>&1
            openssl req -new -x509 -days 2 -nodes -subj "/CN=wrong-ca" \
              -out /tmp/pgssl/wrong-ca.crt -keyout /tmp/pgssl/wrong-ca.key >/dev/null 2>&1

            openssl req -new -nodes -subj "/CN=localhost" \
              -out /tmp/pgssl/server.csr -keyout /tmp/pgssl/server.key >/dev/null 2>&1
            openssl x509 -req -in /tmp/pgssl/server.csr -CA /tmp/pgssl/ca.crt -CAkey /tmp/pgssl/ca.key \
              -CAcreateserial -out /tmp/pgssl/server.crt -days 2 -extfile /tmp/pgssl/ext_valid.cnf -extensions v3_req >/dev/null 2>&1

            openssl req -new -nodes -subj "/CN=wrong-postgres-host.internal" \
              -out /tmp/pgssl/wronghost.csr -keyout /tmp/pgssl/wronghost.key >/dev/null 2>&1
            openssl x509 -req -in /tmp/pgssl/wronghost.csr -CA /tmp/pgssl/ca.crt -CAkey /tmp/pgssl/ca.key \
              -CAcreateserial -out /tmp/pgssl/wronghost.crt -days 2 -extfile /tmp/pgssl/ext_wronghost.cnf -extensions v3_req >/dev/null 2>&1

            openssl req -new -x509 -days 2 -nodes -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost,DNS:host.docker.internal,IP:127.0.0.1" \
              -out /tmp/pgssl/selfsigned.crt -keyout /tmp/pgssl/selfsigned.key >/dev/null 2>&1

            chown -R postgres:postgres /tmp/pgssl /tmp/pgdata
            chmod 600 /tmp/pgssl/*.key

            su - postgres -c "initdb -D /tmp/pgdata --auth=trust >/dev/null"
            cat >> /tmp/pgdata/postgresql.conf <<EOF
            listen_addresses = '*'
            port = 5432
            ssl = on
            ssl_cert_file = '/tmp/pgssl/server.crt'
            ssl_key_file = '/tmp/pgssl/server.key'
            password_encryption = 'scram-sha-256'
            EOF

            cat > /tmp/pgdata/pg_hba.conf <<EOF
            local all all trust
            hostssl identity identity_owner all scram-sha-256
            hostssl clinical clinical_owner all scram-sha-256
            host all identity_owner,clinical_owner all reject
            host all all all scram-sha-256
            EOF

            su - postgres -c "pg_ctl -D /tmp/pgdata -l /tmp/pg.log start >/dev/null"
            su - postgres -c "psql -v ON_ERROR_STOP=1 -d postgres" <<SQL
            CREATE ROLE identity_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD 'IdTlsPass_05C!';
            CREATE ROLE clinical_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD 'ClTlsPass_05C!';
            CREATE DATABASE app;
            CREATE DATABASE identity OWNER identity_owner;
            CREATE DATABASE clinical OWNER clinical_owner;
            SQL
            exec su - postgres -c "pg_ctl -D /tmp/pgdata stop >/dev/null && postgres -D /tmp/pgdata"
            """;

        await using var pgContainer = new ContainerBuilder("postgres:17-alpine")
            .WithPortBinding(5432, true)
            .WithCommand("bash", "-c", startupScript.Replace("\r\n", "\n", StringComparison.Ordinal))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("database system is ready to accept connections"))
            .Build();

        await pgContainer.StartAsync(ct);

        var host = pgContainer.Hostname;
        var port = pgContainer.GetMappedPublicPort(5432);
        var tenantId = Guid.NewGuid();

        var trustDir = Path.Combine(Path.GetTempPath(), $"plat05c-pg-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(trustDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(trustDir, "ca.crt"), await pgContainer.ReadFileAsync("/tmp/pgssl/ca.crt", ct), ct);
            await File.WriteAllBytesAsync(Path.Combine(trustDir, "wrong-ca.crt"), await pgContainer.ReadFileAsync("/tmp/pgssl/wrong-ca.crt", ct), ct);

            // 1. Authorized CA + matching SAN -> Passes
            var validVerifier = CreateVerifier(trustDir, "ca.crt", port);
            var validOwner = await validVerifier.RevokePublicConnectAndVerifyOwnerSessionAsync(
                tenantId, host, port, ServiceDatabaseTarget.Identity, ServiceDatabaseTarget.Clinical, "IdTlsPass_05C!", ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.Passed, validOwner.Outcome);

            // 2. Wrong CA -> Terminal PG_TLS_VERIFICATION_FAILED (never treated as SQL isolation)
            var wrongCaVerifier = CreateVerifier(trustDir, "wrong-ca.crt", port);
            var wrongCaOwner = await wrongCaVerifier.RevokePublicConnectAndVerifyOwnerSessionAsync(
                tenantId, host, port, ServiceDatabaseTarget.Identity, ServiceDatabaseTarget.Clinical, "IdTlsPass_05C!", ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.TerminalFailure, wrongCaOwner.Outcome);
            Assert.Equal("PG_TLS_VERIFICATION_FAILED", wrongCaOwner.ErrorCode);

            var wrongCaNegativeProbe = await wrongCaVerifier.VerifyPostLoginNegativeMatrixAsync(
                tenantId,
                host,
                port,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["identity"] = "IdTlsPass_05C!",
                    ["clinical"] = "ClTlsPass_05C!"
                },
                ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.TerminalFailure, wrongCaNegativeProbe.Outcome);
            Assert.Equal("PG_TLS_VERIFICATION_FAILED", wrongCaNegativeProbe.ErrorCode);

            // 3. Missing CA file -> Terminal PG_TLS_CONFIGURATION_INVALID
            var missingConfigVerifier = CreateVerifier(Path.Combine(trustDir, "missing"), "ca.crt", port);
            var missingResult = await missingConfigVerifier.RevokePublicConnectAndVerifyOwnerSessionAsync(
                tenantId, host, port, ServiceDatabaseTarget.Identity, ServiceDatabaseTarget.Clinical, "IdTlsPass_05C!", ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.TerminalFailure, missingResult.Outcome);
            Assert.Equal("PG_TLS_CONFIGURATION_INVALID", missingResult.ErrorCode);

            // 4. Wrong hostname certificate on server -> Terminal PG_TLS_VERIFICATION_FAILED
            await ReloadServerCertAsync(pgContainer, "wronghost.crt", "wronghost.key", ct);
            var wrongHostResult = await validVerifier.RevokePublicConnectAndVerifyOwnerSessionAsync(
                tenantId, host, port, ServiceDatabaseTarget.Identity, ServiceDatabaseTarget.Clinical, "IdTlsPass_05C!", ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.TerminalFailure, wrongHostResult.Outcome);
            Assert.Equal("PG_TLS_VERIFICATION_FAILED", wrongHostResult.ErrorCode);

            // 5. Untrusted self-signed certificate -> Terminal PG_TLS_VERIFICATION_FAILED
            await ReloadServerCertAsync(pgContainer, "selfsigned.crt", "selfsigned.key", ct);
            var selfSignedResult = await validVerifier.RevokePublicConnectAndVerifyOwnerSessionAsync(
                tenantId, host, port, ServiceDatabaseTarget.Identity, ServiceDatabaseTarget.Clinical, "IdTlsPass_05C!", ct);
            Assert.Equal(ServiceDatabaseSqlVerificationOutcome.TerminalFailure, selfSignedResult.Outcome);
            Assert.Equal("PG_TLS_VERIFICATION_FAILED", selfSignedResult.ErrorCode);
        }
        finally
        {
            Directory.Delete(trustDir, recursive: true);
        }
    }

    private static async Task ReloadServerCertAsync(
        DotNet.Testcontainers.Containers.IContainer pgContainer,
        string certFile,
        string keyFile,
        CancellationToken ct)
    {
        var cmd = $"sed -i \"s|ssl_cert_file = .*|ssl_cert_file = '/tmp/pgssl/{certFile}'|; s|ssl_key_file = .*|ssl_key_file = '/tmp/pgssl/{keyFile}'|\" /tmp/pgdata/postgresql.conf && su - postgres -c 'pg_ctl -D /tmp/pgdata reload >/dev/null'";
        var res = await pgContainer.ExecAsync(["bash", "-c", cmd], ct);
        Assert.Equal(0, res.ExitCode);
    }

    private static NpgsqlServiceDatabaseSqlVerifier CreateVerifier(string trustDir, string caFileName, int port)
    {
        var options = new CloudNativePgOptions
        {
            ServiceDatabases = new CloudNativePgServiceDatabasesOptions
            {
                Enabled = true,
                PostgreSqlPort = port,
                SqlConnectTimeoutSeconds = 3,
                SqlCommandTimeoutSeconds = 5,
                TlsTrust = new PostgreSqlTlsTrustOptions
                {
                    TrustDirectory = trustDir,
                    CommonCaFileName = caFileName
                }
            }
        };

        return new NpgsqlServiceDatabaseSqlVerifier(options, NullLogger<NpgsqlServiceDatabaseSqlVerifier>.Instance);
    }

    private static void WriteSelfSignedPem(string path, string subject)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(path, cert.ExportCertificatePem());
    }
}
