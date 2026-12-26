using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using Microsoft.AspNetCore.WebUtilities;

namespace FlexGet.Api.Trackers
{
    /// <summary>One immutable acquisition credential snapshot, never serialized or logged.</summary>
    internal sealed class TrackerAuthorization(Uri original, string parameter, string passkey)
    {
        internal Uri Original { get; } = original;
        public override string ToString() => "TrackerAuthorization";

        internal Uri Apply(Uri uri)
        {
            if (!string.Equals(uri.IdnHost, Original.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new ExecutionProblem("tracker-cross-host-redirect-denied");
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query.TryGetValue(parameter, out var existing))
            {
                if (existing.Count != 1 || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(existing[0] ?? ""), Encoding.UTF8.GetBytes(passkey)))
                    throw new ExecutionProblem("tracker-passkey-conflict", 400);
                return uri;
            }
            var builder = new UriBuilder(uri);
            builder.Query = uri.Query.TrimStart('?') + (uri.Query.Length > 1 ? "&" : "")
                + Uri.EscapeDataString(parameter) + "=" + Uri.EscapeDataString(passkey);
            if (builder.Uri.AbsoluteUri.Length > 8192) throw new ExecutionProblem("tracker-url-too-long", 400);
            return builder.Uri;
        }
    }
}
