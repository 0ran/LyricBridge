using System;
using System.Text.RegularExpressions;

namespace LyricBridge
{
    internal static class BridgeRequests
    {
        internal static string Header(string head, string name)
        {
            var matches = Regex.Matches(head, @"(?:^|\r\n)" + Regex.Escape(name) + @":[ \t]*([^\r\n]*)", RegexOptions.IgnoreCase);
            return matches.Count == 1 ? matches[0].Groups[1].Value.Trim() : "";
        }

        internal static bool AllowsRequest(string head, int port)
        {
            if (Regex.Matches(head, @"(?:^|\r\n)Origin:", RegexOptions.IgnoreCase).Count > 1) return false;
            string host = Header(head, "Host");
            if (host != "127.0.0.1:" + port && !host.Equals("localhost:" + port, StringComparison.OrdinalIgnoreCase)) return false;
            string origin = Header(head, "Origin");
            // Native clients may omit Origin; "null" includes WE's local-file origin.
            if (origin.Length == 0 || origin == "null" || origin.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return true;
            return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback && (uri.Scheme == "http" || uri.Scheme == "https");
        }

    }
}
