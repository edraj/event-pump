using System.Net;
using System.Text.Json;
using EventPump.Config;
using EventPump.Senders;
using EventPump.Worker;
using Xunit;

namespace EventPump.Tests;

/// <summary>
/// SPEC §12 Amplitude shaping, end to end through the senders: a tenant's
/// `destinations.amplitude.items` and `normalize_values` change the Amplitude
/// payload only, and only when the tenant sets them.
/// </summary>
public class AmplitudeItemsBuilderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Bodies.Add(r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static readonly Guid EventId = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid SessionKey = Guid.Parse("018f4d5e-7b20-7abc-8def-0123456789ab");

    private static IdentitySnapshot Identity() => new(
        AnonymousId: Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"),
        UserId: "u-42",
        SessionNumber: 3,
        Ga4ClientId: "c1", Ga4SessionId: "s1",
        FirebaseAppInstanceId: null,
        AmplitudeDeviceId: "d1",
        AdjustAdid: "adid", AdjustPlatformAdId: null,
        Fbp: null, Fbc: null, ClickIdsJson: "{}",
        ContextJson: """{"os":"Android"}""",
        ClientIp: "203.0.113.9");

    private static DeliveryItem Item(string destination, string eventName, string propsJson) => new(
        "shop", 1, DateTime.UtcNow, destination, 0, EventId,
        eventName, "client", DateTime.UtcNow,
        "u-42", Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"), SessionKey,
        propsJson, "{}", Identity());

    private static EpConfig Config() => new()
    {
        DbConnString = "unused",
        Ga4ApiSecret = "s", Ga4MeasurementId = "G-TEST",
        AmplitudeApiKey = "amp",
        MoEngageAppId = "MOE", MoEngageApiKey = "k",
        AdjustAppToken = "app-tok",
        MetaPixelId = "px", MetaAccessToken = "meta-tok",
    };

    private const string Events = """
        "events": {
          "product_viewed": { "origin": "client", "destinations": ["amplitude", "moengage"] },
          "cart_viewed":    { "origin": "client", "destinations": ["amplitude", "moengage"] },
          "brand_viewed":   { "origin": "client", "destinations": ["amplitude", "moengage"] },
          "tab_clicked":    { "origin": "client", "destinations": ["amplitude", "moengage"] }
        }
        """;

    private const string Shaping = """
        "normalize_values": {
          "category_name": { "case": "snake" },
          "brand_name":    { "case": "snake", "strip_suffix": "-[a-z0-9]{5}$" },
          "tab_name":      { "case": "lower", "map": { "profile": "account" } }
        },
        "items": {
          "single_item_events": ["product_viewed"],
          "multi_item_events": ["cart_viewed"],
          "item_category_keys": ["journey_name", "sub_journey_name"]
        }
        """;

    private static TrackingPlan Plan(string amplitudeBlock = Shaping) =>
        TrackingPlan.Parse($$"""{ {{Events}}, "destinations": { "amplitude": { {{amplitudeBlock}} } } }""");

    private static async Task<string> AmplitudeBody(TrackingPlan plan, string eventName, string propsJson)
    {
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), plan), TenantFactory.TimeoutMs, handler: stub)
            .SendAsync(Item("amplitude", eventName, propsJson), default);
        return stub.Bodies[0];
    }

    private static async Task<JsonElement> AmplitudeProps(TrackingPlan plan, string eventName, string propsJson)
    {
        using var doc = JsonDocument.Parse(await AmplitudeBody(plan, eventName, propsJson));
        return doc.RootElement.GetProperty("events")[0].GetProperty("event_properties").Clone();
    }

    internal static async Task<JsonElement> MoEngageAttributes(TrackingPlan plan, string eventName, string propsJson)
    {
        var stub = new StubHandler();
        await new MoEngageSender(TenantFactory.From(Config(), plan), TenantFactory.TimeoutMs, handler: stub)
            .SendAsync(Item("moengage", eventName, propsJson), default);
        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        return doc.RootElement.GetProperty("actions")[0].GetProperty("attributes").Clone();
    }

    private const string ProductProps = """
        {
          "journey_name": "shopping", "sub_journey_name": "product_details",
          "product_id": "p-1001", "product_name": "Acme Speaker",
          "brand_id": "b-7", "brand_name": "acme-x7k2q",
          "seller_id": "s-3", "seller_name": "Northwind Traders",
          "category_id": "c-9", "category_name": "Home Audio",
          "variant_key": "vk-1", "color": "black",
          "price": 120, "quantity": 3, "currency": "usd", "value": 360,
          "in_stock": true, "link": "https://shop.example.com/p/acme-speaker"
        }
        """;

    [Fact]
    public async Task Without_shaping_Amplitude_gets_the_properties_as_sent()
    {
        var plan = TrackingPlan.Parse($$"""{ {{Events}} }""");

        var brand = await AmplitudeProps(plan, "brand_viewed", """{"brand_name":"Coca-Cola","category_name":"Home & Garden"}""");
        Assert.Equal("Coca-Cola", brand.GetProperty("brand_name").GetString());
        Assert.Equal("Home & Garden", brand.GetProperty("category_name").GetString());

        var product = await AmplitudeProps(plan, "product_viewed", ProductProps);
        Assert.False(product.TryGetProperty("items", out _));
        Assert.Equal("p-1001", product.GetProperty("product_id").GetString());
        Assert.Equal("acme-x7k2q", product.GetProperty("brand_name").GetString());
    }

    [Fact]
    public async Task A_single_item_event_lifts_its_product_keys_into_one_item()
    {
        var props = await AmplitudeProps(Plan(), "product_viewed", ProductProps);

        foreach (var lifted in new[] { "product_id", "product_name", "brand_name", "seller_name", "category_name", "price", "quantity", "color", "link" })
            Assert.False(props.TryGetProperty(lifted, out _), lifted);
        Assert.Equal("usd", props.GetProperty("currency").GetString());
        Assert.Equal(360, props.GetProperty("value").GetInt32());
        Assert.True(props.GetProperty("in_stock").GetBoolean());
        Assert.Equal("shopping", props.GetProperty("journey_name").GetString());

        var item = Assert.Single(props.GetProperty("items").EnumerateArray());
        Assert.Equal("shopping", item.GetProperty("item_category").GetString());
        Assert.Equal("product_details", item.GetProperty("item_category2").GetString());
        Assert.Equal("home_audio", item.GetProperty("item_category3").GetString());
        Assert.Equal("p-1001", item.GetProperty("item_id").GetString());
        Assert.Equal("Acme Speaker", item.GetProperty("item_name").GetString());
        Assert.Equal("acme", item.GetProperty("item_brand").GetString());
        Assert.Equal("Northwind Traders", item.GetProperty("item_seller").GetString()); // no rule for seller_name
        Assert.Equal("vk-1", item.GetProperty("item_variant").GetString());
        Assert.Equal("black", item.GetProperty("item_color").GetString());
        Assert.Equal(120, item.GetProperty("price").GetInt32());
        Assert.Equal(3, item.GetProperty("quantity").GetInt32());
        Assert.Equal("https://shop.example.com/p/acme-speaker", item.GetProperty("item_link").GetString());
    }

    [Fact]
    public async Task Without_item_category_keys_the_products_category_is_item_category()
    {
        var plan = Plan("""
            "normalize_values": { "category_name": { "case": "snake" } },
            "items": { "single_item_events": ["product_viewed"] }
            """);

        var item = (await AmplitudeProps(plan, "product_viewed", ProductProps)).GetProperty("items")[0];

        Assert.Equal("home_audio", item.GetProperty("item_category").GetString());
        Assert.False(item.TryGetProperty("item_category2", out _));
    }

    [Fact]
    public async Task A_single_item_event_defaults_quantity_to_one_and_skips_blanks()
    {
        var item = (await AmplitudeProps(Plan(), "product_viewed",
            """{"product_id":"p-1","seller_name":"","price":null,"brand_name":"acme-x7k2q"}""")).GetProperty("items")[0];

        Assert.Equal(1, item.GetProperty("quantity").GetInt32());
        Assert.False(item.TryGetProperty("item_seller", out _));
        Assert.False(item.TryGetProperty("price", out _));
        Assert.Equal("acme", item.GetProperty("item_brand").GetString());
    }

    [Fact]
    public async Task Without_a_product_id_there_are_no_items_and_the_keys_stay()
    {
        var props = await AmplitudeProps(Plan(), "product_viewed", """{"brand_name":"acme-x7k2q","price":120}""");

        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal("acme", props.GetProperty("brand_name").GetString()); // still normalized
        Assert.Equal(120, props.GetProperty("price").GetInt32());
    }

    [Fact]
    public async Task A_plan_rename_does_not_hide_product_keys_from_the_items()
    {
        var plan = Plan($$"""
            "events": {
              "product_viewed": { "properties": { "product_id": "Product ID", "price": "Price", "currency": "Currency" } }
            },
            {{Shaping}}
            """);

        var props = await AmplitudeProps(plan, "product_viewed", ProductProps);

        Assert.False(props.TryGetProperty("Product ID", out _));
        Assert.False(props.TryGetProperty("Price", out _));
        Assert.Equal("usd", props.GetProperty("Currency").GetString());
        var item = props.GetProperty("items")[0];
        Assert.Equal("p-1001", item.GetProperty("item_id").GetString());
        Assert.Equal(120, item.GetProperty("price").GetInt32());
    }

    [Fact]
    public async Task Built_items_replace_a_producers_own_items_key()
    {
        var body = await AmplitudeBody(Plan(), "product_viewed",
            """{"product_id":"p-1","items":[{"item_id":"p-1","quantity":2}]}""");

        using var doc = JsonDocument.Parse(body);
        var props = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.Equal(1, props.EnumerateObject().Count(p => p.Name == "items"));
        Assert.Equal("p-1", props.GetProperty("items")[0].GetProperty("item_id").GetString());
    }

    [Fact]
    public async Task A_producers_own_items_stay_when_nothing_is_built()
    {
        var props = await AmplitudeProps(Plan(), "product_viewed", """{"items":[{"item_id":"p-1","quantity":2}]}""");

        Assert.Equal(2, Assert.Single(props.GetProperty("items").EnumerateArray()).GetProperty("quantity").GetInt32());
    }

    internal const string CartProps = """
        {
          "journey_name": "shopping", "sub_journey_name": "cart",
          "currency": "usd", "value": 440, "products_count": 2,
          "products": [
            {
              "product_id": "p-1", "product_name": "Acme Speaker",
              "brand_name": "acme-x7k2q", "seller_name": "Northwind Traders",
              "category_name": "Home Audio",
              "price": 120, "quantity": 2,
              "link": "https://shop.example.com/p/acme-speaker"
            },
            {
              "product_id": "p-2", "product_name": "Globex Lamp",
              "brand_name": "globex-9qa1z",
              "category_name": "Lighting",
              "price": 200, "quantity": 1,
              "link": "https://shop.example.com/p/globex-lamp"
            }
          ]
        }
        """;

    [Fact]
    public async Task A_multi_item_event_lifts_its_products_list_into_items()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", CartProps);

        Assert.False(props.TryGetProperty("products", out _));
        Assert.Equal(440, props.GetProperty("value").GetInt32());
        Assert.Equal(2, props.GetProperty("products_count").GetInt32());

        var items = props.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("shopping", items[0].GetProperty("item_category").GetString());
        Assert.Equal("cart", items[0].GetProperty("item_category2").GetString());
        Assert.Equal("home_audio", items[0].GetProperty("item_category3").GetString());
        Assert.Equal("p-1", items[0].GetProperty("item_id").GetString());
        Assert.Equal("acme", items[0].GetProperty("item_brand").GetString());
        Assert.Equal("Northwind Traders", items[0].GetProperty("item_seller").GetString());
        Assert.Equal(2, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal("https://shop.example.com/p/acme-speaker", items[0].GetProperty("item_link").GetString());
        Assert.Equal("globex", items[1].GetProperty("item_brand").GetString());
        Assert.Equal(200, items[1].GetProperty("price").GetInt32());
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
        Assert.False(items[1].TryGetProperty("item_seller", out _)); // absent on this product
    }

    [Fact]
    public async Task A_multi_item_event_defaults_quantity_and_skips_missing_fields()
    {
        var items = (await AmplitudeProps(Plan(), "cart_viewed",
            """{"products":[{"product_id":"p-1","price":100},{"product_id":"p-2"}]}""")).GetProperty("items");

        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(100, items[0].GetProperty("price").GetInt32());
        Assert.False(items[1].TryGetProperty("price", out _));
        Assert.Equal(1, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task A_product_without_a_product_id_is_skipped()
    {
        var items = (await AmplitudeProps(Plan(), "cart_viewed",
            """{"products":[{"product_id":"p-1","price":100},{"price":200}]}""")).GetProperty("items");

        Assert.Equal("p-1", Assert.Single(items.EnumerateArray()).GetProperty("item_id").GetString());
    }

    [Fact]
    public async Task Without_a_products_array_there_are_no_items()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", """{"value":300}""");

        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal(300, props.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_products_key_that_is_not_an_array_stays_at_the_top()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", """{"products":"invalid","value":10}""");

        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal("invalid", props.GetProperty("products").GetString());
    }

    // Producers that predate `products` send index-aligned arrays instead.
    internal const string LegacyCartProps = """
        {
          "journey_name": "shopping", "sub_journey_name": "cart",
          "currency": "usd", "value": 440, "products_count": 2,
          "product_ids": ["p-1", "p-2"],
          "product_names": ["Acme Speaker", "Globex Lamp"],
          "brand_names": ["acme-x7k2q", "globex-9qa1z"],
          "seller_names": ["Northwind Traders", ""],
          "category_names": ["Home Audio", "Lighting"],
          "prices": [120, 200],
          "quantities": [2, 1],
          "links": ["https://shop.example.com/p/acme-speaker", "https://shop.example.com/p/globex-lamp"]
        }
        """;

    [Fact]
    public async Task Without_a_products_list_parallel_arrays_build_the_same_items()
    {
        var legacy = await AmplitudeProps(Plan(), "cart_viewed", LegacyCartProps);
        var current = await AmplitudeProps(Plan(), "cart_viewed", CartProps);

        foreach (var lifted in new[] { "product_ids", "product_names", "brand_names", "seller_names", "category_names", "prices", "quantities", "links" })
            Assert.False(legacy.TryGetProperty(lifted, out _), lifted);
        Assert.Equal(2, legacy.GetProperty("products_count").GetInt32());
        // Same items either way, padded '' seller included (no item_seller on the second).
        Assert.Equal(current.GetProperty("items").GetRawText(), legacy.GetProperty("items").GetRawText());
    }

    [Fact]
    public async Task The_fallback_defaults_quantity_and_tolerates_short_arrays()
    {
        var items = (await AmplitudeProps(Plan(), "cart_viewed",
            """{"product_ids":["p-1","p-2"],"prices":[100]}""")).GetProperty("items");

        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(100, items[0].GetProperty("price").GetInt32());
        Assert.False(items[1].TryGetProperty("price", out _));
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task The_fallback_skips_an_index_without_a_product_id()
    {
        var items = (await AmplitudeProps(Plan(), "cart_viewed",
            """{"product_ids":["p-1",""],"prices":[100,200]}""")).GetProperty("items");

        Assert.Equal("p-1", Assert.Single(items.EnumerateArray()).GetProperty("item_id").GetString());
    }

    [Fact]
    public async Task In_the_fallback_without_product_ids_the_arrays_stay()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", """{"prices":[100,200],"value":300}""");

        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal(2, props.GetProperty("prices").GetArrayLength());
    }

    [Fact]
    public async Task In_the_fallback_a_list_key_that_is_not_an_array_stays_at_the_top()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", """{"product_ids":["p-1"],"brand_names":"acme,globex"}""");

        Assert.Equal("acme,globex", props.GetProperty("brand_names").GetString());
        Assert.False(props.GetProperty("items")[0].TryGetProperty("item_brand", out _));
    }

    [Fact]
    public async Task A_products_list_wins_over_parallel_arrays_sent_alongside()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed",
            """{"products":[{"product_id":"p-new"}],"product_ids":["p-old"]}""");

        Assert.Equal("p-new", Assert.Single(props.GetProperty("items").EnumerateArray()).GetProperty("item_id").GetString());
        Assert.False(props.TryGetProperty("products", out _));
        Assert.Equal("p-old", props.GetProperty("product_ids")[0].GetString()); // not what the items carry
    }

    // Older mobile builds send `products` as product-page URLs alongside the
    // parallel arrays. Items[] falls back to those arrays and the URL list
    // stays at the top so it still reaches Amplitude.
    [Fact]
    public async Task A_products_array_of_non_objects_falls_back_to_parallel_arrays()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed", $$"""
            {
              "products": ["https://shop.example.com/p/acme-speaker", "https://shop.example.com/p/globex-lamp"],
              "product_ids": ["p-1", "p-2"],
              "product_names": ["Acme Speaker", "Globex Lamp"],
              "prices": [120, 200],
              "quantities": [2, 1],
              "value": 440
            }
            """);

        var items = props.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("p-1", items[0].GetProperty("item_id").GetString());
        Assert.Equal("p-2", items[1].GetProperty("item_id").GetString());
        // Parallel arrays lifted into items[].
        foreach (var lifted in new[] { "product_ids", "product_names", "prices", "quantities" })
            Assert.False(props.TryGetProperty(lifted, out _), lifted);
        // URL list preserved at the top so it still reaches Amplitude.
        var urls = props.GetProperty("products");
        Assert.Equal(2, urls.GetArrayLength());
        Assert.Equal("https://shop.example.com/p/acme-speaker", urls[0].GetString());
        Assert.Equal(440, props.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task An_empty_products_array_falls_back_to_parallel_arrays()
    {
        var props = await AmplitudeProps(Plan(), "cart_viewed",
            """{"products":[],"product_ids":["p-1"],"prices":[100]}""");

        Assert.Equal("p-1", Assert.Single(props.GetProperty("items").EnumerateArray()).GetProperty("item_id").GetString());
        Assert.Empty(props.GetProperty("products").EnumerateArray());
    }

    [Fact]
    public async Task An_event_not_listed_gets_no_items()
    {
        var props = await AmplitudeProps(Plan(), "brand_viewed", """{"product_id":"p-1","brand_name":"acme-x7k2q"}""");

        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal("p-1", props.GetProperty("product_id").GetString());
    }

    [Fact]
    public async Task Amplitude_normalizes_while_MoEngage_keeps_the_label()
    {
        const string brand = """{"brand_name":"acme-x7k2q","category_name":"Home Security","brand_id":"b-7"}""";
        var amplitude = await AmplitudeProps(Plan(), "brand_viewed", brand);
        var moengage = await MoEngageAttributes(Plan(), "brand_viewed", brand);

        Assert.Equal("acme", amplitude.GetProperty("brand_name").GetString());
        Assert.Equal("home_security", amplitude.GetProperty("category_name").GetString());
        Assert.Equal("b-7", amplitude.GetProperty("brand_id").GetString()); // no rule
        Assert.Equal("acme-x7k2q", moengage.GetProperty("brand_name").GetString());
        Assert.Equal("Home Security", moengage.GetProperty("category_name").GetString());

        Assert.Equal("account", (await AmplitudeProps(Plan(), "tab_clicked", """{"tab_name":"Profile"}"""))
            .GetProperty("tab_name").GetString());
        Assert.Equal("Profile", (await MoEngageAttributes(Plan(), "tab_clicked", """{"tab_name":"Profile"}"""))
            .GetProperty("tab_name").GetString());
    }

    [Fact]
    public async Task MoEngage_keeps_the_flat_product_shape_for_single_item_events()
    {
        var attributes = await MoEngageAttributes(Plan(), "product_viewed", ProductProps);

        Assert.False(attributes.TryGetProperty("items", out _));
        Assert.False(attributes.TryGetProperty("products", out _));
        Assert.Equal("p-1001", attributes.GetProperty("product_id").GetString());
    }
}
