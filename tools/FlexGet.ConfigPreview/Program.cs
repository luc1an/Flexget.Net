using FlexGet.ConfigPreview;
internal static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };
        return PreviewCommand.Run(args, Console.Out, Console.Error, cancellation.Token);
    }
}
