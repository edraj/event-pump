using System.Net;
using System.Text;
using System.Text.Json;
using EventPump.Config;
using EventPump.Senders;
using EventPump.Worker;
using Xunit;

namespace EventPump.Tests;

/// <summary>
/// End-to-end tests for <see cref="AmplitudeItemsBuilder"/>. Confirms the
/// flat ecommerce payload Zain Mart's mobile emits is reshaped into the
/// TSD <c>items[]</c> array on Amplitude only — MoEngage keeps the flat
/// shape (the sender for it does not call the builder).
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

    private static TrackingPlan Plan() => TrackingPlan.Parse(
        """
        {
          "events": {
            "view_product": {
              "origin": "client",
              "destinations": ["amplitude", "moengage"],
              "properties": [
                "journey_name", "sub_journey_name", "page_type",
                "country", "account_type", "language",
                "product_id", "product_name", "brand_name", "brand_id",
                "seller_name", "seller_id", "category_name", "category_id",
                "color", "storage", "variant_name", "variant_key",
                "price", "currency", "value", "in_stock", "is_favorite", "link"
              ]
            }
          },
          "destinations": {
            "amplitude": {
              "events": {
                "view_product": {
                  "name": "Product Viewed",
                  "properties": {
                    "journey_name": "journey_name",
                    "sub_journey_name": "sub_journey_name",
                    "page_type": "page_type",
                    "country": "country_cd",
                    "account_type": "account_type",
                    "language": "language_cd",
                    "product_id": "product_id",
                    "product_name": "product_name",
                    "brand_name": "brand_name",
                    "brand_id": "brand_id",
                    "seller_name": "seller_name",
                    "seller_id": "seller_id",
                    "category_name": "category_name",
                    "category_id": "category_id",
                    "color": "color",
                    "storage": "storage",
                    "variant_name": "variant_name",
                    "variant_key": "variant_key",
                    "price": "price",
                    "currency": "currency",
                    "value": "value",
                    "in_stock": "in_stock",
                    "is_favorite": "is_favorite",
                    "link": "link"
                  }
                }
              }
            },
            "moengage": {
              "events": {
                "view_product": {
                  "name": "Product Viewed",
                  "properties": {
                    "journey_name": "journey_name",
                    "product_id": "product_id",
                    "product_name": "product_name",
                    "brand_name": "brand_name",
                    "price": "price",
                    "currency": "currency"
                  }
                }
              }
            }
          }
        }
        """);

    private const string FlatProps = """
        {
          "journey_name":"ecommerce",
          "sub_journey_name":"product_details",
          "page_type":"product_details_screen",
          "country":"iq",
          "account_type":"logged_in",
          "language":"en",
          "product_id":"b7362...",
          "product_name":"honor-x5c-dual-sim-6-74-inch-...",
          "brand_name":"honor-cj74x",
          "brand_id":"brand-123",
          "seller_name":"elryan-info",
          "seller_id":"elryan",
          "category_name":"mobiles-w510b",
          "category_id":"cat-mob",
          "color":"6uhXMxW",
          "storage":"7b7287r",
          "variant_name":"elryan#4-W3W0R-X5c-DS-4/64GB",
          "variant_key":"vkey-1",
          "price":319300,
          "currency":"iqd",
          "value":319300,
          "in_stock":true,
          "is_favorite":false,
          "link":"https://uat.zainmart.com/..."
        }
        """;

    [Fact]
    public async Task Amplitude_lifts_flat_ecommerce_keys_into_items_array()
    {
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_product", FlatProps), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var evt = doc.RootElement.GetProperty("events")[0];
        var props = evt.GetProperty("event_properties");

        // The flat per-item keys are gone from the top level.
        Assert.False(props.TryGetProperty("product_id", out _));
        Assert.False(props.TryGetProperty("product_name", out _));
        Assert.False(props.TryGetProperty("brand_name", out _));
        Assert.False(props.TryGetProperty("color", out _));
        Assert.False(props.TryGetProperty("storage", out _));
        Assert.False(props.TryGetProperty("variant_key", out _));
        Assert.False(props.TryGetProperty("price", out _));

        // Event-level fields remain at the top.
        Assert.Equal("iqd", props.GetProperty("currency").GetString());
        Assert.Equal(319300, props.GetProperty("value").GetInt32());
        Assert.True(props.GetProperty("in_stock").GetBoolean());
        Assert.False(props.GetProperty("is_favorite").GetBoolean());

        // items[] appears with the expected shape.
        var items = props.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        var item0 = items[0];

        Assert.Equal("ecommerce", item0.GetProperty("item_category").GetString());
        Assert.Equal("product_details", item0.GetProperty("item_category2").GetString());

        Assert.Equal("b7362...", item0.GetProperty("item_id").GetString());
        Assert.Equal("honor-x5c-dual-sim-6-74-inch-...", item0.GetProperty("item_name").GetString());
        // brand_name gets LowerSnakeStripSuffix via the normaliser -> "honor"
        Assert.Equal("honor", item0.GetProperty("item_brand").GetString());
        Assert.Equal("elryan_info", item0.GetProperty("item_seller").GetString()); // seller_name → LowerSnake, '-info' kept
        Assert.Equal("mobiles_w510b", item0.GetProperty("item_category3").GetString()); // category_name snake-cased
        Assert.Equal("vkey-1", item0.GetProperty("item_variant").GetString());
        Assert.Equal("6uhXMxW", item0.GetProperty("item_color").GetString()); // not in normaliser allowlist
        Assert.Equal("7b7287r", item0.GetProperty("item_storage").GetString());
        Assert.Equal(319300, item0.GetProperty("price").GetInt32());
        Assert.Equal(1, item0.GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task MoEngage_keeps_flat_shape_no_items_array()
    {
        var stub = new StubHandler();
        await new MoEngageSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("moengage", "view_product", FlatProps), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var attrs = doc.RootElement.GetProperty("actions")[0].GetProperty("attributes");

        // Flat keys survived; no items[] wrapping.
        Assert.False(attrs.TryGetProperty("items", out _));
        Assert.Equal("b7362...", attrs.GetProperty("product_id").GetString());
        Assert.Equal("honor-cj74x", attrs.GetProperty("brand_name").GetString()); // raw suffix kept for MoEngage
    }

    [Fact]
    public async Task Amplitude_non_items_event_keeps_flat_shape()
    {
        // `search` is not in the single-item event list — no items[] wrap.
        var plan = TrackingPlan.Parse(
            """
            {
              "events": {
                "search": {
                  "origin": "client",
                  "destinations": ["amplitude"],
                  "properties": ["search_term", "results_count"]
                }
              },
              "destinations": {
                "amplitude": {
                  "events": {
                    "search": {
                      "name": "Products Searched",
                      "properties": {
                        "search_term": "search_term",
                        "results_count": "results_count"
                      }
                    }
                  }
                }
              }
            }
            """);
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), plan), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "search", """{"search_term":"honor","results_count":12}"""), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var props = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.False(props.TryGetProperty("items", out _));
        Assert.Equal("honor", props.GetProperty("search_term").GetString());
    }

    private static TrackingPlan WishlistPlan() => TrackingPlan.Parse(
        """
        {
          "events": {
            "view_wishlist": {
              "origin": "client",
              "destinations": ["amplitude", "moengage"],
              "properties": [
                "journey_name", "sub_journey_name", "page_type",
                "country", "account_type", "language",
                "currency", "item_list_id", "item_list_name", "products_count",
                "product_ids", "product_names",
                "brand_ids", "brand_names",
                "seller_ids", "seller_names",
                "category_ids", "category_names",
                "prices", "variant_keys", "links"
              ]
            }
          },
          "destinations": {
            "amplitude": {
              "events": {
                "view_wishlist": {
                  "name": "Wishlist Viewed",
                  "properties": {
                    "journey_name": "journey_name",
                    "sub_journey_name": "sub_journey_name",
                    "page_type": "page_type",
                    "country": "country_cd",
                    "account_type": "account_type",
                    "language": "language_cd",
                    "currency": "currency",
                    "item_list_id": "item_list_id",
                    "item_list_name": "item_list_name",
                    "products_count": "products_count",
                    "product_ids": "product_ids",
                    "product_names": "product_names",
                    "brand_ids": "brand_ids",
                    "brand_names": "brand_names",
                    "seller_ids": "seller_ids",
                    "seller_names": "seller_names",
                    "category_ids": "category_ids",
                    "category_names": "category_names",
                    "prices": "prices",
                    "variant_keys": "variant_keys",
                    "links": "links"
                  }
                }
              }
            },
            "moengage": {
              "events": {
                "view_wishlist": {
                  "name": "Wishlist Viewed",
                  "properties": {
                    "products_count": "products_count",
                    "product_ids": "product_ids",
                    "product_names": "product_names",
                    "brand_names": "brand_names"
                  }
                }
              }
            }
          }
        }
        """);

    private const string WishlistProps = """
        {
          "journey_name":"ecommerce",
          "sub_journey_name":"wishlist",
          "page_type":"wishlist_screen",
          "country":"iq",
          "account_type":"logged_in",
          "language":"en",
          "currency":"iqd",
          "item_list_id":"wishlist",
          "item_list_name":"Wishlist",
          "products_count":2,
          "product_ids":["sn-honor-x5c","sn-honor-x6c"],
          "product_names":["honor-x5c-dual-sim","honor-x6c-dual-sim"],
          "brand_ids":["honor","honor"],
          "brand_names":["honor-cj74x","honor-cj74x"],
          "seller_ids":["elryan",""],
          "seller_names":["elryan-info",""],
          "category_ids":["cat-mob","cat-mob"],
          "category_names":["mobiles-w510b","mobiles-w510b"],
          "prices":[319300,214250],
          "variant_keys":["vkey-1",""],
          "links":[
            "https://uat.zainmart.com/products/honor-x5c-dual-sim/sellers/elryan/vkey-1",
            "https://uat.zainmart.com/products/honor-x6c-dual-sim"
          ]
        }
        """;

    [Fact]
    public async Task Amplitude_zips_parallel_arrays_into_items_for_view_wishlist()
    {
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), WishlistPlan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_wishlist", WishlistProps), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var props = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");

        // Parallel arrays are gone from the top level.
        Assert.False(props.TryGetProperty("product_ids", out _));
        Assert.False(props.TryGetProperty("product_names", out _));
        Assert.False(props.TryGetProperty("brand_names", out _));
        Assert.False(props.TryGetProperty("seller_names", out _));
        Assert.False(props.TryGetProperty("category_names", out _));
        Assert.False(props.TryGetProperty("prices", out _));
        Assert.False(props.TryGetProperty("variant_keys", out _));
        Assert.False(props.TryGetProperty("links", out _));

        // Event-level fields (list attribution + currency + common block) stay at the top.
        Assert.Equal("iqd", props.GetProperty("currency").GetString());
        Assert.Equal("wishlist", props.GetProperty("item_list_id").GetString());
        Assert.Equal("Wishlist", props.GetProperty("item_list_name").GetString());
        Assert.Equal(2, props.GetProperty("products_count").GetInt32());
        Assert.Equal("iq", props.GetProperty("country_cd").GetString());
        Assert.Equal("en", props.GetProperty("language_cd").GetString());

        // items[] has one entry per index with the right item_ keys and values.
        var items = props.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var i0 = items[0];
        Assert.Equal("ecommerce", i0.GetProperty("item_category").GetString());
        Assert.Equal("wishlist", i0.GetProperty("item_category2").GetString());
        Assert.Equal("sn-honor-x5c", i0.GetProperty("item_id").GetString());
        Assert.Equal("honor-x5c-dual-sim", i0.GetProperty("item_name").GetString());
        // brand_names[i] flows through LowerSnakeStripSuffix via "brand_name".
        Assert.Equal("honor", i0.GetProperty("item_brand").GetString());
        // seller_names[i] flows through LowerSnake via "seller_name" — '-info' kept.
        Assert.Equal("elryan_info", i0.GetProperty("item_seller").GetString());
        // category_names[i] snake-cased via "category_name".
        Assert.Equal("mobiles_w510b", i0.GetProperty("item_category3").GetString());
        Assert.Equal(319300, i0.GetProperty("price").GetInt32());
        Assert.Equal("vkey-1", i0.GetProperty("item_variant").GetString());
        Assert.Equal(
            "https://uat.zainmart.com/products/honor-x5c-dual-sim/sellers/elryan/vkey-1",
            i0.GetProperty("item_link").GetString());
        Assert.Equal(1, i0.GetProperty("quantity").GetInt32());

        var i1 = items[1];
        Assert.Equal("sn-honor-x6c", i1.GetProperty("item_id").GetString());
        Assert.Equal("honor", i1.GetProperty("item_brand").GetString());
        Assert.Equal(214250, i1.GetProperty("price").GetInt32());
        // Empty seller / variant slots drop their keys rather than write ''.
        Assert.False(i1.TryGetProperty("item_seller", out _));
        Assert.False(i1.TryGetProperty("item_seller_id", out _));
        Assert.False(i1.TryGetProperty("item_variant", out _));
    }

    [Fact]
    public async Task MoEngage_view_wishlist_keeps_parallel_arrays_no_items()
    {
        var stub = new StubHandler();
        await new MoEngageSender(TenantFactory.From(Config(), WishlistPlan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("moengage", "view_wishlist", WishlistProps), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var attrs = doc.RootElement.GetProperty("actions")[0].GetProperty("attributes");

        Assert.False(attrs.TryGetProperty("items", out _));
        Assert.Equal(2, attrs.GetProperty("product_ids").GetArrayLength());
        // Raw suffix kept for MoEngage — no Amplitude-only normaliser runs here.
        Assert.Equal("honor-cj74x", attrs.GetProperty("brand_names")[0].GetString());
    }

    private static TrackingPlan CartPlan() => TrackingPlan.Parse(
        """
        {
          "events": {
            "view_cart": {
              "origin": "client",
              "destinations": ["amplitude"],
              "properties": [
                "journey_name", "sub_journey_name", "page_type",
                "country", "account_type", "language",
                "currency", "value", "item_list_id", "item_list_name", "products_count",
                "product_ids", "product_names",
                "brand_ids", "brand_names",
                "prices", "quantities", "variant_keys"
              ]
            }
          },
          "destinations": {
            "amplitude": {
              "events": {
                "view_cart": {
                  "name": "Cart Viewed",
                  "properties": {
                    "journey_name": "journey_name",
                    "sub_journey_name": "sub_journey_name",
                    "page_type": "page_type",
                    "country": "country_cd",
                    "account_type": "account_type",
                    "language": "language_cd",
                    "currency": "currency",
                    "value": "value",
                    "item_list_id": "item_list_id",
                    "item_list_name": "item_list_name",
                    "products_count": "products_count",
                    "product_ids": "product_ids",
                    "product_names": "product_names",
                    "brand_ids": "brand_ids",
                    "brand_names": "brand_names",
                    "prices": "prices",
                    "quantities": "quantities",
                    "variant_keys": "variant_keys"
                  }
                }
              }
            }
          }
        }
        """);

    [Fact]
    public async Task Amplitude_view_cart_zips_quantities_into_items_quantity()
    {
        // Two cart lines with different quantities — the per-item quantity from
        // the `quantities` column wins over the default-to-1 fallback.
        const string props = """
            {
              "journey_name":"ecommerce","sub_journey_name":"cart","page_type":"cart_screen",
              "country":"iq","account_type":"logged_in","language":"en",
              "currency":"iqd","value":490000,
              "item_list_id":"cart","item_list_name":"Cart","products_count":2,
              "product_ids":["sn-a","sn-b"],
              "product_names":["slug-a","slug-b"],
              "brand_ids":["brand-a","brand-b"],
              "brand_names":["honor-cj74x","samsung-ab12x"],
              "prices":[170000,80000],
              "quantities":[2,1],
              "variant_keys":["vk-a","vk-b"]
            }
            """;
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), CartPlan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_cart", props), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var ep = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");

        // Cart-level fields stay at the top.
        Assert.Equal(490000, ep.GetProperty("value").GetInt32());
        Assert.Equal("cart", ep.GetProperty("item_list_id").GetString());

        var items = ep.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        // Per-item quantities carry through, not the default.
        Assert.Equal(2, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
        Assert.Equal(170000, items[0].GetProperty("price").GetInt32());
        // Suffix strip still runs via brand_name normaliser rule.
        Assert.Equal("honor", items[0].GetProperty("item_brand").GetString());
        Assert.Equal("samsung", items[1].GetProperty("item_brand").GetString());
    }

    [Fact]
    public async Task Amplitude_view_wishlist_still_defaults_quantity_when_no_quantities_column()
    {
        // view_wishlist carries no `quantities` column — each item still gets
        // the quantity:1 default.
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), WishlistPlan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_wishlist", WishlistProps), default);
        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var items = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties").GetProperty("items");
        Assert.Equal(1, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task Amplitude_view_wishlist_tolerates_misaligned_array_lengths()
    {
        // Producer sends a shorter prices array. The longer arrays still produce
        // items[] entries; the shorter one just drops its field past its length.
        const string props = """
            {
              "journey_name":"ecommerce",
              "sub_journey_name":"wishlist",
              "page_type":"wishlist_screen",
              "country":"iq","account_type":"not_logged_in","language":"en",
              "currency":"iqd","item_list_id":"wishlist","item_list_name":"Wishlist",
              "products_count":2,
              "product_ids":["a","b"],
              "product_names":["slug-a","slug-b"],
              "prices":[100]
            }
            """;
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), WishlistPlan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_wishlist", props), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var items = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties").GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(100, items[0].GetProperty("price").GetInt32());
        Assert.False(items[1].TryGetProperty("price", out _));
        Assert.Equal("b", items[1].GetProperty("item_id").GetString());
    }
}
