using System.Reflection;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Dashboards;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Integration;

// Widget types are dispatched by hand-written switches spread over several files, with nothing
// tying them together at compile time (see the dashboard-widgets skill). Missing one doesn't throw
// - the widget saves but renders blank, can't be configured, or fails the whole dashboard save -
// so these tests check every WidgetType against every switch instead of trusting review to.
[TestClass]
public class WidgetDispatchCoverageTests
{
    private static IEnumerable<WidgetType> RealWidgetTypes =>
        Enum.GetValues<WidgetType>().Where(x => x != WidgetType.Unknown);

    private static DbContextOptions<ApplicationDbContext> GetInMemoryOptions() =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static Dictionary<WidgetType, Type> MappedWidgetTypes()
    {
        using ApplicationDbContext ctx = new(GetInMemoryOptions());

        return ctx.Model.GetEntityTypes()
            .Where(x => typeof(DashboardWidget).IsAssignableFrom(x.ClrType) && x.ClrType != typeof(DashboardWidget))
            .ToDictionary(x => (WidgetType)x.GetDiscriminatorValue()!, x => x.ClrType);
    }

    [TestMethod]
    public void EveryWidgetType_HasADiscriminatorMapping()
    {
        Dictionary<WidgetType, Type> mapped = MappedWidgetTypes();

        List<WidgetType> missing = [.. RealWidgetTypes.Where(x => !mapped.ContainsKey(x))];

        Assert.IsEmpty(missing,
            "WidgetType values with no HasValue<...>() in ApplicationDbContext's discriminator chain: " + string.Join(", ", missing));
    }

