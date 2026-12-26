using System.Runtime.CompilerServices;

// The notification internals are visible to the test projects only. They hold the
// deterministic seams of the transports: the resolver, the handler and the bounded
// timeout of one delivery.
[assembly: InternalsVisibleTo("FlexGet.CompatibilityTests")]
[assembly: InternalsVisibleTo("FlexGet.Api.IntegrationTests")]
