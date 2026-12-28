namespace SampleLib;

/// <summary>
/// Static extension host consumed only via <c>animal.LoudName()</c> / <c>QuietName()</c>.
/// The type-name token is absent at those call sites so <c>find_consumers</c> must union
/// per-member references instead of the type-level index.
/// Distinct from <see cref="AnimalExtensions"/>, which shares a file with mixed call patterns.
/// </summary>
public static class IAnimalNamingExtensions
{
    public static string LoudName(this IAnimal animal) =>
        animal.Name.ToUpperInvariant();

    public static string QuietName(this IAnimal animal) =>
        animal.Name.ToLowerInvariant();
}

/// <summary>
/// In-assembly extension-syntax consumer of the host above. Top-level Program call sites
/// do not surface as a consumer type, so this type is the live <c>find_consumers</c> fixture.
/// </summary>
public sealed class AnimalNameAnnouncer
{
    public string AnnounceLoud(IAnimal animal) => animal.LoudName();

    public string AnnounceQuiet(IAnimal animal) => animal.QuietName();
}
