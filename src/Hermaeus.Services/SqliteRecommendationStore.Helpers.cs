using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Services;

public sealed partial class SqliteRecommendationStore
{
    private ConfigurationRecommendation Prepare(ConfigurationRecommendation recommendation)
    {
        ValidateOpaque(recommendation.Id, nameof(recommendation.Id));
        ValidateOpaque(recommendation.TargetIdentity, nameof(recommendation.TargetIdentity));
        ValidateOpaque(recommendation.CurrentConfigurationIdentity, nameof(recommendation.CurrentConfigurationIdentity));
        ValidateOpaque(recommendation.RuleId, nameof(recommendation.RuleId));
        ValidateOpaque(recommendation.ReasonCode, nameof(recommendation.ReasonCode));
        var patch = RecommendationPatch.Create(
            recommendation.ProposedPatch.TargetDomain,
            recommendation.ProposedPatch.CanonicalJson);
        if (!string.Equals(patch.Sha256, recommendation.ProposedPatch.Sha256, StringComparison.Ordinal))
            throw new InvalidOperationException("Recommendation patch identity does not match its canonical content.");
        if (Encoding.UTF8.GetByteCount(patch.CanonicalJson) > MaximumPayloadBytes)
            throw new InvalidOperationException("Recommendation patch exceeds the persistence bound.");
        var evidence = recommendation.Evidence.Select(Prepare).ToArray();
        var conditions = recommendation.Conditions
            .Select(value => Prepare((value.Code, value.Value), nameof(recommendation.Conditions)))
            .Select(value => new RecommendationCondition(value.Code, value.Value))
            .ToArray();
        var tradeoffs = recommendation.Tradeoffs
            .Select(value => Prepare((value.Code, value.Value), nameof(recommendation.Tradeoffs)))
            .Select(value => new RecommendationTradeoff(value.Code, value.Value))
            .ToArray();
        return recommendation with
        {
            ProposedPatch = patch,
            Evidence = evidence,
            Conditions = conditions,
            Tradeoffs = tradeoffs
        };
    }

    private RecommendationEvidenceReference Prepare(RecommendationEvidenceReference value)
    {
        ValidateOpaque(value.EvidenceId, nameof(value.EvidenceId));
        ValidateToken(value.EvidenceKind, nameof(value.EvidenceKind), 96);
        if (value.MaximumAge is { } maximumAge
            && (maximumAge <= TimeSpan.Zero || maximumAge > TimeSpan.FromDays(365)))
            throw new ArgumentOutOfRangeException(nameof(value.MaximumAge));
        return value with { ObservedAtUtc = value.ObservedAtUtc.ToUniversalTime() };
    }

    private (string Code, string Value) Prepare((string Code, string Value) value, string field)
    {
        ValidateToken(value.Code, field, 96);
        var redacted = _redaction.Redact(value.Value ?? string.Empty) ?? string.Empty;
        if (redacted.Length > 1024)
            throw new InvalidOperationException($"Recommendation {field} value exceeds the persistence bound.");
        return (value.Code.Trim(), redacted);
    }

    private static RecommendationDecisionRecord Prepare(RecommendationDecisionRecord value)
    {
        ValidateOpaque(value.Id, nameof(value.Id));
        ValidateOpaque(value.RecommendationId, nameof(value.RecommendationId));
        ValidateToken(value.Actor, nameof(value.Actor), 96);
        if (value.ExpectedCurrentConfigurationIdentity is not null)
            ValidateOpaque(value.ExpectedCurrentConfigurationIdentity, nameof(value.ExpectedCurrentConfigurationIdentity));
        ValidateToken(value.ResultCode, nameof(value.ResultCode), 128);
        return value with { CreatedAtUtc = value.CreatedAtUtc.ToUniversalTime() };
    }

    private static RecommendationRollbackRecord Prepare(RecommendationRollbackRecord value)
    {
        ValidateOpaque(value.Id, nameof(value.Id));
        ValidateOpaque(value.RecommendationId, nameof(value.RecommendationId));
        var canonical = ExperienceJson.CanonicalizeJson(value.PreImageJson);
        if (Encoding.UTF8.GetByteCount(canonical) > MaximumPayloadBytes)
            throw new InvalidOperationException("Recommendation rollback exceeds the persistence bound.");
        return value with
        {
            PreImageJson = canonical,
            PreImageHash = ExperienceJson.Hash(canonical),
            PostApplyConfigurationIdentity = ValidateOpaque(value.PostApplyConfigurationIdentity, nameof(value.PostApplyConfigurationIdentity)),
            CreatedAtUtc = value.CreatedAtUtc.ToUniversalTime()
        };
    }

    private static void AddOptional(SqliteCommand command, ICollection<string> clauses, string column, string parameter, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        clauses.Add($"{column}={parameter}");
        Add(command, parameter, ValidateOpaque(value, column));
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string ValidateOpaque(string? value, string field)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > 256 || trimmed.Any(char.IsWhiteSpace)
            || trimmed.Contains('/') || trimmed.Contains('\\'))
            throw new ArgumentException($"Recommendation {field} must be a path-free opaque value.", field);
        return trimmed;
    }

    private static string ValidateToken(string? value, string field, int maximum)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maximum || trimmed.Any(character =>
            !char.IsLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
            throw new ArgumentException($"Recommendation {field} must be a bounded token.", field);
        return trimmed;
    }

    private static DateTime ParseUtc(string value) =>
        DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await EnableForeignKeysAsync(connection, ct);
        return connection;
    }

    private static async Task EnableForeignKeysAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON";
        await command.ExecuteNonQueryAsync(ct);
    }
}
