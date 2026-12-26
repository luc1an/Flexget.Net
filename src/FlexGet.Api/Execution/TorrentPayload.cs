using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Simulation;

namespace FlexGet.Api.Execution
{
    public sealed class ExecutionProblem(string code, int status = 422, bool definitelyNotSubmitted = false) : Exception(code)
    {
        public int Status { get; } = status;
        public bool DefinitelyNotSubmitted { get; } = definitelyNotSubmitted;
    }

    public interface ITorrentPayload
    {
        string Hash { get; }

        byte[]? Metainfo { get; }

        string? Magnet { get; }

        string[]? Files { get; }

        string? DisplayName { get; }
    }

    internal sealed record TorrentPayload(string Hash, byte[]? Metainfo, string? Magnet, string[]? Files, string? DisplayName = null) : ITorrentPayload
    {
        public override string ToString() => "TorrentPayload";
    }

    public interface ITorrentAcquirer
    {
        ITorrentPayload Acquire(string url, CancellationToken cancellation);
        ITorrentPayload AcquireManual(string url, CancellationToken cancellation) => Acquire(url, cancellation);
    }

    public sealed class TorrentAcquirer(ConfiguredRssFetcher fetcher, Trackers.PrivateTrackerStore? trackers = null) : ITorrentAcquirer
    {
        public ITorrentPayload Acquire(string url, CancellationToken cancellation) => Acquire(url, cancellation, manual: false);
        public ITorrentPayload AcquireManual(string url, CancellationToken cancellation) => Acquire(url, cancellation, manual: true);
        private ITorrentPayload Acquire(string url, CancellationToken cancellation, bool manual)
        {
            cancellation.ThrowIfCancellationRequested();
            if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                return TorrentMetainfo.Magnet(url);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new ExecutionProblem("torrent-url-invalid");
            try
            {
                return TorrentMetainfo.Parse(fetcher.FetchTorrent(uri, cancellation, manual ? trackers?.AuthorizationFor(uri) : null));
            }
            catch (SimulationProblem e)
            {
                throw new ExecutionProblem(e.Message.Replace("configured-rss", "torrent", StringComparison.Ordinal));
            }
        }
    }

    /// <summary>Bounded canonical v1 metainfo decoder; hashes the original info bytes.</summary>
    public static class TorrentMetainfo
    {
        public static ITorrentPayload Parse(byte[] bytes)
        {
            try
            {
                if (bytes.Length is 0 or > 1048576)
                    throw new FormatException();
                var reader = new Decoder(bytes);
                var root = reader.Value(0) as Dictionary<string, object> ?? throw new FormatException();
                if (reader.Position != bytes.Length || !root.TryGetValue("info", out var value) || value is not Dictionary<string, object> info || reader.InfoStart < 0)
                    throw new FormatException();
                // Metainfo strings are UTF-8. A name in another encoding is not guessed at: it is
                // refused with its own reason.
                string Text(object value)
                {
                    try { return new UTF8Encoding(false, true).GetString((byte[])value); }
                    catch (DecoderFallbackException) { throw new ExecutionProblem("torrent-filename-encoding-invalid"); }
                }
                string Part(object value)
                {
                    var text = Text(value);
                    if (text.Length is 0 or > 255 || text is "." or ".." || text.Any(c => char.IsControl(c) || c is '/' or '\\' or ':'))
                        throw new FormatException();
                    return text;
                }
                // The ".utf-8" form of a name wins, as in pinned FlexGet and Transmission. The
                // plain form beside it may be in any encoding, but may not escape the folder.
                string Preferred(Dictionary<string, object> map, string key)
                {
                    if (!map.TryGetValue(key + ".utf-8", out var preferred)) return Part(map[key]);
                    Unescaped(map[key]);
                    return Part(preferred);
                }
                void Unescaped(object value)
                {
                    var bytes = (byte[])value;
                    if (bytes.Length == 0 || bytes.AsSpan().SequenceEqual("."u8) || bytes.AsSpan().SequenceEqual(".."u8) ||
                        bytes.AsSpan().IndexOfAny((byte)'/', (byte)'\\', (byte)0) >= 0)
                        throw new FormatException();
                }
                string[] Path(Dictionary<string, object> file)
                {
                    var plain = file["path"] as List<object> ?? throw new FormatException();
                    if (plain.Count is 0 or > 16) throw new FormatException();
                    if (!file.TryGetValue("path.utf-8", out var other)) return [.. plain.Select(Part)];
                    foreach (var part in plain) Unescaped(part);
                    var preferred = other as List<object> ?? throw new FormatException();
                    if (preferred.Count != plain.Count) throw new FormatException();
                    return [.. preferred.Select(Part)];
                }

                long Number(Dictionary<string, object> map, string key) => map.TryGetValue(key, out var v) && v is long n && n >= 0 ? n : throw new FormatException();
                string name = Preferred(info, "name");
                var files = new List<string>();
                long total = 0;
                if (info.TryGetValue("files", out var multi))
                {
                    if (info.ContainsKey("length") || multi is not List<object> rows || rows.Count is 0 or > 128)
                        throw new FormatException();
                    foreach (var row in rows)
                    {
                        var file = row as Dictionary<string, object> ?? throw new FormatException();
                        total = checked(total + Number(file, "length"));
                        var full = name + "/" + string.Join('/', Path(file));
                        if (full.Length > 1024)
                            throw new FormatException();
                        files.Add(full);
                    }
                }
                else
                {
                    total = Number(info, "length");
                    files.Add(name);
                }

                if (files.Distinct(StringComparer.Ordinal).Count() != files.Count)
                    throw new FormatException();
                long size = Number(info, "piece length");
                if (size == 0 || info["pieces"] is not byte[] pieces || pieces.Length % 20 != 0 || pieces.Length / 20 != total / size + (total % size == 0 ? 0 : 1))
                    throw new FormatException();
                return new TorrentPayload(Convert.ToHexStringLower(SHA1.HashData(bytes.AsSpan(reader.InfoStart, reader.InfoLength))), bytes.ToArray(), null, files.ToArray(), name);
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or KeyNotFoundException or OverflowException or DecoderFallbackException or ArgumentException)
            {
                throw new ExecutionProblem("torrent-metainfo-invalid");
            }
        }

