using FlexGet.Api.Import;

internal static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, press) => { press.Cancel = true; cancellation.Cancel(); };
        return LegacyAssessmentCommand.Run(args, Console.Out, Console.Error, cancellation.Token);
    }
}
