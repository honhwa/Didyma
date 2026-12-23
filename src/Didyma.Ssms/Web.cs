using System;
using System.Net;
using System.Net.Http;

namespace Didyma.Ssms;

/// <summary>How Didyma reaches the internet, for the assistant and for updates: through the system proxy, answering its challenges with the Windows login unless SSMS already gave it credentials.</summary>
internal static class Web
{
    private static readonly Lazy<HttpClient> s_client = new(() =>
    {
        var proxy = SystemProxy();
        return new HttpClient(new HttpClientHandler { Proxy = proxy, UseProxy = proxy is not null });
    });

    /// <summary>One client for everything, as HttpClient is meant to be used.</summary>
    public static HttpClient Client => s_client.Value;

    /// <summary>The system proxy with credentials; null when there is none.</summary>
    public static IWebProxy? SystemProxy()
    {
        var proxy = WebRequest.DefaultWebProxy;
        if (proxy is not null && proxy.Credentials is null) proxy.Credentials = CredentialCache.DefaultCredentials;
        return proxy;
    }
}