        public static ITorrentPayload Magnet(string value)
        {
            if (value.Length > 8192 || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "magnet" || uri.Fragment.Length != 0)
                throw new ExecutionProblem("magnet-invalid");
            var hashes = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0] == "xt").Select(p => Uri.UnescapeDataString(p[1])).ToArray();
            if (hashes.Length != 1 || !hashes[0].StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase))
                throw new ExecutionProblem("magnet-v1-hash-required");
            string hash = hashes[0][9..];
            if (hash.Length == 32)
            {
                int bits = 0, buffer = 0;
                var output = new List<byte>();
                foreach (char c in hash.ToUpperInvariant())
                {
                    int n = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
                    if (n < 0)
                        throw new ExecutionProblem("magnet-invalid");
                    buffer = (buffer << 5) | n;
                    bits += 5;
                    if (bits >= 8)
                    {
                        bits -= 8;
                        output.Add((byte)(buffer >> bits));
                    }
                }

                hash = Convert.ToHexStringLower(output.ToArray());
            }

            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                throw new ExecutionProblem("magnet-invalid");
            var displayNames = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0] == "dn").Select(p => Uri.UnescapeDataString(p[1].Replace('+', ' '))).ToArray();
            var displayName = displayNames.Length == 1 && displayNames[0].Length is > 0 and <= 512 && !displayNames[0].Any(char.IsControl) ? displayNames[0] : null;
            return new TorrentPayload(hash.ToLowerInvariant(), null, value, null, displayName);
        }

        private sealed class Decoder(byte[] bytes)
        {
            public int Position;
            public int InfoStart = -1;
            public int InfoLength;
            private int nodes;
            public object Value(int depth)
            {
                if (depth > 24 || ++nodes > 16384 || Position >= bytes.Length)
                    throw new FormatException();
                byte c = bytes[Position];
                if (c == 'i')
                {
                    int start = ++Position;
                    while (Position < bytes.Length && bytes[Position] != 'e')
                        Position++;
                    string raw = Encoding.ASCII.GetString(bytes, start, Position - start);
                    if (Position++ >= bytes.Length || !long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) || n.ToString(CultureInfo.InvariantCulture) != raw)
                        throw new FormatException();
                    return n;
                }

                if (c is >= (byte)'0' and <= (byte)'9')
                {
                    int start = Position;
                    while (Position < bytes.Length && bytes[Position] != ':')
                        Position++;
                    string raw = Encoding.ASCII.GetString(bytes, start, Position - start);
                    if (Position++ >= bytes.Length || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length.ToString(CultureInfo.InvariantCulture) != raw || length > bytes.Length - Position)
                        throw new FormatException();
                    var result = bytes.AsSpan(Position, length).ToArray();
                    Position += length;
                    return result;
                }

                if (c == 'l')
                {
                    Position++;
                    var list = new List<object>();
                    while (Position < bytes.Length && bytes[Position] != 'e')
                        list.Add(Value(depth + 1));
                    if (Position++ >= bytes.Length)
                        throw new FormatException();
                    return list;
                }

                if (c == 'd')
                {
                    Position++;
                    var map = new Dictionary<string, object>(StringComparer.Ordinal);
                    byte[]? previous = null;
                    while (Position < bytes.Length && bytes[Position] != 'e')
                    {
                        if (Value(depth + 1) is not byte[] key || previous is not null && previous.AsSpan().SequenceCompareTo(key) >= 0)
                            throw new FormatException();
                        previous = key;
                        string text = new UTF8Encoding(false, true).GetString(key);
                        int start = Position;
                        var v = Value(depth + 1);
                        map.Add(text, v);
                        if (depth == 0 && text == "info")
                        {
                            InfoStart = start;
                            InfoLength = Position - start;
                        }
                    }

                    if (Position++ >= bytes.Length)
                        throw new FormatException();
                    return map;
                }

                throw new FormatException();
            }
        }
    }
}
