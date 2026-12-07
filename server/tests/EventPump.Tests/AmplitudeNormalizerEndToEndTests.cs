using System.Net;
using System.Text.Json;
using EventPump.Config;
using EventPump.Senders;
using EventPump.Worker;
using Xunit;

namespace EventPump.Tests;

/// <summary>
/// End-to-end confirmation that <see cref="AmplitudeValueNormalizer"/> runs
/// on the Amplitude payload only. MoEngage keeps the raw display label so
/// campaign copy stays human-readable; Amplitude gets the TSD stable key
/// for dashboard consistency.
/// </summary>
public class AmplitudeNormalizerEndToEndTests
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

    /// <summary>
    /// A tracking plan where view_category passes category_name through
    /// identically on Amplitude and MoEngage. The sender's normaliser is
    /// the only layer that touches values; this plan proves it.
    /// </summary>
    private static TrackingPlan Plan() => TrackingPlan.Parse(
        """
        {
          "events": {
            "view_category": {
              "origin": "client",
              "destinations": ["amplitude", "moengage"],
              "properties": ["category_name", "category_id"]
            },
            "click_navigation": {
              "origin": "client",
              "destinations": ["amplitude", "moengage"],
              "properties": ["tab_name", "click_position"]
            }
          },
          "destinations": {
            "amplitude": {
              "events": {
                "view_category": {
                  "name": "Category Viewed",
                  "properties": {
                    "category_name": "category_name",
                    "category_id": "category_id"
                  }
                },
                "click_navigation": {
                  "name": "Navigation Clicked",
                  "properties": {
                    "tab_name": "tab_name",
                    "click_position": "click_position"
                  }
                }
              }
            },
            "moengage": {
              "events": {
                "view_category": {
                  "name": "Category Viewed",
                  "properties": {
                    "category_name": "category_name",
                    "category_id": "category_id"
                  }
                },
                "click_navigation": {
                  "name": "Navigation Clicked",
                  "properties": {
                    "tab_name": "tab_name",
                    "click_position": "click_position"
                  }
                }
              }
            }
          }
        }
        """);

    [Fact]
    public async Task Amplitude_snake_cases_category_name()
    {
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "view_category", """{"category_name":"Home Security","category_id":"cat-123"}"""), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var props = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.Equal("home_security", props.GetProperty("category_name").GetString());
        Assert.Equal("cat-123", props.GetProperty("category_id").GetString()); // not in allowlist — raw
    }

    [Fact]
    public async Task Amplitude_lowercases_and_remaps_profile_tab_name()
    {
        var stub = new StubHandler();
        await new AmplitudeSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stub).SendAsync(
            Item("amplitude", "click_navigation", """{"tab_name":"Profile","click_position":"bottom"}"""), default);

        using var doc = JsonDocument.Parse(stub.Bodies[0]);
        var props = doc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.Equal("account", props.GetProperty("tab_name").GetString());
        Assert.Equal("bottom", props.GetProperty("click_position").GetString()); // not in allowlist — raw
    }

    [Fact]
    public async Task MoEngage_keeps_raw_category_name_when_Amplitude_normalises()
    {
        var stubAmp = new StubHandler();
        var stubMoe = new StubHandler();

        await new AmplitudeSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stubAmp).SendAsync(
            Item("amplitude", "view_category", """{"category_name":"Home Security","category_id":"cat-123"}"""), default);
        await new MoEngageSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stubMoe).SendAsync(
            Item("moengage", "view_category", """{"category_name":"Home Security","category_id":"cat-123"}"""), default);

        using var ampDoc = JsonDocument.Parse(stubAmp.Bodies[0]);
        var ampProps = ampDoc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.Equal("home_security", ampProps.GetProperty("category_name").GetString());

        using var moeDoc = JsonDocument.Parse(stubMoe.Bodies[0]);
        var moeAttrs = moeDoc.RootElement.GetProperty("actions")[0].GetProperty("attributes");
        Assert.Equal("Home Security", moeAttrs.GetProperty("category_name").GetString()); // raw label preserved
    }

    [Fact]
    public async Task MoEngage_keeps_raw_tab_name_profile_when_Amplitude_remaps()
    {
        var stubAmp = new StubHandler();
        var stubMoe = new StubHandler();

        await new AmplitudeSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stubAmp).SendAsync(
            Item("amplitude", "click_navigation", """{"tab_name":"Profile","click_position":"bottom"}"""), default);
        await new MoEngageSender(TenantFactory.From(Config(), Plan()), TenantFactory.TimeoutMs, handler: stubMoe).SendAsync(
            Item("moengage", "click_navigation", """{"tab_name":"Profile","click_position":"bottom"}"""), default);

        using var ampDoc = JsonDocument.Parse(stubAmp.Bodies[0]);
        var ampProps = ampDoc.RootElement.GetProperty("events")[0].GetProperty("event_properties");
        Assert.Equal("account", ampProps.GetProperty("tab_name").GetString());

        using var moeDoc = JsonDocument.Parse(stubMoe.Bodies[0]);
        var moeAttrs = moeDoc.RootElement.GetProperty("actions")[0].GetProperty("attributes");
        Assert.Equal("Profile", moeAttrs.GetProperty("tab_name").GetString()); // raw, no lowercase, no remap
    }
}
