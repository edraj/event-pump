using System.Text.Json;
using EventPump.Config;

namespace EventPump.Senders;

/// <summary>
/// SPEC §12: applies a tenant's `destinations.amplitude.normalize_values` on
/// the way out to Amplitude, so its dashboards group on a stable form of a
/// label (lowercase, snake_case) while MoEngage, Adjust, GA4 and Meta keep the
/// label as sent. Rules are keyed by canonical property name and run before the
/// plan's rename (SPEC §6.2 R3). A tenant without the block sends values
/// unchanged.
/// </summary>
public static class AmplitudeValueNormalizer
{
    /// <summary>
    /// The normalized string for <paramref name="canonicalKey"/>'s value, or
    /// null to pass the value through unchanged: no rule for the key, a value
    /// that is not a string, or a rule that would leave nothing of it.
    /// </summary>
    public static string? NormalizeOrNull(
        IReadOnlyDictionary<string, ValueNormalization>? rules, string canonicalKey, JsonElement value)
    {
        if (rules is null || !rules.TryGetValue(canonicalKey, out var rule)) return null;
        if (value.ValueKind != JsonValueKind.String) return null;
        return rule.Apply(value.GetString()!);
    }
}
