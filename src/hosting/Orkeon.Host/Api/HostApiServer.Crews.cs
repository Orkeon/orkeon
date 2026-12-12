using System.Net;

namespace Orkeon.Host.Api;

/// <summary><c>GET /crews</c> (issue #544): the crews the daemon hosts, read from the registry alone.</summary>
internal sealed partial class HostApiServer
{
    /// <summary>
    /// Lists the crews of <c>Orkeon:Host:Crews</c> in their order, each with its limit and the runs of it in flight in
    /// this process, whatever started them. Loads no crew and reads no history: it answers with the run history off and
    /// while the host stops. The path and the mounts of a crew stay out: they are physical paths of the server.
    /// </summary>
    private async Task ListCrewsAsync(HttpListenerContext context)
    {
        var running = _registry.Running;
        var crews = _registry.Crews
            .Select(crew => new CrewDto
            {
                Name = crew.Name,
                Description = string.IsNullOrWhiteSpace(crew.Description) ? null : crew.Description,
                MaxConcurrentRuns = crew.Profile.MaxConcurrentRuns,
                // The count TryStart compares with the limit: running == max_concurrent_runs means the next POST is a 429.
                Running = running.Count(run => string.Equals(run.CrewName, crew.Name, StringComparison.OrdinalIgnoreCase)),
            })
            .ToList();
        await WriteAsync(context, 200, new CrewListDto { Crews = crews }).ConfigureAwait(false);
    }
}
