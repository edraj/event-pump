using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EventPump.Config;

/// <summary>
/// SPEC §12: one entry of `destinations.amplitude.normalize_values`. Rewrites a
/// property's string value on the way to Amplitude only, so dashboards group on
/// a stable form while every other destination keeps the label as sent.
/// Keyed by canonical property name; off unless the tenant lists the key.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ValueNormalization
{
    /// <summary>`lower`: trim and lowercase. `snake`: lowercase, every run of
    /// characters that are not letters or digits becomes one `_`.</summary>
    [JsonPropertyName("case")]
    public string Case { get; set; } = "";

    /// <summary>`snake` only: also break before an uppercase letter that follows
    /// a lowercase letter or digit (`priceHighToLow` → `price_high_to_low`).
    /// Off by default, since it splits brand labels like `OnePlus`.</summary>
    [JsonPropertyName("split_camel_case")]
    public bool SplitCamelCase { get; set; }

    /// <summary>A regex whose first match is removed before the case rule,
    /// e.g. `-[a-z0-9]{5}$` for a slug's random tag. Only text it matches
    /// goes, so labels it doesn't match keep their hyphens.</summary>
    [JsonPropertyName("strip_suffix")]
    public string? StripSuffix { get; set; }

    /// <summary>Exact substitutions applied after the case rule, keyed by the
    /// normalized value (`{"profile": "account"}`).</summary>
    [JsonPropertyName("map")]
    public Dictionary<string, string>? Map { get; set; }

    private Regex? _stripSuffix;

    /// <summary>
    /// The normalized value, or null to send the raw value unchanged: a
    /// normalization that leaves nothing would collapse distinct labels into
    /// one empty string on Amplitude.
    /// </summary>
    public string? Apply(string raw)
    {
        var normalized = Normalize(raw);
        if (normalized.Length == 0) return null;
        return Map is not null && Map.TryGetValue(normalized, out var mapped) ? mapped : normalized;
    }

    private string Normalize(string raw)
    {
        var value = raw;
        if (_stripSuffix is { } suffix)
        {
            try
            {
                var stripped = suffix.Replace(value, "", 1);
                if (!string.IsNullOrWhiteSpace(stripped)) value = stripped;
            }
            catch (RegexMatchTimeoutException)
            {
                // Pathological input against the operator's pattern: keep the value whole.
            }
        }
        return Case == "lower" ? value.Trim().ToLowerInvariant() : ToSnake(value, SplitCamelCase);
    }

    /// <summary>Plan-load validation (SPEC §12); compiles `strip_suffix` once.</summary>
    internal void Validate(string path)
    {
        if (Case is not ("lower" or "snake"))
            throw new InvalidDataException($"tracking plan: {path}.case must be lower|snake");
        if (SplitCamelCase && Case != "snake")
            throw new InvalidDataException($"tracking plan: {path}.split_camel_case is only valid with case snake");
        if (StripSuffix is { } pattern)
        {
            try
            {
                _stripSuffix = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException($"tracking plan: {path}.strip_suffix is not a valid regex: {ex.Message}", ex);
            }
        }
        foreach (var (from, to) in Map ?? [])
        {
            // Values are normalized before the lookup, so a key in any other
            // form ("Profile") could never match and the remap would be silently off.
            if (Normalize(from) is var normalized && normalized != from)
                throw new InvalidDataException(
                    $"tracking plan: {path}.map key '{from}' can never match: values are normalized first " +
                    $"(it would become '{normalized}')");
            if (string.IsNullOrEmpty(to))
                throw new InvalidDataException($"tracking plan: {path}.map value for '{from}' must not be empty");
        }
    }

    private static string ToSnake(string input, bool splitCamelCase)
    {
        var sb = new StringBuilder(input.Length + 4);
        var pendingSeparator = false;
        var afterLowerOrDigit = false;
        foreach (var rune in input.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (!IsWordPart(category))
            {
                pendingSeparator = true;
                afterLowerOrDigit = false;
                continue;
            }
            var camelBreak = splitCamelCase && category == UnicodeCategory.UppercaseLetter && afterLowerOrDigit;
            if (sb.Length > 0 && (pendingSeparator || camelBreak)) sb.Append('_');
            pendingSeparator = false;
            sb.Append(Rune.ToLowerInvariant(rune).ToString());
            afterLowerOrDigit = category is UnicodeCategory.LowercaseLetter or UnicodeCategory.DecimalDigitNumber;
        }
        return sb.ToString();
    }

    // Letters and digits in any script, plus combining marks so an Arabic
    // word with its diacritics stays one word.
    private static bool IsWordPart(UnicodeCategory category) => category is
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
        or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
        or UnicodeCategory.DecimalDigitNumber;
}

/// <summary>
/// SPEC §12: `destinations.amplitude.items`. Lifts the listed events' product
/// keys into Amplitude's `items[]`. Off unless the tenant sets it.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ItemsShaping
{
    /// <summary>Events carrying one product as flat keys (`product_id`, `price`, …).</summary>
    [JsonPropertyName("single_item_events")]
    public string[] SingleItemEvents { get; set; } = [];

    /// <summary>Events carrying a `products` list of objects (`[{product_id, price, …}, …]`),
    /// or, from earlier producers, parallel arrays (`product_ids[i]`, `prices[i]`, …).</summary>
    [JsonPropertyName("multi_item_events")]
    public string[] MultiItemEvents { get; set; } = [];

    /// <summary>Event-level properties copied into every item as `item_category`,
    /// `item_category2`, … in order; the product's own category fills the next
    /// level. Empty: the product's category is `item_category`.</summary>
    [JsonPropertyName("item_category_keys")]
    public string[] ItemCategoryKeys { get; set; } = [];

    // The GA4 item schema these keys follow stops at item_category5.
    internal const int MaxCategoryLevels = 5;
}
