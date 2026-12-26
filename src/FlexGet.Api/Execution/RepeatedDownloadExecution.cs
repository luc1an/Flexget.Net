using FlexGet.Api.Simulation;
using FlexGet.StatefulCompatibility;

namespace FlexGet.Api.Execution
{
    /// <summary>
    /// Whether a task execution may submit anything when a history it loaded holds a quality of
    /// an episode downloaded more than once. Such a task could not be evaluated at all, so
    /// nothing of it was submitted, until the acceptance evaluator learned the release order of
    /// FlexGet. Submitting from it is something an operator turns on after looking at the
    /// previews. The withholding is task wide on purpose: it keeps what an execution submits
    /// what it was before.
    /// <para>
    /// This only withholds. It decides nothing about an episode: simulations and plans report the
    /// decision of the evaluator whatever the setting says. A withheld entry is blocked, never
    /// failed: it is not remembered as a failure, it reserves nothing, and a later execution
    /// considers it afresh.
    /// </para>
    /// </summary>
    internal static class RepeatedDownloadExecution
    {
        /// <summary>The operator setting. Only the exact value "true" enables it.</summary>
        internal const string Setting = "FLEXGET_REPEATED_DOWNLOAD_EXECUTION_ENABLED";
        internal const string WithheldReason = "repeated-download-history-withheld";
        internal const string WithheldTrace = "execution-policy:repeated-download-history:withheld";
        internal const string AuthorizedTrace = "execution-policy:repeated-download-history:authorized";

        internal static bool Enabled(IConfiguration configuration) => configuration[Setting] == "true";

        /// <summary>
        /// The condition that used to make a task unevaluable: any loaded series history, whether
        /// or not an entry concerns the repeated episode, holds two downloaded releases of one
        /// episode and quality.
        /// </summary>
        internal static bool InHistory(SyntheticState? state) => state is not null &&
            (state.EpisodeAcceptance is { } single ? state.SeriesHistories.Append(single) : state.SeriesHistories)
                .Any(history => history.Releases.Where(release => release.Downloaded)
                    .GroupBy(release => (release.Identifier, release.Quality)).Any(group => group.Count() > 1));

        /// <summary>Whether the entry must not be submitted under the current setting.</summary>
        internal static bool Withholds(IConfiguration configuration, SimulationEntry entry) =>
            entry.TaskHasRepeatedDownloads && !Enabled(configuration);

        /// <summary>The trace of an entry in an execution, saying what the setting did to it.</summary>
        internal static string[] Trace(IConfiguration configuration, SimulationEntry entry) =>
            entry.TaskHasRepeatedDownloads && entry.Decision == "accepted"
                ? [.. entry.Trace, Enabled(configuration) ? AuthorizedTrace : WithheldTrace]
                : entry.Trace;
    }
}
