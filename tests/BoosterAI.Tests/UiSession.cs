using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using BoosterAI;

namespace BoosterAI.Tests;

/// <summary>
/// One headless Avalonia platform for the whole test run, on its own UI thread: Avalonia binds its dispatcher to the
/// thread that starts it, and xUnit runs tests on varying threads. Everything that touches controls runs through
/// <see cref="Run"/>. Nothing is shown on screen. The App is created once (it sets the language from the config file
/// it finds then), so a test that needs a language sets it inside its own work.
/// </summary>
internal static class UiSession
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(UiSession), AvaloniaTestIsolationLevel.PerAssembly));

    /// <summary>Called by <see cref="HeadlessUnitTestSession"/>: the real App with Skia, so fonts and resources resolve.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public static T Run<T>(Func<T> work) => Session.Value.Dispatch(work, CancellationToken.None).GetAwaiter().GetResult();

    public static void Run(Action work) => Session.Value.Dispatch(work, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Every type of Avalonia and the app that can hold Avalonia properties; of the app's static classes none does.</summary>
    internal static IEnumerable<Type> AvaloniaTypes() =>
        new[] { typeof(AvaloniaObject), typeof(Avalonia.Controls.Control), typeof(Avalonia.Themes.Fluent.FluentTheme), typeof(App) }
            .Select(t => t.Assembly).Distinct().SelectMany(a => a.GetTypes())
            .Where(t => !t.ContainsGenericParameters && (typeof(AvaloniaObject).IsAssignableFrom(t) || t.IsAbstract && t.IsSealed && t.Assembly != typeof(App).Assembly));

    /// <summary>Types that could not be initialized, which would stay unusable for the whole run; none is expected.</summary>
    internal static List<string> RegisterFailures { get; } = [];

    /// <summary>
    /// Registers every Avalonia property on the UI thread. Avalonia numbers them with a plain counter when a type is first used, so two
    /// types first used at once, on a test thread and here, could share a number and then read each other's values (#526).
    /// </summary>
    internal static void RegisterProperties() => Run(() =>
    {
        foreach (var type in AvaloniaTypes())
            try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); }
            catch (TypeInitializationException e) { RegisterFailures.Add($"{type}: {e.InnerException?.Message}"); }
    });

    /// <summary>
    /// The catalog's shared colour brushes are Avalonia objects, created by its type initializer on whichever thread first
    /// uses it. If a UI test has already started the session, a view-model test thread may not create them, the type
    /// initializer fails and every later use of the catalog fails with it (#190). Create them before any test runs.
    /// </summary>
    [ModuleInitializer]
    internal static void CreateSharedBrushes() => RuntimeHelpers.RunClassConstructor(typeof(Catalog).TypeHandle);
}
