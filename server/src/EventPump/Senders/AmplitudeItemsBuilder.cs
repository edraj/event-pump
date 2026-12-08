using System.Text.Json;

namespace EventPump.Senders;

/// <summary>
/// Reshapes an ecommerce event's flat property bag into the TSD-standard
/// <c>items[]</c> array shape on the way out to Amplitude only. Mobile
/// continues to emit flat keys (<c>product_id</c>, <c>brand_name</c>, …);
/// AmplitudeSender calls this helper to lift those into a nested
/// <c>items[0]</c> object with GA4-style <c>item_*</c> keys, and the flat
/// keys are dropped from the top-level payload. MoEngage / Adjust / GA4
/// still see the flat shape — they do not go through this path.
///
/// Scope today: single-item events (one product per emit). Multi-item
/// events (place_order, review_order) use parallel arrays and need a
/// separate assembler.
/// </summary>
public static class AmplitudeItemsBuilder
{
    /// <summary>
    /// Canonical event names (as emitted by the mobile app) that carry
    /// one ecommerce product and should be reshaped into items[].
    /// </summary>
    private static readonly HashSet<string> SingleItemEvents = new(StringComparer.Ordinal)
    {
        "view_product",
        "select_product",
        "add_to_cart",
        "remove_from_cart",
        "add_to_wishlist",
        "remove_from_wishlist",
        "increment_cart_item",
        "decrement_cart_item",
    };

    /// <summary>
    /// Flat canonical property keys and the item_ key they become inside
    /// <c>items[0]</c>. Keys not listed here stay at the top level of the
    /// Amplitude payload (<c>currency</c>, <c>value</c>, <c>item_list_id</c>,
    /// <c>item_list_name</c>, <c>link</c>, <c>in_stock</c>, <c>is_favorite</c>,
    /// and the common-block keys).
    /// </summary>
    private static readonly Dictionary<string, string> FlatToItemKey = new(StringComparer.Ordinal)
    {
        ["product_id"] = "item_id",
        ["product_name"] = "item_name",
        ["product_slug"] = "item_slug",
        ["brand_id"] = "item_brand_id",
        ["brand_name"] = "item_brand",
        ["seller_id"] = "item_seller_id",
        ["seller_name"] = "item_seller",
        ["category_id"] = "item_category_id",
        ["category_name"] = "item_category3",
        ["price"] = "price",
        ["variant_key"] = "item_variant",
        ["variant_name"] = "item_variant_name",
        ["color"] = "item_color",
        ["storage"] = "item_storage",
    };

    public static bool AppliesTo(string canonicalEventName) =>
        SingleItemEvents.Contains(canonicalEventName);

    public static bool IsItemKey(string canonicalKey) =>
        FlatToItemKey.ContainsKey(canonicalKey);

    /// <summary>
    /// Writes an <c>items</c> array holding a single item object built from
    /// flat property keys on <paramref name="eventProperties"/>. Each item
    /// also carries <c>item_category</c> = journey_name and
    /// <c>item_category2</c> = sub_journey_name per TSD, so Amplitude
    /// dashboards can segment catalog by funnel without reading the
    /// event-level block. Values pass through
    /// <see cref="AmplitudeValueNormalizer"/> with the canonical key so the
    /// stable-key contract still applies (brand_name suffix strip, etc.).
    /// </summary>
    public static void WriteItemsArray(Utf8JsonWriter writer, JsonElement eventProperties)
    {
        string? journeyName = null;
        string? subJourneyName = null;
        if (eventProperties.ValueKind == JsonValueKind.Object)
        {
            if (eventProperties.TryGetProperty("journey_name", out var j) && j.ValueKind == JsonValueKind.String)
                journeyName = j.GetString();
            if (eventProperties.TryGetProperty("sub_journey_name", out var sj) && sj.ValueKind == JsonValueKind.String)
                subJourneyName = sj.GetString();
        }

        writer.WritePropertyName("items");
        writer.WriteStartArray();
        writer.WriteStartObject();

        if (journeyName is not null) writer.WriteString("item_category", journeyName);
        if (subJourneyName is not null) writer.WriteString("item_category2", subJourneyName);

        if (eventProperties.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in eventProperties.EnumerateObject())
            {
                if (!FlatToItemKey.TryGetValue(prop.Name, out var itemKey)) continue;
                var normalized = AmplitudeValueNormalizer.NormalizeOrNull(prop.Name, prop.Value);
                if (normalized is not null)
                {
                    writer.WriteString(itemKey, normalized);
                }
                else
                {
                    writer.WritePropertyName(itemKey);
                    prop.Value.WriteTo(writer);
                }
            }
        }

        // Single-item events default quantity to 1 (view/select/add-one).
        // increment / decrement events emit the delta on their own key at
        // the top level if present; the item still represents one product.
        writer.WriteNumber("quantity", 1);

        writer.WriteEndObject();
        writer.WriteEndArray();
    }
}
