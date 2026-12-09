namespace EventPump.Config;

/// <summary>
/// SPEC §12: the two shapes a multi-item event's products take. The canonical
/// one is <c>products: [{product_id, price, …}, …]</c>; the other is parallel
/// arrays (<c>product_ids</c>, <c>prices</c>, …), index i of each for product
/// i. `destinations.moengage.products_as_arrays` turns the first into the
/// second for MoEngage, and Amplitude's items[] reads the second from
/// producers that predate <c>products</c>.
/// </summary>
public static class ProductArrays
{
    public const string ProductsKey = "products";

    /// <summary>
    /// The product keys that have an array form, and its name. Explicit
    /// because <c>quantity</c> pluralizes irregularly; a product key not
    /// listed here has no array form.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ArrayKeyOf =
        new Dictionary<string, string>(StringComparer.Ordinal)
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

    private static readonly HashSet<string> ArrayKeys = new(ArrayKeyOf.Values, StringComparer.Ordinal);

    /// <summary>A key the fan-out can write.</summary>
    public static bool IsArrayKey(string key) => ArrayKeys.Contains(key);
}
