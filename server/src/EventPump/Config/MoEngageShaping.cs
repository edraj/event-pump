namespace EventPump.Config;

/// <summary>
/// SPEC §12: `destinations.moengage.products_as_arrays`. The listed events'
/// <c>products: [{product_id, price, …}, …]</c> list reaches MoEngage as
/// parallel arrays (<c>product_ids</c>, <c>prices</c>, …). Off unless the
/// tenant sets it: MoEngage takes arrays of objects once object attributes are
/// enabled for the account, so this is for a tenant whose MoEngage segments
/// and campaigns already read the parallel arrays.
/// </summary>
public static class ProductArrays
{
    public const string ProductsKey = "products";

    /// <summary>
    /// The per-product keys that fan out, and the array each fills. Explicit
    /// because <c>quantity</c> pluralizes irregularly; a product key not
    /// listed here doesn't reach MoEngage.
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
