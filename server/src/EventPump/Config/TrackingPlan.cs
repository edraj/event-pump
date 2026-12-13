using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhoneNumbers;

namespace EventPump.Config;

/// <summary>
/// The tracking plan (SPEC §13): the single source of truth for event names,
/// their producing origin, routing, per-destination translations (SPEC §6.2),
/// and the user-attribute allowlist (SPEC §6.1). Loaded from the
/// EP_TRACKING_PLAN file and synced into event_registry at boot.
/// </summary>
public sealed class TrackingPlan
{
    public const string AttributesSyncedEventName = "ep_attributes_synced";

    // Destinations stay empty in the plan: routing is per tenant, decided by
    // TenantConfig.ErasureDestinations(). A baked-in list would mint delivery
    // rows for pipelines SenderFactory never registered, stranding them
    // `pending` forever.
    public const string ErasureRequestedEventName = "ep_erasure_requested";

    public const string AttributesErasureRequestedEventName =
        "ep_attributes_erasure_requested";

    public const string FirstVisitEventName = "first_visit";
    public const string MoEngageCustomerDestination = "moengage_customer";

    public const string MoEngageErasureDestination = "moengage_erasure";
    public const string AdjustErasureDestination = "adjust_erasure";
    public const string AmplitudeErasureDestination = "amplitude_erasure";
    public const string Ga4ErasureDestination = "ga4_erasure";

    public static bool IsErasureDestination(string destination) =>
        destination is MoEngageErasureDestination or AdjustErasureDestination
                    or AmplitudeErasureDestination or Ga4ErasureDestination;

    [JsonPropertyName("events")]
    public Dictionary<string, PlanEvent> Events { get; set; } = [];

    [JsonPropertyName("attributes")]
    public Dictionary<string, AttributeDef> Attributes { get; set; } = [];

    /// <summary>
    /// SPEC §6.2: per-destination event-name and property-key rename map.
    /// Keyed by destination code (`ga4`, `moengage`, `amplitude`, `adjust`,
    /// `meta`). Each entry lists renames for a subset of events routed to
    /// that destination. R6 forbids `name` under `adjust` — Adjust identifies
    /// events by token, not name.
    /// </summary>
    [JsonPropertyName("destinations")]
    public Dictionary<string, DestinationOverrides> Destinations { get; set; } = [];

    public static TrackingPlan Parse(string json)
    {
        TrackingPlan? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize(json, PlanJsonContext.Default.TrackingPlan);
        }
        catch (JsonException ex) when (ex.Path is { } path)
        {
            // Carries AttributeDef's unmapped-member refusal: a misspelled key
            // (`country_code` for `country_codes`) must not load clean with the
            // setting silently off. Same failure mode as meta_name below.
            throw new InvalidDataException($"tracking plan: {path.TrimStart('$', '.')}: {ex.Message}", ex);
        }
        var plan = parsed ?? throw new InvalidDataException("tracking plan: empty document");
        RejectRetiredMetaName(json);
        foreach (var (name, evt) in plan.Events)
        {
            if (!Model.EventName.IsValid(name))
                throw new InvalidDataException($"tracking plan: invalid event name '{name}'");
            if (evt.Origin is not ("client" or "server"))
                throw new InvalidDataException($"tracking plan: event '{name}' origin must be client|server");
            if (evt.Reserved && evt.Origin != "server")
                throw new InvalidDataException($"tracking plan: reserved event '{name}' must have origin=server");

            if (name == FirstVisitEventName && (evt.Origin != "server" || evt.Reserved))
            {
                throw new InvalidDataException(
                    $"tracking plan: event '{FirstVisitEventName}' must have origin=server and must not be "
                    + "reserved — the pump emits it, not a producer. Declare it to set its destinations, but "
                    + "leave those two alone: anything else makes emit_event() raise inside the caller's "
                    + "transaction for every first-time visitor, permanently breaking /v1/identity and any "
                    + "producer that emits for a new anonymous_id.");
            }
        }
        foreach (var (name, def) in plan.Attributes)
        {
            if (!Model.AttributeName.IsValid(name))
                throw new InvalidDataException($"tracking plan: invalid attribute name '{name}'");
            if (def.Type is not ("string" or "email" or "e164" or "enum"))
                throw new InvalidDataException($"tracking plan: attribute '{name}' unknown type '{def.Type}'");
            if (def.Type == "enum" && (def.Values is null || def.Values.Length == 0))
                throw new InvalidDataException($"tracking plan: enum attribute '{name}' requires non-empty values");
            if (def.CountryCodes is { } codes)
            {
                if (def.Type != "e164")
                    throw new InvalidDataException($"tracking plan: attribute '{name}' country_codes is only valid for type e164");
                foreach (var code in codes)
                {
                    // 1-digit codes (+1, +7) are refused: their numbers overlap other
                    // countries' national numbers.
                    // A leading 0 is refused before int.Parse can drop it: "044"
                    // would look up as GB, yet no phone's digits start with 044.
                    if (code is null || code.Length is < 2 or > 3 || code[0] == '0' || !code.All(char.IsAsciiDigit)
                        || PhoneNumberUtil.GetInstance().GetRegionCodeForCountryCode(int.Parse(code, CultureInfo.InvariantCulture)) == "ZZ")
                    {
                        throw new InvalidDataException(
                            $"tracking plan: attribute '{name}' country code '{code ?? "null"}' must be a 2-3 digit calling code without +");
                    }
                }
            }
        }

