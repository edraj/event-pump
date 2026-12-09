using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EventPump.Config;

namespace EventPump.Senders;

/// <summary>
/// SPEC §12: builds Amplitude's <c>items[]</c> for the events a tenant lists
/// in <c>destinations.amplitude.items</c>, from the event's canonical
/// properties. A single-item event carries one product as flat keys
/// (<c>product_id</c>, <c>price</c>, …); a multi-item event carries
/// index-aligned arrays (<c>product_ids[i]</c>, <c>prices[i]</c>, …), and each
/// index becomes one item. Item keys follow GA4's item schema, with
/// <c>item_*</c> names for the fields it has none for. Only the Amplitude
/// payload changes: the other destinations get the properties as sent, and GA4
/// builds its own items[] (<see cref="Ga4EcommerceTransform"/>).
/// </summary>
public static class AmplitudeItemsBuilder
{
    // The product's own category. Its item key is the first item_category
    // level the tenant's item_category_keys leave free.
    private const string CategoryName = "category_name";

    /// <summary>
    /// Single-item path: flat canonical keys and the item key each becomes.
    /// Everything else (<c>currency</c>, <c>value</c>, <c>item_list_id</c>, …)
    /// stays at the top level.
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
        [CategoryName] = "item_category",
        ["price"] = "price",
        ["quantity"] = "quantity",
        ["variant_key"] = "item_variant",
        ["variant_name"] = "item_variant_name",
        ["color"] = "item_color",
        ["storage"] = "item_storage",
    };

    /// <summary>
    /// Multi-item path: array keys, the singular canonical key whose
    /// normalization rule applies to each element (<c>brand_names[i]</c> is
    /// normalized as <c>brand_name</c>), and the item key it becomes.
    /// </summary>
    private static readonly Dictionary<string, (string SingularKey, string ItemKey)> ArrayToItemKey =
        new(StringComparer.Ordinal)
        {
            ["product_ids"] = ("product_id", "item_id"),
            ["product_names"] = ("product_name", "item_name"),
            ["brand_ids"] = ("brand_id", "item_brand_id"),
            ["brand_names"] = ("brand_name", "item_brand"),
            ["seller_ids"] = ("seller_id", "item_seller_id"),
            ["seller_names"] = ("seller_name", "item_seller"),
            ["category_ids"] = ("category_id", "item_category_id"),
            ["category_names"] = (CategoryName, "item_category"),
            ["prices"] = ("price", "price"),
            ["quantities"] = ("quantity", "quantity"),
            ["variant_keys"] = ("variant_key", "item_variant"),
            ["variant_names"] = ("variant_name", "item_variant_name"),
            ["colors"] = ("color", "item_color"),
            ["storages"] = ("storage", "item_storage"),
            ["links"] = ("link", "item_link"),
        };

    /// <summary>
    /// The <c>items</c> array as JSON text, or null when the event isn't
    /// listed or names no product: a product without an id is not one
    /// Amplitude should count.
    /// </summary>
    public static string? BuildItemsJson(
        ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        string canonicalEventName, JsonElement canonicalProps)
    {
        if (canonicalProps.ValueKind != JsonValueKind.Object) return null;
        var single = Array.IndexOf(shaping.SingleItemEvents, canonicalEventName) >= 0;
        if (!single && Array.IndexOf(shaping.MultiItemEvents, canonicalEventName) < 0) return null;

        var buffer = new ArrayBufferWriter<byte>();
        int count;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            count = single
                ? WriteSingleItem(writer, shaping, rules, canonicalProps)
                : WriteZippedItems(writer, shaping, rules, canonicalProps);
            writer.WriteEndArray();
        }
        return count == 0 ? null : Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// True when a built items[] carries this top-level key's contents, so the
    /// key is dropped from the top level. On a multi-item event only an array
    /// is lifted: any other value under an array key is left where it is.
    /// </summary>
    public static bool IsLiftedKey(ItemsShaping shaping, string canonicalEventName, string canonicalKey, JsonElement value)
    {
        if (Array.IndexOf(shaping.SingleItemEvents, canonicalEventName) >= 0)
            return FlatToItemKey.ContainsKey(canonicalKey);
        return Array.IndexOf(shaping.MultiItemEvents, canonicalEventName) >= 0
               && value.ValueKind == JsonValueKind.Array
               && ArrayToItemKey.ContainsKey(canonicalKey);
    }

    private static int WriteSingleItem(
        Utf8JsonWriter writer, ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        JsonElement props)
    {
        if (!props.TryGetProperty("product_id", out var productId) || !HasIdentity(productId)) return 0;

        writer.WriteStartObject();
        WriteCategories(writer, shaping, rules, props);
        var wroteQuantity = false;
        foreach (var prop in props.EnumerateObject())
        {
            if (!FlatToItemKey.TryGetValue(prop.Name, out var itemKey) || IsEmpty(prop.Value)) continue;
            WriteItemField(writer, rules, prop.Name, ItemKey(shaping, prop.Name, itemKey), prop.Value);
            wroteQuantity |= prop.Name == "quantity";
        }
        // One of the product unless the producer said how many.
        if (!wroteQuantity) writer.WriteNumber("quantity", 1);
        writer.WriteEndObject();
        return 1;
    }

    private static int WriteZippedItems(
        Utf8JsonWriter writer, ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        JsonElement props)
    {
        // Every array the event carries, read index by index. A shorter array
        // just leaves its field off the items past its end.
        var columns = new List<(string SingularKey, string ItemKey, JsonElement[] Elements)>();
        JsonElement[] productIds = [];
        foreach (var prop in props.EnumerateObject())
        {
            if (!ArrayToItemKey.TryGetValue(prop.Name, out var entry) || prop.Value.ValueKind != JsonValueKind.Array)
                continue;
            var elements = prop.Value.EnumerateArray().ToArray();
            columns.Add((entry.SingularKey, ItemKey(shaping, entry.SingularKey, entry.ItemKey), elements));
            if (prop.Name == "product_ids") productIds = elements;
        }

        var count = 0;
        for (var i = 0; i < productIds.Length; i++)
        {
            if (!HasIdentity(productIds[i])) continue;
            writer.WriteStartObject();
            WriteCategories(writer, shaping, rules, props);
            var wroteQuantity = false;
            foreach (var (singularKey, itemKey, elements) in columns)
            {
                if (i >= elements.Length || IsEmpty(elements[i])) continue;
                WriteItemField(writer, rules, singularKey, itemKey, elements[i]);
                wroteQuantity |= singularKey == "quantity";
            }
            if (!wroteQuantity) writer.WriteNumber("quantity", 1);
            writer.WriteEndObject();
            count++;
        }
        return count;
    }

    // item_category, item_category2, … from the tenant's event-level keys.
    private static void WriteCategories(
        Utf8JsonWriter writer, ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        JsonElement props)
    {
        for (var level = 0; level < shaping.ItemCategoryKeys.Length; level++)
        {
            var key = shaping.ItemCategoryKeys[level];
            if (props.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && !IsEmpty(value))
                WriteItemField(writer, rules, key, CategoryLevel(level + 1), value);
        }
    }

    private static string ItemKey(ItemsShaping shaping, string canonicalKey, string itemKey) =>
        canonicalKey == CategoryName ? CategoryLevel(shaping.ItemCategoryKeys.Length + 1) : itemKey;

    private static string CategoryLevel(int level) =>
        level == 1 ? "item_category" : "item_category" + level.ToString(CultureInfo.InvariantCulture);

    private static void WriteItemField(
        Utf8JsonWriter writer, IReadOnlyDictionary<string, ValueNormalization>? rules,
        string canonicalKey, string itemKey, JsonElement value)
    {
        if (AmplitudeValueNormalizer.NormalizeOrNull(rules, canonicalKey, value) is { } normalized)
        {
            writer.WriteString(itemKey, normalized);
        }
        else
        {
            writer.WritePropertyName(itemKey);
            value.WriteTo(writer);
        }
    }

    private static bool HasIdentity(JsonElement id) =>
        id.ValueKind == JsonValueKind.Number
        || (id.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(id.GetString()));

    // Producers pad parallel arrays with '' (and null prices) to keep them
    // aligned; a blank contributes no field rather than an empty one.
    private static bool IsEmpty(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null
        || (element.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(element.GetString()));
}
