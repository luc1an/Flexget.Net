using FlexGet.Api.Configuration;

namespace FlexGet.Api.Configuration
{
    public static class TaskEndpoints
    {
        public static void MapTaskReads(this RouteGroupBuilder api)
        {
            api.MapGet("/tasks", (ConfiguredTaskReader tasks, bool? include_config) =>
            {
                try
                {
                    // Never expose raw configuration values until credential redaction is implemented.
                    if (include_config == true) return Results.Problem("Configuration values are unavailable until secrets redaction is implemented.", statusCode: 501);
                    var configured = tasks.Read();
                    return Results.Ok(configured.Select(t => t.Name));
                }
                catch (FileNotFoundException) { return Results.Problem("FlexGet configuration file not found.", statusCode: 503); }
                catch (InvalidOperationException) { return Results.Problem("FlexGet configuration path not configured.", statusCode: 503); }
                catch (InvalidDataException) { return Results.Problem("Invalid FlexGet YAML task configuration.", statusCode: 422); }
                catch (IOException) { return Results.Problem("FlexGet configuration file is unavailable.", statusCode: 503); }
                catch (UnauthorizedAccessException) { return Results.Problem("FlexGet configuration file is unavailable.", statusCode: 503); }
            });
            api.MapGet("/tasks/{task}", (string task, ConfiguredTaskReader tasks) =>
            {
                try
                {
                    var configured = tasks.Read().FirstOrDefault(t => string.Equals(t.Name, task, StringComparison.Ordinal));
                    return configured is null ? Results.NotFound() : Results.Ok(new { name = configured.Name, plugins = configured.Plugins, configAvailable = false, executionEnabled = false });
                }
                catch (FileNotFoundException) { return Results.Problem("FlexGet configuration file not found.", statusCode: 503); }
                catch (InvalidOperationException) { return Results.Problem("FlexGet configuration path not configured.", statusCode: 503); }
                catch (InvalidDataException) { return Results.Problem("Invalid FlexGet YAML task configuration.", statusCode: 422); }
                catch (IOException) { return Results.Problem("FlexGet configuration file is unavailable.", statusCode: 503); }
                catch (UnauthorizedAccessException) { return Results.Problem("FlexGet configuration file is unavailable.", statusCode: 503); }
            });
        }
    }
}
