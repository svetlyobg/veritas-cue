using System.Globalization;
using System.IO;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Xunit;

namespace VeritasCue.App.Tests;

public sealed class AppHostRegistrationTests
{
    [Fact]
    public void BuildHost_ValidatesAllRegistrationsAndScopes_AndRoutesILoggerToSerilogFileSink()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "veritas-cue-host-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "host-test.log");
        string marker = "host-registration-probe-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

        try
        {
            using (Serilog.Core.Logger serilogLogger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    logPath,
                    formatProvider: CultureInfo.InvariantCulture,
                    encoding: Encoding.UTF8)
                .CreateLogger())
            {
                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
                {
                    ValidateOnBuild = true,
                    ValidateScopes = true,
                }));
                builder.Services.AddVeritasCueApp(builder.Configuration, serilogLogger);

                using IHost host = builder.Build();
                ILogger<AppHostRegistrationTests> logger = host.Services.GetRequiredService<ILogger<AppHostRegistrationTests>>();
                logger.LogInformation("App host registration verified: {Marker}", marker);
            }

            File.Exists(logPath).Should().BeTrue("the Serilog file sink should create the log file in the temp folder");
            string contents = File.ReadAllText(logPath, Encoding.UTF8);
            contents.Should().Contain(marker);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
