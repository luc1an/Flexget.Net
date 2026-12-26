using System.Text.Json;
using FlexGet.ConfigurationPreview;

namespace FlexGet.ConfigPreview
{
    public static class PreviewCommand
    {
        public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation = default)
        {
            try
            {
                if (args.Length != 4 || args[0] != "--config-copy" || args[2] != "--report") throw new InvalidDataException();
                var report = TaskPreviewReader.Preview(LocalPreviewFiles.ReadText(args[1]), cancellation);
                var payload = JsonSerializer.Serialize(report, new JsonSerializerOptions
                { WriteIndented = true, NewLine = "\n", PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                cancellation.ThrowIfCancellationRequested();
                LocalPreviewFiles.WriteReport(args[3], payload, args[1]);
                stdout.WriteLine("Offline compatibility preview written; no task executed.");
                return 0;
            }
            catch { stderr.WriteLine("Configuration preview failed; no private details emitted."); return 1; }
        }
    }
}
