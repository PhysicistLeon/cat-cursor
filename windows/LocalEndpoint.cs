using System;

internal static class LocalEndpoint
{
    // Never send a probe (including its key) to a remote server.
    internal static bool Allowed(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0) return false;
        return uri.Host == "127.0.0.1" || uri.Host == "[::1]" || uri.Host == "localhost";
    }
}
