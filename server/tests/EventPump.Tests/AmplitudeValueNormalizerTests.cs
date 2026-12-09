using System.Text.Json;
using EventPump.Config;
using EventPump.Senders;
using Xunit;

namespace EventPump.Tests;

/// <summary>
/// SPEC §12 `destinations.amplitude.normalize_values`: each rule kind, the
/// values a rule must leave alone, and the plan-load refusals. The sender
/// side is covered end to end in AmplitudeItemsBuilderTests.
/// </summary>
public class AmplitudeValueNormalizerTests
{
    private static ValueNormalization Rule(string ruleJson) => TrackingPlan.Parse(
        $$"""{ "events": {}, "destinations": { "amplitude": { "normalize_values": { "k": {{ruleJson}} } } } }""")
        .Destinations["amplitude"].NormalizeValues!["k"];

    private static readonly ValueNormalization Lower = Rule("""{ "case": "lower" }""");
    private static readonly ValueNormalization Snake = Rule("""{ "case": "snake" }""");

    [Theory]
    [InlineData("WishList", "wishlist")]
    [InlineData(" Home ", "home")]
    [InlineData("Gift Cards", "gift cards")] // lower keeps spaces
    public void Lower_trims_and_lowercases(string raw, string expected) => Assert.Equal(expected, Lower.Apply(raw));

    [Theory]
    [InlineData("Profile")]
    [InlineData("PROFILE")]
    public void Map_applies_after_the_case_rule(string raw)
    {
        var rule = Rule("""{ "case": "lower", "map": { "profile": "account" } }""");
        Assert.Equal("account", rule.Apply(raw));
        Assert.Equal("home", rule.Apply("Home"));
    }

    [Theory]
    [InlineData("Home Security", "home_security")]
    [InlineData("Mobiles & Tablets", "mobiles_tablets")]
    [InlineData("Home  Security", "home_security")]
    [InlineData("-Home Security-", "home_security")]
    [InlineData("World Cup 2026", "world_cup_2026")]
    // No camelCase split by default: one label, one key, whatever its casing.
    [InlineData("OnePlus", "oneplus")]
    [InlineData("5G Routers", "5g_routers")]
    public void Snake_lowercases_and_joins_words(string raw, string expected) => Assert.Equal(expected, Snake.Apply(raw));

    [Theory]
    [InlineData("هواتف ذكية", "هواتف_ذكية")]
    [InlineData("مُنتجات", "مُنتجات")]          // a diacritic doesn't split the word
    [InlineData("Café Crème", "café_crème")]
    public void Snake_keeps_letters_of_every_script(string raw, string expected) => Assert.Equal(expected, Snake.Apply(raw));

    [Theory]
    [InlineData("priceHighToLow", "price_high_to_low")]
    [InlineData("relevance", "relevance")]
    [InlineData("Discount", "discount")]
    public void Split_camel_case_breaks_on_uppercase(string raw, string expected) =>
        Assert.Equal(expected, Rule("""{ "case": "snake", "split_camel_case": true }""").Apply(raw));

    [Theory]
    [InlineData("acme-x7k2q", "acme")]            // a slug's random tag
    [InlineData("acme-home-x7k2q", "acme_home")]  // only the tag goes
    [InlineData("Coca-Cola", "coca_cola")]        // a label's hyphen is not a tag
    [InlineData("Mercedes-Benz", "mercedes_benz")]
    [InlineData("hewlett-packard", "hewlett_packard")]
    [InlineData("acme", "acme")]
    [InlineData("-x7k2q", "x7k2q")]               // nothing left: the value is kept whole
    public void Strip_suffix_removes_only_what_it_matches(string raw, string expected) =>
        Assert.Equal(expected, Rule("""{ "case": "snake", "strip_suffix": "-[a-z0-9]{5}$" }""").Apply(raw));

    [Theory]
    [InlineData("")]
    [InlineData("!!!")]
    [InlineData("   ")]
    public void A_snake_rule_that_leaves_nothing_passes_the_value_through(string raw) => Assert.Null(Snake.Apply(raw));

    [Fact]
    public void A_blank_value_passes_through_a_lower_rule() => Assert.Null(Lower.Apply("   "));

    [Fact]
    public void Only_listed_keys_and_string_values_are_normalized()
    {
        var rules = new Dictionary<string, ValueNormalization> { ["category_name"] = Snake };
        JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

        Assert.Equal("home_security", AmplitudeValueNormalizer.NormalizeOrNull(rules, "category_name", Json("\"Home Security\"")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull(rules, "search_term", Json("\"Home Security\"")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull(rules, "category_name", Json("42")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull(rules, "category_name", Json("null")));
        Assert.Null(AmplitudeValueNormalizer.NormalizeOrNull(null, "category_name", Json("\"Home Security\"")));
    }

    private const string Routed = """
        "events": {
          "product_viewed": { "origin": "client", "destinations": ["amplitude"] },
          "cart_viewed":    { "origin": "client", "destinations": ["amplitude"] },
          "page_viewed":    { "origin": "client", "destinations": ["ga4"] }
        }
        """;

    [Theory]
    [InlineData("""{ "normalize_values": { "k": { "case": "title" } } }""", "case must be lower|snake")]
    [InlineData("""{ "normalize_values": { "k": { "case": "lower", "split_camel_case": true } } }""", "only valid with case snake")]
    [InlineData("""{ "normalize_values": { "k": { "case": "snake", "strip_suffix": "([" } } }""", "not a valid regex")]
    [InlineData("""{ "normalize_values": { "k": { "case": "lower", "map": { "Profile": "account" } } } }""", "map key 'Profile' can never match")]
    [InlineData("""{ "normalize_values": { "k": { "case": "lower", "map": { "profile": "" } } } }""", "must not be empty")]
    [InlineData("""{ "normalize_values": { "k": { "case": "lower", "strip_sufix": "-x" } } }""", "strip_sufix")]
    [InlineData("""{ "normalize_values": { "k": null } }""", "must be an object")]
    [InlineData("""{ "items": { "single_item_events": ["page_viewed"] } }""", "'page_viewed', which is not an event routed to amplitude")]
    [InlineData("""{ "items": { "single_item_events": ["product_added"] } }""", "'product_added', which is not an event routed to amplitude")]
    [InlineData("""{ "items": { "multi_item_events": [null] } }""", "'null', which is not an event routed to amplitude")]
    [InlineData("""{ "items": { "single_item_events": ["cart_viewed"], "multi_item_events": ["cart_viewed"] } }""", "more than once")]
    [InlineData("""{ "items": { "multi_item_events": ["cart_viewed"], "item_category_keys": ["a", "b", "c", "d", "e"] } }""", "at most 4")]
    [InlineData("""{ "items": { "single_item_events": ["product_viewed"], "single_events": [] } }""", "single_events")]
    public void Plan_load_refuses_a_shaping_mistake(string amplitudeBlock, string expectedFragment)
    {
        var error = Assert.Throws<InvalidDataException>(() => TrackingPlan.Parse(
            $$"""{ {{Routed}}, "destinations": { "amplitude": {{amplitudeBlock}} } }"""));
        Assert.Contains(expectedFragment, error.Message);
    }

    [Theory]
    [InlineData("ga4")]
    [InlineData("moengage")]
    public void Shaping_is_only_valid_under_amplitude(string destination)
    {
        var error = Assert.Throws<InvalidDataException>(() => TrackingPlan.Parse(
            $$"""{ {{Routed}}, "destinations": { "{{destination}}": { "normalize_values": { "k": { "case": "lower" } } } } }"""));
        Assert.Contains("only valid under amplitude", error.Message);
    }
}
