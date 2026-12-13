using System.Reflection;
using Xunit;

namespace Vereinsmeier.Tests;

/// <summary>
/// The image build runs <c>dotnet test --filter "Category!=Integration"</c> without Docker. A class that needs a container
/// (Postgres, GreenMail) and misses the trait would fail that build, so this finds it without Docker.
/// </summary>
public class IntegrationTraitTests
{
    private static readonly Type[] ContainerFixtures = [typeof(PostgresFixture), typeof(GreenMailFixture)];

    private static bool IsContainerFixture(Type t) => ContainerFixtures.Any(f => f.IsAssignableFrom(t));

    private static bool IsIntegration(MemberInfo m) =>
        m.GetCustomAttributesData().Any(a =>
            a.AttributeType.Name == nameof(TraitAttribute)
            && a.ConstructorArguments.Count == 2
            && a.ConstructorArguments[0].Value as string == "Category"
            && a.ConstructorArguments[1].Value as string == "Integration");

    private static bool IsTest(MethodInfo m) =>
        m.GetCustomAttributes<FactAttribute>(true).Any();

    private static string? CollectionName(Type t, bool definition = false) =>
        t.GetCustomAttributesData()
            .Where(a => a.AttributeType.Name == (definition ? nameof(CollectionDefinitionAttribute) : nameof(CollectionAttribute)))
            .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
            .FirstOrDefault();

    private static IEnumerable<Type> FixtureTypes(Type cls)
    {
        foreach (var i in cls.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IClassFixture<>)))
            yield return i.GetGenericArguments()[0];
        foreach (var c in cls.GetConstructors())
            foreach (var p in c.GetParameters())
                yield return p.ParameterType;
        // [Collection("name")] / [CollectionDefinition("name")] (the name is the first constructor argument)
        var name = CollectionName(cls);
        if (name is null) yield break;
        foreach (var def in cls.Assembly.GetTypes().Where(t => CollectionName(t, definition: true) == name))
            foreach (var i in def.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollectionFixture<>)))
                yield return i.GetGenericArguments()[0];
    }

    [Fact]
    public void Classes_that_need_a_container_are_marked_Integration()
    {
        var missing = typeof(IntegrationTraitTests).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && FixtureTypes(t).Any(IsContainerFixture))
            .Where(t => !IsIntegration(t))
            .Where(t => t.GetMethods().Where(IsTest).Any(m => !IsIntegration(m)))
            .Select(t => t.FullName)
            .Order()
            .ToList();
        Assert.True(missing.Count == 0,
            "Add [Trait(\"Category\", \"Integration\")] to: " + string.Join(", ", missing));
    }
}
