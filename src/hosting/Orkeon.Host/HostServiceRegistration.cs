using Orkeon.Infrastructure.Configuration;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orkeon.Application.Configuration;
using Orkeon.Host.Api;
using Orkeon.Application.Interfaces.AgentCommunication;
using Orkeon.Infrastructure.AgentCommunication;
using Orkeon.Rag.Onnx.DependencyInjection;

namespace Orkeon.Host;

/// <summary>
/// What the daemon adds to the runner host, and its hosted services in the one order that is
/// correct — kept out of <c>Program.cs</c> so a test builds the very host the binary runs and
/// holds the order.
/// </summary>
internal static class HostServiceRegistration
{
    /// <summary>
    /// The daemon's own registrations on top of <c>RunnerHost</c>'s: its options, the crew
    /// registry and runner, the per-run progress hook, the chat channel, the A2A server when
    /// <c>Orkeon:Host:A2A</c> turns it on, and the hosted services
    /// (<see cref="AddHostLifetimeServices"/>).
    /// </summary>
    public static IServiceCollection AddHostServices(
        this IServiceCollection services,
        IConfiguration configuration,
        HostCrewMountPlan crewPlan)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(crewPlan);

        // The daemon's sections — Orkeon:Host with its A2A, and Discord, Teams and Telegram below — are read once,
        // here, and their instances are what the services get (GAP-35). Bound lazily, a value the
        // binder could not convert escaped the start as a crash when the host built its services.
        // Read now, it refuses the start, naming its key (exit 78).
        var hostSection = HostStartup.ReadSection<OrkeonHostOptions>(configuration, OrkeonHostOptions.SectionName);
        services.AddSingleton(Options.Create(hostSection));

        // Their keys are judged with every section the runner host reads (GAP-40): a key the daemon
        // does not know (a misspelt RunTimeout under Orkeon:Host, say) refuses the start (exit 78),
        // where it used to be read as absent. orkeon run leaves them to the daemon.
        services.DeclareSettingsShape(OrkeonHostOptions.SectionName, typeof(OrkeonHostOptions));
        services.DeclareSettingsShape(Gateway.DiscordChannelOptions.SectionName, typeof(Gateway.DiscordChannelOptions));
        services.DeclareSettingsShape(Gateway.TeamsChannelOptions.SectionName, typeof(Gateway.TeamsChannelOptions));
        services.DeclareSettingsShape(Gateway.TelegramChannelOptions.SectionName, typeof(Gateway.TelegramChannelOptions));

        // The crew→virtual-path map travels with the mounts that made it true: CrewRunner
        // loads a hosted crew by its virtual spelling, never by the operator's disk path.
        services.AddSingleton(crewPlan);

        // The generic host caps the WHOLE stop sequence at HostOptions.ShutdownTimeout
        // (default 30 s). Left alone, an operator raising ShutdownGracePeriod past ~25 s
        // silently truncated their own drain — the docs tell them to scale TimeoutStopSec,
        // and the framework then cut them off underneath it. Budget: the grace, the drain's
        // 5 s teardown wait, and 5 s for the channel to disconnect.
        services.Configure<Microsoft.Extensions.Hosting.HostOptions>(
            o => o.ShutdownTimeout = hostSection.ShutdownGracePeriod + TimeSpan.FromSeconds(10));

        // The allow-list of LLM profiles hosted crews may name (GAP-17): third-party crews
        // pick a profile by name, and the operator decides which names answer.
        services.Configure<Orkeon.Infrastructure.LLMs.Profiles.LlmProfileAccessOptions>(
            o => o.AllowedProfiles = hostSection.LlmProfiles);

        // The ONNX cross-encoder the balanced and quality RAG profiles rerank with (GAP-25):
        // RunnerHost registers the RAG subsystem, each binary adds the reranker, so a hosted
        // crew's knowledge: offers the same profiles as orkeon run. Weights are embedded and
        // loaded on first use: a host whose crews never rerank pays nothing.
        services.AddOrkeonOnnxReranker();
        // ADR-020: Llm:Provider = agent-cli (experimental), with its Llm:AgentCli settings.
        Orkeon.Interop.AgentCli.DependencyInjection.AgentCliServiceCollectionExtensions.AddOrkeonAgentCli(services);

