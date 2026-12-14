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
/// (<c>product_id</c>, <c>price</c>, …); a multi-item event carries a
/// <c>products</c> list of objects with the same keys, and each object
/// becomes one item. A multi-item event without that list falls back to
/// the parallel arrays earlier producers send (<c>product_ids[i]</c>,
/// <c>prices[i]</c>, …), one item per index. Item keys follow GA4's item schema, with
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
    /// Canonical product keys and the item key each becomes. Shared by both
    /// paths: the single-item path reads these from the top-level props;
    /// the multi-item path reads them from each object in <c>products[]</c>.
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
        ["link"] = "item_link",
    };

    /// <summary>The top-level key a multi-item event carries: an array of
    /// per-line objects (<c>[{product_id, price, …}, …]</c>).</summary>
    private const string ProductsKey = ProductArrays.ProductsKey;

    /// <summary>
    /// Fallback for producers that predate <c>products</c>: each parallel
    /// array (<c>product_ids</c>, <c>brand_names</c>, …) and the product key
    /// its elements stand for, whose item key and normalization rule they get.
    /// </summary>
    private static readonly Dictionary<string, string> ProductKeyOfArray =
        ProductArrays.ArrayKeyOf.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);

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
            count = single ? WriteSingleItem(writer, shaping, rules, canonicalProps)
                : HasProductsList(canonicalProps) ? WriteProductsItems(writer, shaping, rules, canonicalProps)
                : WriteZippedItems(writer, shaping, rules, canonicalProps);
            writer.WriteEndArray();
        }
        return count == 0 ? null : Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// True when a built items[] carries this top-level key's contents, so the
    /// key is dropped from the top level. For a single-item event each of the
    /// flat product keys is lifted. For a multi-item event it is the
    /// <c>products</c> list, or, from a producer without one, the parallel
    /// arrays (only actual arrays).
    /// </summary>
    public static bool IsLiftedKey(
        ItemsShaping shaping, string canonicalEventName, JsonElement canonicalProps, string canonicalKey, JsonElement value)
    {
        if (Array.IndexOf(shaping.SingleItemEvents, canonicalEventName) >= 0)
            return FlatToItemKey.ContainsKey(canonicalKey);
        if (Array.IndexOf(shaping.MultiItemEvents, canonicalEventName) < 0 || value.ValueKind != JsonValueKind.Array)
            return false;
        return HasProductsList(canonicalProps)
            ? canonicalKey == ProductsKey
            : ProductKeyOfArray.ContainsKey(canonicalKey);
    }

    // Only treats `products` as the canonical list when it holds at least one
    // object: older producers sent it as an array of product-page URLs, and we
    // fall back to the parallel arrays they also sent (product_ids, …) and
    // leave the URL array alone at the top level.
    private static bool HasProductsList(JsonElement props)
    {
        if (!props.TryGetProperty(ProductsKey, out var products)
            || products.ValueKind != JsonValueKind.Array) return false;
        foreach (var element in products.EnumerateArray())
            if (element.ValueKind == JsonValueKind.Object) return true;
        return false;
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

    private static int WriteProductsItems(
        Utf8JsonWriter writer, ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        JsonElement props)
    {
        var count = 0;
        foreach (var product in props.GetProperty(ProductsKey).EnumerateArray())
        {
            if (product.ValueKind != JsonValueKind.Object) continue;
            if (!product.TryGetProperty("product_id", out var productId) || !HasIdentity(productId)) continue;

            writer.WriteStartObject();
            WriteCategories(writer, shaping, rules, props);
            var wroteQuantity = false;
            foreach (var prop in product.EnumerateObject())
            {
                if (!FlatToItemKey.TryGetValue(prop.Name, out var itemKey) || IsEmpty(prop.Value)) continue;
                WriteItemField(writer, rules, prop.Name, ItemKey(shaping, prop.Name, itemKey), prop.Value);
                wroteQuantity |= prop.Name == "quantity";
            }
            // One of the product unless the producer said how many.
            if (!wroteQuantity) writer.WriteNumber("quantity", 1);
            writer.WriteEndObject();
            count++;
        }
        return count;
    }

    // The parallel-array fallback: index i of every array is product i. A
    // shorter array just leaves its field off the items past its end.
    private static int WriteZippedItems(
        Utf8JsonWriter writer, ItemsShaping shaping, IReadOnlyDictionary<string, ValueNormalization>? rules,
        JsonElement props)
    {
        var columns = new List<(string ProductKey, string ItemKey, JsonElement[] Elements)>();
        JsonElement[] productIds = [];
        foreach (var prop in props.EnumerateObject())
        {
            if (!ProductKeyOfArray.TryGetValue(prop.Name, out var productKey) || prop.Value.ValueKind != JsonValueKind.Array)
                continue;
            var elements = prop.Value.EnumerateArray().ToArray();
            columns.Add((productKey, ItemKey(shaping, productKey, FlatToItemKey[productKey]), elements));
            if (productKey == "product_id") productIds = elements;
        }

        var count = 0;
        for (var i = 0; i < productIds.Length; i++)
        {
            if (!HasIdentity(productIds[i])) continue;
            writer.WriteStartObject();
            WriteCategories(writer, shaping, rules, props);
            var wroteQuantity = false;
            foreach (var (productKey, itemKey, elements) in columns)
            {
                if (i >= elements.Length || IsEmpty(elements[i])) continue;
                WriteItemField(writer, rules, productKey, itemKey, elements[i]);
                wroteQuantity |= productKey == "quantity";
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

    // A blank ('' or null) contributes no field rather than an empty one.
    private static bool IsEmpty(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null
        || (element.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(element.GetString()));
}
