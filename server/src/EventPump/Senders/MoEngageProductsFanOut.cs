using System.Buffers;
using System.Text;
using System.Text.Json;
using EventPump.Config;

namespace EventPump.Senders;

/// <summary>
/// SPEC §12 `destinations.moengage.products_as_arrays`: expands
/// <c>products: [{product_id, price, …}, …]</c> into parallel arrays
/// (<c>product_ids: […], prices: […], …</c>) on the event's canonical
/// properties, before the plan's MoEngage rename. A product missing a field
/// gets a null slot in that column, so the arrays stay index-aligned.
/// </summary>
public static class MoEngageProductsFanOut
{
    /// <summary>
    /// The properties with the products list expanded, as JSON text, or null
    /// when there is no products array with a known key in it (the caller
    /// keeps its input).
    /// </summary>
    public static string? FanOutOrNull(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty(ProductArrays.ProductsKey, out var products)
            || products.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var productArray = products.EnumerateArray().ToArray();

        // First-seen order across every product, so columns on the wire follow
        // the shape of the data rather than an alphabetical sort.
        var columns = new List<(string ArrayKey, JsonElement?[] Slots)>();
        var slotsByKey = new Dictionary<string, JsonElement?[]>(StringComparer.Ordinal);
        for (var i = 0; i < productArray.Length; i++)
        {
            if (productArray[i].ValueKind != JsonValueKind.Object) continue;
            foreach (var prop in productArray[i].EnumerateObject())
            {
                if (!ProductArrays.ArrayKeyOf.TryGetValue(prop.Name, out var arrayKey)) continue;
                if (!slotsByKey.TryGetValue(prop.Name, out var slots))
                {
                    slots = new JsonElement?[productArray.Length];
                    slotsByKey[prop.Name] = slots;
                    columns.Add((arrayKey, slots));
                }
                slots[i] = prop.Value;
            }
        }
        if (columns.Count == 0) return null;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            // A producer's own copy of an array the fan-out writes is replaced,
            // not duplicated; any other key passes through.
            foreach (var prop in properties.EnumerateObject())
            {
                if (prop.Name == ProductArrays.ProductsKey
                    || columns.Exists(c => c.ArrayKey == prop.Name)) continue;
                prop.WriteTo(writer);
            }
            foreach (var (arrayKey, slots) in columns)
            {
                writer.WriteStartArray(arrayKey);
                foreach (var value in slots)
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