        services.AddSingleton<CrewHostRegistry>();
        services.AddSingleton<CrewRunner>();
        services.AddSingleton<ICrewRunner>(sp => sp.GetRequiredService<CrewRunner>());

        // Other agents run the exposed crews over A2A (GAP-23) — only when the operator turns it
        // on: a daemon must not open a port nobody asked for.
        if (hostSection.A2A.Enabled)
            services.AddHostA2A(configuration, hostSection.A2A);

        // The run API and the probes (FWK-14): the idempotency keys, the daemon's readiness checks, and the
        // listener (a hosted service that does nothing unless Orkeon:Host:Api:Enabled, started by AddHostLifetimeServices).
        services.AddSingleton(sp => new Api.RunIdempotencyStore(
            hostSection.Api.IdempotencyTtl, hostSection.Api.IdempotencyMaxKeys, sp.GetService<TimeProvider>()));
        services.AddHostReadinessChecks();

        // One progress hook per run scope: the strategies dispatch task completions into it,
        // and CrewRunner wires its callback to the conversation watching the run. This is
        // what makes "reports progress as tasks finish" true rather than documented.
        services.AddScoped<RunProgressHook>();

        // The run history (FWK-08) and the host-wide stream: a run puts the strategies' task events in front of the progress
        // hook, which keeps receiving every callback; the stream drops all but the run's status at once, so with the history
        // off a run pays for little more than the observer.
        services.AddScoped<HostRunRecording>();
        // The source of the host API's host-wide stream, GET /events (#545), history or not: each run publishes its status
        // events to it, and nothing is redacted nor copied while no stream wants them.
        services.AddSingleton<HostEventHub>();

        // A question a hosted run puts to a human is held for its answer (POST /runs/{id}/input), 30 minutes unless the
        // settings say otherwise, then the run suspends with the question persisted (FWK-23).
        // The `human_input` tool and its provider: the daemon had none, so a crew that asked a human could not load here.
        Orkeon.Infrastructure.DependencyInjection.HumanInputExtensions.AddOrkeonHumanInput(services);
        // Whether the host keeps files or not: a crew that names `chat_attach` loads, and each call says what it may.
        Orkeon.Hosting.Conversations.ChatAttachExtensions.AddOrkeonChatAttach(services);
        Orkeon.Infrastructure.DependencyInjection.HumanInputExtensions.UseHoldByDefault(services, TimeSpan.FromMinutes(30));
        services.AddScoped<Orkeon.Application.Crew.ICrewExecutionHook>(
            sp => sp.GetRequiredService<HostRunRecording>().Hook(sp.GetRequiredService<RunProgressHook>()));

        // The agent loops' events of a recorded run (agent.compacted, agent.skills, agent.route, agent.effort, agent.pruned): scoped like
        // the orchestrator that holds them, over the run's publisher read at each write, since the recording opens it after
        // the run's scope exists. Nothing is written when the history is off: the host-wide stream carries none of them.
        Orkeon.Hosting.Runs.AgentRunEventObservers.AddAgentRunEventObservers(services, ServiceLifetime.Scoped, sp =>
        {
            var recording = sp.GetRequiredService<HostRunRecording>();
            return new Orkeon.Hosting.Runs.DeferredRunEventSink(() => recording.Events);
        });

        services.AddSingleton(Options.Create(
            HostStartup.ReadSection<Gateway.DiscordChannelOptions>(configuration, Gateway.DiscordChannelOptions.SectionName)));
        services.AddSingleton(Options.Create(
            HostStartup.ReadSection<Gateway.TeamsChannelOptions>(configuration, Gateway.TeamsChannelOptions.SectionName)));
        services.AddSingleton(Options.Create(
            HostStartup.ReadSection<Gateway.TelegramChannelOptions>(configuration, Gateway.TelegramChannelOptions.SectionName)));

        // The bounds of the images a run's tasks are shown (Orkeon:MultiModal).
        Orkeon.Infrastructure.MultiModal.MultiModalServiceExtensions.AddOrkeonMultiModal(services, configuration);

