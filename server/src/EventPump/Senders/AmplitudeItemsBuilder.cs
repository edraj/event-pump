using System.Text.Json;

namespace EventPump.Senders;

/// <summary>
/// Reshapes an ecommerce event's flat property bag into the TSD-standard
/// <c>items[]</c> array shape on the way out to Amplitude only. Mobile
/// continues to emit flat keys (<c>product_id</c>, <c>brand_name</c>, …)
/// for single-item events and flat parallel arrays (<c>product_ids</c>,
/// <c>brand_names</c>, …) for multi-item list events; AmplitudeSender
/// calls this helper to lift those into a nested <c>items[]</c> array
/// with GA4-style <c>item_*</c> keys, and the flat keys are dropped from
/// the top-level payload. MoEngage / Adjust / GA4 still see the flat
/// shape — they do not go through this path.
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
    /// Canonical event names that carry an index-aligned list of products as
    /// parallel scalar arrays (<c>product_ids[i]</c>, <c>brand_names[i]</c>,
    /// …). Each index becomes one entry in the Amplitude <c>items[]</c>
    /// array.
    /// </summary>
    private static readonly HashSet<string> MultiItemEvents = new(StringComparer.Ordinal)
    {
        "view_wishlist",
        "view_cart",
        "start_checkout",
        "choose_shipping_address",
        "choose_payment_method",
        "attempt_payment",
        "place_order",
    };

    /// <summary>
    /// Flat canonical property keys (single-item path) and the item_ key
    /// they become inside <c>items[0]</c>. Keys not listed here stay at
    /// the top level of the Amplitude payload (<c>currency</c>,
    /// <c>value</c>, <c>item_list_id</c>, <c>item_list_name</c>,
    /// <c>link</c>, <c>in_stock</c>, <c>is_favorite</c>, and the common-
    /// block keys).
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

    /// <summary>
    /// Parallel-array property keys (multi-item path), the singular
    /// canonical key used to pick up the right normaliser rule for each
    /// element (<c>brand_names[i]</c> normalises as <c>brand_name</c>),
    /// and the item_ key they become inside every <c>items[i]</c>.
    /// </summary>
    private static readonly Dictionary<string, (string SingularKey, string ItemKey)> ArrayFlatToItemKey =
        new(StringComparer.Ordinal)
        {
            ["product_ids"] = ("product_id", "item_id"),
            ["product_names"] = ("product_name", "item_name"),
            ["brand_ids"] = ("brand_id", "item_brand_id"),
            ["brand_names"] = ("brand_name", "item_brand"),
            ["seller_ids"] = ("seller_id", "item_seller_id"),
            ["seller_names"] = ("seller_name", "item_seller"),
            ["category_ids"] = ("category_id", "item_category_id"),
            ["category_names"] = ("category_name", "item_category3"),
            ["prices"] = ("price", "price"),
            ["quantities"] = ("quantity", "quantity"),
            ["variant_keys"] = ("variant_key", "item_variant"),
            ["variant_names"] = ("variant_name", "item_variant_name"),
            ["colors"] = ("color", "item_color"),
            ["storages"] = ("storage", "item_storage"),
            ["links"] = ("link", "item_link"),
        };

    public static bool AppliesTo(string canonicalEventName) =>
        SingleItemEvents.Contains(canonicalEventName)
        || MultiItemEvents.Contains(canonicalEventName);

    /// <summary>
    /// True when the top-level key should be stripped from the Amplitude
    /// event_properties — because its contents are being lifted into
    /// items[] by one of the builder paths. Picks the right lookup table
    /// based on whether the event is single-item or multi-item.
    /// </summary>
    public static bool IsItemKey(string canonicalEventName, string canonicalKey)
    {
        if (SingleItemEvents.Contains(canonicalEventName))
            return FlatToItemKey.ContainsKey(canonicalKey);
        if (MultiItemEvents.Contains(canonicalEventName))
            return ArrayFlatToItemKey.ContainsKey(canonicalKey);
        return false;
    }

    /// <summary>
    /// Writes an <c>items</c> array for Amplitude. For a single-item event
    /// the array holds one object built from the flat keys; for a multi-
    /// item event it holds one object per index of the parallel arrays
    /// (<c>product_ids[i]</c>, <c>brand_names[i]</c>, …). Each item
    /// carries <c>item_category</c> = journey_name and
    /// <c>item_category2</c> = sub_journey_name per TSD, so Amplitude
    /// dashboards can segment catalog by funnel without reading the
    /// event-level block. Values pass through
    /// <see cref="AmplitudeValueNormalizer"/> with the singular canonical
    /// key so the stable-key contract (brand_name suffix strip, …) still
    /// applies inside items[].
    /// </summary>
    public static void WriteItemsArray(Utf8JsonWriter writer, string canonicalEventName, JsonElement eventProperties)
    {
        var (journeyName, subJourneyName) = ReadJourney(eventProperties);

        writer.WritePropertyName("items");
        writer.WriteStartArray();

        if (SingleItemEvents.Contains(canonicalEventName))
        {
            WriteSingleItem(writer, eventProperties, journeyName, subJourneyName);
        }
        else if (MultiItemEvents.Contains(canonicalEventName))
        {
            WriteZippedItems(writer, eventProperties, journeyName, subJourneyName);
        }

        writer.WriteEndArray();
    }

    private static (string? Journey, string? SubJourney) ReadJourney(JsonElement eventProperties)
    {
        if (eventProperties.ValueKind != JsonValueKind.Object) return (null, null);
        string? journey = null;
        string? subJourney = null;
        if (eventProperties.TryGetProperty("journey_name", out var j) && j.ValueKind == JsonValueKind.String)
            journey = j.GetString();
        if (eventProperties.TryGetProperty("sub_journey_name", out var sj) && sj.ValueKind == JsonValueKind.String)
            subJourney = sj.GetString();
        return (journey, subJourney);
    }

    private static void WriteSingleItem(
        Utf8JsonWriter writer, JsonElement eventProperties, string? journeyName, string? subJourneyName)
    {
        writer.WriteStartObject();
        if (journeyName is not null) writer.WriteString("item_category", journeyName);
        if (subJourneyName is not null) writer.WriteString("item_category2", subJourneyName);

        if (eventProperties.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in eventProperties.EnumerateObject())
            {
                if (!FlatToItemKey.TryGetValue(prop.Name, out var itemKey)) continue;
                WriteItemField(writer, prop.Name, itemKey, prop.Value);
            }
        }

        // Single-item events default quantity to 1 (view/select/add-one).
        // increment / decrement events emit the delta on their own key at
        // the top level if present; the item still represents one product.
        writer.WriteNumber("quantity", 1);
        writer.WriteEndObject();
    }

    private static void WriteZippedItems(
        Utf8JsonWriter writer, JsonElement eventProperties, string? journeyName, string? subJourneyName)
    {
        // Gather every parallel array the event carries, each with the
        // singular canonical key (so the value normaliser rule fires) and
        // the item_ key it writes under. Mobile builds the arrays in one
        // loop so lengths match, but take the max defensively — a producer
        // with shorter arrays just gets missing fields past that length,
        // not a crash.
        var columns = new List<(string SingularKey, string ItemKey, JsonElement[] Elements)>();
        var itemCount = 0;
        if (eventProperties.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in eventProperties.EnumerateObject())
            {
                if (!ArrayFlatToItemKey.TryGetValue(prop.Name, out var entry)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                var elements = prop.Value.EnumerateArray().ToArray();
                columns.Add((entry.SingularKey, entry.ItemKey, elements));
                if (elements.Length > itemCount) itemCount = elements.Length;
            }
        }

        for (var i = 0; i < itemCount; i++)
        {
            writer.WriteStartObject();
            if (journeyName is not null) writer.WriteString("item_category", journeyName);
            if (subJourneyName is not null) writer.WriteString("item_category2", subJourneyName);

            var wroteQuantity = false;
            foreach (var (singularKey, itemKey, elements) in columns)
            {
                if (i >= elements.Length) continue;
                var element = elements[i];
                if (IsEmpty(element)) continue;
                WriteItemField(writer, singularKey, itemKey, element);
                if (itemKey == "quantity") wroteQuantity = true;
            }

            // Default quantity to 1 for list events (view_wishlist) that never
            // emit a quantities column. view_cart carries the real per-item
            // quantity through the quantities array.
            if (!wroteQuantity) writer.WriteNumber("quantity", 1);
            writer.WriteEndObject();
        }
    }

    private static void WriteItemField(Utf8JsonWriter writer, string canonicalKey, string itemKey, JsonElement value)
    {
        var normalized = AmplitudeValueNormalizer.NormalizeOrNull(canonicalKey, value);
        if (normalized is not null)
        {
            writer.WriteString(itemKey, normalized);
        }
        else
        {
            writer.WritePropertyName(itemKey);
            value.WriteTo(writer);
        }
    }

    // Mobile pre-fills missing slots in parallel arrays with '' (and nullable
    // prices with JSON null) so the arrays stay length-aligned — those slots
    // should contribute no field to their items[] entry rather than a blank.
    private static bool IsEmpty(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null
        || (element.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(element.GetString()));
}
