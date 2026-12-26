using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using Microsoft.Extensions.Configuration;
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {

        // Operator-only probe. Never called by automated tests or the web application.
        if (args.Length != 1 || args[0] != "--confirm-submit-harmless-test-torrent")
        {
            Console.WriteLine("Manual use only. Requires explicit submission flag, enabled execution and interactive confirmation.");
            return 2;
        }
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        if (!TransmissionSettings.Enabled(config)) { Console.WriteLine("Execution is disabled."); return 2; }
        Console.WriteLine("This will add one paused, private, trackerless test torrent. It never reads your RSS feed or changes existing torrents.");
        Console.Write("Type SUBMIT to authorize: ");
        if (Console.ReadLine() != "SUBMIT") { Console.WriteLine("Cancelled."); return 2; }
        try
        {
            var settings = TransmissionSettings.Read(config) with { Paused = true, Labels = [] };
            var client = new TransmissionClient(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var session = await client.Verify(settings, timeout.Token);
            const string name = "FlexGet.NET harmless integration test.txt";
            var prefix = Encoding.UTF8.GetBytes("d4:infod6:lengthi1e4:name" + name.Length + ":" + name + "12:piece lengthi16384e6:pieces20:");
            var bytes = prefix.Concat(SHA1.HashData("x"u8)).Concat(Encoding.ASCII.GetBytes("7:privatei1eee")).ToArray();
            var payload = TorrentMetainfo.Parse(bytes);
            var result = await client.Find(settings, payload.Hash, timeout.Token) ?? await client.Add(settings, payload, session, timeout.Token);
            Console.WriteLine($"RPC {session.RpcVersion}: {(result.Duplicate ? "already present; unchanged" : "test torrent submitted paused")}. ID {result.Id}. Hash {result.Hash}.");
            Console.WriteLine("Cleanup, if desired, is an operator action in Transmission. This probe does not remove torrents or data.");
            return 0;
        }
        catch (ExecutionProblem e) { Console.Error.WriteLine(e.Message); return 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { Console.Error.WriteLine("Manual test unavailable or cancelled."); return 1; }
    }
}
