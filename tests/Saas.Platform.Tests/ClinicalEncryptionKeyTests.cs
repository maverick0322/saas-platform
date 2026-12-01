using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class ClinicalEncryptionKeyTests
{
    private const string VectorBase64Key = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private const string Vector1ExpectedHex = "ae5c31a063aeeea57c537cced8ff3479387b4ec4b3d5817de98eb824302801ca";
    private const string Vector2ExpectedHex = "6130745332d72ddec5298c8e52226061296418c5f2bdc5d49fa7367f6bbf4aaa";
    private const string Vector3ExpectedHex = "5da82a091326621ec743a4d86340abe32cf430b0045b999cf292c841f3855293";
    private static readonly Guid VectorTenant1 = Guid.Parse("10000000-0000-7000-8000-000000000001");
    private static readonly Guid VectorTenant3 = Guid.Parse("20000000-0000-7000-8000-000000000002");

    [Theory]
    [InlineData("10000000-0000-7000-8000-000000000001", 1u, Vector1ExpectedHex)]
    [InlineData("20000000-0000-7000-8000-000000000002", 1u, Vector2ExpectedHex)]
    [InlineData("10000000-0000-7000-8000-000000000001", 2u, Vector3ExpectedHex)]
    public void Fingerprint_MatchesCanonicalTestVectorsExactly(string tenantIdRaw, uint keyVersion, string expectedHex)
    {
        var syntheticKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        Assert.Equal(VectorBase64Key, ClinicalEncryptionKeyFingerprint.EncodeCanonicalBase64(syntheticKey));

        var tenantId = Guid.Parse(tenantIdRaw);
        var fingerprint = ClinicalEncryptionKeyFingerprint.Compute(tenantId, keyVersion, syntheticKey);
        var actualHex = Convert.ToHexStringLower(fingerprint);

        Assert.Equal(32, fingerprint.Length);
        Assert.Equal(expectedHex, actualHex);

        // Verify SHA-256 is not computed over Base64 string bytes or little-endian GUID bytes.
        var base64Bytes = Encoding.UTF8.GetBytes(VectorBase64Key);
        var wrongConcat = Encoding.UTF8.GetBytes("saas-vital/clinical/key-fingerprint/v1\0")
            .Concat(tenantId.ToByteArray()) // little-endian .NET default instead of big-endian
            .Concat(BitConverter.GetBytes(keyVersion).Reverse())
            .Concat(base64Bytes)
            .ToArray();
        Assert.NotEqual(expectedHex, Convert.ToHexStringLower(SHA256.HashData(wrongConcat)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!")]
    [InlineData("AAECAw==")] // too short (<32 bytes)
    [InlineData(" AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")] // leading whitespace (non-canonical)
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh9=")] // non-canonical padding bits
    public void TryDecodeCanonicalBase64Key_RejectsInvalidOrNonCanonicalKeys(string? candidate)
    {
        Assert.False(ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(candidate, out _));
    }

    [Fact]
    public async Task KeyProvisioner_GeneratesIndependentCanonicalV1KeysPerTenantAndPreservesOtherTenants()
    {
        var options = CreateClinicalOptions();
        var client = new InMemoryKeySecretClient(options);
        var otherTenantId = Guid.Parse("99999999-1111-2222-3333-444444444444");
        var otherKeyEntry = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(otherTenantId, 1u);
        client.Data[otherKeyEntry] = VectorBase64Key;

        var tenantA = Guid.Parse("11111111-2222-3333-4444-555555555551");
        var tenantB = Guid.Parse("11111111-2222-3333-4444-555555555552");

        var writerA = new RecordingKeyEvidenceWriter();
        var writerB = new RecordingKeyEvidenceWriter();

        var provisioner = new ClinicalEncryptionKeyProvisioner(client, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var resA = await provisioner.EnsureKeyProvisionedAsync(CreateContext(tenantA, writer: writerA), options, CancellationToken.None);
        var resB = await provisioner.EnsureKeyProvisionedAsync(CreateContext(tenantB, writer: writerB), options, CancellationToken.None);

        Assert.Equal(ClinicalKeyProvisioningOutcome.Ready, resA.Outcome);
        Assert.Equal(1u, resA.KeyVersion);
        Assert.Equal(32, resA.KeyFingerprint!.Length);
        Assert.Equal(1, writerA.PersistCalls);

        Assert.Equal(ClinicalKeyProvisioningOutcome.Ready, resB.Outcome);
        Assert.Equal(1u, resB.KeyVersion);
        Assert.Equal(32, resB.KeyFingerprint!.Length);
        Assert.Equal(1, writerB.PersistCalls);

        var keyA = client.Data[ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantA, 1u)];
        var keyB = client.Data[ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantB, 1u)];
        Assert.NotEqual(keyA, keyB);
        Assert.True(ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(keyA, out _));
        Assert.True(ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(keyB, out _));

        // Other tenant entry preserved untouched.
        Assert.Equal(VectorBase64Key, client.Data[otherKeyEntry]);
    }

    [Fact]
    public async Task KeyProvisioner_EnforcesAllFiveReconciliationMatrixCasesStrictly()
    {
        var options = CreateClinicalOptions();
        var provisioner = new ClinicalEncryptionKeyProvisioner(
            new InMemoryKeySecretClient(options),
            NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);

        // Case 1: Absent + Absent -> Generates ONLY if initial provisioning is accredited
        var notInitialCtx = CreateContext(
            VectorTenant1,
            clinicalMigrationVersion: "20261129_init",
            writer: new RecordingKeyEvidenceWriter());
        var notInitialResult = await provisioner.EnsureKeyProvisionedAsync(notInitialCtx, options, CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.TerminalFailure, notInitialResult.Outcome);
        Assert.Equal("CLINICAL_KEY_RECONCILIATION_REQUIRED", notInitialResult.ErrorCode);

        // Case 2: Present + Compatible -> Reuses without rewriting Secret
        var client2 = new InMemoryKeySecretClient(options);
        var entryKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(VectorTenant1, 1u);
        client2.Data[entryKey] = VectorBase64Key;
        Assert.True(ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(VectorBase64Key, out var rawKey));
        var expectedFp = ClinicalEncryptionKeyFingerprint.Compute(VectorTenant1, 1u, rawKey);

        var prov2 = new ClinicalEncryptionKeyProvisioner(client2, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var reuseResult = await prov2.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, keyVersion: 1u, keyFingerprint: expectedFp),
            options,
            CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.Ready, reuseResult.Outcome);
        Assert.Equal(0, client2.ReplaceCalls);
        Assert.True(ClinicalEncryptionKeyFingerprint.AreFingerprintsEqual(expectedFp, reuseResult.KeyFingerprint));

        // Case 3: Present + Absent -> Stops and demands recovery of original key
        var client3 = new InMemoryKeySecretClient(options);
        var prov3 = new ClinicalEncryptionKeyProvisioner(client3, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var missingKeyResult = await prov3.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, keyVersion: 1u, keyFingerprint: expectedFp),
            options,
            CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.TerminalFailure, missingKeyResult.Outcome);
        Assert.Equal("CLINICAL_KEY_RECOVERY_REQUIRED", missingKeyResult.ErrorCode);
        Assert.Empty(client3.Data);

        // Case 4: Present + Different -> Rejects without overwriting
        var client4 = new InMemoryKeySecretClient(options);
        var differentKeyBase64 = ClinicalEncryptionKeyFingerprint.EncodeCanonicalBase64(Enumerable.Repeat((byte)0x42, 32).ToArray());
        client4.Data[entryKey] = differentKeyBase64;
        var prov4 = new ClinicalEncryptionKeyProvisioner(client4, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var mismatchResult = await prov4.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, keyVersion: 1u, keyFingerprint: expectedFp),
            options,
            CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.TerminalFailure, mismatchResult.Outcome);
        Assert.Equal("CLINICAL_KEY_FINGERPRINT_MISMATCH", mismatchResult.ErrorCode);
        Assert.Equal(differentKeyBase64, client4.Data[entryKey]);
        Assert.Equal(0, client4.ReplaceCalls);

        // Case 5: Absent + Existing -> Stops for reconciliation without overwriting or adopting
        var client5 = new InMemoryKeySecretClient(options);
        client5.Data[entryKey] = VectorBase64Key;
        var writer5 = new RecordingKeyEvidenceWriter();
        var prov5 = new ClinicalEncryptionKeyProvisioner(client5, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var reconcileResult = await prov5.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, writer: writer5),
            options,
            CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.TerminalFailure, reconcileResult.Outcome);
        Assert.Equal("CLINICAL_KEY_RECONCILIATION_REQUIRED", reconcileResult.ErrorCode);
        Assert.Equal(0, writer5.PersistCalls);
        Assert.Equal(0, client5.ReplaceCalls);
    }

    [Fact]
    public async Task KeyProvisioner_HandlesResourceVersionConflictAndLeaseLossAndPostFingerprintCrash()
    {
        var options = CreateClinicalOptions();
        var otherKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(VectorTenant3, 1u);

        // 1. ResourceVersion 409 Conflict retry succeeds and preserves concurrent entries from other tenants
        var conflictClient = new InMemoryKeySecretClient(options)
        {
            ConflictsRemaining = 1,
            OnConflictAction = data => data[otherKey] = VectorBase64Key
        };
        var writer = new RecordingKeyEvidenceWriter();
        var provisioner = new ClinicalEncryptionKeyProvisioner(conflictClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var conflictResult = await provisioner.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, writer: writer),
            options,
            CancellationToken.None);

        Assert.Equal(ClinicalKeyProvisioningOutcome.Ready, conflictResult.Outcome);
        Assert.Equal(2, conflictClient.ReplaceCalls);
        Assert.Equal(VectorBase64Key, conflictClient.Data[otherKey]);
        Assert.True(conflictClient.Data.ContainsKey(ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(VectorTenant1, 1u)));

        // 2. Lease lost when persisting fingerprint prevents writing to Kubernetes Secret
        var leaseLostClient = new InMemoryKeySecretClient(options);
        var leaseLostWriter = new RecordingKeyEvidenceWriter { OutcomeToReturn = ClinicalKeyEvidencePersistStatus.LeaseLost };
        var leaseLostProvisioner = new ClinicalEncryptionKeyProvisioner(leaseLostClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var leaseLostResult = await leaseLostProvisioner.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, writer: leaseLostWriter),
            options,
            CancellationToken.None);

        Assert.Equal(ClinicalKeyProvisioningOutcome.LeaseLost, leaseLostResult.Outcome);
        Assert.Equal(0, leaseLostClient.ReplaceCalls);
        Assert.Empty(leaseLostClient.Data);

        // 3. Failure window: timeout writing K8s after fingerprint persisted -> UncertainTimeout, preserves durable evidence, does NOT regenerate
        var timeoutClient = new InMemoryKeySecretClient(options) { TimeoutOnReplace = true };
        var persistentWriter = new RecordingKeyEvidenceWriter();
        var timeoutProvisioner = new ClinicalEncryptionKeyProvisioner(timeoutClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var timeoutResult = await timeoutProvisioner.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, writer: persistentWriter),
            options,
            CancellationToken.None);

        Assert.Equal(ClinicalKeyProvisioningOutcome.UncertainTimeout, timeoutResult.Outcome);
        Assert.Equal("CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN", timeoutResult.ErrorCode);
        Assert.Equal(1, persistentWriter.PersistCalls);
        Assert.NotNull(persistentWriter.PersistedFingerprint);

        // Retry after durable fingerprint persisted while K8s write failed -> stops for recovery (no silent regeneration)
        timeoutClient.TimeoutOnReplace = false;
        var retryMissingK8s = await timeoutProvisioner.EnsureKeyProvisionedAsync(
            CreateContext(VectorTenant1, keyVersion: persistentWriter.PersistedVersion, keyFingerprint: persistentWriter.PersistedFingerprint),
            options,
            CancellationToken.None);
        Assert.Equal(ClinicalKeyProvisioningOutcome.TerminalFailure, retryMissingK8s.Outcome);
        Assert.Equal("CLINICAL_KEY_RECOVERY_REQUIRED", retryMissingK8s.ErrorCode);
    }

    private static ClinicalPreparationOptions CreateClinicalOptions()
        => new()
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = "SyntheticClinicalInternalKey123!",
            DeadlineSeconds = 60,
            KeyDistributionMaxConcurrencyRetries = 3,
            EncryptionKeySecret = new ServiceDistributionSecretOptions
            {
                Namespace = "saas-vital",
                Name = "clinical-tenant-keys"
            }
        };

    private static ProvisioningStageContext CreateContext(
        Guid tenantId,
        uint? keyVersion = null,
        byte[]? keyFingerprint = null,
        string? clinicalMigrationVersion = null,
        IClinicalKeyEvidenceWriter? writer = null)
        => new(
            Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            tenantId,
            "clinica-crypto-01",
            "Clinica Cripto",
            "req-crypto-01",
            "Admin Cripto",
            "admin@crypto.test",
            ProvisioningStage.ClinicalPreparation,
            RequiresVerification: false,
            AttemptCount: 1,
            InfrastructureResourceRef: $"saas-tenant-databases/pg-{tenantId:N}@11111111-1111-1111-1111-111111111111",
            ClinicalMigrationVersion: clinicalMigrationVersion,
            InitialAdminAccountId: null,
            ClinicalEncryptionKeyVersion: keyVersion,
            ClinicalEncryptionKeyFingerprint: keyFingerprint,
            KeyEvidenceWriter: writer);

    private sealed class RecordingKeyEvidenceWriter : IClinicalKeyEvidenceWriter
    {
        public ClinicalKeyEvidencePersistStatus OutcomeToReturn { get; init; } = ClinicalKeyEvidencePersistStatus.Persisted;
        public int PersistCalls { get; private set; }
        public uint? PersistedVersion { get; private set; }
        public byte[]? PersistedFingerprint { get; private set; }

        public Task<ClinicalKeyEvidencePersistStatus> TryPersistAsync(
            uint keyVersion,
            ReadOnlyMemory<byte> fingerprint,
            CancellationToken cancellationToken)
        {
            PersistCalls++;
            if (OutcomeToReturn == ClinicalKeyEvidencePersistStatus.Persisted)
            {
                PersistedVersion = keyVersion;
                PersistedFingerprint = fingerprint.ToArray();
            }

            return Task.FromResult(OutcomeToReturn);
        }
    }

    private sealed class InMemoryKeySecretClient(ClinicalPreparationOptions options)
        : ICloudNativePgServiceDatabaseResourcesClient
    {
        private int _resourceVersion = 1;
        public Dictionary<string, string> Data { get; } = new(StringComparer.Ordinal);
        public int ReplaceCalls { get; private set; }
        public int ConflictsRemaining { get; set; }
        public bool TimeoutOnReplace { get; set; }
        public Action<Dictionary<string, string>>? OnConflictAction { get; set; }

        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> GetSecretAsync(
            string @namespace,
            string name,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(@namespace, options.EncryptionKeySecret.Namespace, StringComparison.Ordinal)
                || !string.Equals(name, options.EncryptionKeySecret.Name, StringComparison.Ordinal))
            {
                return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(KubernetesResourceCallStatus.NotFound));
            }

            var snapshot = new KubernetesSecretSnapshot(
                name,
                @namespace,
                "sec-uid-1",
                _resourceVersion.ToString(),
                ServiceDatabaseTarget.OpaqueSecretType,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CloudNativePgClusterSpec.ManagedByLabelKey] = CloudNativePgClusterSpec.ManagedByLabelValue,
                    [ServiceDatabaseTarget.PurposeLabelKey] = ClinicalEncryptionKeyFingerprint.EncryptionKeyPurposeLabelValue,
                    [ServiceDatabaseTarget.ServiceLabelKey] = ServiceDatabaseTarget.Clinical.ServiceKey
                },
                new Dictionary<string, string>(StringComparer.Ordinal),
                new Dictionary<string, string>(Data, StringComparer.Ordinal));

            return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                KubernetesResourceCallStatus.Found,
                Snapshot: snapshot));
        }

        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> ReplaceSecretDataAsync(
            string @namespace,
            string name,
            KubernetesSecretSnapshot existingSnapshot,
            IReadOnlyDictionary<string, string> updatedData,
            CancellationToken cancellationToken)
        {
            ReplaceCalls++;
            if (TimeoutOnReplace)
            {
                return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                    KubernetesResourceCallStatus.TimeoutUncertain,
                    ErrorCode: "CNPG_API_TIMEOUT_UNCERTAIN",
                    ErrorSummary: "Simulated timeout"));
            }

            if (ConflictsRemaining > 0)
            {
                ConflictsRemaining--;
                _resourceVersion++;
                OnConflictAction?.Invoke(Data);
                return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                    KubernetesResourceCallStatus.Conflict));
            }

            if (!string.Equals(existingSnapshot.ResourceVersion, _resourceVersion.ToString(), StringComparison.Ordinal))
            {
                return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                    KubernetesResourceCallStatus.Conflict));
            }

            _resourceVersion++;
            Data.Clear();
            foreach (var entry in updatedData)
            {
                Data[entry.Key] = entry.Value;
            }

            return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                KubernetesResourceCallStatus.Replaced,
                Snapshot: existingSnapshot with
                {
                    ResourceVersion = _resourceVersion.ToString(),
                    Data = new Dictionary<string, string>(Data, StringComparer.Ordinal)
                }));
        }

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
