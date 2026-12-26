using FlexGet.DecisionPreview.Cli;
internal static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };
        return DecisionPreviewCommand.Run(args, Console.Out, Console.Error, cancellation.Token);
    }
}
