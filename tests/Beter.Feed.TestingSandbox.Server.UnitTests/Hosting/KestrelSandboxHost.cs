using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

/// <summary>
/// The host of <see cref="SandboxHost"/> on Kestrel, at a free port of the loopback address:
/// for what the in-memory server does not have, a TCP connection the host can abort.
/// </summary>
public sealed class KestrelSandboxHost : SandboxHost
{
    /// <summary>Gets the address the host listens at.</summary>
    public Uri Address { get; private set; }

    /// <inheritdoc />
    protected override void Configure(IDictionary<string, string> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0";
    }

    /// <inheritdoc />
    protected override void UseServer(IWebHostBuilder web)
    {
    }

    /// <inheritdoc />
    protected override HttpClient CreateClient(IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        Address = new Uri(addresses.Addresses.Single());
        return new HttpClient { BaseAddress = Address };
    }
}
