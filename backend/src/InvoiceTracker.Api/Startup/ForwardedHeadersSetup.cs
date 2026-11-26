using Microsoft.AspNetCore.HttpOverrides;

namespace InvoiceTracker.Api.Startup;

public static class ForwardedHeadersSetup
{
    /// <summary>
    /// Honours X-Forwarded-For and X-Forwarded-Proto only from the networks listed in
    /// <c>ForwardedHeaders:KnownNetworks</c> (CIDR). With none listed the middleware is not added at
    /// all, because ASP.NET Core accepts the headers from any sender when its trust lists are empty.
    /// </summary>
    public static IApplicationBuilder UseTrustedForwardedHeaders(
        this IApplicationBuilder app, IConfiguration configuration)
    {
        var networks = (configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(System.Net.IPNetwork.Parse)
            .ToList();

        if (networks.Count == 0)
        {
            return app;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };

        // The configured ranges replace the framework's loopback defaults.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        networks.ForEach(options.KnownIPNetworks.Add);

        return app.UseForwardedHeaders(options);
    }
}
