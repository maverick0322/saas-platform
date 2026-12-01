using System.Text.RegularExpressions;

namespace Saas.Platform.Api.Domain;

/// <summary>
/// Plan comercial mínimo del catálogo global de Platform (PLAT-07).
/// Su código y capacidad máxima son inmutables tras su creación para el alcance del MVP.
/// </summary>
public sealed partial class Plan
{
    public const int CodeMinLength = 2;
    public const int CodeMaxLength = 64;
    public const int NameMinLength = 2;
    public const int NameMaxLength = 150;
    public const int MinMaxActiveAccounts = 1;

    private Plan()
    {
    }

    private Plan(
        Guid id,
        string code,
        string name,
        int maxActiveAccounts,
        DateTimeOffset createdAtUtc)
    {
        Id = id;
        Code = code;
        Name = name;
        MaxActiveAccounts = maxActiveAccounts;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Code { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public int MaxActiveAccounts { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public static bool TryCreate(
        string? code,
        string? name,
        int? maxActiveAccounts,
        DateTimeOffset createdAtUtc,
        out Plan? plan,
        out IReadOnlyList<TenantValidationError> errors)
    {
        var validationErrors = new List<TenantValidationError>();

        var normalizedCode = NormalizeCode(code);
        if (string.IsNullOrEmpty(normalizedCode))
        {
            validationErrors.Add(new TenantValidationError(
                nameof(Code),
                "required",
                "Code is required."));
        }
        else if (normalizedCode.Length < CodeMinLength || normalizedCode.Length > CodeMaxLength)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(Code),
                "length",
                $"Code must be between {CodeMinLength} and {CodeMaxLength} characters."));
        }
        else if (!CodeRegex().IsMatch(normalizedCode))
        {
            validationErrors.Add(new TenantValidationError(
                nameof(Code),
                "format",
                "Code must use lowercase ASCII letters, digits, and single internal hyphens (without dots or spaces)."));
        }

        var normalizedName = AdministrativeValidation.ValidatePersonOrEntityName(
            name,
            nameof(Name),
            "Name",
            NameMinLength,
            NameMaxLength,
            validationErrors);

        if (maxActiveAccounts is null)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "required",
                "MaxActiveAccounts is required."));
        }
        else if (maxActiveAccounts.Value < MinMaxActiveAccounts)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "range",
                $"MaxActiveAccounts must be at least {MinMaxActiveAccounts}."));
        }

        if (validationErrors.Count > 0)
        {
            plan = null;
            errors = validationErrors;
            return false;
        }

        var utcNow = createdAtUtc.ToUniversalTime();
        plan = new Plan(
            id: Guid.CreateVersion7(utcNow),
            code: normalizedCode,
            name: normalizedName,
            maxActiveAccounts: maxActiveAccounts!.Value,
            createdAtUtc: utcNow);

        errors = [];
        return true;
    }

    public static string NormalizeCode(string? value) =>
        value?.Trim().ToLowerInvariant() ?? string.Empty;

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();
}
