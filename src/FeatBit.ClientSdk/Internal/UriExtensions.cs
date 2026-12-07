using System;

namespace FeatBit.Sdk.Client.Internal
{
    internal static class UriExtensions
    {
        // Relative URLs are resolved against the last '/' of the base, so "http://host/featbit" would lose
        // "featbit" when "api/..." is appended to it.
        public static Uri WithTrailingSlash(this Uri uri)
        {
            if (!uri.IsAbsoluteUri || uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            {
                return uri;
            }

            return new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
        }
    }
}
