using System.Text;
using System.Net.Http.Headers;
using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Configuration;

public static class ConfigurationEditorEndpoints
{
    public static void MapConfigurationEditor(this RouteGroupBuilder api)
    {
        // Same administrator-only authenticated management surface as source uploads.
        // The current identity model has bootstrap administrators, not user roles.
        var group = api.MapGroup("/management/configuration").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        { context.HttpContext.Response.Headers.CacheControl = "no-store"; return await next(context); });
        group.MapGet("", (ImportedSources sources) =>
        {
            try { return Results.Ok(new { yaml = sources.ReadRawConfiguration(), saveEnabled = sources.Enabled, maxConfigurationBytes = TaskYamlMetadata.MaximumBytes }); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
            { return Results.Problem("Active configuration is unavailable or exceeds the supported text limits.", statusCode: 503); }
        });
        group.MapPost("/validate", (HttpContext context, ImportedSources sources) => Submit(context, sources, false)).WithName("ValidateRawConfiguration");
        group.MapPut("", (HttpContext context, ImportedSources sources) => Submit(context, sources, true)).WithName("SaveRawConfiguration");
    }

    private static async Task<IResult> Submit(HttpContext context, ImportedSources sources, bool save)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
            contentType.MediaType is not ("text/plain" or "application/yaml") ||
            contentType.CharSet is { } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            return Results.Problem("Submit raw UTF-8 YAML as text/plain or application/yaml.", statusCode: 415);
        if (save && !sources.Enabled) return Results.Problem("Private managed source storage is not enabled; mounted configuration is read only.", statusCode: 503);
        using var receiving = save ? sources.TryReceive() : null;
        if (save && receiving is null) return Results.Conflict(new { error = "Another configuration save or source upload is in progress." });
        try
        {
            var bytes = new byte[TaskYamlMetadata.MaximumBytes + 1];
            int count = await context.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, context.RequestAborted);
            if (count > TaskYamlMetadata.MaximumBytes) return Results.Problem("Configuration exceeds the 1 MiB UTF-8 limit.", statusCode: 413);
            var yaml = new UTF8Encoding(false, true).GetString(bytes, 0, count);
            var report = ConfigurationEditor.Validate(yaml, context.RequestAborted);
            if (!report.Valid) return Results.UnprocessableEntity(report);
            if (!save) return Results.Ok(report);
            var history = context.RequestServices.GetRequiredService<Execution.IExecutionHistoryStore>() as Execution.ExecutionHistoryStore;
            var taskCount = sources.SaveConfiguration(yaml, context.RequestAborted,
                configurationOnly: history?.InstallationAuthority()?.Authority == Execution.ExecutionHistoryStore.NativeAuthority);
            return taskCount is null ? Results.Conflict(new { error = "Another configuration save or source upload is in progress." }) :
                Results.Ok(new { saved = true, taskCount, validation = report });
        }
        catch (DecoderFallbackException) { return Results.UnprocessableEntity(new { error = "Configuration must be valid UTF-8." }); }
        catch (BadHttpRequestException error) { return Results.Problem(error.StatusCode == 413 ? "Configuration exceeds the 1 MiB limit." : "Configuration request could not be read.", statusCode: error.StatusCode == 413 ? 413 : 400); }
        catch (Exception error) when (error is InvalidDataException or SqliteException or LegacySeriesSchemaException or InvalidOperationException or InvalidCastException)
        { return Results.UnprocessableEntity(new { error = "Configuration could not be activated with the current standalone SQLite snapshot. The previous configuration remains active." }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Results.Problem("Configuration storage is unavailable. The previous configuration remains active.", statusCode: 503); }
    }
}
