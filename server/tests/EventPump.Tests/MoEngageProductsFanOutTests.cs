using System.Text.Json;
using EventPump.Config;
using Xunit;
using static EventPump.Tests.AmplitudeItemsBuilderTests;

namespace EventPump.Tests;

/// <summary>
/// SPEC §12 `destinations.moengage.products_as_arrays`, end to end through the
/// MoEngage sender: a listed event's products list reaches MoEngage as
/// parallel arrays, renamed by the plan's map like any canonical key, and only
/// when the tenant opts in.
/// </summary>
public class MoEngageProductsFanOutTests
{
    private const string Events = """
        "events": {
          "cart_viewed":     { "origin": "client", "destinations": ["moengage"] },
          "order_completed": { "origin": "server", "destinations": ["moengage"],
                               "properties": ["value", "products"] },
          "search":          { "origin": "client", "destinations": ["moengage"] },
          "page_viewed":     { "origin": "client", "destinations": ["ga4"] }
        }
        """;

    private static TrackingPlan Plan(string moengageBlock = """ "products_as_arrays": ["cart_viewed"] """) =>
        TrackingPlan.Parse($$"""{ {{Events}}, "destinations": { "moengage": { {{moengageBlock}} } } }""");

    [Fact]
    public async Task Without_the_opt_in_MoEngage_gets_the_products_list_as_sent()
    {
        var attributes = await MoEngageAttributes(TrackingPlan.Parse($$"""{ {{Events}} }"""), "cart_viewed", CartProps);

        Assert.Equal(2, attributes.GetProperty("products").GetArrayLength());
        Assert.False(attributes.TryGetProperty("product_ids", out _));
    }

    [Fact]
    public async Task An_event_the_tenant_did_not_list_keeps_its_products_list()
    {
        var attributes = await MoEngageAttributes(Plan(), "search", """{"products":[{"product_id":"p-1"}]}""");

        Assert.Equal("p-1", attributes.GetProperty("products")[0].GetProperty("product_id").GetString());
    }

    [Fact]
    public async Task A_listed_event_fans_its_products_out_into_parallel_arrays()
    {
        var attributes = await MoEngageAttributes(Plan(), "cart_viewed", CartProps);

        Assert.False(attributes.TryGetProperty("products", out _));
        Assert.Equal(440, attributes.GetProperty("value").GetInt32());
        Assert.Equal(new[] { "p-1", "p-2" }, attributes.GetProperty("product_ids").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(new[] { 120, 200 }, attributes.GetProperty("prices").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(new[] { 2, 1 }, attributes.GetProperty("quantities").EnumerateArray().Select(e => e.GetInt32()));
        // Values as sent: MoEngage gets no normalization.
        Assert.Equal("acme-x7k2q", attributes.GetProperty("brand_names")[0].GetString());
        // The second product has no seller: a null slot keeps the columns aligned.
        var sellers = attributes.GetProperty("seller_names");
        Assert.Equal("Northwind Traders", sellers[0].GetString());
        Assert.Equal(JsonValueKind.Null, sellers[1].ValueKind);
    }

    [Fact]
    public async Task A_product_key_outside_the_list_does_not_reach_MoEngage()
    {
        var attributes = await MoEngageAttributes(Plan(), "cart_viewed",
            """{"products":[{"product_id":"p-1","gift_wrap":true}]}""");

        Assert.Equal(new[] { "product_ids" }, attributes.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task A_written_array_replaces_the_producers_own_and_other_keys_pass()
    {
        var attributes = await MoEngageAttributes(Plan(), "cart_viewed",
            """{"product_ids":["stale"],"colors":["red"],"products":[{"product_id":"p-1"}]}""");

        Assert.Equal("p-1", Assert.Single(attributes.GetProperty("product_ids").EnumerateArray()).GetString());
        Assert.Equal("red", attributes.GetProperty("colors")[0].GetString()); // no product carried a color
    }

    [Theory]
    [InlineData("""{"value":42}""")]
    [InlineData("""{"value":42,"products":[]}""")]
    [InlineData("""{"value":42,"products":"p-1"}""")]
    public async Task Without_a_products_list_the_properties_pass_unchanged(string props)
    {
        var attributes = await MoEngageAttributes(Plan(), "cart_viewed", props);

        Assert.False(attributes.TryGetProperty("product_ids", out _));
        Assert.Equal(42, attributes.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task Parallel_arrays_from_a_producer_that_predates_products_pass_unchanged()
    {
        var attributes = await MoEngageAttributes(Plan(), "cart_viewed", LegacyCartProps);

        Assert.Equal(new[] { "p-1", "p-2" }, attributes.GetProperty("product_ids").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal("", attributes.GetProperty("seller_names")[1].GetString());
    }

    [Fact]
    public async Task The_plans_rename_applies_to_the_arrays()
    {
        var plan = Plan("""
            "products_as_arrays": ["order_completed"],
            "events": { "order_completed": { "properties": { "value": "revenue", "product_ids": "skus" } } }
            """);

        var attributes = await MoEngageAttributes(plan, "order_completed",
            """{"value":99,"products":[{"product_id":"p-1","price":99}]}""");

        // The map is an allow-list: prices isn't in it, so it's dropped.
        Assert.Equal(new[] { "revenue", "skus" }, attributes.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("p-1", attributes.GetProperty("skus")[0].GetString());
    }

    [Theory]
    [InlineData(""" "products_as_arrays": ["page_viewed"] """, "'page_viewed', which is not an event routed to moengage")]
    [InlineData(""" "products_as_arrays": ["checkout_started"] """, "'checkout_started', which is not an event routed to moengage")]
    [InlineData(""" "products_as_arrays": [null] """, "'null', which is not an event routed to moengage")]
    [InlineData(""" "products_as_arrays": ["cart_viewed", "cart_viewed"] """, "more than once")]
    [InlineData("""
        "products_as_arrays": ["order_completed"],
        "events": { "order_completed": { "properties": { "products": "products" } } }
        """, "lists 'products', which products_as_arrays replaces")]
    // Without the opt-in, an array key is held to the declared properties as before.
    [InlineData("""
        "events": { "order_completed": { "properties": { "product_ids": "product_ids" } } }
        """, "references 'product_ids' which is not in the base properties")]
    public void Plan_load_refuses_a_fan_out_mistake(string moengageBlock, string expectedFragment)
    {
        var error = Assert.Throws<InvalidDataException>(() => Plan(moengageBlock));
        Assert.Contains(expectedFragment, error.Message);
    }

    [Theory]
    [InlineData("amplitude")]
    [InlineData("ga4")]
    public void The_fan_out_is_only_valid_under_moengage(string destination)
    {
        var error = Assert.Throws<InvalidDataException>(() => TrackingPlan.Parse(
            $$"""{ {{Events}}, "destinations": { "{{destination}}": { "products_as_arrays": ["cart_viewed"] } } }"""));
        Assert.Contains("only valid under moengage", error.Message);
    }
}
