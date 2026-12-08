using System.Text.Json;
using EventPump.Senders;
using Xunit;

namespace EventPump.Tests;

/// <summary>
/// Unit tests for <see cref="AmplitudeValueNormalizer"/>. Confirms the TSD
/// stable-key contract is enforced on the allowlisted Amplitude properties
/// (tab_name / click_text / sort_type / category_name / collection_name)
/// and that everything else passes through so other destinations stay
/// unaffected.
/// </summary>
public class AmplitudeValueNormalizerTests
{
    private static JsonElement S(string v) => JsonDocument.Parse($"\"{v}\"").RootElement;
    private static JsonElement Num(string v) => JsonDocument.Parse(v).RootElement;

    // ---------------------------------------------------------- tab_name

    [Theory]
    [InlineData("WishList", "wishlist")]
    [InlineData("Home", "home")]
    [InlineData("Cart", "cart")]
    [InlineData("Categories", "categories")]
    [InlineData("account", "account")] // already normal
    public void TabName_lowercases(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("tab_name", S(raw)));
    }

    [Theory]
    [InlineData("Profile", "account")]
    [InlineData("profile", "account")]
    [InlineData("PROFILE", "account")]
    public void TabName_remaps_profile_to_account(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("tab_name", S(raw)));
    }

    // -------------------------------------------------------- click_text

    [Theory]
    [InlineData("Brands", "brands")]
    [InlineData("Sellers", "sellers")]
    [InlineData("Zain Vanity Numbers", "zain vanity numbers")] // LowerOnly keeps spaces
    public void ClickText_lowercases(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("click_text", S(raw)));
    }

    // ---------------------------------------------------------- sort_type

    [Theory]
    [InlineData("priceHighToLow", "price_high_to_low")]
    [InlineData("priceLowToHigh", "price_low_to_high")]
    [InlineData("relevance", "relevance")]
    [InlineData("newest", "newest")]
    [InlineData("Discount", "discount")]
    public void SortType_snake_cases_camel_input(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("sort_type", S(raw)));
    }

    // ------------------------------------------------------ category_name

    [Theory]
    [InlineData("Home Security", "home_security")]
    [InlineData("Mobiles & Tablets", "mobiles_tablets")]
    [InlineData("zain-products-eg852", "zain_products_eg852")]
    [InlineData("Laptops & PCs", "laptops_pcs")] // '&' + spaces collapse to one '_'
    [InlineData("Home  Security", "home_security")] // collapses repeated separators
    public void CategoryName_snake_cases(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("category_name", S(raw)));
    }

    // ---------------------------------------------------- collection_name

    [Theory]
    [InlineData("Black friday discounts", "black_friday_discounts")]
    [InlineData("Top Picks", "top_picks")]
    [InlineData("Discounts & Offers", "discounts_offers")]
    public void CollectionName_snake_cases(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("collection_name", S(raw)));
    }

    // -------------------------------------------------------- banner_name

    [Theory]
    [InlineData("Tablets", "tablets")]
    [InlineData("World Cup 2026", "world_cup_2026")]
    [InlineData("Scratch & Win", "scratch_win")]
    public void BannerName_snake_cases(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("banner_name", S(raw)));
    }

    // --------------------------------------------------------- brand_name

    [Theory]
    [InlineData("hisense-ejjpp", "hisense")] // dmart suffix stripped
    [InlineData("Hisense-EJJPP", "hisense")] // case-insensitive strip
    [InlineData("samsung", "samsung")]       // no suffix, passes through
    [InlineData("Apple", "apple")]           // no suffix, lowercased
    [InlineData("pepsi-cola-abcde", "pepsi_cola")] // only the LAST segment goes
    public void BrandName_strips_dmart_suffix(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("brand_name", S(raw)));
    }

    // -------------------------------------------------------- seller_name

    [Theory]
    [InlineData("Zainiraq", "zainiraq")]                          // TitleCase passthrough
    [InlineData("alae556", "alae556")]
    [InlineData("DNA", "dna")]
    [InlineData("nextgeneration-info", "nextgeneration_info")]    // '-info' is meaningful; KEEP
    [InlineData("karadahstoregaming-info", "karadahstoregaming_info")]
    [InlineData("Next Generation", "next_generation")]
    public void SellerName_lower_snakes_but_keeps_hyphen_segments(string raw, string expected)
    {
        Assert.Equal(expected, AmplitudeValueNormalizer.NormalizeOrNull("seller_name", S(raw)));
    }

    // ----------------------------------------------------- pass-through

    [Fact]
    public void Non_allowlisted_key_passes_through_as_null()
    {
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("search_term", S("iPhone 15")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("product_name", S("Samsung Galaxy A17")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("journey_name", S("zain_mart")));
    }

    [Fact]
    public void Non_string_value_passes_through_as_null()
    {
        // results_count-shaped number, boolean, null all bypass the transform
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("category_name", Num("42")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("category_name", JsonDocument.Parse("true").RootElement));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("category_name", JsonDocument.Parse("null").RootElement));
    }

    [Fact]
    public void Empty_string_passes_through_as_null()
    {
        // Rather than emitting an empty-string override, leave the raw
        // value in place so the sender's downstream behaviour is unchanged.
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull("category_name", S("")));
    }

    [Fact]
    public void Trailing_and_leading_separators_are_trimmed()
    {
        Assert.Equal("home_security",
            AmplitudeValueNormalizer.NormalizeOrNull("category_name", S("  Home Security  ")));
        Assert.Equal("home_security",
            AmplitudeValueNormalizer.NormalizeOrNull("category_name", S("-Home Security-")));
    }

    // ----------------------------------------------------- state name casing

    [Fact]
    public void Default_state_name_lowercases()
    {
        Assert.Equal("baghdad", AmplitudeValueNormalizer.NormalizeOrNull("default_state_name", S("Baghdad")));
        Assert.Equal("baghdad", AmplitudeValueNormalizer.NormalizeOrNull("default_state_name", S("baghdad")));
        Assert.Equal("erbil",   AmplitudeValueNormalizer.NormalizeOrNull("default_state_name", S("Erbil")));
    }
}
