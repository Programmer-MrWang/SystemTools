using System;
using System.Net;

namespace SystemTools.Shared;

internal static class AiEndpoint
{
    internal static Uri NormalizeBaseApiUri(string configuredUrl)
    {
        var trimmed = (configuredUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("API 请求地址必须是有效的 HTTP 或 HTTPS 绝对地址。");
        }

        if (!string.IsNullOrEmpty(baseUri.UserInfo) || string.IsNullOrWhiteSpace(baseUri.Host))
            throw new InvalidOperationException("API 地址必须指定主机，不能包含用户名或密码。");
        if (!string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new InvalidOperationException("API 请求地址不能包含查询参数或片段。");
        }

        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/chat/completions".Length].TrimEnd('/');
        }
        else if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/models".Length].TrimEnd('/');
        }

        var builder = new UriBuilder(baseUri)
        {
            Path = string.IsNullOrEmpty(path) ? "/" : path + "/"
        };
        return builder.Uri;
    }

    internal static bool IsRemoteHttp(Uri endpoint)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttp) return false;
        var host = endpoint.DnsSafeHost;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return false;
        return !IPAddress.TryParse(host, out var ip) || !IPAddress.IsLoopback(ip);
    }

    internal static bool NeedsConsent(string address, string? approved)
    {
        try
        {
            var endpoint = NormalizeBaseApiUri(address);
            return IsRemoteHttp(endpoint) && endpoint.AbsoluteUri != approved;
        }
        catch (InvalidOperationException) { return false; } // Invalid addresses fail in BuildEndpoint.
    }
}