        // The conversations' files, when the operator turns them on: nothing of them is registered otherwise. Their
        // retention touches no run, and starts before anything can start one.
        if (hostSection.Files.Enabled)
        {
            services.TryAddSingleton<HostApiOptionalServices>();
            services.AddSingleton<Files.ConversationFiles>();
            services.AddSingleton<Files.CrewFileFolders>();
            // The path validator keeps to the working directory: a root elsewhere is allowed as the sandbox session's is,
            // and one it already holds is not widened. No mount but the conversations' own reaches it: the start was refused,
            // and the registry refuses each access that would (FileSystemRegistry.ReservedFolder).
            services.PostConfigure<PathSecurityOptions>(options => Files.HostFilesStartup.Allow(options, hostSection.Files.Root));
            services.AddHostedService<Files.ConversationRetentionService>();
        }

        // The MCP connection, the A2A server, the chat channel, the crew host — in that order,
        // which is both start order and stop order reversed.
        services.AddHostLifetimeServices();
        return services;
    }

    /// <summary>
    /// The A2A server of the exposed crews (GAP-23). The host's router first: it is what the
    /// card lists and what a task runs through, and <c>AddOrkeonA2A</c> registers its own agent
    /// router — and the process-wide agent directory that router reads, which would share every
    /// run's agents with the next — only when no router is.
    /// </summary>
    private static void AddHostA2A(this IServiceCollection services, IConfiguration configuration, HostA2AOptions a2a)
    {
        services.AddSingleton<IA2ATaskRouter, HostedCrewA2ARouter>();

        // The A2A section as the daemon means it: the listener from Orkeon:Host:A2A, and no
        // EnableServer — which would register a hosted service starting a second server, at the
        // wrong place in the start order; HostA2AService starts the one registered below. The rest
        // of the section is read as written: the card's identity, A2A:Security and the bearer
        // validators its AzureAD/Oidc subsections declare. An EnableServer, Host or Port the
        // operator wrote under A2A is refused at start (HostA2AService), not overridden in silence.
        var a2aConfiguration = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["A2A:EnableServer"] = "false",
                ["A2A:Host"] = a2a.Host,
                ["A2A:Port"] = a2a.Port.ToString(CultureInfo.InvariantCulture),
            })
            .Build();

        // Read at start, like the daemon's own sections (GAP-35): AddOrkeonA2A binds the A2A section
        // and its bearer validators now, and A2A:Security is bound when the server is built — a
        // value the binder cannot convert crashed the start there. Read here, it refuses it (78).
        _ = HostStartup.ReadSection<A2ASecurityOptions>(a2aConfiguration, "A2A:Security");
        try
        {
            services.AddOrkeonA2A(a2aConfiguration);
        }
        catch (InvalidOperationException ex)
        {
            throw new HostConfigurationException(ex.Message, ex);
        }

        services.TryAddSingleton<IA2AServer, A2AServer>();
    }

    /// <summary>
    /// Registers the hosted services. They start in this order and stop in the reverse one:
    /// <list type="number">
    /// <item><see cref="McpConnectionService"/> first, so the MCP servers' tools are in the
    /// registry before the channel can deliver a message that loads a crew, and so the servers
    /// stay connected until every run has drained (GAP-11);</item>
    /// <item><see cref="ToolBridgeConnectionService"/> right after, so the tools the bridge runs are in place before a
    /// crew resolves them (#445);</item>
    /// <item><see cref="HostA2AService"/>, after MCP for the same reason — a task loads a crew —
    /// and before the chat channel and the crew host, so it stops after the drain and a run in
    /// flight still answers the peer that asked for it (GAP-23);</item>
    /// <item><see cref="Api.HostApiServer"/> (FWK-14), after the A2A server for the same reasons and, like it, stopped after
    /// the drain, so a client keeps reading its run while it finishes;</item>
    /// <item>the chat channel before the crew host, so it stops after it — the drain must run
    /// while the channel can still deliver, or the grace period keeps runs alive to produce
    /// answers nobody can receive;</item>
    /// <item><see cref="CrewHostService"/>, whose stop is the drain.</item>
    /// </list>
    /// </summary>
    public static IServiceCollection AddHostLifetimeServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<McpConnectionService>();
        services.AddHostedService<ToolBridgeConnectionService>();
        services.AddHostedService<HostA2AService>();
        services.TryAddSingleton<Api.HostApiOptionalServices>();
        services.AddHostedService<Api.HostApiServer>();
        services.AddHostedService<Gateway.ChatChannelService>();
        services.AddHostedService<CrewHostService>();
        return services;
    }
}
