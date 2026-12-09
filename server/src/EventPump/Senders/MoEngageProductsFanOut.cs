using System.Buffers;
using System.Text;
using System.Text.Json;

namespace EventPump.Senders;

/// <summary>
/// Expands <c>products: [{product_id, price, ...}, ...]</c> into parallel
/// arrays (<c>product_ids: [...], prices: [...], ...</c>). MoEngage accepts
/// arrays of primitives but not arrays of objects, so a multi-item event's
/// products list has to be fanned out before it ships. A product missing a
/// field gets a null slot in that column so the parallel arrays stay
/// index-aligned.
/// </summary>
public static class MoEngageProductsFanOut
{
    private const string ProductsKey = "products";

    // Per-product singular key → event-level plural key. Explicit because
    // "quantity" pluralizes irregularly, and only keys we understand should
    // make it through — anything else on a product is dropped by the fan-out.
    private static readonly Dictionary<string, string> Pluralize = new(StringComparer.Ordinal)
    {
        ["product_id"] = "product_ids",
        ["product_name"] = "product_names",
        ["product_slug"] = "product_slugs",
        ["brand_id"] = "brand_ids",
        ["brand_name"] = "brand_names",
        ["seller_id"] = "seller_ids",
        ["seller_name"] = "seller_names",
        ["category_id"] = "category_ids",
        ["category_name"] = "category_names",
        ["price"] = "prices",
        ["quantity"] = "quantities",
        ["variant_key"] = "variant_keys",
        ["variant_name"] = "variant_names",
        ["color"] = "colors",
        ["storage"] = "storages",
        ["link"] = "links",
    };

    private static readonly HashSet<string> PluralKeys = new(Pluralize.Values, StringComparer.Ordinal);

    /// <summary>
    /// Returns a new JSON string with the products array expanded into
    /// parallel arrays, or null when the attributes carry no non-empty
    /// products array (caller keeps its input as-is).
    /// </summary>
    public static string? FanOutOrNull(JsonElement attributes)
    {
        if (attributes.ValueKind != JsonValueKind.Object) return null;
        if (!attributes.TryGetProperty(ProductsKey, out var products)) return null;
        if (products.ValueKind != JsonValueKind.Array) return null;
        var productArray = products.EnumerateArray().ToArray();
        if (productArray.Length == 0) return null;

        // First-seen order across every product, so columns on the wire follow
        // the shape of the data rather than an alphabetical sort.
        var keys = new List<string>();
        var slotsByKey = new Dictionary<string, JsonElement?[]>(StringComparer.Ordinal);
        for (var i = 0; i < productArray.Length; i++)
        {
            var product = productArray[i];
            if (product.ValueKind != JsonValueKind.Object) continue;
            foreach (var prop in product.EnumerateObject())
            {
                if (!Pluralize.ContainsKey(prop.Name)) continue;
                if (!slotsByKey.TryGetValue(prop.Name, out var slots))
                {
                    slots = new JsonElement?[productArray.Length];
                    slotsByKey[prop.Name] = slots;
                    keys.Add(prop.Name);
                }
                slots[i] = prop.Value;
            }
        }
        if (keys.Count == 0) return null;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            // Pass through every top-level property that isn't the products
            // array itself or a plural key we're about to generate (so a
            // legacy producer sending both shapes doesn't cause a duplicate).
            foreach (var prop in attributes.EnumerateObject())
            {
                if (prop.Name == ProductsKey) continue;
                if (PluralKeys.Contains(prop.Name)) continue;
                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }
            foreach (var key in keys)
            {
                writer.WritePropertyName(Pluralize[key]);
                writer.WriteStartArray();
                foreach (var value in slotsByKey[key])
                {
                    if (value is { } v) v.WriteTo(writer);
                    else writer.WriteNullValue();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
