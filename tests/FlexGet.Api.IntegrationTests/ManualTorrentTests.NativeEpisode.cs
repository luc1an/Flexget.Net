using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed partial class ManualTorrentTests
    {
        /// <summary>
        /// S1: a manual addition of a series episode whose identity is established (high-confidence
        /// classification of a native series) reserves the episode as a task would. Removing the
        /// receipt does not release it; another series or an unestablished identity reserves nothing.
        /// </summary>
        [Theory]
        [InlineData("Wardens", true)]
        [InlineData("Unregistered", false)]
        public async Task S1_AManualEpisodeAdditionReservesTheEpisodeDurablyWhenItsIdentityIsEstablished(string native, bool reserved)
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var owner = await Owner(factory);
            factory.Services.GetRequiredService<NativeStateStore>().RegisterSeries(owner, native);

            var receipt = await Confirm(client, await Inspect(client, "https://fixture.invalid/Wardens.S02E04.1080p.torrent"));

            var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var submissions = factory.Services.GetRequiredService<TransmissionSubmissionService>();
            var endpoint = submissions.Endpoint(TransmissionSettings.Read(factory.Services.GetRequiredService<IConfiguration>()));
            var key = history.Identity(endpoint + ":episode:wardens:S02E04");
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(reserved, history.HasIdentity(key));
            // Removing the presentation receipt keeps the reservation.
            using (await client.DeleteAsync("/api/execution/history/" + receipt.GetProperty("id").GetString())) { }
            Assert.Equal(reserved, history.HasIdentity(key));
        }
    }
}
