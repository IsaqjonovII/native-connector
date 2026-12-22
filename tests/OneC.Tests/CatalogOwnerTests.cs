using OneC.Host;
using Xunit;

namespace OneC.Tests;

/// <summary>A subordinate catalog's Владелец is writable: a reference whose value names its own type.</summary>
public class CatalogOwnerTests
{
    [Fact]
    public void The_owner_takes_a_typed_reference_and_nothing_else()
    {
        var f = CatalogWriter.OwnerField;
        Assert.True(f.HasRefs);
        Assert.True(f.Wide);
        Assert.Null(f.SingleRef);
        Assert.False(f.String || f.Number || f.Date || f.Boolean);
    }
}
