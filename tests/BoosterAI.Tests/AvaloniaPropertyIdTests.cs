using System.Reflection;
using Avalonia;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Avalonia numbers its properties with a plain counter when a control type is first used. Two types first used at the same time on two
/// test threads can get the same number; controls then read each other's values, which fails unrelated tests or hangs the run (#526).
/// </summary>
[Collection(ConfigFileCollection.Name)] // runs after the parallel tests
public sealed class AvaloniaPropertyIdTests
{
    [Fact]
    public void EveryPropertyHasItsOwnNumber()
    {
        Assert.Empty(UiSession.RegisterFailures);
        var id = typeof(AvaloniaProperty).GetProperty("Id", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var properties = UiSession.Run(() => UiSession.AvaloniaTypes()
            .Where(t => !t.ContainsGenericParameters)
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => typeof(AvaloniaProperty).IsAssignableFrom(f.FieldType))
            .Select(f => f.GetValue(null)).OfType<AvaloniaProperty>().Distinct(ReferenceEqualityComparer.Instance).Cast<AvaloniaProperty>().ToList());
        Assert.True(properties.Count > 500, $"only {properties.Count} properties found");
        var shared = properties.GroupBy(p => id.GetValue(p)).Where(g => g.Count() > 1)
            // AddOwner gives a type its own property object with the original's number.
            .Where(g => g.Select(p => p.Name).Distinct().Count() > 1)
            .Select(g => string.Join(" = ", g.Select(p => p.OwnerType.Name + "." + p.Name)));
        Assert.Empty(shared);
    }
}
