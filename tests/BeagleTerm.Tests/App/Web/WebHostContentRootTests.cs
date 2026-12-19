using BeagleTerm.Web;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host's content root is its install directory, not the directory it was started in, and it reloads no
/// configuration: the builder watches its content root recursively, and a host started from a home directory held
/// tens of thousands of inotify watches (<see cref="WebHost.BuilderOptions"/>).
/// </summary>
public class WebHostContentRootTests
{
    [Fact]
    public void ContentRoot_IsTheInstallDirectory_NotTheWorkingDirectory()
    {
        var builder = WebApplication.CreateSlimBuilder(WebHost.BuilderOptions());

        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(builder.Environment.ContentRootPath)));
    }

    [Fact]
    public void ConfigReload_IsOff()
    {
        var builder = WebApplication.CreateSlimBuilder(WebHost.BuilderOptions());

        Assert.Equal("false", builder.Configuration["hostBuilder:reloadConfigOnChange"]);
    }
}
