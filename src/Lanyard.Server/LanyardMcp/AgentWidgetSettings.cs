using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lanyard.Infrastructure.DTO.Compliance;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// Reads and writes a dashboard widget's own settings by name. A widget type's settings are the
// properties its class adds to DashboardWidget, so a new widget type works here with no change,
// apart from an id it stores (DashboardTools has to know how to check that one) and any limit its
// settings panel puts on a number (Clamp below).
public static class AgentWidgetSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly Dictionary<WidgetType, Type> Types = typeof(DashboardWidget).Assembly.GetTypes()
        .Where(x => x.IsSubclassOf(typeof(DashboardWidget)) && !x.IsAbstract)
        .ToDictionary(x => ((DashboardWidget)Activator.CreateInstance(x)!).Type);

    public static IEnumerable<WidgetType> All => Types.Keys.OrderBy(x => x.ToString());

    public static DashboardWidget Create(WidgetType type) => Types.TryGetValue(type, out Type? found)
        ? (DashboardWidget)Activator.CreateInstance(found)!
        : throw new McpException($"{type} widgets can't be added here.");

    public static IEnumerable<PropertyInfo> SettingsOf(Type widget) =>
        widget.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(x => x.CanRead && x.CanWrite);

    public static string NameOf(PropertyInfo setting) => JsonNamingPolicy.CamelCase.ConvertName(setting.Name);

    public static Dictionary<string, JsonElement> Read(DashboardWidget widget) =>
        SettingsOf(widget.GetType()).ToDictionary(NameOf, x => JsonSerializer.SerializeToElement(x.GetValue(widget), x.PropertyType, Json));

    // Applies what was passed and returns the settings it changed, so ids can be checked.
    public static List<PropertyInfo> Apply(DashboardWidget widget, IReadOnlyDictionary<string, JsonElement> settings)
    {
        List<PropertyInfo> known = [.. SettingsOf(widget.GetType())];
        List<PropertyInfo> changed = [];

        foreach ((string name, JsonElement value) in settings)
        {
            PropertyInfo setting = known.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"A {widget.Type} widget has no setting called {name}. It has: {string.Join(", ", known.Select(NameOf))}.");

            object? read;

            try
            {
                read = value.Deserialize(setting.PropertyType, Json);
            }
            catch (JsonException)
            {
                throw new McpException($"{name} must be {Describe(setting.PropertyType)}.");
            }

            if (Nullable.GetUnderlyingType(setting.PropertyType) is null && setting.PropertyType.IsValueType && read is null
                || (Nullable.GetUnderlyingType(setting.PropertyType) ?? setting.PropertyType) is { IsEnum: true } type && read is not null && !Enum.IsDefined(type, read))
            {
                throw new McpException($"{name} must be {Describe(setting.PropertyType)}.");
            }

            if (!Equals(read, setting.GetValue(widget)))
            {
                setting.SetValue(widget, read);
                changed.Add(setting);
            }
        }

        Clamp(widget);

        return changed;
    }

    // As in the designer: what a widget may show on kiosks was chosen for its old location, so it's
    // chosen again for the new one. Anything passed along with the new location was.
    public static void StartScreenChoicesAgain(DashboardWidget widget, IReadOnlyDictionary<string, JsonElement> settings)
    {
        bool isChosen(string name) => settings.Keys.Contains(name, StringComparer.OrdinalIgnoreCase);

        switch (widget)
        {
            case WhatsOnTodayWidget whatsOn when !isChosen(nameof(WhatsOnTodayWidget.ShowNames)):
                whatsOn.ShowNames = null;
                break;
            case PartyDayWidget partyDay:
                partyDay.ShowNames = partyDay.ShowNames && isChosen(nameof(PartyDayWidget.ShowNames));
                partyDay.ShowAllergies = partyDay.ShowAllergies && isChosen(nameof(PartyDayWidget.ShowAllergies));
                break;
        }
    }

    public static string Describe(Type type)
    {
        Type inner = Nullable.GetUnderlyingType(type) ?? type;

        return inner.IsEnum ? $"one of: {string.Join(", ", Enum.GetNames(inner))}"
            : inner == typeof(bool) ? "true or false"
            : inner == typeof(int) ? "a whole number"
            : inner == typeof(Guid) ? "an id"
            : "text";
    }

    // The limits the designer's settings panels put on numbers.
    private static void Clamp(DashboardWidget widget)
    {
        switch (widget)
        {
            case AnnouncementsWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 1, AnnouncementsWidget.MaxSupportedItems);
                break;
            case ComplianceSummaryWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 0, ComplianceSummaryWidget.MaxSupportedItems);
                x.ExpiryWindowDays = Math.Clamp(x.ExpiryWindowDays, ComplianceQuery.MinExpiryWindowDays, ComplianceQuery.MaxExpiryWindowDays);
                break;
            case DemandStaffingWidget x:
                x.RangeDays = Math.Clamp(x.RangeDays, DemandStaffingWidget.MinRangeDays, InsightsQuery.MaxRangeDays);
                break;
            case LightingScenesWidget x:
                x.Columns = Math.Clamp(x.Columns, LightingScenesWidget.MinColumns, LightingScenesWidget.MaxColumns);
                x.MomentarySeconds = Math.Clamp(x.MomentarySeconds, LightingScenesWidget.MinMomentarySeconds, LightingScenesWidget.MaxMomentarySeconds);
                break;
            case ButtonWidget { MomentarySeconds: int seconds } x:
                x.MomentarySeconds = Math.Clamp(seconds, LightingScenesWidget.MinMomentarySeconds, LightingScenesWidget.MaxMomentarySeconds);
                break;
            case MyShiftsWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 1, MyShiftsWidget.MaxSupportedItems);
                x.DaysAhead = Math.Clamp(x.DaysAhead, 1, MyShiftsWidget.MaxDaysAhead);
                break;
            case MyTrainingWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 1, 50);
                break;
            case PendingTimeOffWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 1, PendingTimeOffWidget.MaxSupportedItems);
                break;
            case WhatsOnTodayWidget x:
                x.MaxItems = Math.Clamp(x.MaxItems, 1, WhatsOnTodayWidget.MaxSupportedItems);
                break;
        }
    }
}
