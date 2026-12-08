using System.Text;
using System.Text.Json;

namespace EventPump.Senders;

/// <summary>
/// Normalises specific property VALUES on the way out to Amplitude so
/// dashboards see the TSD stable-key contract (lowercase, snake_case where
/// appropriate). Scope is limited to Amplitude because MoEngage / Adjust
/// / GA4 either use their own catalogues or want the human-readable label
/// for message copy — splitting the normalisation here keeps the raw
/// value on the wire for them while Amplitude gets the stable form.
///
/// Only an allowlist of property keys is transformed (key match is on the
/// destination key, i.e. after <see cref="TrackingPlan.ResolvePropertiesJson"/>
/// has renamed canonical → Amplitude). Keys outside the allowlist, and
/// values that are not strings, pass through unchanged — this protects
/// free-form inputs like <c>search_term</c>, numeric fields, and
/// identifiers from accidental transforms.
/// </summary>
public static class AmplitudeValueNormalizer
{
    private enum Kind
    {
        /// <summary>Lowercase only. For single-word tokens whose TSD form
        /// is just the lowercase of the UI label (e.g. "WishList" →
        /// "wishlist", "Brands" → "brands", "Baghdad" → "baghdad").</summary>
        LowerOnly,
        /// <summary>Lowercase + non-alphanumeric → '_', with camelCase split
        /// on uppercase boundaries (e.g. "priceHighToLow" → "price_high_to_low",
        /// "Home Security" → "home_security", "zain-products-eg852" →
        /// "zain_products_eg852").</summary>
        LowerSnake,
        /// <summary>Drop everything from the last '-' onward, then apply
        /// LowerSnake to the remainder. Handles the dmart slug convention
        /// used on brand shortnames, where a human-readable base is
        /// joined to a random disambiguation tag with a hyphen
        /// (e.g. "hisense-ejjpp" → "hisense"). A value with no hyphen
        /// passes through to LowerSnake unchanged ("Samsung" → "samsung").
        /// </summary>
        LowerSnakeStripSuffix,
    }

    private static readonly Dictionary<string, Kind> Rules = new(StringComparer.Ordinal)
    {
        ["tab_name"] = Kind.LowerOnly,
        ["click_text"] = Kind.LowerOnly,
        ["sort_type"] = Kind.LowerSnake,
        ["category_name"] = Kind.LowerSnake,
        ["collection_name"] = Kind.LowerSnake,
        ["banner_name"] = Kind.LowerSnake,
        ["brand_name"] = Kind.LowerSnakeStripSuffix,
        ["seller_name"] = Kind.LowerSnake,
        ["default_state_name"] = Kind.LowerOnly,
    };

    /// <summary>
    /// Post-normalisation value substitutions, applied after the kind
    /// transform. Used for semantic remaps that can't be expressed as a
    /// mechanical case change (e.g. bottom-nav "Profile" screen becomes
    /// "account" in the Amplitude dashboard, because the dashboard groups
    /// the tab under the Account label the user sees).
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> Remaps = new(StringComparer.Ordinal)
    {
        ["tab_name"] = new(StringComparer.Ordinal)
        {
            ["profile"] = "account",
        },
    };

    /// <summary>
    /// Returns the normalised string for <paramref name="key"/>'s value, or
    /// null when the value should pass through unchanged. Null covers three
    /// cases: the key is not in the allowlist; the value is not a string;
    /// the string was empty.
    /// </summary>
    public static string? NormalizeOrNull(string key, JsonElement value)
    {
        if (!Rules.TryGetValue(key, out var kind)) return null;
        if (value.ValueKind != JsonValueKind.String) return null;
        var raw = value.GetString();
        if (string.IsNullOrEmpty(raw)) return null;
        var transformed = kind switch
        {
            Kind.LowerOnly => raw.ToLowerInvariant(),
            Kind.LowerSnake => ToLowerSnake(raw),
            Kind.LowerSnakeStripSuffix => ToLowerSnake(StripLastDashSegment(raw)),
            _ => raw,
        };
        if (Remaps.TryGetValue(key, out var remap) && remap.TryGetValue(transformed, out var mapped))
            return mapped;
        return transformed;
    }

    /// <summary>
    /// Drops the final hyphen-separated segment of [input] (the dmart
    /// disambiguation tag). "hisense-ejjpp" → "hisense"; "samsung" (no
    /// hyphen) passes through. A one-segment input like "-ejjpp" returns
    /// empty, which <see cref="NormalizeOrNull"/> downstream treats like
    /// a trimmed string.
    /// </summary>
    private static string StripLastDashSegment(string input)
    {
        var lastDash = input.LastIndexOf('-');
        return lastDash < 0 ? input : input[..lastDash];
    }

    private static string ToLowerSnake(string input)
    {
        var sb = new StringBuilder(input.Length + 4);
        char prev = '\0';
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            bool isUpper = c >= 'A' && c <= 'Z';
            bool isLower = c >= 'a' && c <= 'z';
            bool isDigit = c >= '0' && c <= '9';
            if (isUpper)
            {
                // Split camelCase on the uppercase boundary: an uppercase
                // that follows a lowercase or digit gets a leading '_' so
                // "priceHighToLow" becomes "price_high_to_low". A leading
                // uppercase ("Brands") just lowercases.
                if (sb.Length > 0 && (prev >= 'a' && prev <= 'z' || prev >= '0' && prev <= '9'))
                    sb.Append('_');
                sb.Append((char)(c + 32));
                prev = c;
                continue;
            }
            if (isLower || isDigit)
            {
                sb.Append(c);
                prev = c;
                continue;
            }
            // Anything else (space, '-', punctuation) collapses to a single
            // separating '_'. A leading separator is skipped so the result
            // doesn't start with '_'.
            if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
            prev = '_';
        }
        // Trim any trailing separator.
        while (sb.Length > 0 && sb[^1] == '_') sb.Length--;
        return sb.ToString();
    }
}
