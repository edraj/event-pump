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
}