        // Auto-inject the reserved attribute-sync event so producers cannot use
        // the name and the SQL/HTTP registry both know about it (SPEC §6.1).
        plan.Events[AttributesSyncedEventName] = new PlanEvent
        {
            Origin = "server",
            Destinations = [MoEngageCustomerDestination],
            Reserved = true,
        };

        foreach (var reservedErasure in
                 new[] { ErasureRequestedEventName, AttributesErasureRequestedEventName })
        {
            plan.Events[reservedErasure] = new PlanEvent
            {
                Origin = "server",
                Destinations = [],
                Reserved = true,
            };
        }

        // SPEC §6.2 R6: Adjust identifies events by token, not name — a `name`
        // rename under `destinations.adjust` would do nothing and confuse anyone
        // who wrote it. Reject at boot.
        if (plan.Destinations.TryGetValue("adjust", out var adjustDest))
        {
            foreach (var (evtName, evt) in adjustDest.Events)
            {
                if (evt.Name is not null)
                    throw new InvalidDataException(
                        $"tracking plan: destinations.adjust.events.{evtName}.name is not allowed " +
                        "— Adjust identifies events by token, not name. Set adjust_token on the event " +
                        "and use destinations.adjust.events.<x>.properties for attribute renames.");
            }
        }

        // SPEC §6.2 R7: every event in a rename map must exist in the top-level
        // `events` block, and the destination that owns the rename must actually
        // route to that event. Otherwise the rename is unreachable dead config.
        // Also: any property key declared under a destination must be in the
        // event's base `properties` schema (when one is declared).
        foreach (var (destName, dest) in plan.Destinations)
        {
            foreach (var (evtName, overrides) in dest.Events)
            {
                if (!plan.Events.TryGetValue(evtName, out var evt))
                    throw new InvalidDataException(
                        $"tracking plan: destinations.{destName}.events references undefined event '{evtName}'");
                if (!evt.Destinations.Contains(destName))
                    throw new InvalidDataException(
                        $"tracking plan: destinations.{destName}.events.{evtName} exists but " +
                        $"'{evtName}' does not route to '{destName}'");
                if (evt.Properties is { } baseProps && overrides.Properties is { } destProps)
                {
                    // A products_as_arrays event's map renames the arrays the
                    // fan-out writes from its declared products list.
                    var fansOut = dest.ProductsAsArrays?.Contains(evtName) == true
                                  && baseProps.Contains(ProductArrays.ProductsKey);
                    foreach (var (canonical, _) in destProps)
                    {
                        if (!baseProps.Contains(canonical) && !(fansOut && ProductArrays.IsArrayKey(canonical)))
                            throw new InvalidDataException(
                                $"tracking plan: destinations.{destName}.events.{evtName}.properties " +
                                $"references '{canonical}' which is not in the base properties of '{evtName}'");
                    }
                }
            }
            ValidateAmplitudeShaping(plan, destName, dest);
            ValidateProductsAsArrays(plan, destName, dest);
        }

