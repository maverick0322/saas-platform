using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Contracts.PlatformClinical.V1;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class ServicePreparationContractTests
{
    private const string SharedServiceKey = "SyntheticInternalGrpcKey2026!";

    [Fact]
    public void Options_RejectPlaintextTransportUnconditionallyForClinicalAndIdentity()
    {
        var cnpg = new CloudNativePgOptions();

        var insecureClinical = new ClinicalPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "http://clinical-api:8093",
            InternalServiceKey = SharedServiceKey,
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };
        Assert.Throws<InvalidOperationException>(() => insecureClinical.Validate(cnpg));

        var insecureIdentity = new IdentityPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "http://identity-api:8082",
            InternalServiceKey = SharedServiceKey
        };
        Assert.Throws<InvalidOperationException>(() => insecureIdentity.Validate());

        Assert.Throws<InvalidOperationException>(() =>
            GrpcTlsChannelFactory.CreateChannel("http://identity-api:8082", null, NullLogger.Instance));

        var validTlsIdentity = new IdentityPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "https://identity-api:8082",
            InternalServiceKey = SharedServiceKey
        };
        validTlsIdentity.Validate();

        // API host must never register provisioning stage adapters.
        using var apiApp = PlatformHostFactory.CreateApiApplication(
            ["--ConnectionStrings:PlatformDatabase=Host=localhost;Database=synthetic;Username=synthetic;Password=synthetic"]);
        Assert.Null(apiApp.Services.GetService<IClinicalProvisioningGrpcClient>());
        Assert.Null(apiApp.Services.GetService<IIdentityProvisioningGrpcClient>());
    }

    [Fact]
    public async Task ClinicalGrpcClient_ValidTlsReady_AndRejectsUntrustedCaAndMismatchResponses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pki = CreateTestPki("localhost");

        var tenantId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var operationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        const string requestId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string infraRef = "saas-tenant-databases/pg-11111111222233334444555555555555@99999999-8888-7777-6666-555555555555";
        var rawKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var fingerprint = ClinicalEncryptionKeyFingerprint.Compute(tenantId, 1u, rawKey);

        EnsureClinicalTenantReadyResponse? nextResponse = null;
        string? observedServiceKey = null;

        await using var server = await StartClinicalGrpcTlsServerAsync(
            pki.ServerCertWithKey,
            (req, ctx) =>
            {
                observedServiceKey = ctx.RequestHeaders.GetValue("x-internal-service-key");
                if (!string.Equals(observedServiceKey, SharedServiceKey, StringComparison.Ordinal))
                {
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid service key"));
                }

                return Task.FromResult(nextResponse ?? new EnsureClinicalTenantReadyResponse
                {
                    TenantId = req.TenantId,
                    OperationId = req.OperationId,
                    ProvisioningRequestId = req.ProvisioningRequestId,
                    InfrastructureResourceRef = req.InfrastructureResourceRef,
                    Status = ClinicalProvisioningStatus.Ready,
                    MigrationVersion = "20261129043333_InitialClinicalSchema",
                    EncryptionKeyVersion = req.EncryptionKeyVersion,
                    EncryptionKeyFingerprint = req.EncryptionKeyFingerprint
                });
            },
            ct);

        var options = CreateClinicalOptions(server.Address, pki.CaCertPath);
        using var backupDir = new TemporaryBackupEvidenceDir(options);
        backupDir.WriteValidReceipt(tenantId, operationId, 1u, fingerprint);

        var backupValidator = new ClinicalKeyBackupEvidenceValidator(options);
        var keyClient = new SingleKeySecretClient(options, tenantId, ClinicalEncryptionKeyFingerprint.EncodeCanonicalBase64(rawKey));
        var provisioner = new ClinicalEncryptionKeyProvisioner(keyClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        using var grpcClient = new GrpcClinicalProvisioningClient(options, TimeProvider.System, NullLogger<GrpcClinicalProvisioningClient>.Instance);
        var handler = new ClinicalPreparationStageHandler(provisioner, backupValidator, grpcClient, options, NullLogger<ClinicalPreparationStageHandler>.Instance);

        var context = CreateContext(ProvisioningStage.ClinicalPreparation, tenantId, operationId, requestId, infraRef, 1u, fingerprint);

        // 1. Valid TLS + matching READY response
        var okResult = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.StageVerified, okResult.Outcome);
        Assert.Equal("20261129043333_InitialClinicalSchema", okResult.TechnicalReference);
        Assert.Equal(SharedServiceKey, observedServiceKey);

        // 2. Status Unspecified -> TerminalFailure
        nextResponse = new EnsureClinicalTenantReadyResponse
        {
            TenantId = tenantId.ToString("D"),
            OperationId = operationId.ToString("D"),
            ProvisioningRequestId = requestId,
            InfrastructureResourceRef = infraRef,
            Status = ClinicalProvisioningStatus.Unspecified,
            MigrationVersion = "20261129043333_InitialClinicalSchema",
            EncryptionKeyVersion = 1u,
            EncryptionKeyFingerprint = ByteString.CopyFrom(fingerprint)
        };
        var unspecified = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, unspecified.Outcome);
        Assert.Equal("CLINICAL_INCOMPATIBLE_RESPONSE", unspecified.ErrorCode);

        // 3. Mismatched tenant_id -> TerminalFailure
        nextResponse.Status = ClinicalProvisioningStatus.Ready;
        nextResponse.TenantId = Guid.NewGuid().ToString("D");
        var wrongTenant = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, wrongTenant.Outcome);

        // 4. Mismatched operation_id, provisioning_request_id, infrastructure_resource_ref, encryption_key_version, and fingerprint -> TerminalFailure
        nextResponse.TenantId = tenantId.ToString("D");
        nextResponse.OperationId = Guid.NewGuid().ToString("D");
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.OperationId = operationId.ToString("D");
        nextResponse.ProvisioningRequestId = "mismatched-request-id";
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.ProvisioningRequestId = requestId;
        nextResponse.InfrastructureResourceRef = "saas-tenant-databases/pg-other@uid";
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.InfrastructureResourceRef = infraRef;
        nextResponse.EncryptionKeyVersion = 2u;
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.EncryptionKeyVersion = 1u;
        nextResponse.EncryptionKeyFingerprint = ByteString.CopyFrom(new byte[32]);
        var wrongFp = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, wrongFp.Outcome);

        // 5. Empty migration_version -> TerminalFailure
        nextResponse.EncryptionKeyFingerprint = ByteString.CopyFrom(fingerprint);
        nextResponse.MigrationVersion = "   ";
        var emptyMigration = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, emptyMigration.Outcome);

        // 6. Untrusted CA certificate must fail closed with TLS terminal error
        using var wrongPki = CreateTestPki("localhost");
        var wrongCaOptions = CreateClinicalOptions(server.Address, wrongPki.CaCertPath);
        wrongCaOptions.BackupEvidenceDirectory = options.BackupEvidenceDirectory;
        using var wrongCaClient = new GrpcClinicalProvisioningClient(wrongCaOptions, TimeProvider.System, NullLogger<GrpcClinicalProvisioningClient>.Instance);
        var wrongCaHandler = new ClinicalPreparationStageHandler(provisioner, new ClinicalKeyBackupEvidenceValidator(wrongCaOptions), wrongCaClient, wrongCaOptions, NullLogger<ClinicalPreparationStageHandler>.Instance);
        var tlsFailResult = await wrongCaHandler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, tlsFailResult.Outcome);
        Assert.Equal("CLINICAL_TLS_VALIDATION_FAILED", tlsFailResult.ErrorCode);
    }

    [Fact]
    public async Task IdentityPreparationHandler_ValidatesReadyAndAdminIdAndRejectsInvalidResponses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pki = CreateTestPki("localhost");

        var tenantId = Guid.Parse("22222222-3333-4444-5555-666666666666");
        var operationId = Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff");
        const string requestId = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";
        var adminId = Guid.Parse("33333333-4444-5555-6666-777777777777");

        ProvisionInitialClinicAdminResponse? nextResponse = null;

        await using var server = await StartIdentityGrpcTlsServerAsync(
            pki.ServerCertWithKey,
            (req, ctx) =>
            {
                if (!string.Equals(ctx.RequestHeaders.GetValue("x-internal-service-key"), SharedServiceKey, StringComparison.Ordinal))
                {
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "Unauthorized"));
                }

                return Task.FromResult(nextResponse ?? new ProvisionInitialClinicAdminResponse
                {
                    TenantId = req.TenantId,
                    ProvisioningRequestId = req.ProvisioningRequestId,
                    InitialAdminAccountId = adminId.ToString("D"),
                    Status = ProvisioningStatus.Ready,
                    EvaluatedAtGmt6 = "2026-11-29T00:00:00-06:00",
                    TemporaryPasswordEmailSent = true
                });
            },
            ct);

        var idOptions = new IdentityPreparationOptions
        {
            Enabled = true,
            GrpcAddress = server.Address,
            InternalServiceKey = SharedServiceKey,
            ServerCaCertificatePath = pki.CaCertPath,
            DeadlineSeconds = 5
        };

        using var idClient = new GrpcIdentityProvisioningClient(idOptions, TimeProvider.System, NullLogger<GrpcIdentityProvisioningClient>.Instance);
        var handler = new IdentityPreparationStageHandler(idClient, NullLogger<IdentityPreparationStageHandler>.Instance);

        var context = CreateContext(
            ProvisioningStage.IdentityPreparation,
            tenantId,
            operationId,
            requestId,
            "saas-tenant-databases/pg-2222@uid",
            1u,
            new byte[32],
            clinicalMigrationVersion: "20261129_init");

        // 1. Valid READY response
        var ok = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.StageVerified, ok.Outcome);
        Assert.Equal(adminId.ToString("D"), ok.TechnicalReference);

        // 2. Empty, Guid.Empty, or non-UUID initial_admin_account_id -> TerminalFailure
        nextResponse = new ProvisionInitialClinicAdminResponse
        {
            TenantId = tenantId.ToString("D"),
            ProvisioningRequestId = requestId,
            InitialAdminAccountId = "not-a-uuid",
            Status = ProvisioningStatus.Ready,
            TemporaryPasswordEmailSent = true
        };
        var invalidAdmin = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, invalidAdmin.Outcome);
        Assert.Equal("IDENTITY_INCOMPATIBLE_RESPONSE", invalidAdmin.ErrorCode);

        nextResponse.InitialAdminAccountId = Guid.Empty.ToString("D");
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        // 3. Mismatched tenant_id, provisioning_request_id, TemporaryPasswordEmailSent=false, or non-READY status -> TerminalFailure
        nextResponse.InitialAdminAccountId = adminId.ToString("D");
        nextResponse.TenantId = Guid.NewGuid().ToString("D");
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.TenantId = tenantId.ToString("D");
        nextResponse.ProvisioningRequestId = "mismatched-request-id";
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.ProvisioningRequestId = requestId;
        nextResponse.TemporaryPasswordEmailSent = false;
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, (await handler.ExecuteAsync(context, ct)).Outcome);

        nextResponse.TemporaryPasswordEmailSent = true;
        nextResponse.Status = ProvisioningStatus.PendingActivation;
        var notReady = await handler.ExecuteAsync(context, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, notReady.Outcome);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, ProvisioningStageOutcomeKind.TransientFailure, "CLINICAL_UNAVAILABLE")]
    [InlineData(StatusCode.Aborted, ProvisioningStageOutcomeKind.TransientFailure, "CLINICAL_ABORTED")]
    [InlineData(StatusCode.ResourceExhausted, ProvisioningStageOutcomeKind.TransientFailure, "CLINICAL_RESOURCE_EXHAUSTED")]
    [InlineData(StatusCode.DeadlineExceeded, ProvisioningStageOutcomeKind.UncertainTimeout, "CLINICAL_TIMEOUT_UNCERTAIN")]
    [InlineData(StatusCode.Cancelled, ProvisioningStageOutcomeKind.UncertainTimeout, "CLINICAL_CALL_CANCELLED_UNCERTAIN")]
    [InlineData(StatusCode.Internal, ProvisioningStageOutcomeKind.UncertainTimeout, "CLINICAL_INTERNAL_UNCERTAIN")]
    [InlineData(StatusCode.Unknown, ProvisioningStageOutcomeKind.UncertainTimeout, "CLINICAL_UNKNOWN_UNCERTAIN")]
    [InlineData(StatusCode.InvalidArgument, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_INVALID_ARGUMENT")]
    [InlineData(StatusCode.Unauthenticated, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_UNAUTHENTICATED")]
    [InlineData(StatusCode.PermissionDenied, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_PERMISSION_DENIED")]
    [InlineData(StatusCode.FailedPrecondition, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_FAILED_PRECONDITION")]
    [InlineData(StatusCode.AlreadyExists, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_ALREADY_EXISTS")]
    [InlineData(StatusCode.Unimplemented, ProvisioningStageOutcomeKind.TerminalFailure, "CLINICAL_GRPC_REJECTED")]
    public void GrpcErrorClassifier_MapsAllStatusCodesIncludingUncertainInternalAndUnknown(
        StatusCode statusCode,
        ProvisioningStageOutcomeKind expectedOutcome,
        string expectedCode)
    {
        var rpcEx = new RpcException(new Status(statusCode, "synthetic"));
        var result = GrpcProvisioningErrorClassifier.ClassifyRpcException(rpcEx, "CLINICAL", CancellationToken.None);

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedCode, result.ErrorCode);
    }

    [Fact]
    public async Task GrpcErrorClassifier_DetectsEncapsulatedTlsFailuresAndIndeterminateDisconnects()
    {
        var tlsInUnavailableDebug = new RpcException(
            new Status(StatusCode.Unavailable, "TLS handshake failed", new AuthenticationException("Untrusted root")));
        var tlsDebugResult = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            tlsInUnavailableDebug,
            "CLINICAL",
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, tlsDebugResult.Outcome);
        Assert.Equal("CLINICAL_TLS_VALIDATION_FAILED", tlsDebugResult.ErrorCode);

        var tlsInUnavailableInner = new RpcException(
            new Status(
                StatusCode.Unavailable,
                "transport error",
                new HttpRequestException("TLS failed", new CryptographicException("Bad certificate"))));
        var tlsInnerResult = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            tlsInUnavailableInner,
            "IDENTITY",
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, tlsInnerResult.Outcome);
        Assert.Equal("IDENTITY_TLS_VALIDATION_FAILED", tlsInnerResult.ErrorCode);

        var indeterminateInUnavailable = new RpcException(
            new Status(
                StatusCode.Unavailable,
                "connection ended",
                new HttpRequestException(HttpRequestError.ResponseEnded, "Response ended prematurely")));
        var disconnectResult = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            indeterminateInUnavailable,
            "CLINICAL",
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.UncertainTimeout, disconnectResult.Outcome);
        Assert.Equal("CLINICAL_DISCONNECT_UNCERTAIN", disconnectResult.ErrorCode);

        var ioInUnavailable = new RpcException(
            new Status(StatusCode.Unavailable, "stream reset", new IOException("The response ended prematurely.")));
        var ioResult = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            ioInUnavailable,
            "IDENTITY",
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.UncertainTimeout, ioResult.Outcome);
        Assert.Equal("IDENTITY_DISCONNECT_UNCERTAIN", ioResult.ErrorCode);

        var responseEndedCall = await GrpcProvisioningErrorClassifier.ExecuteGrpcCallAsync<EnsureClinicalTenantReadyResponse>(
            (_, _, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded, "premature end"),
            SharedServiceKey,
            DateTime.UtcNow.AddSeconds(10),
            "CLINICAL",
            NullLogger.Instance,
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.UncertainTimeout, responseEndedCall.Failure!.Outcome);
        Assert.Equal("CLINICAL_TRANSPORT_UNCERTAIN", responseEndedCall.Failure.ErrorCode);

        var connectionRefusedCall = await GrpcProvisioningErrorClassifier.ExecuteGrpcCallAsync<EnsureClinicalTenantReadyResponse>(
            (_, _, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused"),
            SharedServiceKey,
            DateTime.UtcNow.AddSeconds(10),
            "CLINICAL",
            NullLogger.Instance,
            CancellationToken.None);
        Assert.Equal(ProvisioningStageOutcomeKind.TransientFailure, connectionRefusedCall.Failure!.Outcome);
        Assert.Equal("CLINICAL_UNAVAILABLE", connectionRefusedCall.Failure.ErrorCode);
    }

    [Fact]
    public async Task TlsValidation_RejectsIncompatibleEkuWrongHostnameAndPreservesCallerOwnedCertificate()
    {
        var ct = TestContext.Current.CancellationToken;
        const string clientAuthOnlyEku = "1.3.6.1.5.5.7.3.2";
        const string serverAuthEku = "1.3.6.1.5.5.7.3.1";

        using var wrongEkuPki = CreateTestPki("localhost", clientAuthOnlyEku);
        using var wrongHostPki = CreateTestPki("wrong-host.internal", serverAuthEku);

        var roots = GrpcTlsChannelFactory.LoadCaCertificates(wrongEkuPki.CaCertPath, NullLogger.Instance);
        Assert.False(GrpcTlsChannelFactory.ValidateServerCertificate(
            wrongEkuPki.ServerCertWithKey,
            chain: null,
            SslPolicyErrors.None,
            roots,
            "localhost"));

        // Ensure ValidateServerCertificate did NOT dispose the runtime/caller-owned X509Certificate2.
        Assert.NotEqual(IntPtr.Zero, wrongEkuPki.ServerCertWithKey.Handle);
        Assert.False(string.IsNullOrEmpty(wrongEkuPki.ServerCertWithKey.Thumbprint));

        var wrongHostRoots = GrpcTlsChannelFactory.LoadCaCertificates(wrongHostPki.CaCertPath, NullLogger.Instance);
        Assert.False(GrpcTlsChannelFactory.ValidateServerCertificate(
            wrongHostPki.ServerCertWithKey,
            chain: null,
            SslPolicyErrors.None,
            wrongHostRoots,
            "localhost"));

        // Verify over-the-wire TLS handshake rejection when server presents ClientAuth-only EKU certificate.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverAcceptTask = Task.Run(async () =>
        {
            using var tcpClient = await listener.AcceptTcpClientAsync(ct);
            await using var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await sslStream.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = wrongEkuPki.ServerCertWithKey,
                        ClientCertificateRequired = false
                    },
                    ct);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException)
            {
                // Expected when client aborts TLS handshake due to incompatible server EKU.
            }
        }, ct);

        var wrongEkuOptions = CreateClinicalOptions($"https://localhost:{port}", wrongEkuPki.CaCertPath);
        using var wrongEkuClient = new GrpcClinicalProvisioningClient(wrongEkuOptions, TimeProvider.System, NullLogger<GrpcClinicalProvisioningClient>.Instance);
        var ekuCallResult = await wrongEkuClient.EnsureClinicalTenantReadyAsync(new EnsureClinicalTenantReadyRequest
        {
            TenantId = Guid.NewGuid().ToString("D"),
            OperationId = Guid.NewGuid().ToString("D"),
            ProvisioningRequestId = "req-eku-test",
            InfrastructureResourceRef = "saas-tenant-databases/pg-test@uid",
            EncryptionKeyVersion = 1u,
            EncryptionKeyFingerprint = ByteString.CopyFrom(new byte[32])
        }, ct);

        await serverAcceptTask;

        Assert.False(ekuCallResult.Succeeded);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, ekuCallResult.Failure!.Outcome);
        Assert.Equal("CLINICAL_TLS_VALIDATION_FAILED", ekuCallResult.Failure.ErrorCode);

        // Verify over-the-wire TLS handshake rejection against Kestrel when server certificate has wrong hostname.
        await using var wrongHostServer = await StartClinicalGrpcTlsServerAsync(
            wrongHostPki.ServerCertWithKey,
            (_, _) => throw new InvalidOperationException("Handshake must fail before reaching service."),
            ct);
        var wrongHostUri = new Uri(wrongHostServer.Address);
        var wrongHostOptions = CreateClinicalOptions($"https://localhost:{wrongHostUri.Port}", wrongHostPki.CaCertPath);
        using var wrongHostClient = new GrpcClinicalProvisioningClient(wrongHostOptions, TimeProvider.System, NullLogger<GrpcClinicalProvisioningClient>.Instance);
        var wrongHostCallResult = await wrongHostClient.EnsureClinicalTenantReadyAsync(new EnsureClinicalTenantReadyRequest
        {
            TenantId = Guid.NewGuid().ToString("D"),
            OperationId = Guid.NewGuid().ToString("D"),
            ProvisioningRequestId = "req-host-test",
            InfrastructureResourceRef = "saas-tenant-databases/pg-test@uid",
            EncryptionKeyVersion = 1u,
            EncryptionKeyFingerprint = ByteString.CopyFrom(new byte[32])
        }, ct);

        Assert.False(wrongHostCallResult.Succeeded);
        Assert.Equal(ProvisioningStageOutcomeKind.TerminalFailure, wrongHostCallResult.Failure!.Outcome);
        Assert.Equal("CLINICAL_TLS_VALIDATION_FAILED", wrongHostCallResult.Failure.ErrorCode);
    }

    [Fact]
    public void GrpcErrorClassifier_PropagatesCallerCancellationAndMapsIdentitySpecificCodes()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelled = new RpcException(new Status(StatusCode.Cancelled, "caller cancelled"));
        Assert.Throws<OperationCanceledException>(() =>
            GrpcProvisioningErrorClassifier.ClassifyRpcException(cancelled, "IDENTITY", cts.Token));

        var failedPrecondition = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            new RpcException(new Status(StatusCode.FailedPrecondition, "conflict")),
            "IDENTITY",
            CancellationToken.None);
        Assert.Equal("IDENTITY_PROVISIONING_CONFLICT", failedPrecondition.ErrorCode);

        var alreadyExists = GrpcProvisioningErrorClassifier.ClassifyRpcException(
            new RpcException(new Status(StatusCode.AlreadyExists, "exists")),
            "IDENTITY",
            CancellationToken.None);
        Assert.Equal("INITIAL_ADMIN_ALREADY_EXISTS", alreadyExists.ErrorCode);
    }

    private static ClinicalPreparationOptions CreateClinicalOptions(string grpcAddress, string caCertPath)
        => new()
        {
            Enabled = true,
            GrpcAddress = grpcAddress,
            InternalServiceKey = SharedServiceKey,
            ServerCaCertificatePath = caCertPath,
            DeadlineSeconds = 60,
            BackupEvidenceDirectory = "/tmp/synthetic-unused",
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };

    private sealed class TemporaryBackupEvidenceDir : IDisposable
    {
        private readonly string _path;

        public TemporaryBackupEvidenceDir(ClinicalPreparationOptions options)
        {
            _path = Path.Combine(Path.GetTempPath(), $"plat-h04-contract-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_path);
            options.BackupEvidenceDirectory = _path;
        }

        public void WriteValidReceipt(Guid tenantId, Guid operationId, uint keyVersion, byte[] fingerprint)
        {
            var filePath = Path.Combine(_path, ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(tenantId, keyVersion));
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tenantId = tenantId.ToString("D"),
                operationId = operationId.ToString("D"),
                keyVersion,
                keyFingerprint = Convert.ToHexStringLower(fingerprint),
                backupId = $"bkp-{tenantId:N}-v{keyVersion}",
                encryptedArtifactSha256 = new string('a', 64),
                restorationVerifiedAtUtc = "2026-11-29T12:00:00Z"
            });
            File.WriteAllText(filePath, json);
        }

        public void Dispose()
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, recursive: true);
            }
        }
    }

    private static ProvisioningStageContext CreateContext(
        ProvisioningStage stage,
        Guid tenantId,
        Guid operationId,
        string requestId,
        string infraRef,
        uint keyVersion,
        byte[] fingerprint,
        string? clinicalMigrationVersion = null)
        => new(
            operationId,
            tenantId,
            "clinica-contract-01",
            "Clinica Contrato",
            requestId,
            "Admin Contrato",
            "admin@contrato.test",
            stage,
            RequiresVerification: false,
            AttemptCount: 1,
            InfrastructureResourceRef: infraRef,
            ClinicalMigrationVersion: clinicalMigrationVersion,
            InitialAdminAccountId: null,
            ClinicalEncryptionKeyVersion: keyVersion,
            ClinicalEncryptionKeyFingerprint: fingerprint);

    private static TestPkiBundle CreateTestPki(string sanDnsHost, string ekuOid = "1.3.6.1.5.5.7.3.1")
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"plat05c-grpc-pki-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        using var caRsa = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=vital-test-grpc-ca", caRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var caCert = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        var caPath = Path.Combine(tempDir, "ca.crt");
        File.WriteAllText(caPath, caCert.ExportCertificatePem());

        using var serverRsa = RSA.Create(2048);
        var serverReq = new CertificateRequest($"CN={sanDnsHost}", serverRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        serverReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ekuOid)], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(sanDnsHost);
        if (string.Equals(sanDnsHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            san.AddIpAddress(IPAddress.Loopback);
        }

        serverReq.CertificateExtensions.Add(san.Build());

        var serial = BitConverter.GetBytes(Random.Shared.NextInt64(1, long.MaxValue));
        using var signedServer = serverReq.Create(caCert, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(15), serial);
        using var serverWithKey = signedServer.CopyWithPrivateKey(serverRsa);
        var pfxBytes = serverWithKey.Export(X509ContentType.Pfx);
        var reloadable = X509CertificateLoader.LoadPkcs12(pfxBytes, null, X509KeyStorageFlags.Exportable);

        return new TestPkiBundle(tempDir, caPath, reloadable);
    }

    private static async Task<TestGrpcServer> StartClinicalGrpcTlsServerAsync(
        X509Certificate2 serverCert,
        Func<EnsureClinicalTenantReadyRequest, ServerCallContext, Task<EnsureClinicalTenantReadyResponse>> handler,
        CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(serverCert);
            });
        });
        builder.Services.AddGrpc();
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IServiceMethodProvider<TestClinicalGrpcService>, TestClinicalServiceMethodProvider>());
        builder.Services.AddSingleton(handler);

        var app = builder.Build();
        app.MapGrpcService<TestClinicalGrpcService>();
        await app.StartAsync(ct);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new TestGrpcServer(app, address);
    }

    private static async Task<TestGrpcServer> StartIdentityGrpcTlsServerAsync(
        X509Certificate2 serverCert,
        Func<ProvisionInitialClinicAdminRequest, ServerCallContext, Task<ProvisionInitialClinicAdminResponse>> handler,
        CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(serverCert);
            });
        });
        builder.Services.AddGrpc();
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IServiceMethodProvider<TestClinicalGrpcService>, TestClinicalServiceMethodProvider>());
        builder.Services.AddSingleton(handler);

        var app = builder.Build();
        app.MapGrpcService<TestIdentityGrpcService>();
        await app.StartAsync(ct);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new TestGrpcServer(app, address);
    }

    private sealed class TestClinicalGrpcService(
        Func<EnsureClinicalTenantReadyRequest, ServerCallContext, Task<EnsureClinicalTenantReadyResponse>> handler)
    {
        public Task<EnsureClinicalTenantReadyResponse> EnsureClinicalTenantReady(
            EnsureClinicalTenantReadyRequest request,
            ServerCallContext context)
            => handler(request, context);
    }

    private sealed class TestClinicalServiceMethodProvider : IServiceMethodProvider<TestClinicalGrpcService>
    {
        private static readonly Method<EnsureClinicalTenantReadyRequest, EnsureClinicalTenantReadyResponse> Method = new(
            MethodType.Unary,
            "vital.platform_clinical.v1.ClinicalProvisioningService",
            "EnsureClinicalTenantReady",
            Marshallers.Create(req => req.ToByteArray(), EnsureClinicalTenantReadyRequest.Parser.ParseFrom),
            Marshallers.Create(res => res.ToByteArray(), EnsureClinicalTenantReadyResponse.Parser.ParseFrom));

        public void OnServiceMethodDiscovery(ServiceMethodProviderContext<TestClinicalGrpcService> context)
        {
            context.AddUnaryMethod(
                Method,
                [],
                (service, request, serverCallContext) => service.EnsureClinicalTenantReady(request, serverCallContext));
        }
    }

    private sealed class TestIdentityGrpcService(
        Func<ProvisionInitialClinicAdminRequest, ServerCallContext, Task<ProvisionInitialClinicAdminResponse>> handler)
        : IdentityProvisioningService.IdentityProvisioningServiceBase
    {
        public override Task<ProvisionInitialClinicAdminResponse> ProvisionInitialClinicAdmin(
            ProvisionInitialClinicAdminRequest request,
            ServerCallContext context)
            => handler(request, context);
    }

    private sealed class TestGrpcServer(WebApplication app, string address) : IAsyncDisposable
    {
        public string Address { get; } = address;
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private sealed class TestPkiBundle(string directory, string caCertPath, X509Certificate2 serverCertWithKey) : IDisposable
    {
        public string CaCertPath { get; } = caCertPath;
        public X509Certificate2 ServerCertWithKey { get; } = serverCertWithKey;

        public void Dispose()
        {
            ServerCertWithKey.Dispose();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private sealed class SingleKeySecretClient(
        ClinicalPreparationOptions options,
        Guid tenantId,
        string base64Key) : ICloudNativePgServiceDatabaseResourcesClient
    {
        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> GetSecretAsync(string @namespace, string name, CancellationToken cancellationToken)
        {
            var entryKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantId, 1u);
            var snapshot = new KubernetesSecretSnapshot(
                options.EncryptionKeySecret.Name,
                options.EncryptionKeySecret.Namespace,
                "sec-1",
                "1",
                ServiceDatabaseTarget.OpaqueSecretType,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CloudNativePgClusterSpec.ManagedByLabelKey] = CloudNativePgClusterSpec.ManagedByLabelValue,
                    [ServiceDatabaseTarget.PurposeLabelKey] = ClinicalEncryptionKeyFingerprint.EncryptionKeyPurposeLabelValue,
                    [ServiceDatabaseTarget.ServiceLabelKey] = ServiceDatabaseTarget.Clinical.ServiceKey
                },
                new Dictionary<string, string>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal) { [entryKey] = base64Key });

            return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                KubernetesResourceCallStatus.Found,
                Snapshot: snapshot));
        }

        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> ReplaceSecretDataAsync(string @namespace, string name, KubernetesSecretSnapshot existingSnapshot, IReadOnlyDictionary<string, string> updatedData, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> GetDatabaseRoleAsync(string @namespace, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> CreateDatabaseRoleAsync(string @namespace, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> ReplaceDatabaseRoleAsync(string @namespace, string name, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseSnapshot>> GetDatabaseAsync(string @namespace, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseSnapshot>> CreateDatabaseAsync(string @namespace, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> CreateBasicAuthSecretAsync(string @namespace, string name, IReadOnlyDictionary<string, string> labels, string username, string password, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
