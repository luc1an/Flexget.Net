using System.Net.Http.Headers;
using System.Text.Json;

namespace FlexGet.Api.Simulation;

internal sealed class TmdbCredential(string value, bool bearer)
{
    internal string Value { get; } = value;
    internal bool Bearer { get; } = bearer;
    internal bool IsValid => Value.Length <= 4096 && !Value.Any(char.IsControl);
    public override string ToString() => "TMDb credential";
}

internal static class TmdbJson
{
    internal static TmdbCredential? Authentication(IConfiguration configuration)
    {
        var token = configuration["FLEXGET_TMDB_READ_TOKEN"];
        if (!string.IsNullOrWhiteSpace(token)) return new(token, true);
        var key = configuration["FLEXGET_TMDB_API_KEY"];
        return string.IsNullOrWhiteSpace(key) ? null : new(key, false);
    }

    internal static JsonDocument Get(HttpClient client, TmdbCredential credential, string path, CancellationToken cancellation)
    {
        if (!credential.IsValid) throw new InvalidOperationException("tmdb-configuration-invalid");
        if (!credential.Bearer) path += (path.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(credential.Value);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.themoviedb.org/3/" + path);
        if (credential.Bearer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException();
        if (response.Content.Headers.ContentLength > 262144) throw new InvalidDataException();
        using var stream = response.Content.ReadAsStreamAsync(cancellation).GetAwaiter().GetResult();
        using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
        while ((count = stream.ReadAsync(chunk, cancellation).AsTask().GetAwaiter().GetResult()) != 0)
        {
            if (buffer.Length + count > 262144) throw new InvalidDataException();
            buffer.Write(chunk, 0, count);
        }
        return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
    }
}
