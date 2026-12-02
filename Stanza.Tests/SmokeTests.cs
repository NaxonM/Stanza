namespace Stanza.Tests;

public class SmokeTests
{
    [Fact]
    public void TestProject_CanReferenceStanza()
    {
        var config = new Stanza.Models.AppConfig();
        Assert.NotNull(config);
    }
}
