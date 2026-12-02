using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class SmokeTests
{
    [Fact]
    public void LauncherAssemblyLoads()
    {
        Assert.NotEmpty(EnvCatalog.Profiles);
    }
}