        return plan;
    }

    /// <summary>
    /// SPEC §12: `destinations.moengage.products_as_arrays`. A listed event
    /// that doesn't reach MoEngage would leave the fan-out silently off, so it
    /// fails the plan load.
    /// </summary>
    private static void ValidateProductsAsArrays(TrackingPlan plan, string destName, DestinationOverrides dest)
    {
        if (dest.ProductsAsArrays is not { } events) return;
        if (destName != "moengage")
            throw new InvalidDataException(
                $"tracking plan: destinations.{destName}: products_as_arrays is only valid under moengage");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var evtName in events)
        {
            if (evtName is null || !plan.Events.TryGetValue(evtName, out var evt) || !evt.Destinations.Contains("moengage"))
                throw new InvalidDataException(
                    $"tracking plan: destinations.moengage.products_as_arrays lists '{evtName ?? "null"}', which is not an event routed to moengage");
            if (!seen.Add(evtName))
                throw new InvalidDataException(
                    $"tracking plan: destinations.moengage.products_as_arrays lists '{evtName}' more than once");
            // The map runs after the fan-out, so a map that keeps `products`
            // and none of the arrays would drop every product without a word.
            if (dest.Events.TryGetValue(evtName, out var map) && map.Properties?.ContainsKey(ProductArrays.ProductsKey) == true)
                throw new InvalidDataException(
                    $"tracking plan: destinations.moengage.events.{evtName}.properties lists 'products', which " +
                    "products_as_arrays replaces before the rename; list the arrays to keep (product_ids, prices, …) instead");
        }
    }

    /// <summary>
    /// SPEC §12: the Amplitude-only shaping blocks. Each mistake here would
    /// otherwise load clean and leave the shaping silently off for an event or
    /// a remap, so all of them fail the plan load.
    /// </summary>
    private static void ValidateAmplitudeShaping(TrackingPlan plan, string destName, DestinationOverrides dest)
    {
        if (dest.NormalizeValues is null && dest.Items is null) return;
        if (destName != "amplitude")
            throw new InvalidDataException(
                $"tracking plan: destinations.{destName}: normalize_values and items are only valid under amplitude");

        foreach (var (key, rule) in dest.NormalizeValues ?? [])
        {
            if (rule is null)
                throw new InvalidDataException($"tracking plan: destinations.amplitude.normalize_values.{key} must be an object");
            rule.Validate($"destinations.amplitude.normalize_values.{key}");
        }

        if (dest.Items is not { } items) return;
        // JSON null arrives as a null array, which the checks below read as empty.
        items.SingleItemEvents ??= [];
        items.MultiItemEvents ??= [];
        items.ItemCategoryKeys ??= [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var evtName in items.SingleItemEvents.Concat(items.MultiItemEvents))
        {
            if (evtName is null || !plan.Events.TryGetValue(evtName, out var evt) || !evt.Destinations.Contains("amplitude"))
                throw new InvalidDataException(
                    $"tracking plan: destinations.amplitude.items lists '{evtName ?? "null"}', which is not an event routed to amplitude");
            if (!seen.Add(evtName))
                throw new InvalidDataException(
                    $"tracking plan: destinations.amplitude.items lists '{evtName}' more than once");
        }
        if (items.ItemCategoryKeys.Length >= ItemsShaping.MaxCategoryLevels
            || items.ItemCategoryKeys.Any(string.IsNullOrEmpty))
        {
            throw new InvalidDataException(
                $"tracking plan: destinations.amplitude.items.item_category_keys takes at most " +
                $"{ItemsShaping.MaxCategoryLevels - 1} non-empty property names (the product's category takes the next level)");
        }
    }

    public static TrackingPlan Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>
    /// SPEC §6.2 R4: `meta_name` was replaced by the per-destination rename map.
    /// System.Text.Json ignores unknown members, so a plan still carrying the
    /// retired key would load clean and silently stop renaming events for Meta —
    /// `order_placed` would reach Meta under its canonical name instead of
    /// `Purchase`, with nothing in the logs. Fail loudly with the migration
    /// instead.
    /// </summary>
    private static void RejectRetiredMetaName(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("events", out var events)
            || events.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        foreach (var evt in events.EnumerateObject())
        {
            if (evt.Value.ValueKind == JsonValueKind.Object
                && evt.Value.TryGetProperty("meta_name", out var metaName))
            {
                var replacement = metaName.ValueKind == JsonValueKind.String
                    ? metaName.GetString()
                    : "<name>";
                throw new InvalidDataException(
                    $"tracking plan: events.{evt.Name}.meta_name is retired (SPEC §6.2 R4). " +
                    $"Move it to destinations.meta.events.{evt.Name}.name = \"{replacement}\" — " +
                    "leaving it in place would silently send the canonical name to Meta.");
            }
        }
    }

    /// <summary>
    /// SPEC §6.2 R1/R2: destination-specific event name if declared,
    /// otherwise the canonical name.
    /// </summary>
    public string ResolveEventName(string canonicalName, string destination)
        => Destinations.TryGetValue(destination, out var dest)
           && dest.Events.TryGetValue(canonicalName, out var evt)
           && evt.Name is { } name
            ? name
            : canonicalName;

    /// <summary>
    /// SPEC §6.2: filter + rename incoming properties for a destination.
    /// When `destinations.&lt;dest&gt;.events.&lt;x&gt;.properties` is declared,
    /// only listed canonical keys are forwarded (renamed to their destination
    /// key) — unlisted keys are DROPPED. When no map is declared, all base
    /// properties pass through as-is (R1 fallback). Called by each
    /// event-carrying sender before it materializes its payload.
    /// </summary>
    public string ResolvePropertiesJson(string canonicalName, string destination, string sourceJson)
    {
        if (!Destinations.TryGetValue(destination, out var dest)
            || !dest.Events.TryGetValue(canonicalName, out var evt)
            || evt.Properties is null)
        {
            return sourceJson;
        }

        using var doc = JsonDocument.Parse(sourceJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return sourceJson;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!evt.Properties.TryGetValue(property.Name, out var renamed)) continue;
                writer.WritePropertyName(renamed);
                property.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

public sealed class PlanEvent
{
    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "";

    [JsonPropertyName("destinations")]
    public string[] Destinations { get; set; } = [];

    [JsonPropertyName("adjust_token")]
    public string? AdjustToken { get; set; }

    [JsonPropertyName("reserved")]
    public bool Reserved { get; set; }

    /// <summary>
    /// Declared property schema for this event (SPEC §6.2). Documentation
    /// for what the app SHOULD send; ingest does NOT reject extras. Used at
    /// plan-load to verify per-destination property maps are subsets.
    /// </summary>
    [JsonPropertyName("properties")]
    public string[]? Properties { get; set; }
}

/// <summary>SPEC §6.2: destination-specific overrides — event-name and property-key renames.</summary>
public sealed class DestinationOverrides
{
    [JsonPropertyName("events")]
    public Dictionary<string, EventOverride> Events { get; set; } = [];

    /// <summary>SPEC §12, `amplitude` only: per-property value normalization, keyed by canonical name.</summary>
    [JsonPropertyName("normalize_values")]
    public Dictionary<string, ValueNormalization>? NormalizeValues { get; set; }

    /// <summary>SPEC §12, `amplitude` only: which events get an `items[]` array.</summary>
    [JsonPropertyName("items")]
    public ItemsShaping? Items { get; set; }

    /// <summary>SPEC §12, `moengage` only: events whose `products` list reaches MoEngage as parallel arrays.</summary>
    [JsonPropertyName("products_as_arrays")]
    public string[]? ProductsAsArrays { get; set; }
}

public sealed class EventOverride
{
    /// <summary>Overrides the outbound event name (R1/R2). Rejected under `adjust` per R6.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Property key rename map: `{canonical_key: destination_key}` (R3).</summary>
    [JsonPropertyName("properties")]
    public Dictionary<string, string>? Properties { get; set; }
}

[JsonSerializable(typeof(TrackingPlan))]
internal sealed partial class PlanJsonContext : JsonSerializerContext;