    [TestMethod]
    public async Task EveryWidgetType_CanBeAddedToADashboardAndSaved()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));
        Mock<Lanyard.Application.Services.Authentication.ISecurityService> security = new();
        security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);
        DashboardService service = new(factory.Object, security.Object);

        List<string> failures = [];

        foreach ((WidgetType type, Type clrType) in MappedWidgetTypes())
        {
            Dashboard dashboard = new() { Id = Guid.NewGuid(), Name = type.ToString(), IsActive = true, CreateDate = DateTime.UtcNow };

            await using (ApplicationDbContext ctx = new(options))
            {
                ctx.Dashboards.Add(dashboard);
                await ctx.SaveChangesAsync();
            }

            // Guid.Empty takes the new-widget path through CreateWidgetCopy, whose fallback arm
            // fails the whole save for a type it doesn't know.
            DashboardWidget widget = (DashboardWidget)Activator.CreateInstance(clrType)!;
            widget.Id = Guid.Empty;
            widget.IsActive = true;
            dashboard.Widgets = [widget];

            Result<bool> result = await service.SaveDashboardAsync(dashboard);

            if (!result.IsSuccess)
            {
                failures.Add($"{type}: {result.Error}");
            }
        }

        Assert.IsEmpty(failures, "Widget types DashboardService can't save:\n" + string.Join('\n', failures));
    }

    [TestMethod]
    public void EveryWidgetType_HasACatalogEntryThatBuildsAndRendersIt()
    {
        Dictionary<WidgetType, Type> mapped = MappedWidgetTypes();
        List<string> problems = [];

        foreach (WidgetType type in RealWidgetTypes)
        {
            WidgetDescriptor? descriptor = DashboardWidgetCatalog.Get(type);

            if (descriptor is null)
            {
                problems.Add($"{type}: no entry in DashboardWidgetCatalog.All");
                continue;
            }

            DashboardWidget created = descriptor.Create();

            if (created.Type != type)
            {
                problems.Add($"{type}: the catalog's Create() makes a {created.Type} widget");
            }

            if (mapped.TryGetValue(type, out Type? clrType) && created.GetType() != clrType)
            {
                problems.Add($"{type}: the catalog's Create() makes a {created.GetType().Name}, but the discriminator maps it to {clrType.Name}");
            }

            if (created.GridW < 1 || created.GridH < 1)
            {
                problems.Add($"{type}: {created.GetType().Name}'s constructor sets no default size");
            }

            // DynamicComponent hands the renderer a "Widget" parameter, so it must take one the
            // widget can be assigned to, or the widget renders nothing at runtime.
            PropertyInfo? widgetParameter = descriptor.Component.GetProperty("Widget");

            if (!typeof(IComponent).IsAssignableFrom(descriptor.Component)
                || widgetParameter?.GetCustomAttribute<ParameterAttribute>() is null
                || !widgetParameter.PropertyType.IsAssignableFrom(created.GetType()))
            {
                problems.Add($"{type}: {descriptor.Component.Name} has no [Parameter] Widget that takes a {created.GetType().Name}");
            }
        }

        List<WidgetType> duplicates = [.. DashboardWidgetCatalog.All.GroupBy(x => x.Type).Where(g => g.Count() > 1).Select(g => g.Key)];

        if (duplicates.Count > 0)
        {
            problems.Add("Listed more than once in DashboardWidgetCatalog.All: " + string.Join(", ", duplicates));
        }

        Assert.IsEmpty(problems, string.Join('\n', problems));
    }

    [TestMethod]
    public void EveryInlineSettingsPanel_TakesTheWidgetAndAnOnChangedCallback()
    {
        List<string> problems = [];

        // Greeting is the only widget with nothing to set.
        foreach (WidgetType type in DashboardWidgetCatalog.All.Where(x => x.SettingsComponent is null).Select(x => x.Type))
        {
            if (type != WidgetType.Greeting)
            {
                problems.Add($"{type}: no SettingsComponent in DashboardWidgetCatalog, so it can't be configured in the designer");
            }
        }

        foreach (WidgetDescriptor descriptor in DashboardWidgetCatalog.All.Where(x => x.SettingsComponent is not null))
        {
            Type settings = descriptor.SettingsComponent!;
            PropertyInfo? widget = settings.GetProperty("Widget");
            PropertyInfo? onChanged = settings.GetProperty("OnChanged");

            if (widget?.GetCustomAttribute<ParameterAttribute>() is null || !widget.PropertyType.IsAssignableFrom(descriptor.Create().GetType()))
            {
                problems.Add($"{descriptor.Type}: {settings.Name} has no [Parameter] Widget that takes the widget");
            }

            if (onChanged?.GetCustomAttribute<ParameterAttribute>() is null || onChanged.PropertyType != typeof(EventCallback<string>))
            {
                problems.Add($"{descriptor.Type}: {settings.Name} has no [Parameter] EventCallback<string> OnChanged");
            }
        }

        Assert.IsEmpty(problems, string.Join('\n', problems));
    }

    // Duplicating a widget in the designer copies it by reflection; check every type comes back as
    // a new widget of the same type with the same settings.
    [TestMethod]
    public void EveryWidgetType_CanBeDuplicatedWithItsSettings()
    {
        List<string> problems = [];

        foreach (WidgetDescriptor descriptor in DashboardWidgetCatalog.All)
        {
            DashboardWidget original = descriptor.Create();
            original.DashboardId = Guid.NewGuid();
            original.Title = "Original";
            original.ShowTitle = true;
            original.GridX = 3;
            original.GridW = 5;
            original.PhoneOrder = 4;

            DashboardWidget copy = Lanyard.App.Components.Dashboards.Designer.DashboardWidgetCloner.Clone(original);

            if (copy.Id == original.Id || copy.GetType() != original.GetType() || copy.Type != original.Type)
            {
                problems.Add($"{descriptor.Type}: the copy isn't a new widget of the same type");
            }

            if (copy.DashboardId != Guid.Empty || copy.PhoneOrder is not null)
            {
                problems.Add($"{descriptor.Type}: the copy kept the original's dashboard or phone order");
            }

            if (copy.Title != "Original" || !copy.ShowTitle || copy.GridW != 5)
            {
                problems.Add($"{descriptor.Type}: the copy lost the original's settings");
            }
        }

        Assert.IsEmpty(problems, string.Join('\n', problems));
    }

    // Names on a screen are a decision about that one screen. Undo puts back what was there, though.
    [TestMethod]
    public void DuplicatingWhatsOnToday_StartsWithNamesOff()
    {
        WhatsOnTodayWidget original = new() { ShowNames = true, LocationId = 7 };

        WhatsOnTodayWidget copy = (WhatsOnTodayWidget)Lanyard.App.Components.Dashboards.Designer.DashboardWidgetCloner.Clone(original);

        Assert.IsNull(copy.ShowNames);
        Assert.AreEqual(7, copy.LocationId);
        Assert.IsTrue(((WhatsOnTodayWidget)Lanyard.App.Components.Dashboards.Designer.DashboardWidgetCloner.CloneExact(original)).ShowNames);
    }

    // Buttons and controls only act on a live dashboard whose controls are on - never in the
    // designer, nor in its Phone and TV previews.
    [TestMethod]
    public void RenderParameters_AllowTriggerOnlyWhenLiveAndControlsEnabled()
    {
        WidgetDescriptor button = DashboardWidgetCatalog.Get(WidgetType.Button)!;
        DashboardWidget widget = button.Create();

        Assert.IsTrue((bool)DashboardWidgetCatalog.RenderParameters(button, widget, live: true, companyId: 1)["AllowTrigger"]!);
        Assert.IsFalse((bool)DashboardWidgetCatalog.RenderParameters(button, widget, live: false, companyId: 1)["AllowTrigger"]!);
        Assert.IsFalse((bool)DashboardWidgetCatalog.RenderParameters(button, widget, live: true, companyId: 1, controlsEnabled: false)["AllowTrigger"]!);
    }

    // A widget's settings are copied by hand in three places in DashboardService: CreateWidgetCopy
    // (a new widget), UpdateTypeSpecificWidgetProperties (an existing widget saved with its
    // dashboard) and SaveWidgetAsync (one widget saved on its own, e.g. from a kiosk). The last
    // two have no fallback arm, so a type or property left out there saves "successfully" while
    // quietly keeping the old value. This changes every column a widget type adds to the EF model
    // and checks each path stores it.
    [TestMethod]
    public async Task EveryWidgetSetting_IsStoredByEverySavePath()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        DashboardService service = CreateService(options);
        List<string> problems = [];

        foreach (WidgetDescriptor descriptor in DashboardWidgetCatalog.All)
        {
            List<IProperty> settings = SettingsOf(descriptor.Create().GetType());

            if (settings.Count == 0)
            {
                continue;
            }

            Dashboard dashboard = new() { Id = Guid.NewGuid(), Name = descriptor.Type.ToString(), IsActive = true, CreateDate = DateTime.UtcNow };

            await using (ApplicationDbContext ctx = new(options))
            {
                ctx.Dashboards.Add(dashboard);
                await ctx.SaveChangesAsync();
            }

            // 1. A new widget, saved with its dashboard (CreateWidgetCopy).
            DashboardWidget added = descriptor.Create();
            added.Id = Guid.NewGuid();
            Dictionary<IProperty, object?> expected = Change(added, settings, problems, descriptor.Type);
            dashboard.Widgets = [added];
            await CheckAsync("a new widget saved with its dashboard", (await service.SaveDashboardAsync(dashboard, overwrite: true)).Error);

            // 2. Changed again and saved with its dashboard (UpdateTypeSpecificWidgetProperties).
            DashboardWidget updated = await LoadAsync(options, added.Id);
            expected = Change(updated, settings, problems, descriptor.Type);
            dashboard.Widgets = [updated];
            await CheckAsync("an existing widget saved with its dashboard", (await service.SaveDashboardAsync(dashboard, overwrite: true)).Error);

            // 3. Changed again and saved on its own (SaveWidgetAsync).
            DashboardWidget single = await LoadAsync(options, added.Id);
            expected = Change(single, settings, problems, descriptor.Type);
            await CheckAsync("a widget saved on its own", (await service.SaveWidgetAsync(single)).Error);

            async Task CheckAsync(string path, string? error)
            {
                if (error is not null)
                {
                    problems.Add($"{descriptor.Type}, {path}: the save failed: {error}");
                    return;
                }

                DashboardWidget stored = await LoadAsync(options, added.Id);

                foreach ((IProperty property, object? value) in expected)
                {
                    object? actual = property.PropertyInfo!.GetValue(stored);

                    if (!Equals(actual, value))
                    {
                        problems.Add($"{descriptor.Type}.{property.Name}, {path}: saved {value ?? "null"} but stored {actual ?? "null"}");
                    }
                }
            }
        }

        Assert.IsEmpty(problems, "Widget settings DashboardService doesn't store. Copy them in CreateWidgetCopy, "
            + "UpdateTypeSpecificWidgetProperties and SaveWidgetAsync:\n" + string.Join('\n', problems));
    }

    // A widget that belongs to a paid module must be mapped to it in CompanyFeatureCatalog.ForWidget,
    // or the grid keeps showing it at locations that don't have the module. Nothing fails if the
    // mapping is forgotten, so every widget is either mapped or listed here as one everyone gets.
    private static readonly HashSet<WidgetType> WidgetsEveryLocationGets =
    [
        WidgetType.DigitalClock,
        WidgetType.TextArea,
        WidgetType.ClientZoneLaserGameStatus,
        WidgetType.ClientZoneLaserScoreboard,
        WidgetType.Button,
        WidgetType.MusicPlaylistSelector,
        WidgetType.MusicTimeline,
        WidgetType.AutomationRuleStatus,
        WidgetType.KioskHealth,
        WidgetType.HallOfFame,
        WidgetType.Greeting,
        WidgetType.ProjectionStatus,
        WidgetType.ComplianceSummary, // spans Training and Onboarding, so it hides its own sections
        WidgetType.LiveCapture,
        WidgetType.MusicUpNext,
        WidgetType.MusicSongSearch,
        WidgetType.MusicKiosksOverview,
        WidgetType.MusicScheduleToday,
        WidgetType.MusicBeatPulse,
        WidgetType.LaserArenaScreen,
        WidgetType.LightingScenes
    ];

    [TestMethod]
    public void EveryWidgetType_IsMappedToItsModuleOrListedAsForEveryone()
    {
        List<string> problems = [];

        foreach (WidgetType type in RealWidgetTypes)
        {
            CompanyFeature? feature = CompanyFeatureCatalog.ForWidget(type);

            if (feature is null && !WidgetsEveryLocationGets.Contains(type))
            {
                problems.Add($"{type}: not mapped in CompanyFeatureCatalog.ForWidget. If every location gets it, add it to WidgetsEveryLocationGets in this test.");
            }

            if (feature is not null && WidgetsEveryLocationGets.Contains(type))
            {
                problems.Add($"{type}: mapped to {feature} but also listed in WidgetsEveryLocationGets");
            }
        }

        Assert.IsEmpty(problems, string.Join('\n', problems));
    }

    private static DashboardService CreateService(DbContextOptions<ApplicationDbContext> options)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));
        Mock<Lanyard.Application.Services.Authentication.ISecurityService> security = new();
        security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);
        return new DashboardService(factory.Object, security.Object);
    }

    private static async Task<DashboardWidget> LoadAsync(DbContextOptions<ApplicationDbContext> options, Guid id)
    {
        await using ApplicationDbContext ctx = new(options);
        return await ctx.DashboardWidgets.AsNoTracking().FirstAsync(x => x.Id == id);
    }

    // The columns a widget type adds on top of DashboardWidget's own (title, layout and so on,
    // which UpdateCommonMutableWidgetProperties copies for every type).
    private static List<IProperty> SettingsOf(Type widgetType)
    {
        using ApplicationDbContext ctx = new(GetInMemoryOptions());
        IEntityType? entity = ctx.Model.FindEntityType(widgetType);

        Assert.IsNotNull(entity, $"{widgetType.Name} isn't in the EF model");

        IEntityType baseEntity = ctx.Model.FindEntityType(typeof(DashboardWidget))!;

        return [.. entity.GetProperties().Where(x => x.DeclaringType != baseEntity && x.PropertyInfo is { CanWrite: true })];
    }

    // Settings the service rewrites into a normal form, so any old string won't survive a save.
    private static readonly Dictionary<string, Func<object>> ValidSamples = new()
    {
        [$"{nameof(AudioClipSoundboardWidget)}.{nameof(AudioClipSoundboardWidget.ClipIds)}"] = () => $"{Guid.NewGuid()},{Guid.NewGuid()}",
        [$"{nameof(LightingScenesWidget)}.{nameof(LightingScenesWidget.SceneIds)}"] = () => $"{Guid.NewGuid()},{Guid.NewGuid()}"
    };

    // Sets every setting to a value that differs from what it holds now, and returns what was set.
    private static Dictionary<IProperty, object?> Change(DashboardWidget widget, List<IProperty> settings, List<string> problems, WidgetType type)
    {
        Dictionary<IProperty, object?> set = [];

        foreach (IProperty property in settings)
        {
            PropertyInfo info = property.PropertyInfo!;
            object? current = info.GetValue(widget);
            Type clr = Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType;
            object? next;

            if (ValidSamples.TryGetValue($"{widget.GetType().Name}.{property.Name}", out Func<object>? sample))
            {
                next = sample();
            }
            else if (clr == typeof(bool))
            {
                next = !(bool)(current ?? false);
            }
            else if (clr == typeof(int))
            {
                // Toggles between the type's default and one above it, which stays inside the
                // clamp range unless the default is the maximum. If a new setting's is, saves
                // report "saved N but stored N-1": add it to ValidSamples.
                int fallback = (int)(info.GetValue(Activator.CreateInstance(widget.GetType())) ?? 0);
                next = (int?)current == fallback ? fallback + 1 : fallback;
            }
            else if (clr == typeof(string))
            {
                next = $"{property.Name}-{Guid.NewGuid():N}";
            }
            else if (clr == typeof(Guid))
            {
                next = Guid.NewGuid();
            }
            else if (clr.IsEnum)
            {
                next = Enum.GetValues(clr).Cast<object>().FirstOrDefault(x => !x.Equals(current));
            }
            else
            {
                problems.Add($"{type}.{property.Name}: this test doesn't know how to change a {clr.Name}; teach Change() about it");
                continue;
            }

            info.SetValue(widget, next);
            set[property] = next;
        }

        return set;
    }

    private static string ReadSource(string relativePath)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LanyardApp.sln")))
        {
            directory = directory.Parent;
        }

        Assert.IsNotNull(directory, "Couldn't find the repository root (LanyardApp.sln) above the test output folder.");

        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
