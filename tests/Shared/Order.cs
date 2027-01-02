using System.Globalization;

namespace SnapshotAssertions.Samples;

/// <summary>An order, as the code under test has it, for the tests in every test framework.</summary>
/// <param name="Number">The number.</param>
/// <param name="Country">The country it goes to.</param>
internal sealed record Order(int Number, string Country)
{
    /// <summary>Renders the order as the text of its snapshot.</summary>
    /// <returns>The text.</returns>
    public string ToText() => string.Create(CultureInfo.InvariantCulture, $"Order {Number}\nCountry: {Country}\n");
}
